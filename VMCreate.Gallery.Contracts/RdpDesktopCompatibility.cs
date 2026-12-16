using System.Collections.Generic;

namespace VMCreate
{
    /// <summary>
    /// The RDP-backend / desktop rules both front ends and the deployment
    /// orchestrator enforce, in one place:
    /// <list type="bullet">
    /// <item>xrdp only on X11-only desktops (<see cref="DesktopEnvironmentOption.XrdpSupported"/>).
    /// Picking KDE or GNOME with xrdp used to run the X11 fixups against the
    /// stock Xfce pre-boot, then install a Wayland-only GNOME post-boot that
    /// xrdp could not serve (Kali, 2026-11-03).</item>
    /// <item>wayrdp only where <see cref="LinuxDistroExtensions.SupportsWayrdp(GalleryItem)"/>
    /// holds (Omarchy / Hyprland, Kali / Parrot KDE, Kali GNOME), and on a
    /// catalog desktop only when it is <see cref="DesktopEnvironmentOption.WayrdpSupported"/>
    /// (Kali: KDE or GNOME, not the stock Xfce).</item>
    /// </list>
    /// Images without a desktop catalog (Parrot, Ubuntu, …) are not desktop
    /// checked: there xrdp keeps its Force X11 fallback.
    /// </summary>
    public static class RdpDesktopCompatibility
    {
        /// <summary>
        /// Returns why this backend cannot be deployed with the effective
        /// desktop, or null when the combination is valid. The effective
        /// desktop is the pending switch target, or the catalog default when
        /// no switch is pending. Auto and None are always valid.
        /// </summary>
        public static string? Validate(
            GalleryItem? item, RdpBackend backend, DesktopEnvironmentOption? effectiveDesktop)
        {
            if (backend == RdpBackend.Wayrdp && !item.SupportsWayrdp())
                return "wayrdp supports Hyprland (Omarchy images), KDE Plasma on Kali, Parrot and BlackArch, and GNOME on Kali and BlackArch at this time — use auto or xrdp.";

            // xorgxrdp is AUR-only: in neither Arch's repos nor BlackArch's, so
            // xrdp can't be installed on any Arch-based image. wayrdp is the
            // only RDP backend there.
            if (backend == RdpBackend.Xrdp && item?.LinuxDistro == LinuxDistro.Arch)
                return "xrdp can't be installed on Arch-based images: xorgxrdp is AUR-only. Use auto or wayrdp.";

            if (effectiveDesktop == null)
                return null;

            if (backend == RdpBackend.Wayrdp && !item.HasTag("omarchy") && !effectiveDesktop.WayrdpSupported)
                return $"wayrdp cannot serve {effectiveDesktop.DisplayName}: on this image it needs KDE Plasma or GNOME. Pick one of those, or use auto or xrdp.";

            if (backend == RdpBackend.Xrdp && !effectiveDesktop.XrdpSupported)
                return $"xrdp cannot serve {effectiveDesktop.DisplayName}: it runs on Wayland, and xrdp needs an X11 desktop. " +
                       "Use auto or wayrdp, or pick an X11 desktop.";

            return null;
        }

        /// <summary>
        /// <see cref="Validate(GalleryItem?, RdpBackend, DesktopEnvironmentOption?)"/>
        /// for a deployment's customizations: resolves the effective desktop
        /// against the item's catalog first. An unknown desktop id is left to
        /// <c>DesktopSwitchStep</c>, which fails loudly on it.
        /// </summary>
        public static string? Validate(
            GalleryItem? item, VmCustomizations customizations, IEnumerable<IDesktopEnvironmentCatalog>? catalogs)
        {
            var catalog = catalogs.ForItem(item);
            var desktop = catalog?.Resolve(customizations.DesktopEnvironmentId);
            return Validate(item, customizations.RdpBackend, desktop);
        }

        /// <summary>
        /// The backend a deployment of <paramref name="item"/> starts on when
        /// the user has not picked one in this wizard run, given their saved
        /// default. Omarchy images start on wayrdp, whose wlroots backend was
        /// built for their Hyprland desktop, when the saved default is Auto or
        /// xrdp: Omarchy ships only a Wayland session, and a saved xrdp default
        /// is a habit from X11 desktops. A saved None is kept.
        /// </summary>
        public static RdpBackend InitialBackend(GalleryItem? item, RdpBackend savedDefault)
            => item.HasTag("omarchy") && item.SupportsWayrdp()
               && savedDefault is RdpBackend.Auto or RdpBackend.Xrdp
                ? RdpBackend.Wayrdp
                : savedDefault;
    }
}
