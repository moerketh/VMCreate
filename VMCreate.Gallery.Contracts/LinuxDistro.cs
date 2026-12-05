using System;

namespace VMCreate
{
    /// <summary>
    /// Identifies the Linux distribution family of a <see cref="GalleryItem"/>, used
    /// to gate distribution-specific customization steps (e.g. Lamco RDP Server is
    /// only supported on a subset of recent distributions). Populated by gallery
    /// loaders as metadata so the pre-deployment UI can show/hide options without a
    /// live SSH shell. <see cref="DistroDetector"/> re-verifies at execution time.
    /// </summary>
    public enum LinuxDistro
    {
        /// <summary>Unknown / not a Linux gallery item, or distro not yet classified.</summary>
        Unknown,

        Ubuntu,
        Debian,
        Fedora,
        OpenSuse,
        Parrot,
        Kali,

        /// <summary>
        /// RHEL-compatible family (Rocky, AlmaLinux, and other ID_LIKE=rhel
        /// derivatives). rpm/dnf-based; the Elastic SIEM appliance (Rocky 10
        /// GenericCloud) lives here.
        /// </summary>
        Rocky,

        /// <summary>
        /// pacman-family distributions (Arch, Athena Arch, Manjaro and other
        /// ID_LIKE=arch derivatives). Lamco-capable via the fork pipeline's
        /// amd64 Arch pacman package (lamco-rdp-server-1.4.5.hyperv8-1),
        /// which Omarchy (Arch + Hyprland) and Athena Arch install through
        /// pacman -U.
        /// </summary>
        Arch,

        /// <summary>
        /// Declarative Nix-family distributions (NixOS, Athena Nix
        /// &mdash; ID=athenaos). Post-boot service installs via a package
        /// manager are structurally impossible there; Nix automation would
        /// have to flow through the installer's config instead.
        /// </summary>
        NixOs
    }

    /// <summary>
    /// Extension methods for <see cref="LinuxDistro"/> and <see cref="GalleryItem"/>
    /// distro gating. Kept in the contracts assembly so both gallery loaders and
    /// customization steps can use it without a circular reference.
    /// </summary>
    public static class LinuxDistroExtensions
    {
        /// <summary>
        /// Returns true if the Lamco RDP Server backend is supported on this
        /// distribution. The install path is a pinned amd64 Debian deb on the
        /// Debian lineage and a pinned amd64 Arch pacman package on the pacman
        /// lineage (Omarchy, Athena Arch); the fork release pipeline does not
        /// build rpm/flatpak assets for this lineage. Kali is Debian-family
        /// (ID_LIKE=debian, dpkg/apt) and the pinned deb path works there,
        /// including the Kali-KDE image whose KDE/Plasma 6 desktop defaults
        /// to Wayland — the strongest Auto→Lamco candidate. Fedora/openSUSE
        /// regain Lamco support when the fork pipeline ships rpms for them.
        /// </summary>
        public static bool SupportsLamco(this LinuxDistro distro) =>
            distro is LinuxDistro.Ubuntu
                or LinuxDistro.Debian
                or LinuxDistro.Parrot
                or LinuxDistro.Kali
                or LinuxDistro.Arch;

        /// <summary>
        /// Convenience overload: returns true when <see cref="GalleryItem.LinuxDistro"/>
        /// indicates a Lamco-supported distribution. Null-safe: a null item
        /// (or one without a distro hint) is not Lamco-capable.
        /// </summary>
        public static bool SupportsLamco(this GalleryItem? item) =>
            item?.LinuxDistro.SupportsLamco() == true;

        /// <summary>
        /// Returns true if the wayrdp backend is targetable on this
        /// distribution. wayrdp is the project's own MIT Wayland-native RDP
        /// server on FreeRDP 3; its supported set tracks the Lamco set
        /// (Debian-family via libfreerdp3 runtime libs, Arch-family via the
        /// <c>freerdp</c> package). The package is delivered host-side as a
        /// locally-built tarball (the wayrdp repo is private — no anonymous
        /// curl flow like the Lamco fork) and installed to /usr/local.
        /// </summary>
        public static bool SupportsWayrdp(this LinuxDistro distro) =>
            distro.SupportsLamco();

        /// <summary>
        /// True for the distros wayrdp's KDE backend is validated on: Kali
        /// (Plasma 6.7), Parrot (Plasma 6.3) and Arch (BlackArch's KDE
        /// desktop; Plasma 6.8). Other Debian-family KDE guests stay on Lamco
        /// until they are validated too.
        /// </summary>
        public static bool SupportsWayrdpKde(this LinuxDistro distro) =>
            distro is LinuxDistro.Kali or LinuxDistro.Parrot or LinuxDistro.Arch;

        /// <summary>
        /// True for the distros wayrdp's GNOME backend is validated on: Kali
        /// (GNOME 50) and Arch (BlackArch's GNOME desktop; GNOME 51). Other
        /// GNOME guests (Ubuntu, Debian) stay on Lamco until they are
        /// validated too.
        /// </summary>
        public static bool SupportsWayrdpGnome(this LinuxDistro distro) =>
            distro is LinuxDistro.Kali or LinuxDistro.Arch;

        /// <summary>
        /// True when wayrdp can serve this gallery item: an Omarchy image
        /// (tag <c>omarchy</c>, Hyprland: the wlroots backend) on a
        /// wayrdp-targetable distro, or a Kali / Parrot image (the KDE
        /// or GNOME backend). The distro check alone is not enough: wayrdp has
        /// no Xfce backend, so the desktop is checked as well — by
        /// <see cref="RdpDesktopCompatibility"/> for catalog desktops (Kali),
        /// and by the Auto resolver's in-guest Plasma / GNOME detection. Null-safe.
        /// </summary>
        public static bool SupportsWayrdp(this GalleryItem? item) =>
            (item.HasTag("omarchy") && item!.LinuxDistro.SupportsWayrdp())
            || item?.LinuxDistro.SupportsWayrdpKde() == true
            || item?.LinuxDistro.SupportsWayrdpGnome() == true;
    }
}
