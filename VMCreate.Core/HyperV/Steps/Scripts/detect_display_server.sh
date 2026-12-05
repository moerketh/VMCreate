#!/bin/bash
set -o pipefail

# Auto RDP backend detection — runs INSIDE the guest, post-boot, before any
# RDP backend is installed. Answers one question: would a fresh graphical
# login on this guest land on a Wayland session?
#
#   yes → the Wayland-native Lamco RDP Server is a candidate
#         (AutoRdpBackendResolveStep additionally requires a Lamco-capable
#          distro — Debian-family deb or Arch-family pacman — before
#          committing to it)
#   no  → xrdp (X11) is the only workable backend
#
# This is deliberately a STATIC capability check of the installed desktop
# (session files + defaults), not a probe of a live session: at post-boot
# time nobody has graphically logged in yet, and the decision must be
# reproducible across reboots.
#
# Output contract: the machine-readable terminal line
#     RDP_DETECT=wayland|x11
# preceded, when the Wayland default is KDE Plasma, by
#     RDP_PLASMA=<kwin version, e.g. 6.7.4>
# or, when it is GNOME, by
#     RDP_GNOME=<gnome-shell version, e.g. 50.5>
# or, when it is Hyprland, by
#     RDP_HYPRLAND=<hyprland version, or "unknown">
# AutoRdpBackendResolveStep parses ONLY these lines; everything else is
# diagnostic output for the deployment log.

verdict="x11"

# -- 1. Is a Wayland session even installed? --------------------------------
have_wayland=0
for f in /usr/share/wayland-sessions/*.desktop; do
    [ -f "$f" ] || continue
    have_wayland=1
    break
done

if [ "$have_wayland" = "0" ]; then
    echo "No /usr/share/wayland-sessions/*.desktop found — X11-only desktop."
    echo "RDP_DETECT=x11"
    exit 0
fi

echo "Wayland sessions found:"
ls /usr/share/wayland-sessions/ 2>/dev/null || true

# -- 2. Would the default session manager start Wayland? ---------------------
# The Debian update-alternatives slot 'x-session-manager' is the canonical
# default session manager; desktop_switch_apt.sh deliberately points it at
# the switched desktop's starter, so this check also carries user intent.
default_sm=""
if command -v update-alternatives >/dev/null 2>&1; then
    default_sm=$(update-alternatives --query x-session-manager 2>/dev/null \
        | awk -F': ' '/^Value:/ { print $2 }' | head -n1)
    echo "x-session-manager alternative: ${default_sm:-<none>}"
fi

case "$default_sm" in
    *wayland*)
        # startplasma-wayland, labwc, weston … an explicit Wayland starter.
        verdict="wayland"
        ;;
    *x11*|*startkde*|*xfce4-session*|*mate-session*|*lxsession*)
        # An explicit X11 starter (startplasma-x11, startkde, xfce4-session…)
        verdict="x11"
        ;;
esac

# -- 3. SDDM special case -----------------------------------------------------
# SDDM (KDE's display manager; stock on Parrot KDE, Debian KDE, Kali KDE)
# does not participate in the x-session-manager alternative, so stock
# Plasma 6 guests matched nothing in section 2 and fell through to the
# x11 verdict — losing the Lamco path entirely.
# What a fresh graphical login lands on under SDDM: the greeter preselects
# the Session= pinned in /etc/sddm.conf (or /etc/sddm.conf.d/*.conf, which
# override it — SDDM reads conf.d in alphabetical order, later wins); with
# no pin anywhere it falls back to the compiled-in default session, which
# on Plasma 6 is the WAYLAND plasma. Section 1 already proved a Wayland
# session is installed, so an unpinned SDDM ⇒ fresh login lands on Wayland.
if [ "$verdict" = "x11" ] && command -v sddm >/dev/null 2>&1; then
    sddm_session=""
    # Last non-empty Session= wins (conf.d overrides the main file).
    for conf in /etc/sddm.conf /etc/sddm.conf.d/*.conf; do
        [ -f "$conf" ] || continue
        found=$(grep -hE '^[[:space:]]*Session[[:space:]]*=' "$conf" 2>/dev/null \
            | head -n1 | cut -d= -f2- | tr -d '[:space:]')
        [ -n "$found" ] && sddm_session="$found"
    done

    if [ -n "$sddm_session" ]; then
        # Normalize: strip any path prefix and .desktop suffix — SDDM
        # accepts both 'plasma' and 'plasma.desktop' spellings.
        sddm_session=${sddm_session##*/}
        sddm_session=${sddm_session%.desktop}

        if [ -f "/usr/share/xsessions/$sddm_session.desktop" ] \
            && [ ! -f "/usr/share/wayland-sessions/$sddm_session.desktop" ]; then
            # Resolves under xsessions only (plasmax11 and friends): the
            # pin explicitly targets an X11 session — keep the x11 verdict.
            echo "SDDM session pinned to X11: $sddm_session"
        else
            # Resolves under wayland-sessions (plasma → Wayland on
            # Plasma 6), or under both (wayland-sessions checked first
            # because a same-named pin is how Plasma names its Wayland
            # session).
            verdict="wayland"
            echo "SDDM session $sddm_session -> Wayland default."
        fi
    else
        # No Session pin anywhere: Plasma 6's SDDM greeter preselects its
        # compiled-in default — the Wayland session.
        verdict="wayland"
        echo "SDDM Session pin unset - Plasma 6 greeter defaults to the Wayland session."
    fi
fi

# -- 3b. Wayland only ---------------------------------------------------------
# No X11 session installed at all: whatever starts the desktop (greetd on
# Omarchy 4.6, which replaced SDDM; a compositor launched from a tty) can
# only start a Wayland one.
if [ "$verdict" = "x11" ]; then
    have_x11=0
    for f in /usr/share/xsessions/*.desktop; do
        [ -f "$f" ] || continue
        have_x11=1
        break
    done
    if [ "$have_x11" = "0" ]; then
        verdict="wayland"
        echo "No /usr/share/xsessions/*.desktop found - Wayland-only desktop."
    fi
fi

# -- 4. GNOME special case ----------------------------------------------------
# gnome-session is desktop-server-agnostic; GDM decides the display server,
# and modern GNOME defaults to Wayland unless WaylandEnable=false opts out.
# Debian names the binary gdm3, Arch gdm.
if [ "$verdict" = "x11" ] && { command -v gdm3 || command -v gdm; } >/dev/null 2>&1; then
    if ! grep -qE '^[[:space:]]*WaylandEnable[[:space:]]*=[[:space:]]*false' \
            /etc/gdm3/custom.conf /etc/gdm/custom.conf 2>/dev/null; then
        verdict="wayland"
        echo "GDM with a Wayland session installed and no WaylandEnable=false opt-out — Wayland default."
    fi
fi

# -- 5. Is the Wayland default KDE Plasma? (wayrdp's KDE backend) -----------
# AutoRdpBackendResolveStep prefers wayrdp over Lamco on Plasma 6.3+ (Kali,
# Parrot). Plasma is the default when the session-manager slot names
# startplasma (Kali after a KDE switch: startplasma-wayland; stock Parrot:
# startplasma-x11, overridden to Wayland by its unpinned SDDM above) and the
# Plasma Wayland session is installed. The KWin version comes from the
# package database, not `kwin_wayland --version`: this also runs in the ISO
# chroot, where nothing can be executed against a live session.
if [ "$verdict" = "wayland" ] && [ -f /usr/share/wayland-sessions/plasma.desktop ]; then
    case "$default_sm" in
        *startplasma*|"")
            kwin_ver=""
            if command -v dpkg-query >/dev/null 2>&1; then
                kwin_ver=$(dpkg-query -W -f='${Version}' kwin-wayland 2>/dev/null)
            elif command -v pacman >/dev/null 2>&1; then
                kwin_ver=$(pacman -Q kwin 2>/dev/null | awk '{print $2}')
            fi
            # 4:6.7.4-2+b1 -> 6.7.4 (strip epoch, then Debian/Arch revision).
            kwin_ver=$(printf '%s' "$kwin_ver" | sed -E 's/^[0-9]+://; s/[-+~].*$//')
            if [ -n "$kwin_ver" ]; then
                echo "Default Wayland desktop is KDE Plasma (KWin $kwin_ver)."
                echo "RDP_PLASMA=$kwin_ver"
            fi
            ;;
    esac
fi

# -- 6. Is the Wayland default GNOME? (wayrdp's GNOME backend) ---------------
# AutoRdpBackendResolveStep prefers wayrdp over Lamco on GNOME 50+ (Kali).
# GNOME is the default when no Plasma default was found above, the GNOME
# Wayland session is installed, and the session-manager slot names
# gnome-session (Kali after a GNOME switch) or nothing (GDM picks GNOME).
# Version from the package database, as for Plasma (also runs in the chroot).
if [ "$verdict" = "wayland" ] && [ -z "${kwin_ver:-}" ] \
        && [ -f /usr/share/wayland-sessions/gnome.desktop ]; then
    case "$default_sm" in
        *gnome-session*|"")
            gnome_ver=""
            if command -v dpkg-query >/dev/null 2>&1; then
                gnome_ver=$(dpkg-query -W -f='${Version}' gnome-shell 2>/dev/null)
            elif command -v pacman >/dev/null 2>&1; then
                gnome_ver=$(pacman -Q gnome-shell 2>/dev/null | awk '{print $2}')
            fi
            # 50.5-1 -> 50.5, 1:50.5-1 -> 50.5, 50~rc-1 -> 50.
            gnome_ver=$(printf '%s' "$gnome_ver" | sed -E 's/^[0-9]+://; s/[-+~].*$//')
            if [ -n "$gnome_ver" ]; then
                echo "Default Wayland desktop is GNOME (gnome-shell $gnome_ver)."
                echo "RDP_GNOME=$gnome_ver"
            fi
            ;;
    esac
fi

# -- 7. Is the Wayland default Hyprland? (wayrdp's wlroots backend) ----------
# AutoRdpBackendResolveStep prefers wayrdp over Lamco on Omarchy images.
# Hyprland counts when no Plasma or GNOME default was found above, a
# Wayland session starts Hyprland (Omarchy pins its uwsm session in SDDM up
# to 4.5; 4.6 logs in through greetd with no X11 session, see 3b),
# and the compositor is installed. The version is informational: the
# package may be a -git variant that `pacman -Q hyprland` does not name.
if [ "$verdict" = "wayland" ] && [ -z "${kwin_ver:-}" ] && [ -z "${gnome_ver:-}" ] \
        && grep -qil hyprland /usr/share/wayland-sessions/*.desktop 2>/dev/null \
        && { command -v Hyprland >/dev/null 2>&1 || command -v hyprctl >/dev/null 2>&1; }; then
    hypr_ver=""
    if command -v pacman >/dev/null 2>&1; then
        hypr_ver=$(pacman -Q hyprland 2>/dev/null | awk '{print $2}')
    elif command -v dpkg-query >/dev/null 2>&1; then
        hypr_ver=$(dpkg-query -W -f='${Version}' hyprland 2>/dev/null)
    fi
    hypr_ver=$(printf '%s' "$hypr_ver" | sed -E 's/^[0-9]+://; s/[-+~].*$//')
    echo "Default Wayland desktop is Hyprland (${hypr_ver:-version unknown})."
    echo "RDP_HYPRLAND=${hypr_ver:-unknown}"
fi

echo "RDP_DETECT=$verdict"
exit 0