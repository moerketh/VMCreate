#!/bin/bash
set -o pipefail

# =========================================================================
# wayrdp — install + configure (Wayland-native, MIT, FreeRDP 3)
# =========================================================================
# wayrdp is the replacement for the Lamco fork: same high-level shape
# (post-boot SSH install, systemd USER unit, kept-Wayland headless capture)
# but on the project's own protocol stack (libfreerdp-server) with
# compositor-specific backends — the wlroots backend drives Hyprland via
# `hyprctl output create headless` + ext-image-copy-capture, and the KDE
# backend (Plasma 6.3+: Kali, Parrot) drives a KWin virtual output +
# PipeWire + EIS input. Neither needs portal consent; wayrdp picks the
# backend from XDG_CURRENT_DESKTOP at startup.
#
# SECURITY/RELIABILITY CONTRACT (same as install_lamco.sh):
#   - FAIL LOUDLY: no fallback path, no partial install silently accepted.
#   - STREAM RULE: the SSH transport returns STDOUT ONLY on zero-exit runs
#     (stderr is dropped to a debug log), so every DEGRADED/WARNING/NOTICE
#     reason line prints to stdout; only hard-failure ERROR lines use stderr
#     (there stderr IS captured into the thrown SSH exception).
#   - Result contract: prints exactly one terminal line
#     WAYRDP_RESULT=ok|degraded — hard failures exit non-zero BEFORE that
#     line is reached.
#
# wayrdp lives in the PUBLIC repo moerketh/wayrdp: CI (GitHub Actions)
# publishes tagged releases, and this script downloads the PINNED release
# asset, verifies its sha256 against the pinned digest, extracts the
# bundle and runs its install.sh — the same pinned-curl contract as
# install_lamco.sh's fork-deb download.
#
# The tarball layout (CI release workflow):
#   wayrdp-<ver>-linux-x86_64/
#     bin/wayrdp
#     lib/systemd/user/wayrdp.service
#     share/doc/wayrdp/LICENSE
#     share/wayrdp/plugins/hyprland-capture/{Makefile,main.cpp}
#     share/applications/wayrdp.desktop — KWin grants zkde_screencast only
#                             to a binary a desktop file names (KDE backend)
#     install.sh            — installs to /usr/local (default prefix)
#
# Pinned release constants — bump these three together when pinning a new
# release (sha256 from the release's SHA256SUMS asset). The filename is
# version-numbered, so a `releases/latest` that no longer carries this
# exact asset 404s loudly instead of silently installing a different one.
WAYRDP_REPO="moerketh/wayrdp"
WAYRDP_VERSION="0.4.3"
WAYRDP_TARBALL="wayrdp-${WAYRDP_VERSION}-linux-x86_64.tar.gz"
WAYRDP_TARBALL_SHA256="438286120d7c5ba118a4f67e13f32ddd6fcb745dc7df15f941c9c2b9371a708e"
WAYRDP_TARBALL_URL="https://github.com/${WAYRDP_REPO}/releases/latest/download/${WAYRDP_TARBALL}"

DEGRADED=0

echo "=== wayrdp install (Wayland-native, FreeRDP 3) ==="
echo "NOTICE: wayrdp is MIT-licensed (c) moerketh — the project's own"
echo "        Wayland-native RDP server replacing the BSL-licensed Lamco fork."

# -- Validate distro: Debian family or pacman family (freerdp3 available) ---
if [ ! -f /etc/os-release ]; then
    echo "ERROR: /etc/os-release not found — cannot determine distro." >&2
    exit 1
fi
. /etc/os-release
DISTRO_ID="${ID}"
DISTRO_LIKE="${ID_LIKE:-}"
is_debian_family() {
    case "$DISTRO_ID" in
        ubuntu|debian|parrot|kali) return 0 ;;
    esac
    case " $DISTRO_LIKE " in
        *" debian"*|*" ubuntu"*) return 0 ;;
    esac
    return 1
}
is_arch_family() {
    case "$DISTRO_ID" in
        arch|omarchy|athenaos) return 0 ;;
    esac
    case " $DISTRO_LIKE " in
        *" arch"*) return 0 ;;
    esac
    return 1
}
if ! is_debian_family && ! is_arch_family; then
    echo "ERROR: distro '${DISTRO_ID}' (ID_LIKE='${DISTRO_LIKE}') is neither Debian-family nor pacman-family." >&2
    echo "       wayrdp needs FreeRDP 3 from the distro packages; rpm distros await" >&2
    echo "       a packaging line." >&2
    exit 1
fi

# -- Runtime dependency: FreeRDP 3 server libs ------------------------------
# wayrdp links libfreerdp-server3 / libfreerdp3 / libwinpr3 at runtime, and
# (since 0.3.0, the KDE backend's capture) libpipewire-0.3 — on every
# desktop, Hyprland included.
# Debian: trixie (13, stable) has freerdp3; bookworm (12) needs backports.
# Arch ships it as the 'freerdp' package.
# KDE Plasma guests additionally need the tools wayrdp's KDE backend shells
# out to (its preflight refuses to start without them): kscreen-doctor
# (kscreen), gdbus (libglib2.0-bin) and pkill (procps).
is_plasma_guest() {
    [ -f /usr/share/wayland-sessions/plasma.desktop ]
}
# GNOME guest = the GNOME Wayland session without Plasma (Plasma wins, as in
# detect_display_server.sh): wayrdp's GNOME backend (Mutter).
is_gnome_guest() {
    [ -f /usr/share/wayland-sessions/gnome.desktop ] && ! is_plasma_guest
}
install_freerdp_deps() {
    if is_arch_family; then
        echo "Installing runtime deps via pacman: freerdp openssl libxkbcommon wayland libpipewire"
        # -Syu, not a bare -Sy: refreshing databases without upgrading is a
        # partial upgrade, which Arch warns can break packages against the
        # mixed-version databases on a stale image.
        # OMARCHY_ALLOW_DIRECT_PACMAN=1: Omarchy's 00-omarchy-update-guard pacman
        # hook (AbortOnFail) rejects every -S+-u transaction not run through
        # `omarchy update` (live: openvpn and the lamco -Syu both refused). The
        # variable is the guard's documented bypass; other Arch guests ignore it.
        # KDE guests: the tools wayrdp's KDE backend shells out to
        # (kscreen-doctor, gdbus, pkill), as on the apt path below.
        PACMAN_KDE_DEPS=""
        if is_plasma_guest; then
            PACMAN_KDE_DEPS="kscreen glib2 procps-ng"
        fi
        # $PACMAN_KDE_DEPS is a deliberate word list (or empty).
        # shellcheck disable=SC2086
        OMARCHY_ALLOW_DIRECT_PACMAN=1 pacman -Syu --noconfirm --needed freerdp openssl libxkbcommon wayland libpipewire $PACMAN_KDE_DEPS 2>&1 || {
            echo "ERROR: pacman failed to install freerdp runtime deps." >&2
            exit 1
        }
    elif is_debian_family; then
        export DEBIAN_FRONTEND=noninteractive
        apt-get update -qq 2>&1 || true
        # trixie renamed the lib for the 64-bit time_t transition (t64).
        PIPEWIRE_LIB="libpipewire-0.3-0t64"
        if ! apt-cache show "$PIPEWIRE_LIB" >/dev/null 2>&1; then
            PIPEWIRE_LIB="libpipewire-0.3-0"
        fi
        # winpr-hash3 seeds the NLA SAM below; without it wayrdp refuses TCP
        # and restart-loops. It ships as winpr-utils (Kali, newer Debian) or
        # winpr3-utils (Debian 13). Take the one built from the same FreeRDP
        # as the libwinpr3-3 apt installs: on Parrot, winpr-utils is a 3.32
        # backport whose libwinpr-tools3-3 would sit next to 3.15 libraries.
        winpr_candidate() { apt-cache policy "$1" 2>/dev/null | awk '/Candidate:/ {print $2}'; }
        WINPR_VER="$(winpr_candidate libwinpr3-3)"
        WINPR_UTILS="winpr-utils"
        for p in winpr-utils winpr3-utils; do
            if [ -n "$WINPR_VER" ] && [ "$(winpr_candidate "$p")" = "$WINPR_VER" ]; then
                WINPR_UTILS="$p"
                break
            fi
        done
        KDE_DEPS=""
        if is_plasma_guest; then
            KDE_DEPS="kscreen libglib2.0-bin procps"
        fi
        echo "Installing runtime deps via apt: libfreerdp-server3-3 libfreerdp3-3 libwinpr3-3 $WINPR_UTILS openssl $PIPEWIRE_LIB $KDE_DEPS"
        # $KDE_DEPS is a deliberate word list (or empty).
        # shellcheck disable=SC2086
        if ! apt-get install -y -qq libfreerdp-server3-3 libfreerdp3-3 libwinpr3-3 "$WINPR_UTILS" openssl "$PIPEWIRE_LIB" $KDE_DEPS 2>&1; then
            echo "ERROR: apt failed to install freerdp3 runtime libs." >&2
            echo "       wayrdp needs FreeRDP 3; on Debian bookworm enable backports first." >&2
            exit 1
        fi
    fi
}
install_freerdp_deps

# -- Download + verify the pinned release tarball ---------------------------
download_tool=""
if command -v curl >/dev/null 2>&1; then
    download_tool="curl"
elif command -v wget >/dev/null 2>&1; then
    download_tool="wget"
else
    echo "ERROR: neither curl nor wget is available." >&2
    exit 1
fi

fetch_url() {
    # $1 = URL, $2 = output file
    if [ "$download_tool" = "curl" ]; then
        curl -fsSL "$1" -o "$2"
    else
        wget -q "$1" -O "$2"
    fi
}

echo "Downloading $WAYRDP_TARBALL from the pinned wayrdp release ..."
PKG_TMP="$(mktemp /tmp/wayrdp-pkg.XXXXXX)"
if ! fetch_url "$WAYRDP_TARBALL_URL" "$PKG_TMP"; then
    echo "ERROR: download failed for $WAYRDP_TARBALL_URL" >&2
    rm -f "$PKG_TMP"
    exit 1
fi

echo "Verifying sha256 of $WAYRDP_TARBALL ..."
ACTUAL_SHA256="$(sha256sum "$PKG_TMP" | awk '{print $1}')"
if [ "$ACTUAL_SHA256" != "$WAYRDP_TARBALL_SHA256" ]; then
    echo "ERROR: sha256 mismatch for the wayrdp tarball." >&2
    echo "       expected: $WAYRDP_TARBALL_SHA256" >&2
    echo "       actual:   $ACTUAL_SHA256" >&2
    echo "       The 'latest' release may no longer carry this exact asset, or the" >&2
    echo "       asset was replaced. Pin the new version + digest in the install" >&2
    echo "       script only after verifying the release." >&2
    echo "       Refusing to install an unverified/re-pointed package." >&2
    rm -f "$PKG_TMP"
    exit 1
fi
echo "sha256 OK."

# -- Extract + run the bundle's install.sh ----------------------------------
# NOTE on the mktemp name: do NOT use a /tmp/wayrdp-*.XXXXXX template for
# the extract dir — its basename would start with 'wayrdp-', so the
# `for d in "$EXTRACT_DIR"/wayrdp-*/` glob below could match the extract
# dir ITSELF and the loop could pick it over the real nested bundle dir
# (that exact false-match once caused "extracted bundle has no executable
# install.sh"). Use a non-matching template instead.
# The EXIT trap also removes the downloaded tarball, so no root-owned
# package residue is left behind on any exit path.
EXTRACT_DIR="$(mktemp -d /tmp/wrdp-extract.XXXXXX)"
trap 'rm -rf "$EXTRACT_DIR"; rm -f "$PKG_TMP"' EXIT
if ! tar -xzf "$PKG_TMP" -C "$EXTRACT_DIR" 2>&1; then
    echo "ERROR: failed to extract the wayrdp tarball." >&2
    exit 1
fi
# The bundle root is the single top-level directory the tarball creates
# (wayrdp-<ver>-linux-x86_64). Match it explicitly and require install.sh.
BUNDLE_DIR=""
for d in "$EXTRACT_DIR"/wayrdp-*/; do
    if [ -d "$d" ] && [ -e "${d}install.sh" ]; then
        BUNDLE_DIR="${d%/}"
        break
    fi
done
if [ -z "$BUNDLE_DIR" ] || [ ! -x "$BUNDLE_DIR/install.sh" ]; then
    echo "ERROR: extracted bundle has no executable install.sh ($BUNDLE_DIR)." >&2
    exit 1
fi
if ! bash "$BUNDLE_DIR/install.sh" --prefix /usr/local 2>&1; then
    echo "ERROR: wayrdp install.sh failed." >&2
    exit 1
fi
echo "wayrdp installed to /usr/local."

# Post-install sanity: the binary must at least launch far enough to print
# its banner/listener line. wayrdp has no --version flag (Phase 0 spike), so
# the check is "exists + is executable + links resolve".
if [ ! -x /usr/local/bin/wayrdp ]; then
    echo "ERROR: /usr/local/bin/wayrdp missing after install." >&2
    exit 1
fi
if ldd /usr/local/bin/wayrdp 2>/dev/null | grep -q "not found"; then
    echo "ERROR: /usr/local/bin/wayrdp has unresolved shared libraries:" >&2
    ldd /usr/local/bin/wayrdp | grep "not found" >&2
    exit 1
fi
echo "Binary linkage OK."

# -- Hyprland shm-capture plugin (optional, best-effort) ---------------------
# Hyprland guests get the zero-repaint capture path: the compositor plugin
# ships SOURCE-ONLY (Hyprland has no stable C++ ABI) and must be built on the
# guest against its own headers. Without it wayrdp uses ext-image-copy, which
# still works but re-renders the output for every frame (choppy pointer).
#
# The build lives in one guest script, hyprland-plugin-rebuild, run here once
# and again by a pacman hook after every Hyprland upgrade: Omarchy rolls
# Hyprland forward on each -Syu, and a plugin built for the old version no
# longer loads. Each run builds the plugin and enables the shm-plugin drop-in,
# or, when the build fails, REMOVES that drop-in: wayrdp has no fallback of its
# own and would wait for plugin frames forever (black client). Each run ends
# with one machine-readable verdict,
#   WAYRDP_CAPTURE_PATH=<shm-plugin|ext-image-copy> reason=<...> built_for=<v> running=<v>
# which InstallWayrdpRdpStep logs on its own line (a Warning for the
# fallback); hook runs also log it to the journal (tag wayrdp-plugin).
if command -v hyprctl >/dev/null 2>&1; then
    PLUGIN_USER="__AUTOLOGIN_USER__"
    if [ "$PLUGIN_USER" = "__AUTOLOGIN_USER__" ] || [ -z "$PLUGIN_USER" ]; then
        PLUGIN_USER="$(awk -F: '$3 >= 1000 && $3 < 65534 && $6 != "" {print $1; exit}' /etc/passwd 2>/dev/null || echo "")"
    fi
    if [ -n "$PLUGIN_USER" ] && id "$PLUGIN_USER" >/dev/null 2>&1; then
        PLUGIN_HOME="$(getent passwd "$PLUGIN_USER" | cut -d: -f6)"
        REBUILD="/usr/local/lib/wayrdp/hyprland-plugin-rebuild"
        mkdir -p /usr/local/lib/wayrdp
        cat > "$REBUILD" <<'REBUILD_EOF'
#!/bin/bash
# Rebuild the wayrdp Hyprland capture plugin against the installed Hyprland
# and point wayrdp's capture path at the result. Runs as root: once at wayrdp
# install, then from the pacman hook after each Hyprland upgrade.
#   usage: hyprland-plugin-rebuild <desktop-user>
set -u
U="${1:?usage: hyprland-plugin-rebuild <desktop-user>}"
WAYRDP_VERSION="@WAYRDP_VERSION@"
SRC="/usr/local/share/wayrdp/plugins/hyprland-capture"

say() { echo "$*"; logger -t wayrdp-plugin -- "$*" 2>/dev/null || true; }

uid="$(id -u "$U" 2>/dev/null)" || { say "WARNING: user $U not found; plugin not built."; exit 0; }
home="$(getent passwd "$U" | cut -d: -f6)"
dir="$home/.local/share/wayrdp"
so="$dir/hyprland-capture.so"
dropin="$home/.config/systemd/user/wayrdp.service.d"
as_user() { runuser -u "$U" -- env XDG_RUNTIME_DIR="/run/user/$uid" "$@"; }

headers="$(pkg-config --modversion hyprland 2>/dev/null || true)"
running=""
sig="$(ls -t "/run/user/$uid/hypr" 2>/dev/null | head -n1)"
if [ -n "$sig" ]; then
    running="$(as_user env HYPRLAND_INSTANCE_SIGNATURE="$sig" hyprctl version 2>/dev/null \
        | sed -n 's/.*Tag: v\{0,1\}\([^ ,]*\).*/\1/p' | head -n1)"
fi
say "Hyprland: headers ${headers:-missing}, running compositor ${running:-none/unknown}; plugin source from wayrdp ${WAYRDP_VERSION}."

path="ext-image-copy"
reason=""
mkdir -p "$dir" "$dropin"
chown "$U:$U" "$dir" "$dropin" 2>/dev/null || true
if [ ! -d "$SRC" ]; then
    reason="plugin-source-missing"
    say "WARNING: plugin source not at $SRC."
elif ! command -v g++ >/dev/null 2>&1 || ! pkg-config --exists hyprland 2>/dev/null; then
    reason="no-compiler-or-headers"
    say "WARNING: cannot build the plugin (need g++ and the hyprland headers)."
else
    # Build as the desktop user in a staging dir, so no root-owned files land
    # in the user's home. Keep the compiler output for the failure report.
    build="$(mktemp -d /tmp/wayrdp-plugin.XXXXXX)"
    cp "$SRC/main.cpp" "$SRC/Makefile" "$build/"
    # wayrdp >= 0.4.2 ships version.h: the plugin reports that version.
    [ -f "$SRC/version.h" ] && cp "$SRC/version.h" "$build/"
    chown -R "$U:$U" "$build"
    if runuser -u "$U" -- make -C "$build" >"$build/build.log" 2>&1 && [ -f "$build/wayrdp-capture.so" ]; then
        # Canonical name hyprland-capture.so: the autostart hook loads it by
        # absolute path, and mixed paths double-load and race the shm.
        install -m 644 -o "$U" -g "$U" "$build/wayrdp-capture.so" "$so"
        path="shm-plugin"
        reason="plugin-built"
        say "Plugin built against Hyprland ${headers}: $so"
    else
        reason="plugin-build-failed"
        say "WARNING: plugin build FAILED against Hyprland ${headers} headers (plugin source from wayrdp ${WAYRDP_VERSION}). Compiler errors:"
        grep -E ': (fatal )?error|Error [0-9]' "$build/build.log" 2>/dev/null | head -n 12 | while IFS= read -r l; do say "  | $l"; done
    fi
    rm -rf "$build"
fi
find "$dir" -maxdepth 1 -name '*.so' ! -name 'hyprland-capture.so' -delete 2>/dev/null || true

if [ "$path" = "shm-plugin" ]; then
    cat > "$dropin/shm.conf" <<'SHM_EOF'
# Capture frames through the wayrdp Hyprland plugin (loaded from the Hyprland
# autostart). Written only after a successful plugin build; the rebuild
# script removes it again when a build against a newer Hyprland fails, since
# wayrdp would otherwise wait for plugin frames forever.
# WAYRDP_CLIENT_CURSOR: the RDP client draws the pointer and the plugin leaves
# Hyprland's cursor out of the video.
[Service]
Environment=WAYRDP_CAPTURE=shm-plugin
Environment=WAYRDP_CLIENT_CURSOR=1
SHM_EOF
    chown "$U:$U" "$dropin/shm.conf"
else
    # A plugin built for an older Hyprland no longer loads: drop it and the
    # shm-plugin drop-in, so the next wayrdp start uses ext-image-copy.
    rm -f "$dropin/shm.conf" "$so"
fi
# Pick up the drop-in change in the (lingering) user manager. A wayrdp that
# is already running keeps its current path until it restarts.
as_user systemctl --user daemon-reload >/dev/null 2>&1 || true

if [ "$path" = "shm-plugin" ]; then
    say "Capture path: shm-plugin (plugin built for Hyprland ${headers}; client-drawn cursor on)."
else
    say "Capture path: ext-image-copy FALLBACK (${reason}); the pointer will feel choppy."
fi
say "WAYRDP_CAPTURE_PATH=${path} reason=${reason:-unknown} built_for=${headers:-none} running=${running:-unknown}"
REBUILD_EOF
        sed -i "s/@WAYRDP_VERSION@/${WAYRDP_VERSION}/" "$REBUILD"
        chmod 755 "$REBUILD"

        # 120 Hz headless output, plugin or not: Hyprland renders on damage
        # only, so idle costs nothing, and the wait for the next render tick
        # halves (16.7 -> 8.3 ms). Measured on the ext-image-copy path it
        # made the pointer visibly smoother.
        DROPIN_DIR="$PLUGIN_HOME/.config/systemd/user/wayrdp.service.d"
        mkdir -p "$DROPIN_DIR"
        cat > "$DROPIN_DIR/output-hz.conf" <<'HZ_EOF'
[Service]
Environment=WAYRDP_OUTPUT_HZ=120
HZ_EOF
        chown -R "$PLUGIN_USER":"$PLUGIN_USER" "$DROPIN_DIR" 2>/dev/null || true
        echo "Headless output refresh: 120 Hz ($DROPIN_DIR/output-hz.conf)."

        # Plugin autoload, written whatever this build's outcome: a later
        # rebuild from the pacman hook can succeed, and loading a missing .so
        # just fails quietly. hyprctl plugin load is keyed by absolute path,
        # so the filename must match across boots.
        AUTO_LUA="$PLUGIN_HOME/.config/hypr/autostart.lua"
        mkdir -p "$PLUGIN_HOME/.config/hypr" 2>/dev/null || true
        # Remove the previous hook variant: it gated on `hyprctl devices -j`
        # every 250ms at compositor start, and Hyprland 0.56.2 devicesRequest
        # null-derefs an IKeyboard when that poll races virtual-keyboard
        # create/destroy, exactly what vmconnect's connect/fail/retry churn
        # produces (observed live: compositor SIGSEGV in
        # IKeyboard::getActiveLayoutIndex). Never call devices from here.
        if grep -q "active_keymap" "$AUTO_LUA" 2>/dev/null; then
            sed -i '/-- wayrdp shm-capture plugin/,/^os\.execute/d' "$AUTO_LUA" 2>/dev/null || true
            echo "Removed stale devices-poll plugin hook from $AUTO_LUA."
        fi
        if ! grep -q "hyprland-capture.so" "$AUTO_LUA" 2>/dev/null; then
            cat >> "$AUTO_LUA" <<'PLUG_EOF'
-- wayrdp shm-capture plugin: loads the compositor plugin that feeds
-- $XDG_RUNTIME_DIR/wayrdp-capture-<output>. Runs during config parse,
-- before the Hyprland IPC socket necessarily exists, so retry in a
-- backgrounded shell for up to ~15s. The plugin itself refuses to load into
-- a Hyprland it was not built for; /usr/local/lib/wayrdp/hyprland-plugin-rebuild
-- (run by a pacman hook) rebuilds it after Hyprland upgrades.
-- Do not gate this on `hyprctl devices`: devicesRequest raced
-- virtual-keyboard create/destroy in Hyprland 0.56.2 and crashed it.
os.execute("sh -c '(for i in $(seq 1 60); do hyprctl plugin load $HOME/.local/share/wayrdp/hyprland-capture.so >/dev/null 2>&1 && exit 0; sleep 0.25; done) &'")
PLUG_EOF
            chown "$PLUGIN_USER":"$PLUGIN_USER" "$AUTO_LUA" 2>/dev/null || true
            echo "Wrote plugin autoload hook to $AUTO_LUA."
        fi

        # Rebuild after every Hyprland upgrade (Arch-based guests).
        if [ -d /etc/pacman.d ] || command -v pacman >/dev/null 2>&1; then
            mkdir -p /etc/pacman.d/hooks
            cat > /etc/pacman.d/hooks/wayrdp-hyprland-plugin.hook <<HOOK_EOF
[Trigger]
Operation = Install
Operation = Upgrade
Type = Package
Target = hyprland

[Action]
Description = Rebuilding the wayrdp Hyprland capture plugin for the new Hyprland...
When = PostTransaction
Exec = $REBUILD $PLUGIN_USER
HOOK_EOF
            echo "pacman hook: /etc/pacman.d/hooks/wayrdp-hyprland-plugin.hook rebuilds the plugin after Hyprland upgrades."
        else
            echo "NOTE: no pacman; the plugin is not rebuilt automatically after Hyprland upgrades (run $REBUILD $PLUGIN_USER)."
        fi

        # Build now. Its last line is the WAYRDP_CAPTURE_PATH verdict.
        "$REBUILD" "$PLUGIN_USER"

        # If a session is live and the build worked, load the plugin right
        # away (load is keyed by path, so a repeat is harmless; the plugin
        # refuses to load into a compositor older than its headers).
        if [ -f "$PLUGIN_HOME/.local/share/wayrdp/hyprland-capture.so" ]; then
            _uid="$(id -u "$PLUGIN_USER")"
            _sig="$(ls -t "/run/user/$_uid/hypr" 2>/dev/null | head -n1)"
            if [ -n "$_sig" ]; then
                runuser -u "$PLUGIN_USER" -- env XDG_RUNTIME_DIR="/run/user/$_uid" HYPRLAND_INSTANCE_SIGNATURE="$_sig" \
                    hyprctl plugin load "$PLUGIN_HOME/.local/share/wayrdp/hyprland-capture.so" >/dev/null 2>&1 || true
            fi
        fi
    else
        echo "WARNING: no desktop user resolved; Hyprland shm-capture plugin not built."
        echo "WAYRDP_CAPTURE_PATH=ext-image-copy reason=no-desktop-user built_for=$(pkg-config --modversion hyprland 2>/dev/null || echo none) running=unknown"
    fi
fi

# -- Firewall: open RDP port 3389 -------------------------------------------
# Omarchy ships ufw with `INPUT policy DROP`, allowing only ssh(22) +
# localsend(53317) + docker-dns. The wayrdp listener (0.0.0.0:3389) is healthy
# but silently unreachable from the host until 3389 is allowed — this was the
# precise cause of the scripted-T5 "TCP connect to 3389 failed" while ssh
# worked. Open it via ufw when present (best-effort; non-fatal if absent).
if command -v ufw >/dev/null 2>&1; then
    if ufw allow 3389/tcp >/dev/null 2>&1; then
        echo "ufw: allowed 3389/tcp."
    else
        echo "WARN: ufw present but 'ufw allow 3389/tcp' failed (non-fatal)." >&2
    fi
elif command -v firewall-cmd >/dev/null 2>&1; then
    firewall-cmd --permanent --add-port=3389/tcp >/dev/null 2>&1 \
        && firewall-cmd --reload >/dev/null 2>&1 \
        && echo "firewalld: allowed 3389/tcp." \
        || echo "WARN: firewall-cmd present but rule-add failed (non-fatal)." >&2
else
    echo "No ufw/firewalld firewall manager found; leaving 3389 to the distro default."
fi

# -- Hyper-V vsock transport (vmconnect Enhanced Session) --------------------
# wayrdp listens on AF_VSOCK (hv_sock) alongside TCP so vmconnect Enhanced
# Session works with no network dependency. vsock bypasses netfilter entirely,
# so nothing here touches ufw. hv_sock is a module on most guest kernels
# (CONFIG_VSOCKETS=m); load it for the current boot and persist it.
# On non-Hyper-V guests the module is absent — wayrdp then logs once and
# serves TCP only, so failures here are non-fatal; we also skip the
# modules-load entry to keep the boot log clean there.
if [ -d /sys/module/hv_sock ] || modprobe hv_sock 2>/dev/null; then
    echo "hv_sock: loaded."
    printf '# wayrdp: Hyper-V sockets for the vmconnect Enhanced Session transport\nhv_sock\n' \
        > /etc/modules-load.d/wayrdp-vsock.conf
    echo "hv_sock: persisted via /etc/modules-load.d/wayrdp-vsock.conf."
else
    echo "NOTE: hv_sock not available (not a Hyper-V guest?) — Enhanced Session disabled, TCP-only." >&2
fi

# -- Resolve the autologin (desktop) user -----------------------------------
# The C# side substitutes __AUTOLOGIN_USER__ with the gallery item's
# initial username; when blank/absent, fall back to the /etc/passwd scan
# (first UID>=1000 with a home dir), mirroring install_lamco.sh.
AUTOLOGIN_USER="__AUTOLOGIN_USER__"
if [ "$AUTOLOGIN_USER" = "__AUTOLOGIN_USER__" ] || [ -z "$AUTOLOGIN_USER" ]; then
    AUTOLOGIN_USER=""
    AUTOLOGIN_USER="$(awk -F: '$3 >= 1000 && $3 < 65534 && $6 != "" {print $1; exit}' /etc/passwd 2>/dev/null || echo "")"
fi
if [ -z "$AUTOLOGIN_USER" ] || ! id "$AUTOLOGIN_USER" >/dev/null 2>&1; then
    echo "ERROR: could not resolve a desktop user for the wayrdp user unit" >&2
    echo "       (AUTOLOGIN_USER='$AUTOLOGIN_USER')." >&2
    exit 1
fi
echo "Desktop user: $AUTOLOGIN_USER"

# -- systemd USER unit + linger ---------------------------------------------
# wayrdp runs as a USER unit because it must attach to the live Wayland
# session (Wayland socket + hyprctl). Enable linger so the user manager (and
# the unit) starts at boot before any login; bind to graphical-session.target
# so the unit only runs when a Wayland display exists.
UNIT_SRC="/usr/local/lib/systemd/user/wayrdp.service"
if [ ! -f "$UNIT_SRC" ]; then
    echo "ERROR: wayrdp.service not at $UNIT_SRC after install." >&2
    exit 1
fi

loginctl enable-linger "$AUTOLOGIN_USER" 2>/dev/null || true
USER_UID="$(id -u "$AUTOLOGIN_USER")"
run_as_user() {
    sudo -u "$AUTOLOGIN_USER" XDG_RUNTIME_DIR="/run/user/$USER_UID" "$@"
}

# -- KDE: idle lock off -------------------------------------------------------
# wayrdp does not stream the KDE lock screen yet, and on Hyper-V the lock
# greeter can wedge under hyperv_drm framebuffer-error spam and swallow all
# input, vmconnect console included. Disable the idle autolock and the lock
# on resume for the desktop user (read at session start, so the first
# boot is covered). Same settings install_lamco.sh writes.
if is_plasma_guest && command -v kwriteconfig6 >/dev/null 2>&1; then
    if run_as_user kwriteconfig6 --file kscreenlockerrc --group Daemon --key Autolock false 2>/dev/null \
        && run_as_user kwriteconfig6 --file kscreenlockerrc --group Daemon --key LockOnResume false 2>/dev/null; then
        echo "KDE idle lock disabled (kscreenlockerrc Autolock=false, LockOnResume=false)."
    else
        echo "DEGRADED: could not disable the KDE idle lock for $AUTOLOGIN_USER."
        DEGRADED=1
    fi
fi

# -- GNOME: lock screen off, gnome-remote-desktop out of the way ------------
# Mutter refuses remote-desktop sessions while the screen is locked
# ("Session creation inhibited": gnome-shell inhibits remote access outside
# screencast-allowed session modes), so an idle-locked GNOME guest shows
# vmconnect nothing. Turn off the idle lock and the idle blank for the
# desktop user. gsettings needs a session bus: use the live one when the
# user is logged in, else a private one (dconf writes ~/.config/dconf/user,
# read at the next login).
gnome_gsettings() {
    if [ -S "/run/user/$USER_UID/bus" ]; then
        run_as_user env DBUS_SESSION_BUS_ADDRESS="unix:path=/run/user/$USER_UID/bus" gsettings "$@"
    else
        run_as_user dbus-run-session -- gsettings "$@"
    fi
}
if is_gnome_guest; then
    if command -v gsettings >/dev/null 2>&1 \
        && gnome_gsettings set org.gnome.desktop.screensaver lock-enabled false 2>/dev/null \
        && gnome_gsettings set org.gnome.desktop.session idle-delay 'uint32 0' 2>/dev/null; then
        echo "GNOME idle lock disabled (screensaver lock-enabled=false, session idle-delay=0)."
    else
        echo "DEGRADED: could not disable the GNOME idle lock for $AUTOLOGIN_USER (Mutter refuses remote desktop on the lock screen)."
        DEGRADED=1
    fi
    # gnome-remote-desktop (GNOME's own RDP server) would compete for TCP
    # 3389 and for Mutter's remote-desktop session. Disable it for the
    # desktop user and system-wide (headless mode); absent units are fine.
    run_as_user systemctl --user disable --now gnome-remote-desktop.service >/dev/null 2>&1 || true
    systemctl disable --now gnome-remote-desktop.service >/dev/null 2>&1 || true
    echo "gnome-remote-desktop disabled (user and system units, where present)."
fi

# -- TCP listener bind -------------------------------------------------------
# Default TCP bind is loopback-only, which vmconnect (vsock) does not need
# but mstsc from the host absolutely does — a loopback-only 3389 presents as
# the generic mstsc 0x204 "can't connect" error. Listen on all interfaces;
# the firewall section above owns 3389 reachability.
USER_HOME="$(getent passwd "$AUTOLOGIN_USER" | cut -d: -f6)"
AUTO_DROPIN_DIR="$USER_HOME/.config/systemd/user/wayrdp.service.d"
mkdir -p "$AUTO_DROPIN_DIR" 2>/dev/null || true
# mkdir ran as root: every directory it created is root-owned. A root-owned
# ~/.config/systemd/user makes the user's `systemctl --user enable` fail
# (it cannot create graphical-session.target.wants), and on KDE nothing else
# starts the unit (Kali, 2026-11-21: wayrdp stayed disabled). Hand the whole
# chain to the user; this also repairs directories an earlier run left.
for d in "$USER_HOME/.config" "$USER_HOME/.config/systemd" "$USER_HOME/.config/systemd/user"; do
    if [ -d "$d" ] && [ "$(stat -c %u "$d")" = "0" ]; then
        chown "$AUTOLOGIN_USER":"$AUTOLOGIN_USER" "$d" 2>/dev/null || true
    fi
done
cat > "$AUTO_DROPIN_DIR/tcp.conf" <<'TCP_EOF'
# Bind the RDP TCP listener on all interfaces (loopback-only by default) so
# mstsc from the Hyper-V host can reach the guest. vsock is unaffected.
[Service]
Environment=WAYRDP_TCP=1
Environment=WAYRDP_BIND=0.0.0.0
TCP_EOF
chown -R "$AUTOLOGIN_USER":"$AUTOLOGIN_USER" "$AUTO_DROPIN_DIR" 2>/dev/null || true
echo "TCP bind drop-in written ($AUTO_DROPIN_DIR/tcp.conf)."

# -- NLA SAM seed ------------------------------------------------------------
# wayrdp refuses to start when the SAM is missing/empty: "no usable NLA
# credentials", unit restart-loops, 3389 never listens (observed on a cold
# deploy). Seed it once from the gallery item's initial password so the first
# RDP connect accepts the console creds. The password arrives base64-encoded
# from the C# side; if the placeholder survives there is nothing to seed and
# the readiness gate below fails loudly. Write via a temp file + chmod 600 so
# a partial write can never pass as "usable" SAM content on a later run.
WAYRDP_NLA_PASSWORD_B64="__WAYRDP_NLA_PASSWORD_B64__"
SAM_FILE="$USER_HOME/.local/share/wayrdp/SAM"
# Note: the comparison placeholder is split ("..."_B64__") so the C# string
# substitution cannot replace it — otherwise it always compares equal to the
# seeded value and seeding is silently skipped.
if [ "$WAYRDP_NLA_PASSWORD_B64" != "__WAYRDP_NLA_PASSWORD""_B64__" ] && ! run_as_user test -s "$SAM_FILE" 2>/dev/null; then
    NLA_PW="$(printf '%s' "$WAYRDP_NLA_PASSWORD_B64" | base64 -d 2>/dev/null || echo "")"
    # Upstream installs winpr-hash3; Debian's 3.32 winpr-utils (Kali) ships
    # it unversioned as winpr-hash. Same arguments.
    WINPR_HASH="$(command -v winpr-hash3 || command -v winpr-hash || true)"
    if [ -n "$NLA_PW" ] && [ -n "$WINPR_HASH" ]; then
        # As the user: a root `mkdir -p` would also create a missing ~/.local
        # and ~/.local/share owned by root (fresh BlackArch homes), and Plasma
        # then cannot open its activity and clipboard databases.
        run_as_user mkdir -p "$(dirname "$SAM_FILE")" 2>/dev/null \
            || { mkdir -p "$(dirname "$SAM_FILE")" && chown "$AUTOLOGIN_USER":"$AUTOLOGIN_USER" "$(dirname "$SAM_FILE")"; } 2>/dev/null || true
        SAM_TMP="$(dirname "$SAM_FILE")/.SAM.seed.$$"
        if run_as_user "$WINPR_HASH" -u "$AUTOLOGIN_USER" -p "$NLA_PW" -f sam > "$SAM_TMP" 2>/dev/null && [ -s "$SAM_TMP" ]; then
            cp "$SAM_TMP" "$SAM_FILE" && chmod 600 "$SAM_FILE" 2>/dev/null || true
            chown "$AUTOLOGIN_USER":"$AUTOLOGIN_USER" "$SAM_FILE" 2>/dev/null || true
            echo "NLA SAM seeded for '$AUTOLOGIN_USER'."
        else
            echo "DEGRADED: $WINPR_HASH SAM generation failed — wayrdp will refuse to start until a SAM is provisioned."
            DEGRADED=1
        fi
        rm -f "$SAM_TMP" 2>/dev/null || true
    elif [ -n "$NLA_PW" ]; then
        echo "DEGRADED: winpr-hash3 / winpr-hash not installed — cannot seed the wayrdp NLA SAM; wayrdp will refuse to start."
        DEGRADED=1
    fi
    unset NLA_PW
fi

# enable-linger starts the user manager asynchronously; start it
# synchronously so the --user calls below cannot race it (same as
# install_lamco.sh). Idempotent when it already runs.
systemctl start "user@$USER_UID.service" 2>/dev/null || true
run_as_user systemctl --user daemon-reload 2>/dev/null || true
# Enabled = started by graphical-session.target at every login. On KDE that
# is the ONLY start path (Hyprland also has the autostart hook below), so a
# failed enable must not pass silently.
if ! ENABLE_ERR="$(run_as_user systemctl --user enable wayrdp.service 2>&1)"; then
    echo "DEGRADED: systemctl --user enable wayrdp.service failed for $AUTOLOGIN_USER: $ENABLE_ERR"
    DEGRADED=1
fi

# Boot model (decision 2026-10-13): keep the stable socket-guarded autostart.
# Omarchy boots Hyprland WITHOUT UWSM ("started without start-hyprland"), so
# systemd never raises graphical-session.target (every omarchy-* session unit
# is dormant for the same reason). Wayrdp therefore must NOT order itself
# behind that target — it can only be activated by dependency (RefuseManualStart)
# and nothing raises it. Wayrdp instead starts from Hyprland's autostart.lua
# after the Wayland socket exists (main's exec_on_start hook, downstream).
# Strip the stale BindsTo=graphical-session.target drop-in if an earlier
# experiment wrote one, so it no longer gates starting.
ORDER_DROPIN="$AUTO_DROPIN_DIR/order.conf"
if [ -f "$ORDER_DROPIN" ]; then
    rm -f "$ORDER_DROPIN" 2>/dev/null || true
    echo "Removed stale order.conf (graphical-session.target gate); socket-guarded autostart owns start."
fi
run_as_user systemctl --user daemon-reload 2>/dev/null || true

# The exec_on_start hook the boot model above relies on. Without it nothing
# ever starts the unit on Omarchy: graphical-session.target stays inactive and
# wayrdp.service sat "inactive (dead)" with no journal (observed live,
# Omarchy 4.0.6, campaign 3). Same shape as install_lamco.sh's hook: import
# the session env into the user manager first (the unit's
# ConditionEnvironment=WAYLAND_DISPLAY), then start the unit directly.
# Idempotent: marker-guarded.
if command -v Hyprland >/dev/null 2>&1 || [ -d "$USER_HOME/.config/hypr" ]; then
    AUTO_LUA="$USER_HOME/.config/hypr/autostart.lua"
    mkdir -p "$USER_HOME/.config/hypr" 2>/dev/null || true
    # Marker check also accepts the old "vmcreate wayrdp autostart" text, so
    # a rerun on an older guest does not add a second hook.
    if ! grep -qE 'vmcreate wayrdp autostart|^-- wayrdp autostart' "$AUTO_LUA" 2>/dev/null; then
        cat >> "$AUTO_LUA" <<'START_EOF'

-- wayrdp autostart: graphical-session.target
-- never activates on Omarchy (start-hyprland runs outside the uwsm chain), so
-- import the Wayland env into the systemd user manager and start wayrdp
-- directly at hyprland.start.
o.exec_on_start("dbus-update-activation-environment --systemd WAYLAND_DISPLAY XDG_CURRENT_DESKTOP HYPRLAND_INSTANCE_SIGNATURE")
o.exec_on_start("systemctl --user start wayrdp.service")
START_EOF
        chown "$AUTOLOGIN_USER":"$AUTOLOGIN_USER" "$AUTO_LUA" 2>/dev/null || true
        echo "Wrote wayrdp start hook to $AUTO_LUA."
    fi
fi

# -- Defang Omarchy start-hyprland's silent --safe-mode fallback -----------
# Omarchy's /usr/bin/start-hyprland forks Hyprland behind a watchdog pipe and,
# on an UNCLEAN exit ("Hyprland exit not-cleanly, restarting"), relaunches it
# with `--safe-mode`. In safe mode Hyprland's getMainConfigPath() short-circuits
# to <instancePath>/recoverycfg.lua and never reads the real hyprland.lua — when
# that file is absent the compositor falls back to a generated
# `hl.config({ autogenerated = true })` and shows the "autogenerated config"
# error overlay with the wayrdp/plugin hooks never loaded (black vmconnect).
# A single transient boot-time crash (e.g. the <=0.56 devicesRequest null-deref
# triggered by an early hyprctl) therefore wedges the whole session into the
# recovery fallback. Make the boot path deterministic: replace the binary with a
# wrapper that relaunches with the REAL config, never --safe-mode, retries
# FOREVER with capped backoff (a bounded give-up leaves zero Hyprland running =
# permanent black vmconnect until manual SSH intervention, which is worse than
# a retrying log loop). Original is preserved at start-hyprland.real.
START_HL="/usr/bin/start-hyprland"
# Marker check also accepts the old VMC_DETERMINISTIC_WRAPPER marker.
if [ -f "$START_HL" ] && ! grep -qE "VMC_DETERMINISTIC_WRAPPER|DETERMINISTIC_START_HYPRLAND_WRAPPER" "$START_HL" 2>/dev/null; then
    if [ ! -f "${START_HL}.real" ]; then
        cp -a "$START_HL" "${START_HL}.real" 2>/dev/null || true
    fi
    cat > "$START_HL" <<'START_HL_EOF'
#!/bin/bash
# DETERMINISTIC_START_HYPRLAND_WRAPPER (original at start-hyprland.real)
# Drop-in for Omarchy's start-hyprland. Launches Hyprland with the args passed
# through after `--` (sddm greeter passes `--config <greeter.lua>`; the session
# entry passes none). On an unclean exit it does NOT relaunch with --safe-mode:
# that silent fallback hijacks the config path to recoverycfg.lua and was the
# cause of the autogenerated-config + black-RDP boot bug. Instead it relaunches
# the real config, bounded, and fails loud.
set -u
PASS=("$@")
# Strip our own leading `--` separator (sddm: start-hyprland -- --config ...)
[ "${1:-}" = "--" ] && PASS=("${@:2}")
HYPRLAND_BIN="$(command -v Hyprland || echo /usr/bin/Hyprland)"
LOG="$HOME/.cache/hyprland/start-hyprland.wrapper.log"
mkdir -p "$(dirname "$LOG")" 2>/dev/null || LOG=/dev/null
echo "[$(date -Is)] start-hyprland(wrapper): launch '$HYPRLAND_BIN ${PASS[*]}'" >>"$LOG" 2>/dev/null
# Never leave a dead desktop: retry FOREVER with capped exponential backoff.
# The previous bounded give-up was the second half of the crash-loop bug —
# a transient boot-time 0.56.2 devicesRequest SEGV plus wayrdp's IPC storm
# killed compositor after compositor, and after strike 3 there was NO
# Hyprland at all, so vmconnect black-screened until manual SSH + sddm
# restart. A user-visible permanent black screen is worse than a log loop.
attempt=0
backoff=1
while true; do
    attempt=$((attempt + 1))
    "$HYPRLAND_BIN" "${PASS[@]}"
    rc=$?
    echo "[$(date -Is)] Hyprland exited rc=$rc (attempt $attempt, next in ${backoff}s)" >>"$LOG" 2>/dev/null
    # Clean exit (rc 0) -> user logged out: done. Anything else -> relaunch
    # the REAL config after backoff. SIGABRT (134) = Hyprland saved a crash
    # report; SIGKILL (137) = wrapper/sddm teardown racing us — still retry.
    [ $rc -eq 0 ] && exit 0
    sleep $backoff
    backoff=$(( backoff < 15 ? backoff * 2 : 15 ))
done
START_HL_EOF
    chmod 755 "$START_HL"
    echo "Installed deterministic start-hyprland wrapper (no --safe-mode fallback)."
else
    echo "start-hyprland already the deterministic wrapper (or absent); skipping."
fi

# Start it now if a Wayland session is already up; otherwise the autostart
# hook / graphical-session.target brings it up on next login.
WAYLAND_UP="$(run_as_user systemctl --user is-active graphical-session.target 2>/dev/null || true)"
if [ "$WAYLAND_UP" = "active" ] || [ -S "/run/user/$USER_UID/wayland-1" ] || [ -S "/run/user/$USER_UID/wayland-0" ]; then
    run_as_user systemctl --user start wayrdp.service 2>/dev/null || true
    echo "Started wayrdp.service (Wayland session present)."
else
    echo "NOTICE: no active Wayland session yet; wayrdp.service starts on login."
fi

# -- Readiness gate: installed is NOT the same as listening ------------------
# Give the unit a moment, then check it is active. A unit that immediately
# fails is a real failure, not a degraded install.
WAYRDP_ACTIVE="$(run_as_user systemctl --user is-active wayrdp.service 2>/dev/null || true)"
if [ "$WAYRDP_ACTIVE" = "active" ]; then
    echo "wayrdp.service is active."
elif [ "$WAYRDP_ACTIVE" = "inactive" ] || [ -z "$WAYRDP_ACTIVE" ]; then
    # No session yet — unit is enabled + lingered + autostart-hooked, so it
    # comes up on login. Expected on every fresh deploy: the session only
    # starts at step 239, after this install (237), and that step's gate
    # owns listener readiness. A NOTICE, not DEGRADED (same call as the
    # lamco consent line).
    echo "NOTICE: wayrdp.service not active yet (no live Wayland session);"
    echo "        enabled + lingered + autostart-hooked, starts on login."
else
    echo "ERROR: wayrdp.service state '$WAYRDP_ACTIVE' after start attempt." >&2
    run_as_user systemctl --user status wayrdp.service --no-pager -l 2>&1 | tail -20 >&2 || true
    exit 1
fi

# -- Result contract (terminal line) -----------------------------------------
if [ "${DEGRADED:-0}" = "1" ]; then
    echo "WAYRDP_RESULT=degraded"
    exit 0
fi
echo "WAYRDP_RESULT=ok"
exit 0
