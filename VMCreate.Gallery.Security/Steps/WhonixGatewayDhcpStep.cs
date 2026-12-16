using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace VMCreate.Gallery.distributions
{
    /// <summary>
    /// Gives the Whonix Gateway's external interface (eth0) a DHCP address on
    /// Hyper-V. Whonix hardcodes eth0 to VirtualBox's NAT network (10.0.2.15
    /// via 10.0.2.2), which reaches nothing on a Hyper-V switch.
    /// <para>
    /// Whonix removed its DHCP client from the Gateway on purpose, so the
    /// image has none. systemd-networkd, part of the image's systemd, takes
    /// eth0 instead, and ifupdown keeps the internal eth1 (10.152.152.10).
    /// Three file edits, all through Whonix's own configuration points:
    /// eth0 is commented out of /etc/network/interfaces.d/30_non-qubes-whonix,
    /// a networkd .network file and enable links are added, and a
    /// /etc/whonix_firewall.d drop-in lets the systemd-network user through
    /// the Gateway firewall, which would otherwise reject its lease renewals.
    /// </para>
    /// Offline-safe: runs in the ISO stage's chroot and touches files only.
    /// </summary>
    public class WhonixGatewayDhcpStep : ICustomizationStep
    {
        public const string GatewayTag = "whonix-gateway";

        public string Name => "Whonix Gateway DHCP";
        public CustomizationPhase Phase => CustomizationPhase.PostBoot;
        public StepPlatform Platform => StepPlatform.Linux;
        public int Order => 150;
        public bool SupportsChroot => true;
        public bool OfflineSafe => true;
        public string? ProgressPhaseId => "Sub_WhonixGatewayDhcp";

        public bool IsApplicable(GalleryItem? item, VmCustomizations? customizations)
            => item.HasTag(GatewayTag);

        internal const string Script = """
            set -e
            f=/etc/network/interfaces.d/30_non-qubes-whonix
            if [ ! -f "$f" ]; then
                echo "ERROR: $f not found; this Whonix Gateway has an unknown network layout"
                exit 1
            fi

            # 1. ifupdown: comment out eth0's stanzas (auto, iface and their
            #    option lines), keep everything else, eth1 included.
            if grep -q '^## Hyper-V: eth0 is configured by systemd-networkd' "$f"; then
                echo "eth0 already handed to systemd-networkd"
            else
                awk '
                    BEGIN { print "## Hyper-V: eth0 is configured by systemd-networkd (DHCP), see"
                            print "## /etc/systemd/network/50-eth0-dhcp.network" }
                    /^[ \t]*#/ || /^[ \t]*$/ { print; next }
                    /^(auto|allow-hotplug)[ \t]+eth0[ \t]*$/ { print "#" $0; next }
                    /^iface[ \t]+eth0[ \t]/ { stanza = 1; print "#" $0; next }
                    /^[^ \t]/ { stanza = 0 }
                    stanza { print "#" $0; next }
                    { print }
                ' "$f" > "$f.tmp"
                cat "$f.tmp" > "$f"
                rm -f "$f.tmp"
            fi
            if grep -qE '^(auto|allow-hotplug|iface)[ \t]+eth0([ \t]|$)' "$f"; then
                echo "ERROR: eth0 is still configured in $f"
                exit 1
            fi

            # 2. systemd-networkd: DHCP on eth0. Nothing about the VM is sent
            #    beyond its MAC: no hostname, and the client ID is the MAC.
            mkdir -p /etc/systemd/network
            cat > /etc/systemd/network/50-eth0-dhcp.network <<'EOF'
            ## Hyper-V: the external interface takes its address over DHCP. It
            ## replaces the VirtualBox NAT address (10.0.2.15) that eth0 had in
            ## /etc/network/interfaces.d/30_non-qubes-whonix.
            [Match]
            Name=eth0

            [Network]
            DHCP=ipv4
            IPv6AcceptRA=yes

            [DHCPv4]
            ClientIdentifier=mac
            SendHostname=no
            UseDNS=no
            UseNTP=no
            UseHostname=no
            UseDomains=no
            EOF
            systemctl enable systemd-networkd.service 2>&1

            # 3. Gateway firewall: networkd renews the lease as user
            #    systemd-network, which the firewall otherwise rejects.
            mkdir -p /etc/whonix_firewall.d
            cat > /etc/whonix_firewall.d/40_dhcp_external.conf <<'EOF'
            ## Hyper-V: systemd-networkd keeps the external interface's DHCP lease
            ## (see /etc/systemd/network/50-eth0-dhcp.network). Its renewals go out
            ## as user systemd-network.
            NO_NAT_USERS+=" systemd-network"
            EOF
            echo "Whonix Gateway: eth0 set to DHCP via systemd-networkd"
            """;

        public async Task ExecuteAsync(IGuestShell shell, GalleryItem item, VmCustomizations customizations, ILogger logger, CancellationToken ct)
        {
            if (shell.Context != GuestExecutionContext.Chroot)
                throw new InvalidOperationException(
                    "The Whonix Gateway DHCP change runs only in the ISO stage's chroot; the Gateway allows no deploy-time SSH.");

            logger.LogInformation("Switching the Whonix Gateway's external interface to DHCP on VM {VMName}", shell.VmName);
            string output = await shell.RunCommandAsync($"sudo bash -c {BashQuote(Script.Replace("\r\n", "\n"))}", ct);
            logger.LogInformation("Whonix Gateway DHCP: {Output}", output.Trim());
        }

        private static string BashQuote(string s) => "'" + s.Replace("'", "'\\''") + "'";
    }
}
