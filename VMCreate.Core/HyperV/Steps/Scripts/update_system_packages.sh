#!/bin/bash
# Full system upgrade on pacman guests (Omarchy, BlackArch, Arch), run in
# the background so the deployment can show its progress. A month-old
# Omarchy ISO is hundreds of packages and gigabytes behind, and a fresh
# install has no package databases at all, so every later `pacman -S`
# (OpenVPN, wayrdp's freerdp) needs this first. Installing single packages
# against refreshed databases without upgrading is a partial upgrade, which
# breaks Arch systems: today's freerdp needs OpenSSL 4, the ISO ships 3.
#
# Usage: update_system_packages.sh start|poll|cleanup <state-dir>
#   start    wait for the pacman lock, sync the databases, update the
#            keyring, print the plan, start `pacman -Su` detached
#   poll     print progress; once done, the exit status (and on failure
#            the tail of pacman's output)
#   cleanup  remove the state directory
#
# Contract lines (one per call):
#   SYSTEM_UPDATE_SKIP reason=<why>
#   SYSTEM_UPDATE_PLAN packages=<n> download_bytes=<bytes>
#   SYSTEM_UPDATE_POLL state=running|done exit=<rc|-> downloaded_bytes=<bytes> installed=<n>
# start exits non-zero on a hard failure (locked or unreachable databases);
# poll always exits 0 so a transient SSH error is the only failed poll.
set -u

mode="${1:?usage: $0 start|poll|cleanup <state-dir>}"
dir="${2:?usage: $0 start|poll|cleanup <state-dir>}"
cache=/var/cache/pacman/pkg
# Omarchy's 00-omarchy-update-guard pacman hook rejects -Su transactions not
# run through `omarchy update`; this is its documented bypass. Other Arch
# guests ignore it.
export OMARCHY_ALLOW_DIRECT_PACMAN=1

# Bytes in pacman's package cache, including the partial downloads in its
# download-* directories: the growth since start is what was downloaded.
cache_bytes() {
    du -sb "$cache" 2>/dev/null | awk '{ print $1 + 0 }'
}

case "$mode" in
start)
    if ! command -v pacman >/dev/null 2>&1; then
        echo "SYSTEM_UPDATE_SKIP reason=no-pacman"
        exit 0
    fi
    mkdir -p "$dir" && chmod 700 "$dir" || exit 1

    # A first-boot job may still hold the lock.
    for _ in $(seq 1 60); do
        [ -e /var/lib/pacman/db.lck ] || break
        sleep 5
    done
    if [ -e /var/lib/pacman/db.lck ]; then
        echo "ERROR: the pacman database stayed locked (/var/lib/pacman/db.lck) for 5 minutes." >&2
        exit 1
    fi

    if ! pacman -Sy --noconfirm >"$dir/sync.log" 2>&1; then
        echo "ERROR: syncing the package databases failed:" >&2
        tail -n 20 "$dir/sync.log" >&2
        exit 1
    fi
    # An outdated keyring fails the upgrade on package signatures; Arch's
    # advice is to update it on its own first.
    if pacman -Qu archlinux-keyring >/dev/null 2>&1; then
        pacman -S --noconfirm --needed archlinux-keyring >>"$dir/sync.log" 2>&1 \
            || echo "WARNING: updating archlinux-keyring failed; the upgrade may fail on signatures."
    fi

    # Every package the upgrade installs, new dependencies included.
    packages=$(pacman -Sup --print-format '%n' 2>/dev/null | grep -c .)
    bytes=$(pacman -Sup --print-format '%s' 2>/dev/null | awk '{ s += $1 } END { printf "%d", s }')
    wc -l </var/log/pacman.log >"$dir/log_start" 2>/dev/null || echo 0 >"$dir/log_start"
    cache_bytes >"$dir/cache_start"
    echo "SYSTEM_UPDATE_PLAN packages=${packages:-0} download_bytes=${bytes:-0}"

    if [ "${packages:-0}" -eq 0 ]; then
        echo 0 >"$dir/exit"
        exit 0
    fi
    # Detached from this SSH session: a dropped connection must not kill a
    # running transaction. The step polls the files it leaves.
    setsid nohup bash -c 'pacman -Su --noconfirm >"$1/upgrade.log" 2>&1; echo $? >"$1/exit"' _ "$dir" \
        </dev/null >/dev/null 2>&1 &
    ;;
poll)
    if [ -f "$dir/exit" ]; then
        state=done
        rc=$(cat "$dir/exit")
    else
        state=running
        rc=-
    fi
    start_line=$(cat "$dir/log_start" 2>/dev/null || echo 0)
    installed=$(tail -n +"$((start_line + 1))" /var/log/pacman.log 2>/dev/null \
        | grep -cE '\[ALPM\] (upgraded|installed|reinstalled|downgraded) ')
    downloaded=$(( $(cache_bytes) - $(cat "$dir/cache_start" 2>/dev/null || echo 0) ))
    [ "$downloaded" -lt 0 ] && downloaded=0
    echo "SYSTEM_UPDATE_POLL state=$state exit=$rc downloaded_bytes=$downloaded installed=${installed:-0}"
    if [ "$state" = done ] && [ "$rc" != 0 ]; then
        echo "--- pacman output (last 40 lines) ---"
        tail -n 40 "$dir/upgrade.log" 2>/dev/null
    fi
    exit 0
    ;;
cleanup)
    rm -rf "$dir"
    ;;
*)
    echo "ERROR: unknown mode '$mode'" >&2
    exit 2
    ;;
esac
