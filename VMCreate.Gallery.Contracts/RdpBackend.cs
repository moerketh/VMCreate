namespace VMCreate
{
    /// <summary>
    /// Selects which RDP server backend is installed and configured on a Linux guest
    /// for Hyper-V Enhanced Session / remote desktop access.
    /// </summary>
    public enum RdpBackend
    {
        // Explicit values: user preferences store the number, so a member's
        // value never changes. 2 belonged to a removed backend; a stored
        // value that names no member loads as Auto.

        /// <summary>
        /// No RDP server is installed. The guest is accessed only via the Hyper-V
        /// console or SSH. Default for users who explicitly disable remote desktop.
        /// </summary>
        None = 0,

        /// <summary>
        /// The classic xrdp server. Pre-installed by the cloning ISO's chroot
        /// (<c>install_xrdp.sh</c>, built from source with
        /// <c>--enable-vsock</c>) when xrdp is chosen up front, or backfilled
        /// post-boot over SSH (<c>install_xrdp_postboot.sh</c>, distro
        /// packages + a vsock listener appended to <c>xrdp.ini</c>) when the
        /// backend resolves to xrdp late. Disables Wayland and forces X11
        /// because <c>hyperv_drm</c> has incomplete atomic modesetting
        /// support. Default for maximum compatibility across Linux
        /// distributions.
        /// </summary>
        Xrdp = 1,

        /// <summary>
        /// wayrdp — the project's own MIT-licensed Wayland-native RDP server
        /// built on FreeRDP 3 (<c>libfreerdp-server</c>). Keeps Wayland
        /// enabled. Captures via compositor-specific backends, selected
        /// at runtime via <c>WAYRDP_BACKEND</c> (wlroots: a headless output at
        /// the exact client size captured via ext-image-copy-capture — the
        /// path that lands Hyprland parity; kde: KWin virtual outputs +
        /// PipeWire via the shared <c>hyperv-rdp-extras</c> crate; synthetic
        /// for headless smoke tests).
        /// <para>
        /// The package is fetched from the wayrdp repo's public releases: the
        /// install script curls the pinned release asset
        /// (<c>releases/latest/download/wayrdp-&lt;ver&gt;-linux-x86_64.tar.gz</c>)
        /// and verifies its sha256 against the digest pinned in the script
        /// before extracting and running the bundle's install.sh (prefix
        /// /usr/local). A download or digest mismatch fails the deployment
        /// loudly (no fallback paths — a silently absent or re-pointed RDP
        /// server is the worse failure). The script prints a machine-readable
        /// <c>WAYRDP_RESULT=ok|degraded</c> terminal line; install-time
        /// readiness is the systemd user unit being active, with a
        /// session-absent state reported as DEGRADED rather than a hard error.
        /// </para>
        /// Requires a graphical Wayland session to share, so graphical
        /// autologin is enabled. Supported distro families: Debian trixie+
        /// (Ubuntu, Debian, Parrot, Kali — via libfreerdp3 runtime libs) and
        /// Arch-family (incl. Omarchy — via the <c>freerdp</c> package); the
        /// wlroots backend additionally requires <c>hyprctl</c> on the PATH.
        /// Served desktops: Hyprland (Omarchy), KDE Plasma 6.3+ on Kali and
        /// Parrot (and BlackArch), and GNOME 50+ on Kali (and BlackArch); Auto
        /// selects it on all of them.
        /// </summary>
        Wayrdp = 3,

        /// <summary>
        /// Auto-select: the backend is resolved at deployment time instead of
        /// chosen statically. A detection step runs post-boot over SSH, inspects
        /// the guest's actual display-server state (Wayland session present,
        /// session-manager alternatives) and distro, and rewrites this value to
        /// <see cref="Wayrdp"/> (Hyprland on Omarchy, KDE Plasma 6.3+ or
        /// GNOME 50+ on a validated distro) or <see cref="Xrdp"/> (everything
        /// else; <see cref="None"/> after a switch to a Wayland desktop wayrdp
        /// cannot serve).
        /// <para>
        /// While in this state the deployment pipeline behaves conservatively:
        /// pre-boot customization is skipped (no <c>VMCREATE_XRDP</c> flag to
        /// the ISO cycle, so the chroot never pre-installs xrdp — xrdp and
        /// wayrdp conflict on port 3389), and the backend-dependent post-boot
        /// steps re-evaluate their applicability just-in-time as the resolver
        /// runs. When the resolution lands on Xrdp, a post-boot xrdp install
        /// step backfills the install that the skipped chroot would have done.
        /// </para>
        /// <para>
        /// Defaults to Xrdp when detection cannot produce a verdict (SSH
        /// transport failure), preserving the maximum-compatibility behavior.
        /// </para>
        /// </summary>
        Auto = 4
    }
}