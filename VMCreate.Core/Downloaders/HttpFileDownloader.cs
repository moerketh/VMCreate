using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace VMCreate
{
    public interface IDownloader
    {
        Task<string> DownloadFileAsync(string uri, CancellationToken cancellationToken, IProgress<CreateVMProgressInfo>? progressReportInfo, bool useCache);
    }

    public class HttpFileDownloader : IDownloader
    {
        private readonly ILogger<HttpFileDownloader> _logger;
        private readonly IHttpStreamProvider _streamProvider;
        private readonly IFileStreamProvider _fileStreamProvider;
        private readonly IStreamCopierWithProgress _streamCopier;

        public HttpFileDownloader(ILogger<HttpFileDownloader> logger, IHttpStreamProvider streamProvider, IFileStreamProvider fileStreamProvider, IStreamCopierWithProgress streamCopier)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _streamProvider = streamProvider ?? throw new ArgumentNullException(nameof(streamProvider));
            _fileStreamProvider = fileStreamProvider ?? throw new ArgumentNullException(nameof(fileStreamProvider));
            _streamCopier = streamCopier ?? throw new ArgumentNullException(nameof(streamCopier));
        }

        public async Task<string> DownloadFileAsync(string uri, CancellationToken cancellationToken, IProgress<CreateVMProgressInfo>? progressReportInfo, bool useCache)
        {
            const int MaxRetries = 3;
            int attempt = 0;
            string filePath = string.Empty;

            while (attempt < MaxRetries)
            {
                try
                {
                    attempt++;
                    _logger.LogInformation("Download attempt {Attempt} for URI: {Uri}", attempt, uri);

                    DateTime startTime = DateTime.Now;

                    using var response = await _streamProvider.GetResponseAsync(uri, cancellationToken);

                    string finalUri = response.RequestMessage!.RequestUri!.ToString();
                    long? contentLength = response.Content.Headers.ContentLength;

                    var parsedUri = new Uri(finalUri);
                    var rawFileName = Path.GetFileName(parsedUri.LocalPath);
                    rawFileName = new string(rawFileName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
                    filePath = Path.Combine(Path.GetTempPath(), rawFileName);

                    var (writeStream, isCached) = await _fileStreamProvider.GetWriteStreamAsync(filePath, useCache);

                    if (isCached)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        return filePath;
                    }

                    var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken);

                    using (writeStream)
                    {
                        await _streamCopier.CopyAsync(contentStream, writeStream!, contentLength, finalUri, progressReportInfo, cancellationToken);
                    }

                    // Post-download size verification (only when writing to a real file)
                    if (contentLength.HasValue && File.Exists(filePath))
                    {
                        long actualSize = new FileInfo(filePath).Length;
                        if (actualSize != contentLength.Value)
                        {
                            _logger.LogError("Download size mismatch: expected {Expected} bytes, got {Actual} bytes. Deleting corrupt file.",
                                contentLength.Value, actualSize);
                            File.Delete(filePath);
                            throw new IOException($"Downloaded file is incomplete: expected {contentLength.Value} bytes but received {actualSize} bytes.");
                        }
                    }

                    double duration = (DateTime.Now - startTime).TotalSeconds;
                    double avgSpeedMBps = contentLength.HasValue ? (contentLength.Value / duration) / 1024 / 1024 : 0;
                    _logger.LogInformation("Download completed in {Duration:F2} seconds. Average speed: {AvgSpeed:F2} MB/s", duration, avgSpeedMBps);

                    return filePath;
                }
                catch (OperationCanceledException)
                {
                    _logger.LogWarning("Download cancelled for URI: {Uri}", uri);
                    if (File.Exists(filePath))
                    {
                        File.Delete(filePath);
                        _logger.LogWarning("Deleted temporary download file: {FilePath}", filePath);
                    }
                    throw;
                }
                catch (HttpRequestException ex) when (IsPermanentFailure(ex.StatusCode))
                {
                    // A missing or forbidden file does not appear on a retry.
                    _logger.LogError(ex, "Download failed for URI: {Uri} with HTTP {StatusCode}; not retrying", uri, (int)ex.StatusCode!.Value);
                    throw new Exception(
                        $"Download failed: {uri} returned HTTP {(int)ex.StatusCode!.Value} ({ex.StatusCode}). " +
                        "The file is not available on the server; the image may have been renamed or removed upstream.", ex);
                }
                catch (HttpRequestException ex)
                {
                    _logger.LogError(ex, "Download attempt {Attempt} failed for URI: {Uri}", attempt, uri);
                    if (attempt >= MaxRetries)
                    {
                        throw new Exception($"Failed to download after {MaxRetries} attempts: {ex.Message}", ex);
                    }
                    await Task.Delay(1000 * (int)Math.Pow(2, attempt - 1), cancellationToken);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Unexpected error during download attempt {Attempt} for URI: {Uri}", attempt, uri);
                    throw;
                }
            }
            return filePath;
        }

        /// <summary>
        /// A 4xx answer is final, except 408 (timeout) and 429 (rate limit),
        /// which are worth another attempt. No status (a network fault) and
        /// 5xx keep the retry loop.
        /// </summary>
        internal static bool IsPermanentFailure(HttpStatusCode? status)
            => status is { } code
               && (int)code >= 400 && (int)code < 500
               && code != HttpStatusCode.RequestTimeout
               && code != HttpStatusCode.TooManyRequests;
    }
}
