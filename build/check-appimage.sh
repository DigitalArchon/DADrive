#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Checks that the AppImage build is reproducible, and compares the SHA-256 of two builds of the committed tree:
#   - the first here, from clean;
#   - the second from a fresh clone of the same commit, at another path and with another home folder: its own NuGet,
#     cargo and AppImage-runtime caches, and Proton's sources fetched and built from nothing (build/fetch-upstream.sh,
#     build/build-upstream.sh). Only the pinned .NET SDK (./.dotnet), the Rust toolchains (rustup, pinned by version)
#     and the AppImage runtime already downloaded (checked against its pinned SHA-256 on every build) are shared.
# Equal hashes then show that the result depends neither on where it is built nor on anything left from before.
#
#   build/check-appimage.sh [--quick] [--output DIRECTORY] [--image-only]
#
#   --quick   build the second copy here too (minutes rather than half an hour; catches less)
#
# Other arguments are passed on to build-appimage.sh. The full check needs the network (Proton's sources, packages).

set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
quick=false
if [ "${1:-}" = --quick ]; then
    quick=true
    shift
fi

verified_output=
if [ "${1:-}" = --output ]; then
    verified_output=${2:?--output needs a directory for the verified artifacts}
    shift 2
fi

first=$(mktemp -d)
second=$(mktemp -d)
elsewhere=$(mktemp -d)
cleanup() {
    # The clone's podman store (the Dolphin plugin's builder) holds files owned by the user's sub-IDs, which only
    # podman's own user namespace can remove; and its run folder is named after it (see build/build-dolphin-plugin.sh).
    if command -v podman >/dev/null; then
        local store="$elsewhere/another place/DADrive/build/cache/podman"
        podman unshare rm -rf "$elsewhere" "/tmp/dadrive-podrun-$(printf '%s' "$store" | sha256sum | cut -c1-12)" 2>/dev/null || true
    fi
    rm -rf "$first" "$second" "$elsewhere"
}
trap cleanup EXIT

"$root/build/build-appimage.sh" --clean "$@" "$first" >/dev/null

if $quick; then
    "$root/build/build-appimage.sh" --clean "$@" "$second" >/dev/null
else
    clone="$elsewhere/another place/DADrive"
    home="$elsewhere/home"
    mkdir -p "$home"
    git clone --quiet --no-local "$root" "$clone"
    git -C "$clone" checkout --quiet --detach "$(git -C "$root" rev-parse HEAD)"
    ln -s "$root/.dotnet" "$clone/.dotnet"
    # The AppImage runtime already downloaded (checked against its pin all the same); not podman's store, so that the
    # Dolphin plugin's builder is made again from its pins.
    mkdir -p "$clone/build/cache"
    find "$root/build/cache" -maxdepth 1 -type f -name 'appimage-runtime-*' -exec cp {} "$clone/build/cache/" \;

    rustup_home=${RUSTUP_HOME:-$HOME/.rustup}
    (
        export HOME="$home" CARGO_HOME="$home/.cargo" NUGET_PACKAGES="$home/.nuget/packages" RUSTUP_HOME="$rustup_home"

        # No build server may outlive this build: it keeps this environment, and a later build that is handed to it
        # restores its packages into the other home folder, long after that was deleted (a gigabyte left in the
        # temporary folder each time, until the disk was full).
        export MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 UseSharedCompilation=false
        "$clone/build/fetch-upstream.sh"
        "$clone/build/build-upstream.sh"
        "$clone/build/build-appimage.sh" --clean "$@" "$second"
        DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 "$clone/.dotnet/dotnet" build-server shutdown > /dev/null 2>&1 || true
    ) > "$elsewhere/second-build.log" 2>&1 || {
        echo "the second build, elsewhere, failed:" >&2
        tail -20 "$elsewhere/second-build.log" >&2
        exit 1
    }
fi

a=$(cd "$first" && sha256sum -- *)
b=$(cd "$second" && sha256sum -- *)
echo "$a"

if [ "$a" != "$b" ]; then
    echo "NOT reproducible: the second build gave" >&2
    echo "$b" >&2

    # Both kept, and the files that differ listed, to find out why.
    kept="$root/out/not-reproducible"
    rm -rf "$kept" && mkdir -p "$kept/first" "$kept/second"
    cp "$first"/* "$kept/first/" && cp "$second"/* "$kept/second/"
    for build in first second; do
        (cd "$kept/$build" && ./*.AppImage --appimage-extract >/dev/null 2>&1) || true
    done
    echo "kept in $kept; files that differ:" >&2
    diff -rq "$kept/first/squashfs-root" "$kept/second/squashfs-root" >&2 || true
    exit 1
fi

if [ -n "$verified_output" ]; then
    mkdir -p -- "$verified_output"
    cp -p -- "$first"/* "$verified_output/"
fi

echo "reproducible: both builds are identical$($quick && echo " (built in the same place)" || echo ", the second from a fresh clone elsewhere")"
