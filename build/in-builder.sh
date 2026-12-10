#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Runs a command in DA Drive's builder: a container (podman, rootless) made from build/builder/Containerfile with what
# build/toolchain.lock pins. build/build-upstream.sh and build/build-appimage.sh run themselves in it, so that what they
# make does not depend on the distribution they are started on: the same commit gives the same AppImage on Mint, Fedora
# or CachyOS.
#
#   build/in-builder.sh [--offline] [--mount <host folder>:<folder in the builder>[:ro]]... [--] <command> [<argument>...]
#
#   --offline   without the network (the build scripts download first, then build with this)
#
# The project is at /dadrive in the builder (the same path wherever it is cloned), and the builder's home folder, where
# NuGet and cargo keep what they download, is build/cache/builder-home (checked against the lock files on every build,
# as anywhere). The project is read-only there but for what the build writes: Proton's checkouts (built in place), the
# caches, and the bin/ and obj/ folders of DA Drive's projects (the tests' too: build-upstream.sh drops Proton's old
# assemblies from them); so nothing a build does can change a script, or the
# clone's history and Proton's checkouts' histories (a hook, say), that this machine runs later. Podman's store and the
# ignored files the build does not make itself (private folders such as archive/ or .claude/, local secrets) are
# hidden. The builder image is made once per pin, in podman's store under build/cache (not the user's), and run by the
# ID this script recorded when it made it, outside anything a build can write; an image of another ID is made again
# from nothing. FRESH=1 makes it again regardless.

set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)

mounts=()
network=()
while [ $# -gt 0 ]; do
    case "$1" in
        --mount) mounts+=(-v "${2:?--mount needs host:builder}"); shift 2 ;;
        --offline) network=(--network=none); shift ;;
        --) shift; break ;;
        *) break ;;
    esac
done
[ $# -gt 0 ] || { echo "usage: build/in-builder.sh [--offline] [--mount host:builder[:ro]]... <command> [<argument>...]" >&2; exit 2; }

command -v podman >/dev/null || { echo "error: DA Drive is built in a container, with podman, which is not installed (e.g. sudo apt install podman)" >&2; exit 1; }
[ -d "$root/.git" ] || { echo "error: $root is not a git clone of its own (a worktree, or sources without their history): the build needs one" >&2; exit 1; }

# shellcheck source=toolchain.lock
. "$root/build/toolchain.lock"
# shellcheck source=podman.sh
. "$root/build/podman.sh"
podman_for "$root"
podman_runroot

pins=(BUILDER_IMAGE BUILDER_SNAPSHOT BUILDER_PACKAGES_SHA256 RUST_URL RUST_SHA256 DOTNET_URL DOTNET_SHA512 DOTNET_SDK_VERSION DOTNET_FILES_SHA256)
build_args=()
for pin in "${pins[@]}"; do
    [ -n "${!pin:-}" ] || { echo "error: $pin is not pinned in build/toolchain.lock" >&2; exit 1; }
    build_args+=(--build-arg "$pin=${!pin}")
done

# Named after what it is made from (retry.sh is copied into it); the ID it was given is kept outside the store, and
# outside the project.
tag="localhost/dadrive-builder:$( { cat "$root/build/builder/Containerfile" "$root/build/retry.sh"; for pin in "${pins[@]}"; do printf '%s=%s\n' "$pin" "${!pin}"; done; } | sha256sum | cut -c1-16)"
record=$(image_record "${tag##*:}")
if [ "${FRESH:-0}" = 1 ]; then
    "${podman[@]}" image rm -f "$tag" >/dev/null 2>&1 || true
    rm -f "$record"
fi

image=$(recorded_image "$tag" "$record")
if [ -z "$image" ]; then
    context=$(mktemp -d)
    trap 'rm -rf "$context"' EXIT
    cp "$root/build/builder/Containerfile" "$context/Containerfile"
    cp "$root/build/retry.sh" "$context/retry.sh"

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
    # The base image by its digest, with a limit as every download (the Containerfile's own have theirs).
    if ! "${podman[@]}" image exists "$BUILDER_IMAGE"; then
        "$root/build/retry.sh" 5 600 "${podman[@]}" pull -q "$BUILDER_IMAGE" >/dev/null
    fi
    if ! "${podman[@]}" build --no-cache --pull=never --security-opt label=disable -t "$tag" "${build_args[@]}" "$context" >&2; then
        echo "error: the builder image could not be made (Ubuntu's snapshot or the packages it gave, Rust's or .NET's download, or a checksum)" >&2
        exit 1
    fi
    image=$("${podman[@]}" image inspect --format '{{.Id}}' "$tag")
    printf '%s\n' "$image" > "$record"
    rm -rf "$context"
    trap - EXIT
fi

home="$root/build/cache/builder-home"
mkdir -p "$home"

# What the build writes. (The lock files of Proton's projects only when they are made again: build-upstream.sh.)
writable=(upstream build/cache)
for project in "$root"/src/*/*.csproj "$root"/tests/*/*.csproj "$root"/third-party/*.csproj; do
    [ -f "$project" ] || continue
    dir=$(dirname "${project#"$root/"}")
    writable+=("$dir/bin" "$dir/obj")
done
[ "${DADRIVE_UPDATE_LOCKS:-}" != 1 ] || writable+=(build/nuget-locks)
guards=()
for path in "${writable[@]}"; do
    mkdir -p "$root/$path"
    guards+=(-v "$root/$path:/dadrive/$path")
done

# What is kept from the build: podman's store, and (below) ignored folders, each covered by an empty folder, read-only.
# (A bind mount: podman mounts a tmpfs before the project, which then covers it.) The histories, read-only even within
# Proton's checkouts: git in the builder only reads (GIT_OPTIONAL_LOCKS=0: not even the index's refresh is written),
# and check-upstream.sh writes the objects it makes to a folder of its own.
empty="$runroot/empty"
mkdir -p "$empty"
[ -z "$(ls -A "$empty")" ] || { echo "error: $empty is not empty" >&2; exit 1; }
guards+=(-v "$empty:/dadrive/build/cache/containers:ro")
for git_dir in "$root"/upstream/*/.git; do
    [ -d "$git_dir" ] && [ ! -L "$git_dir" ] || continue
    guards+=(-v "$git_dir:/dadrive/${git_dir#"$root/"}:ro")
done
# And every ignored file or folder but those the build makes and uses: Proton's checkouts, the caches and the build
# outputs (bin/ and obj/). Each is covered by the empty folder (or an empty file). Links are left: what they point to
# outside the project is not in the builder.
while IFS= read -r -d '' path; do
    case "$path" in
        upstream/ | build/cache/ | */bin/ | */obj/) continue ;;
        *:*) echo "error: cannot hide $path from the build (its name has a colon); move it out of the project" >&2; exit 1 ;;
    esac
    path=${path%/}
    if [ -L "$root/$path" ]; then
        continue
    elif [ -d "$root/$path" ]; then
        guards+=(-v "$empty:/dadrive/$path:ro")
    else
        guards+=(-v "/dev/null:/dadrive/$path:ro")
    fi
done < <(GIT_OPTIONAL_LOCKS=0 git -C "$root" ls-files -z --others --ignored --exclude-standard --directory)

# label=disable: the project and the caches are used as they are, without relabelling them for SELinux (on Fedora).
exec "${podman[@]}" run --rm --pull=never "${network[@]}" --security-opt label=disable \
    -v "$root:/dadrive:ro" "${guards[@]}" -v "$home:/home/builder" "${mounts[@]}" -w /dadrive \
    -e DADRIVE_IN_BUILDER=1 -e HOME=/home/builder -e TZ=UTC -e LC_ALL=C.UTF-8 \
    -e DADRIVE_HOST_ROOT="$root" -e DADRIVE_HOST_HOME="$HOME" -e DADRIVE_ALLOW_DIRTY="${DADRIVE_ALLOW_DIRTY:-}" \
    -e DADRIVE_UPDATE_LOCKS="${DADRIVE_UPDATE_LOCKS:-}" \
    -e GIT_OPTIONAL_LOCKS=0 -e GIT_CONFIG_NOSYSTEM=1 -e GIT_CONFIG_GLOBAL=/dev/null \
    -e MSBUILDDISABLENODEREUSE=1 -e DOTNET_CLI_USE_MSBUILD_SERVER=0 \
    "$image" "$@"
