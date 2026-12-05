using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VMCreate.Gallery
{
    /// <summary>
    /// Gallery loader for Omarchy (unofficial) — the Arch Linux + Hyprland
    /// distribution from DHH. Loads the latest stable installer ISO from the
    /// official mirror and deploys it fully unattended through Omarchy's native
    /// cidata seed mechanism (see <c>VMCreate.Cidata.CidataSeedBuilder</c>):
    /// a NoCloud-style seed ISO labeled <c>cidata</c> drives the installer's
    /// autoinstall mode — no interactive prompts, and the installer itself
    /// enables sshd for the created user.
    /// <para>
    /// The latest stable release is the default. When GitHub has a newer
    /// pre-release (a release candidate) with an ISO on the mirror, it is
    /// offered as a second release, so upcoming versions can be test-deployed
    /// before they ship.
    /// </para>
    /// </summary>
    public class Omarchy : IGalleryLoader
    {
        // Pinned to the quattro branch tip at development time; a floating branch
        // ref would 404 the gallery icon if the upstream branch is ever deleted.
        private const string SymbolUrl = "https://raw.githubusercontent.com/omacom/omarchy/28ceaae70ebac3a0edcc21f2faa77a90dc6d404c/logo.svg";
        private const string Publisher = "Omarchy (unofficial)";

        private readonly IHttpClientFactory _clientFactory;

        public Omarchy(IHttpClientFactory clientFactory)
        {
            _clientFactory = clientFactory ?? throw new ArgumentNullException(nameof(clientFactory));
        }

        public async Task<List<GalleryItem>> LoadGalleryItems(CancellationToken cancellationToken = default)
        {
            var client = _clientFactory.CreateClient();
            client.DefaultRequestHeaders.Add("User-Agent", ProductInfo.UserAgent);

            var release = await OmarchyRelease.ResolveLatestAsync(client, cancellationToken);
            string bareVersion = release.Version;
            var prerelease = await OmarchyRelease.TryResolvePrereleaseAsync(client, release, cancellationToken);

            return new List<GalleryItem>
            {
                new()
                {
                    // One item with a release switcher, like Kali; the version
                    // shows in the switcher and the Version field.
                    Name = "Omarchy",
                    Publisher = Publisher,
                    Description = "Omarchy — Arch Linux with the Hyprland Wayland desktop, installed fully unattended via the native cidata seed ISO. The installer creates the user below with sudo and enables SSH.",
                    SymbolUri = SymbolUrl,
                    // The ISO lives on the iso.omarchy.org mirror, not as a GitHub
                    // release asset; OmarchyRelease resolves its current file name.
                    DiskUri = release.IsoUri,
                    ChecksumUri = release.ChecksumUri,
                    ChecksumAlgorithm = "sha256",
                    SecureBoot = "false",
                    Version = bareVersion,
                    Category = "Security",
                    LinuxDistro = LinuxDistro.Arch,
                    // The cidata seed bakes these credentials into the install:
                    // InitialUsername becomes the created sudo user, InitialPassword
                    // its password (hashed with SHA-512 crypt on the seed).
                    InitialUsername = "omarchy",
                    InitialPassword = "omarchy",
                    HasUnattendedInstallPath = true,
                    // Marks the item for Omarchy-only tailoring: the GUI shows
                    // the required passwordless-sudo bootstrap card, and the
                    // post-boot pipeline gates the bootstrap/teardown steps on
                    // this tag.
                    Tags = new List<string> { "omarchy" },
                    IsRecommended = false,
                    LastUpdated = FormatDate(release.PublishedAt),
                    ReleaseVariants = BuildVariants(release, prerelease),
                },
            };
        }

        internal static List<ReleaseVariant> BuildVariants(OmarchyRelease stable, OmarchyRelease? prerelease)
        {
            var variants = new List<ReleaseVariant>
            {
                new()
                {
                    Id = "stable",
                    DisplayName = $"Stable ({stable.Version})",
                    Description = "The latest Omarchy release.",
                    DiskUri = stable.IsoUri,
                    ChecksumUri = stable.ChecksumUri,
                    Version = stable.Version,
                    LastUpdated = FormatDate(stable.PublishedAt),
                    IsDefault = true,
                },
            };

            if (prerelease != null)
            {
                variants.Add(new ReleaseVariant
                {
                    Id = "prerelease",
                    DisplayName = $"Pre-release ({prerelease.Version})",
                    Description = "Release candidate from GitHub, for testing that the next Omarchy still deploys. Expect rough edges.",
                    DiskUri = prerelease.IsoUri,
                    ChecksumUri = prerelease.ChecksumUri,
                    Version = prerelease.Version,
                    LastUpdated = FormatDate(prerelease.PublishedAt),
                    IsDefault = false,
                });
            }

            return variants;
        }

        private static string? FormatDate(DateTimeOffset? at)
            => at?.LocalDateTime.ToLongDateString();
    }
}
