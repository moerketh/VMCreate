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
    internal sealed record OmarchyRelease(string Version, string IsoUri, DateTimeOffset? PublishedAt = null)
    {
        internal const string LatestReleaseUrl = "https://api.github.com/repos/omacom/omarchy/releases/latest";

        /// <summary>Newest first; pre-releases and drafts included.</summary>
        internal const string ReleasesUrl = "https://api.github.com/repos/omacom/omarchy/releases?per_page=20";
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
            var published = PublishedAtOf(doc.RootElement);

            string? confirmed = await FirstExistingIsoAsync(client, bareVersion, cancellationToken);

            // Nothing confirmed: the mirror may be unreachable right now, which
            // must not hide the item. Use the current naming; the download step
            // reports a clear 404 if it really is missing.
            return new OmarchyRelease(bareVersion, confirmed ?? CandidateIsoUris(bareVersion)[0], published);
        }

        /// <summary>
        /// The newest GitHub pre-release (e.g. <c>v4.6.0-rc3</c>) when it is
        /// newer than <paramref name="stable"/> and its ISO is on the mirror;
        /// otherwise null. Best-effort, like Kali's weekly build: a failure
        /// here only hides the pre-release choice.
        /// </summary>
        public static async Task<OmarchyRelease?> TryResolvePrereleaseAsync(
            HttpClient client, OmarchyRelease stable, CancellationToken cancellationToken)
        {
            try
            {
                using var response = await client.GetAsync(ReleasesUrl, cancellationToken);
                if (!response.IsSuccessStatusCode)
                    return null;

                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                var candidate = PickPrerelease(doc.RootElement, stable);
                if (candidate == null)
                    return null;

                // Unlike the stable release, an unconfirmed pre-release ISO is
                // not offered: a release candidate that never got an ISO would
                // otherwise sit in the switcher as a guaranteed 404.
                string? iso = await FirstExistingIsoAsync(client, candidate.Value.Version, cancellationToken);
                return iso == null ? null : new OmarchyRelease(candidate.Value.Version, iso, candidate.Value.PublishedAt);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException
                                       || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                return null;
            }
        }

        /// <summary>
        /// From a GitHub releases array (newest first), the first non-draft
        /// pre-release published after <paramref name="stable"/>. Once a stable
        /// release ships, its own release candidates are older and drop out.
        /// </summary>
        internal static (string Version, DateTimeOffset? PublishedAt)? PickPrerelease(JsonElement releases, OmarchyRelease stable)
        {
            if (releases.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var release in releases.EnumerateArray())
            {
                bool prerelease = release.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True;
                bool draft = release.TryGetProperty("draft", out var dr) && dr.ValueKind == JsonValueKind.True;
                if (!prerelease || draft)
                    continue;

                string tag = release.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(tag))
                    continue;

                var published = PublishedAtOf(release);
                if (stable.PublishedAt is { } stableAt && published is { } preAt && preAt <= stableAt)
                    return null;

                return (tag.TrimStart('v', 'V'), published);
            }
            return null;
        }

        private static DateTimeOffset? PublishedAtOf(JsonElement release)
            => release.TryGetProperty("published_at", out var p) && p.ValueKind == JsonValueKind.String
               && DateTimeOffset.TryParse(p.GetString(), System.Globalization.CultureInfo.InvariantCulture,
                      System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
                ? at
                : null;

        private static async Task<string?> FirstExistingIsoAsync(HttpClient client, string bareVersion, CancellationToken cancellationToken)
        {
            foreach (string uri in CandidateIsoUris(bareVersion))
            {
                if (await ExistsAsync(client, uri, cancellationToken))
                    return uri;
            }
            return null;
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
