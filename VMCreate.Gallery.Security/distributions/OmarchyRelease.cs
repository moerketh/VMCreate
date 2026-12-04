using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VMCreate.Gallery
{
    /// <summary>
    /// The latest stable Omarchy release and the installer ISO that matches it,
    /// shared by the <see cref="Omarchy"/> and <see cref="BlackArchOmarchy"/> loaders.
    /// <para>
    /// The release tag comes from GitHub, but the ISOs live on the
    /// iso.omarchy.org mirror, not as release assets, so the ISO URL has to be
    /// derived from the tag. Upstream has renamed the file before: 4.5.0 is
    /// published as <c>omarchy-4.5.0-x86.iso</c>, and the older
    /// <c>omarchy-{version}.iso</c> name now returns 404 for every release.
    /// The resolver probes the known names with HEAD and picks the first that
    /// exists, so a rename surfaces in the log and the gallery instead of as a
    /// 404 halfway through a deployment.
    /// </para>
    /// </summary>
    internal sealed record OmarchyRelease(string Version, string IsoUri)
    {
        internal const string LatestReleaseUrl = "https://api.github.com/repos/omacom/omarchy/releases/latest";
        internal const string IsoBaseUrl = "https://iso.omarchy.org/";

        /// <summary>The GNU-format sha256 sidecar that sits next to every ISO.</summary>
        public string ChecksumUri => IsoUri + ".sha256";

        /// <summary>
        /// ISO file names to try for a version, current naming first. When no
        /// candidate can be confirmed the first one is used.
        /// </summary>
        internal static IReadOnlyList<string> CandidateIsoUris(string bareVersion) => new[]
        {
            IsoBaseUrl + $"omarchy-{bareVersion}-x86.iso",
            IsoBaseUrl + $"omarchy-{bareVersion}.iso",
        };

        public static async Task<OmarchyRelease> ResolveLatestAsync(HttpClient client, CancellationToken cancellationToken)
        {
            using var response = await client.GetAsync(LatestReleaseUrl, cancellationToken);
            response.EnsureSuccessStatusCode();

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            string tag = doc.RootElement.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(tag))
                throw new Exception("Omarchy latest release has no tag_name.");

            // Tag is "v4.5.0"; the ISO name carries the version without the "v".
            string bareVersion = tag.TrimStart('v', 'V');
            var candidates = CandidateIsoUris(bareVersion);

            foreach (string uri in candidates)
            {
                if (await ExistsAsync(client, uri, cancellationToken))
                    return new OmarchyRelease(bareVersion, uri);
            }

            // Nothing confirmed: the mirror may be unreachable right now, which
            // must not hide the item. Use the current naming; the download step
            // reports a clear 404 if it really is missing.
            return new OmarchyRelease(bareVersion, candidates[0]);
        }

        private static async Task<bool> ExistsAsync(HttpClient client, string uri, CancellationToken cancellationToken)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Head, uri);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                return response.IsSuccessStatusCode;
            }
            catch (HttpRequestException)
            {
                return false;
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // HttpClient timeout, not a caller cancellation.
                return false;
            }
        }
    }
}
