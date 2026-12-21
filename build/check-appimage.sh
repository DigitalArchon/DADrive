#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Checks that the AppImage build is reproducible, and compares the SHA-256 of two builds of the committed tree:
#   - the first here, from clean;
#   - the second from a fresh clone of the same commit, at another path and with another home folder: its own podman
#     store, so its own builder image made again from the pins (build/in-builder.sh: Ubuntu's packages, Rust and .NET
#     downloaded and checked afresh), its own NuGet and cargo caches, and Proton's sources fetched and built from
#     nothing (build/fetch-upstream.sh, build/build-upstream.sh). Only the AppImage runtime already downloaded (checked
#     against its pinned SHA-256 on every build) is shared.
# Equal hashes then show that the result depends neither on where it is built nor on anything left from before. Both
# builds run in the builder, so the same check on another distribution gives the same hash.
#
#   build/check-appimage.sh [--quick] [--output DIRECTORY] [--image-only]
#
#   --quick   build the second copy here too (minutes rather than half an hour; catches less)
#
# Other arguments are passed on to build-appimage.sh. The full check needs the network (Proton's sources, packages).

set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
# shellcheck source=podman.sh
. "$root/build/podman.sh"
# shellcheck source=git-plain.sh
. "$root/build/git-plain.sh"

# Both builds are of the commit as it is: a trial build of uncommitted changes is never compared, nor kept as verified.
unset DADRIVE_ALLOW_DIRTY DADRIVE_UPDATE_LOCKS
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
unpacked=$(mktemp -d)
cleanup() {
    rm -rf "$unpacked"
    # The clone's podman store (the Dolphin plugin's builder) holds files owned by the user's sub-IDs, which only
    # podman's own user namespace can remove; and its run folder is named after it (see build/build-dolphin-plugin.sh).
    if command -v podman >/dev/null; then
        podman_for "$elsewhere/another place/DADrive"
        podman unshare rm -rf "$elsewhere" "$runroot" 2>/dev/null || true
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
    # Without this machine's git settings or the user's attributes file (build/git-plain.sh), some of which change
    # files as they are checked out (core.autocrlf, a line-end rule in ~/.config/git/attributes).
    commit=$(git -C "$root" rev-parse --verify HEAD)
    (
        plain_git
        git clone --quiet --no-local "$root" "$clone"
        git -C "$clone" checkout --quiet --detach "$commit"
    )
    # The AppImage runtime already downloaded (checked against its pin all the same); not podman's store, so that the
    # Dolphin plugin's builder is made again from its pins.
    mkdir -p "$clone/build/cache"
    find "$root/build/cache" -maxdepth 1 -type f -name 'appimage-runtime-*' -exec cp {} "$clone/build/cache/" \;

    (
        # Another home folder: the record of which builder image was made is kept there, so none is taken from here.
        # (Podman's own configuration is the user's, as it must be for rootless containers.)
        # (Chained: in a subshell on the left of ||, a failing command would not stop it.)
        export HOME="$home" XDG_STATE_HOME="$home/.local/state"
        "$clone/build/fetch-upstream.sh" &&
            "$clone/build/build-upstream.sh" &&
            "$clone/build/build-appimage.sh" --clean "$@" "$second"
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

# What users get holds no telemetry or crash reporting: the image built, unpacked and looked at again (each build
# looked at what went into it already). Unpacked by the AppImage's own runtime, which runs nothing of DA Drive's.
image=$(find "$first" -maxdepth 1 -type f \( -name '*.AppImage' -o -name '*.squashfs' \) -print -quit)
case "$image" in
    *.AppImage) (cd "$unpacked" && "$image" --appimage-extract >/dev/null) ;;
    *) unsquashfs -no-progress -quiet -d "$unpacked/squashfs-root" "$image" >/dev/null ;;
esac
"$root/build/check-no-telemetry.sh" "$unpacked/squashfs-root"

if [ -n "$verified_output" ]; then
    mkdir -p -- "$verified_output"
    cp -p -- "$first"/* "$verified_output/"
fi

echo "reproducible: both builds are identical$($quick && echo " (built in the same place)" || echo ", the second from a fresh clone elsewhere")"
