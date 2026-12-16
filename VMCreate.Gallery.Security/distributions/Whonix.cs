using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VMCreate.Gallery.distributions;

namespace VMCreate.Gallery
{
    /// <summary>
    /// Static loader for Whonix LXQt. Whonix ships one VirtualBox OVA holding
    /// two VMs, so the gallery offers two cards over the same download:
    /// <list type="bullet">
    /// <item>the Gateway, which runs Tor: its first NIC on the deploy's switch
    /// (DHCP, see <see cref="WhonixGatewayDhcpStep"/>), its second on the
    /// private "Whonix" switch;</item>
    /// <item>the Workstation, whose only NIC is on the private switch, so all
    /// its traffic goes through the Gateway.</item>
    /// </list>
    /// Both are offline items: Whonix's package sources only work over Tor,
    /// and a privacy appliance gets no deploy-time SSH, packages or automation
    /// user. Update <see cref="PinnedVersion"/> when a new stable release is
    /// available at https://www.whonix.org/wiki/VirtualBox.
    /// </summary>
    public class Whonix : IGalleryLoader
    {
        private const string PinnedVersion = "18.2.1.9";
        private const string OvaUrl        = "https://www.whonix.org/download/ova/18.2.1.9/Whonix-LXQt-18.2.1.9.Intel_AMD64.ova";
        // Upstream publishes SHA-512 only — no SHA-256 is available for the OVA.
        // The .sha512sums sidecar is GNU coreutils format (hash  filename) and
        // PGP-signed (.sig); ChecksumVerifier parses the cleartext natively.
        private const string Sha512SumsUrl = OvaUrl + ".sha512sums";

        /// <summary>The private switch joining the Gateway and the Workstation.</summary>
        public const string PrivateSwitch = "Whonix";

        public async Task<List<GalleryItem>> LoadGalleryItems(CancellationToken cancellationToken = default)
        {
            var logoUri = await GalleryIcons.ResolveLogoUriAsync(typeof(Whonix).Assembly, "whonix-logo.svg");

            GalleryItem Item(string role, string description) => new GalleryItem
            {
                Name        = $"Whonix {role} {PinnedVersion} LXQt",
                Publisher   = "Whonix Project",
                Description = description,
                ThumbnailUri = logoUri,
                SymbolUri    = logoUri,
                DiskUri      = OvaUrl,
                ChecksumUri  = Sha512SumsUrl,
                ChecksumAlgorithm = "SHA512",
                EnhancedSessionTransportType = "HvSocket",
                Version      = PinnedVersion,
                LastUpdated  = DateTime.UtcNow.ToString("o"),
                InitialUsername = "user",
                InitialPassword = "changeme",
                Category     = "Security",
                LinuxDistro  = LinuxDistro.Debian,
                DiskFileNameHint = role,
                PrivateSwitchName = PrivateSwitch,
                OfflineCustomizationOnly = true,
            };

            var gateway = Item("Gateway",
                $"Whonix routes all traffic through the Tor anonymity network. The Gateway runs Tor: deploy it first, then the Workstation. " +
                $"It joins your network over DHCP and the Workstation over a private \"{PrivateSwitch}\" switch (version {PinnedVersion}).");
            gateway.Tags = new List<string> { "whonix", WhonixGatewayDhcpStep.GatewayTag };

            var workstation = Item("Workstation",
                $"Whonix routes all traffic through the Tor anonymity network. The Workstation is the desktop you use; its only network is the " +
                $"private \"{PrivateSwitch}\" switch to the Whonix Gateway, so deploy and start the Gateway too (version {PinnedVersion}).");
            workstation.PrivateSwitchOnly = true;
            workstation.Tags = new List<string> { "whonix" };

            return new List<GalleryItem> { gateway, workstation };
        }
    }
}
