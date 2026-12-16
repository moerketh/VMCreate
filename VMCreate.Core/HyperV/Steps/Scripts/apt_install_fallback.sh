#!/bin/bash
# Defines apt_install_fallback: apt-get install the given packages, and when
# that fails on a guest whose sources use Parrot's redirector (deb.parrot.sh),
# retry once from Parrot's direct mirror.
#
# The redirector (deb.parrot.sh -> director.parrot.sh) sends a share of
# downloads to community mirrors; in December 2026 about 1 in 8 went to
# mirror.lyrahosting.com, which was unreachable, and failed the install.
# The retry uses a temporary source list and index folder, so the guest's
# apt configuration and lists are left as they were.
#
# Meant to be prepended to a step's command; defines a function only.

apt_install_fallback() {
    sudo DEBIAN_FRONTEND=noninteractive apt-get install -y -qq "$@" 2>&1 && return 0

    local parts
    parts=$(grep -l "deb.parrot.sh" /etc/apt/sources.list /etc/apt/sources.list.d/* 2>/dev/null)
    [ -n "$parts" ] || return 1

    echo "apt install failed; retrying from the Parrot direct mirror"
    local tmp f rc
    tmp=$(sudo mktemp -d) || return 1
    sudo chmod 755 "$tmp"  # readable by the _apt download user
    sudo mkdir -p "$tmp/parts" "$tmp/lists/partial"
    for f in $parts; do
        sed "s#https\?://deb.parrot.sh/parrot#https://mirror.parrot.sh/direct/parrot#g" "$f" \
            | sudo tee "$tmp/parts/$(basename "$f")" >/dev/null
    done
    local opts=(-o Dir::Etc::SourceList=/dev/null -o "Dir::Etc::SourceParts=$tmp/parts" -o "Dir::State::Lists=$tmp/lists")
    sudo apt-get "${opts[@]}" update -qq 2>&1 \
        && sudo DEBIAN_FRONTEND=noninteractive apt-get "${opts[@]}" install -y -qq "$@" 2>&1
    rc=$?
    sudo rm -rf "$tmp"
    return $rc
}
