#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Runs a command in DA Drive's builder: a container (podman, rootless) made from build/builder/Containerfile with what
# build/toolchain.lock pins. build/build-upstream.sh and build/build-appimage.sh run themselves in it, so that what they
# make does not depend on the distribution they are started on: the same commit gives the same AppImage on Mint, Fedora
# or CachyOS.
#
#   build/in-builder.sh [--mount <host folder>:<folder in the builder>[:ro]]... [--] <command> [<argument>...]
#
# The project is at /dadrive in the builder (the same path wherever it is cloned), and the builder's home folder, where
# NuGet and cargo keep what they download, is build/cache/builder-home (checked against the lock files on every build,
# as anywhere). The builder image is made once per pin, in podman's store under build/cache (not the user's), and used
# only while its ID is the one this script recorded when it made it, outside anything a build can write; otherwise it
# is made again from nothing. FRESH=1 makes it again regardless.

set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)

mounts=()
while [ $# -gt 0 ]; do
    case "$1" in
        --mount) mounts+=(-v "${2:?--mount needs host:builder}"); shift 2 ;;
        --) shift; break ;;
        *) break ;;
    esac
done
[ $# -gt 0 ] || { echo "usage: build/in-builder.sh [--mount host:builder[:ro]]... <command> [<argument>...]" >&2; exit 2; }

command -v podman >/dev/null || { echo "error: DA Drive is built in a container, with podman, which is not installed (e.g. sudo apt install podman)" >&2; exit 1; }

# shellcheck source=toolchain.lock
. "$root/build/toolchain.lock"

# Podman's store for this clone (as build/build-dolphin-plugin.sh keeps it), and a short run folder named after it.
store="$root/build/cache/podman"
runroot="/tmp/dadrive-podrun-$(printf '%s' "$store" | sha256sum | cut -c1-12)"
podman=(podman --root "$store" --runroot "$runroot")

context=$(mktemp -d)
trap 'rm -rf "$context"' EXIT
cp "$root/build/builder/Containerfile" "$context/Containerfile"
pins=(BUILDER_IMAGE BUILDER_SNAPSHOT RUST_URL RUST_SHA256 DOTNET_URL DOTNET_SHA512 DOTNET_SDK_VERSION DOTNET_FILES_SHA256)
build_args=()
for pin in "${pins[@]}"; do
    [ -n "${!pin:-}" ] || { echo "error: $pin is not pinned in build/toolchain.lock" >&2; exit 1; }
    build_args+=(--build-arg "$pin=${!pin}")
done

# Named after what it is made from; the ID it was given is kept outside the store, and outside the project.
tag="localhost/dadrive-builder:$( { cat "$context/Containerfile"; for pin in "${pins[@]}"; do printf '%s=%s\n' "$pin" "${!pin}"; done; } | sha256sum | cut -c1-16)"
state="${XDG_STATE_HOME:-$HOME/.local/state}/dadrive-builder"
record="$state/${tag##*:}-$(printf '%s' "$store" | sha256sum | cut -c1-12).id"
mkdir -p "$state"
if [ "${FRESH:-0}" = 1 ]; then
    "${podman[@]}" image rm -f "$tag" >/dev/null 2>&1 || true
    rm -f "$record"
fi

have=$("${podman[@]}" image inspect --format '{{.Id}}' "$tag" 2>/dev/null || true)
if [ -n "$have" ] && [ "$have" != "$(cat "$record" 2>/dev/null || true)" ]; then
    echo "The builder image $tag is not the one this script made: making it again, from nothing." >&2
    "${podman[@]}" image rm -f "$tag" >/dev/null
    have=""
fi

if [ -z "$have" ]; then
    # The system's certificates, copied into the build context for apt's first HTTPS request (see the Containerfile).
    ca=""
    for candidate in /etc/ssl/certs/ca-certificates.crt /etc/pki/tls/certs/ca-bundle.crt /etc/ssl/ca-bundle.pem /etc/ssl/cert.pem; do
        if [ -f "$candidate" ]; then
            ca=$candidate
            break
        fi
    done
    [ -n "$ca" ] || { echo "error: no CA certificate bundle found for the builder's HTTPS (install ca-certificates)" >&2; exit 1; }
    install -m 0644 "$ca" "$context/hostca.crt"

    echo "Making the builder image (once per pin: Ubuntu's packages, Rust and .NET are downloaded and checked)…" >&2
    if ! "${podman[@]}" build --no-cache --pull=missing --security-opt label=disable -t "$tag" "${build_args[@]}" "$context" >&2; then
        echo "error: the builder image could not be made (Ubuntu's snapshot, Rust's or .NET's download, or a checksum)" >&2
        exit 1
    fi
    "${podman[@]}" image inspect --format '{{.Id}}' "$tag" > "$record"
fi

home="$root/build/cache/builder-home"
mkdir -p "$home"

# label=disable: the project and the caches are used as they are, without relabelling them for SELinux (on Fedora).
exec "${podman[@]}" run --rm --security-opt label=disable \
    -v "$root:/dadrive" -v "$home:/home/builder" "${mounts[@]}" -w /dadrive \
    -e DADRIVE_IN_BUILDER=1 -e HOME=/home/builder -e TZ=UTC -e LC_ALL=C.UTF-8 \
    -e DADRIVE_HOST_ROOT="$root" -e DADRIVE_HOST_HOME="$HOME" -e DADRIVE_ALLOW_DIRTY="${DADRIVE_ALLOW_DIRTY:-}" \
    -e DADRIVE_UPDATE_LOCKS="${DADRIVE_UPDATE_LOCKS:-}" \
    -e MSBUILDDISABLENODEREUSE=1 -e DOTNET_CLI_USE_MSBUILD_SERVER=0 \
    "$tag" "$@"
