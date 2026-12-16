using Microsoft.Extensions.Logging;
using System.Threading;
using System.Threading.Tasks;

namespace VMCreate
{
    /// <summary>
    /// Installs OpenVPN and the NetworkManager OpenVPN plugin on the guest.
    /// Auto-detects the package manager (apt, dnf, yum, pacman, zypper).
    /// Best-effort: on distros where the packages are not in the enabled
    /// repositories (e.g. RHEL-family EL10 needs EPEL), the deployment
    /// continues and a warning is logged rather than the whole run failing
    /// - mirroring DeployVpnConfigsStep, a convenience install must never
    /// kill a deployment. After install on a live system, restarts
    /// NetworkManager so the VPN plugin is loaded.
    /// <para>
    /// Chroot-capable: package installation is pure filesystem work (the
    /// ISO stage's policy-rc.d keeps Debian postinsts from starting
    /// services). The NetworkManager restart is live-only and skipped in
    /// the chroot — nothing loads a plugin into a daemon that is not
    /// running, and first boot starts NetworkManager with the plugin
    /// already installed.
    /// </para>
    /// </summary>
    public class InstallOpenVpnStep : ICustomizationStep, IStepDisplayInfo
    {
        public string Name => "Install OpenVPN";
        public CustomizationPhase Phase => CustomizationPhase.PostBoot;
        public StepPlatform Platform => StepPlatform.Linux;
        public int Order => 200;
        public string ProgressPhaseId => "Sub_InstallOpenVpn";
        public bool SupportsChroot => true;

        public string DeployTitle => "Install OpenVPN";
        public string DeployDescription => "Installing OpenVPN and NetworkManager plugin";
        public string DeployIconName => "Globe24";

        public bool IsApplicable(GalleryItem? item, VmCustomizations? customizations)
            => customizations?.InstallOpenVpn == true;

        public async Task ExecuteAsync(IGuestShell shell, GalleryItem item, VmCustomizations customizations, ILogger logger, CancellationToken ct)
        {
            logger.LogInformation("Installing OpenVPN and NetworkManager plugin on VM {VMName}", shell.VmName);

            // Every branch neutralises its exit status: the SSH automation
            // path treats non-zero guest exits as fatal for the deployment,
            // and a missing optional package must not abort a VM build.
            // No repo-trust changes and no system upgrades are performed:
            // only the requested packages are installed, and if they are
            // unavailable the branch degrades to an owner-visible warning.
            // apt installs go through apt_install_fallback, which retries from
            // Parrot's direct mirror when the redirector hands out a dead one.
            string installCmd = ScriptResourceLoader.Load("apt_install_fallback.sh") + @"
                if command -v apt-get >/dev/null 2>&1; then
                    sudo DEBIAN_FRONTEND=noninteractive apt-get update -y -qq 2>&1 || echo 'WARNING: apt update failed'
                    apt_install_fallback openvpn network-manager-openvpn network-manager-openvpn-gnome || echo 'WARNING: openvpn packages unavailable via apt'
                elif command -v dnf >/dev/null 2>&1; then
                    sudo dnf install -y -q openvpn NetworkManager-openvpn NetworkManager-openvpn-gnome 2>&1 \
                        || sudo dnf install -y -q openvpn NetworkManager-openvpn 2>&1 \
                        || echo 'WARNING: openvpn packages unavailable in enabled dnf repos (EPEL may be required on this distro)'
                elif command -v yum >/dev/null 2>&1; then
                    sudo yum install -y -q openvpn NetworkManager-openvpn NetworkManager-openvpn-gnome 2>&1 \
                        || sudo yum install -y -q openvpn NetworkManager-openvpn 2>&1 \
                        || echo 'WARNING: openvpn packages unavailable in enabled yum repos (EPEL may be required on this distro)'
                elif command -v pacman >/dev/null 2>&1; then
                    sudo pacman -S --needed --noconfirm openvpn networkmanager-openvpn 2>&1 || echo 'WARNING: openvpn packages unavailable via pacman (refreshed DBs may be required)'
                elif command -v zypper >/dev/null 2>&1; then
                    sudo zypper --non-interactive install openvpn NetworkManager-openvpn 2>&1 || echo 'WARNING: openvpn packages unavailable via zypper'
                else
                    echo 'WARNING: unknown package manager - skipping OpenVPN install'
                fi
            ";

            string result = await shell.RunCommandAsync(installCmd, ct);
            logger.LogDebug("OpenVPN install output: {Output}", result);

            // Restart NetworkManager to pick up the new OpenVPN plugin —
            // live only: the chroot has no running daemon to reload, and
            // first boot starts NetworkManager with the plugin present.
            if (shell.Context != GuestExecutionContext.Chroot)
            {
                await shell.RunCommandAsync("sudo systemctl restart NetworkManager 2>&1 || true", ct);
            }

            // Verify the artifact the pipeline actually needs — the
            // NetworkManager OpenVPN plugin (what a later 'nmcli connection
            // import type openvpn' requires) — not just the binary: a
            // preinstalled openvpn binary must not mask a failed plugin
            // transaction. (Neutralised: the transport throws on non-zero.)
            string verify = await shell.RunCommandAsync(@"
                plugin=''
                for d in /usr/lib /usr/lib64 /usr/local/lib; do
                    if compgen -G ""$d/NetworkManager/lib*openvpn*.so*"" >/dev/null 2>&1; then
                        plugin=found
                    fi
                done
                if [ -n ""$plugin"" ]; then
                    echo 'OpenVPN plugin present for NetworkManager'
                elif command -v openvpn >/dev/null 2>&1; then
                    echo 'WARNING: openvpn binary present but the NetworkManager OpenVPN plugin was not found - VPN imports will fail'
                    openvpn --version 2>&1 | head -1
                else
                    echo 'WARNING: openvpn binary not present after install'
                fi
            ", ct);

            if (verify == null || verify.Contains("WARNING"))
            {
                logger.LogWarning(
                    "OpenVPN packages are unavailable on this distro (VM {VMName}) - VPN imports in later steps will fail if openvpn stays missing. Output: {Output}",
                    shell.VmName, (result + System.Environment.NewLine + verify)?.Trim());
            }
            else
            {
                logger.LogInformation("OpenVPN installed: {Version}", verify.Trim());
            }
        }
    }
}