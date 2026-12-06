#!/bin/bash
# Converts a stock Arch Linux image into BlackArch: bootstrap the BlackArch
# repository (strap.sh + keyring), sync package databases, then install a
# curated set of common pentesting tools. The full BlackArch repository stays
# available afterwards (`pacman -S <tool>`, or a group such as
# blackarch-webapp).
#
# Contract: the terminal line is BLACKARCH_RESULT=ok|degraded.
#   ok       — repo added, all curated tools installed.
#   degraded — repo added; a best-effort tool failed to install.
# Hard failures (repo bootstrap, sync, keyring) exit non-zero WITHOUT a
# result line so the caller treats them as failures.

set -o pipefail

# strap.sh changes upstream now and then, breaking every deploy at the
# checksum below. When it does, re-download from STRAP_URL and compare with
# the SHA1 published at https://www.blackarch.org/downloads.html (the script
# content is identical to the site's copy), then update STRAP_SHA1.
# (Not vendored: the strap.sh source repo ships no redistribution license.)
STRAP_URL="https://www.blackarch.org/strap.sh"
STRAP_SHA1="d338a4bb95d9e09f97508da68ac9e17d963b85f6"

if ! command -v pacman >/dev/null 2>&1; then
    echo "ERROR: pacman not found — BlackArch install requires an Arch base." >&2
    exit 1
fi

# -- Bootstrap the BlackArch repository (verified strap.sh) -----------------
workdir="$(mktemp -d)"
trap 'rm -rf "$workdir"' EXIT

curl -fsS "$STRAP_URL" -o "$workdir/strap.sh"
echo "$STRAP_SHA1  $workdir/strap.sh" | sha1sum -c - >/dev/null || {
    echo "ERROR: strap.sh checksum mismatch — aborting." >&2
    exit 1
}

bash "$workdir/strap.sh" || {
    echo "ERROR: strap.sh failed to add the BlackArch repository." >&2
    exit 1
}

# Full sync + upgrade (not a bare -Sy): a refresh without -u is a partial
# upgrade, which Arch warns can break packages once the -S installs below
# pull against mixed-version databases on a stale image.
# OMARCHY_ALLOW_DIRECT_PACMAN=1: Omarchy's 00-omarchy-update-guard pacman
# hook (AbortOnFail) rejects every -S+-u transaction not run through
# `omarchy update` (live: openvpn and an RDP-server -Syu both refused). The
# variable is the guard's documented bypass; other Arch guests ignore it.
OMARCHY_ALLOW_DIRECT_PACMAN=1 pacman -Syu --noconfirm || {
    echo "ERROR: pacman -Syu failed after adding the BlackArch repository." >&2
    exit 1
}

# BlackArch pacman keyring (provides the keys the repo is signed with).
pacman -S --noconfirm --needed blackarch-keyring || {
    echo "ERROR: failed to install blackarch-keyring." >&2
    exit 1
}

# -- Curated tools (best-effort) ---------------------------------------------
# There is no "pentest" group in the BlackArch repository (its groups are
# blackarch plus categories such as blackarch-scanner), and requiring the
# nonexistent blackarch-pentest failed every BlackArch deployment. Install
# common tools instead: most come from Arch's own repositories, burpsuite and
# nuclei from BlackArch's, which also shows that repository works. A missing
# or failed package must not fail the deployment; it reports 'degraded'.
degraded=0
for pkg in nmap wireshark-qt metasploit burpsuite john hashcat sqlmap aircrack-ng hydra nuclei; do
    if ! pacman -S --noconfirm --needed "$pkg"; then
        echo "WARN: failed to install $pkg (continuing)." >&2
        degraded=1
    fi
done

if [ "$degraded" -eq 1 ]; then
    echo "BLACKARCH_RESULT=degraded"
else
    echo "BLACKARCH_RESULT=ok"
fi
exit 0
