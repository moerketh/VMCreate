#!/bin/bash
set -o pipefail

# Result contract: 0 = ok, 1 = degraded (completed with warnings — the host
# step logs these). Hard failures exit non-zero before the terminal
# AUTOLOGIN_RESULT line is reached.
# STREAM RULE: the SSH transport returns STDOUT ONLY on zero-exit runs —
# stderr is dropped to a debug log, so DEGRADED/WARNING reason lines on
# stderr never reached the host's deployment log (TEST_20260910165003).
# Reason lines therefore print to stdout; hard-failure ERROR lines may use
# stderr (captured by the thrown SSH exception on non-zero exits).
DEGRADED=0

USER="__AUTOLOGIN_USER__"

# -- Detect the installed display managers (REAL detection, no mkdir) -----
# The old unconditional `mkdir -p` of all four DM config dirs made the
# later [ -d ] checks meaningless (SDDM and LightDM autologin files were
# written on every guest regardless of what is installed). Only create the
# config dir for a display manager that is actually present.
has_sddm=0; has_lightdm=0; has_gdm=0; has_greetd=0
{ [ -d /etc/sddm.conf.d ] || [ -f /etc/sddm.conf ] || command -v sddm >/dev/null 2>&1; } && has_sddm=1
{ [ -d /etc/lightdm/lightdm.conf.d ] || [ -f /etc/lightdm/lightdm.conf ] || command -v lightdm >/dev/null 2>&1; } && has_lightdm=1
{ [ -d /etc/gdm3 ] || [ -f /etc/gdm3/custom.conf ] || command -v gdm3 >/dev/null 2>&1; } && has_gdm=1
{ [ -f /etc/gdm/custom.conf ] || command -v gdm >/dev/null 2>&1; } && has_gdm=1
# greetd (Omarchy 4.x: greetd + tuigreet + UWSM autologin target; plain Arch
# greetd setups): a shipped /etc/greetd/config.toml is the authoritative
# signal; fall back to the daemon binary.
{ [ -f /etc/greetd/config.toml ] || command -v greetd >/dev/null 2>&1; } && has_greetd=1
if [ "$has_sddm$has_lightdm$has_gdm$has_greetd" = "0000" ]; then
    echo "WARNING: no display manager detected (sddm/lightdm/gdm/greetd) — autologin cannot be configured."
    DEGRADED=1
fi

# -- Detect an available Wayland session name -------------------------------
# Pick the first available wayland-sessions/*.desktop. Prefer plasma/mutter
# (GNOME/KDE) names, fall back to whatever exists. Do NOT disable or move any
# session files — wayrdp needs Wayland enabled.
wayland_session=""
for f in /usr/share/wayland-sessions/*.desktop; do
    [ -f "$f" ] || continue
    base=$(basename "$f" .desktop)
    # Fallback: the FIRST session file, not the last. Last-wins pinned
    # Omarchy to sway: the wayrdp install's `pacman -Syu` pulled in
    # sway.desktop (an omarchy dependency), which sorts after hyprland, so
    # SDDM autologged into sway and wayrdp's Hyprland hook never ran.
    [ -n "$wayland_session" ] || wayland_session="$base"
    # Known desktops win outright. plasmax11 is X11, so not listed.
    # 'hyprland' (not hyprland-uwsm): the session wayrdp's autostart hook
    # is verified with.
    case "$base" in
        plasma|gnome|mutter|hyprland) wayland_session="$base"; break ;;
    esac
done

if [ -z "$wayland_session" ]; then
    echo "No /usr/share/wayland-sessions/*.desktop found — Wayland may not be installed."
    echo "Autologin configured but no Wayland session to select."
    # Fall back to the display manager default rather than failing.
    wayland_session=""
fi

echo "Selected Wayland session: ${wayland_session:-(dm default)}"

# -- Add the user to render/video groups for PipeWire + GPU access ---------
# Best-effort: groups may not exist on minimal installs.
getent group render >/dev/null 2>&1 && usermod -aG render "$USER" 2>/dev/null || true
getent group video  >/dev/null 2>&1 && usermod -aG video  "$USER" 2>/dev/null || true
getent group audio  >/dev/null 2>&1 && usermod -aG audio  "$USER" 2>/dev/null || true

# -- Enable linger so the user's systemd services run at boot --------------
loginctl enable-linger "$USER" 2>/dev/null || true

# -- Report which display managers were detected ---------------------------
# (The old $dm detection ran a sed that never matched hyphen-free unit paths
# like sddm.service and was used only in an echo; it is gone. Branching is
# done with the has_* flags computed at the top of the script.)
echo "Display managers detected: sddm=$has_sddm lightdm=$has_lightdm gdm=$has_gdm greetd=$has_greetd"

# -- GDM (GNOME: Ubuntu, Debian-GNOME) -------------------------------------
# Enable AutomaticLogin in the gdm daemon config. The file name differs:
# Debian/Kali/Parrot gdm3 ships /etc/gdm3/daemon.conf (Debian patch), Ubuntu
# /etc/gdm3/custom.conf, Fedora/Arch /etc/gdm/custom.conf. Only custom.conf
# was handled, so on Kali GNOME the VM sat at the gdm greeter with no
# session and no RDP listener (live: /etc/gdm3 held only daemon.conf).
# Do NOT set WaylandEnable=false — wayrdp requires Wayland.
if [ "$has_gdm" = "1" ]; then
    gdm_configured=0
    for conf in /etc/gdm3/daemon.conf /etc/gdm3/custom.conf /etc/gdm/custom.conf; do
        if [ -f "$conf" ]; then
            if ! grep -q '^\[daemon\]' "$conf"; then
                printf '\n[daemon]\n' >> "$conf"
            fi
            # Remove any existing AutomaticLogin/AutomaticLoginEnable lines then append fresh.
            sed -i '/^#\?AutomaticLogin=/d; /^#\?AutomaticLoginEnable=/d' "$conf"
            sed -i '/^\[daemon\]/a AutomaticLoginEnable=true' "$conf"
            sed -i '/^\[daemon\]/a AutomaticLogin='"$USER" "$conf"
            echo "Configured GDM autologin in $conf"
            gdm_configured=1
        fi
    done
    # A bare /etc/gdm3 dir without the daemon is not a GDM install.
    if [ "$gdm_configured" = "0" ] && { command -v gdm3 >/dev/null 2>&1 || command -v gdm >/dev/null 2>&1; }; then
        echo "WARNING: gdm detected but no daemon.conf/custom.conf found — GDM autologin NOT configured."
        DEGRADED=1
    fi
fi

# -- SDDM (KDE: Parrot-KDE, Debian-KDE) ------------------------------------
# Build the [Autologin] block conditionally — avoid $(...) inside heredocs
# so bash parses cleanly.
if [ "$has_sddm" = "1" ]; then
    mkdir -p /etc/sddm.conf.d
    {
        printf '[Autologin]\nUser=%s\n' "$USER"
        if [ -n "$wayland_session" ]; then
            printf 'Session=%s\n' "$wayland_session"
        fi
    } > /etc/sddm.conf.d/99-autologin.conf
    echo "Configured SDDM autologin in /etc/sddm.conf.d/99-autologin.conf"
fi

# -- LightDM (Parrot, some Debian spins) -----------------------------------
# Parrot historically uses LightDM. Set autologin-user + autologin-session.
if [ "$has_lightdm" = "1" ]; then
    mkdir -p /etc/lightdm/lightdm.conf.d
    {
        printf '[Seat:*]\nautologin-user=%s\nautologin-user-timeout=0\n' "$USER"
        if [ -n "$wayland_session" ]; then
            printf 'autologin-session=%s\n' "$wayland_session"
        fi
    } > /etc/lightdm/lightdm.conf.d/99-autologin.conf
    # LightDM requires the user to be in the autologin group on some distros
    getent group autologin >/dev/null 2>&1 && usermod -aG autologin "$USER" 2>/dev/null || true
    echo "Configured LightDM autologin in /etc/lightdm/lightdm.conf.d/99-autologin.conf"
fi

# -- greetd (Omarchy 4.x on Arch: greetd + tuigreet + UWSM) -----------------
# greetd autologin = an [initial_session] block in /etc/greetd/config.toml
# that starts the session once at boot (greeter-less) as $USER; the
# [default_session] greeter below it only runs when that session exits.
# The session command is parsed out of the existing config when it is a
# tuigreet-style `--cmd` argument, so a future Omarchy layout change to the
# greeter line still yields the compositor the distro wanted. Fallbacks
# cover Arch/UWSM conventions, then bare Hyprland.
if [ "$has_greetd" = "1" ]; then
    greetd_conf="/etc/greetd/config.toml"
    session_cmd=""
    if [ -f "$greetd_conf" ]; then
        # tuigreet greeter form: command = "tuigreet --time --remember --cmd <session>"
        session_cmd="$(grep -oE -- '--cmd[[:space:]]+"?[^"]+"?' "$greetd_conf" | head -1 | sed -E 's/^--cmd[[:space:]]+"?//; s/"$//')"
    fi
    if [ -z "$session_cmd" ]; then
        if command -v uwsm >/dev/null 2>&1 && [ -f /usr/share/wayland-sessions/hyprland.desktop ]; then
            session_cmd="uwsm start -- hyprland.desktop"
        elif command -v Hyprland >/dev/null 2>&1; then
            session_cmd="Hyprland"
        elif [ -n "$wayland_session" ]; then
            session_cmd="$wayland_session"
        fi
    fi
    if [ -z "$session_cmd" ]; then
        echo "WARNING: greetd detected but no session command derivable (no tuigreet --cmd, no uwsm/Hyprland, no wayland-sessions) — greetd autologin NOT configured."
        DEGRADED=1
    else
        mkdir -p /etc/greetd
        # Replace a stale [initial_session] (idempotent re-provisioning), then
        # append a fresh block. sed range-delete, then TOML append, keeps the
        # [default_session] greeter untouched.
        if [ -f "$greetd_conf" ]; then
            sed -i '/^\[initial_session\]/,/^\[/ { /^\[initial_session\]/d; /^\[/!d }' "$greetd_conf"
        fi
        {
            printf '\n[initial_session]\n'
            printf 'command = "%s"\n' "$session_cmd"
            printf 'user = "%s"\n' "$USER"
        } >> "$greetd_conf"
        systemctl enable greetd.service >/dev/null 2>&1 || true
        echo "Configured greetd autologin ([initial_session] command='$session_cmd' user='$USER')."
    fi
fi

echo "=== graphical Wayland autologin configured for $USER ==="
# Machine-readable terminal line: the host-side step parses this to decide
# ok / degraded (warnings logged) — a zero-exit run without the line is
# treated as failed by the C# step.
if [ "${DEGRADED:-0}" = "1" ]; then
    echo "AUTOLOGIN_RESULT=degraded"
    exit 0
fi
echo "AUTOLOGIN_RESULT=ok"
exit 0
