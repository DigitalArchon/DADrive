#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Runs a command in DA Drive's builder: a container (podman, rootless) made from build/builder/Containerfile with what
# build/toolchain.lock pins. build/build-upstream.sh and build/build-appimage.sh run themselves in it, so that what they
# make does not depend on the distribution they are started on: the same commit gives the same AppImage on Mint, Fedora
# or CachyOS.
#
#   build/in-builder.sh [--fetch | --offline] [--mount <host folder>:<folder in the builder>[:ro]]... [--] <command> [<argument>...]
#
#   --fetch     with the network, to download only: nothing of the project can be written but build/cache
#   --offline   without the network (the build scripts download first, with --fetch, then build with this)
#
# The project is at /dadrive in the builder (the same path wherever it is cloned), read-only but for what a step
# writes. A step that compiles writes Proton's checkouts (built in place) and the bin/ and obj/ folders of DA Drive's
# projects (the tests' too: build-upstream.sh drops Proton's old assemblies from them); a step that downloads
# (--fetch) writes none of those, only build/cache. So nothing a build does can change a script, or the clone's history
# and Proton's checkouts' histories (a hook, say), that this machine runs later.
#
# The builder's home folder is new and empty for every run, and gone after it: nothing a step leaves there (a setting
# of MSBuild's, cargo's, curl's or git's) is there for the next. Only the two folders of downloaded packages are kept
# from run to run, and shared by the steps: NuGet's (build/cache/nuget-packages) and cargo's
# (build/cache/cargo-registry). A package's hash is taken when it is downloaded: NuGet writes it down beside the
# unpacked package and compares that with the lock file's at every restore, cargo compares it with the lock file's
# then and there. Neither reads the unpacked files again. So a step that compiles (and runs the packages' code:
# analyzers, build scripts, Proton's tests) can change, unnoticed, what a later step or build takes from those two
# folders, and what is in the folders it writes. What it cannot do is reach the network, or leave code where a step
# with the network runs it: such a step runs the scripts and the builder's own tools (git, cargo fetch, a restore of a
# project made for it, curl) on files that no step can write, that are compared with their pinned commits first
# (Proton's checkouts) or that are new. The two folders of packages it reads as data: which packages are there, and
# cargo's copy of the registries' lists.
#
# Kept from the build altogether: podman's store, and the files and folders git ignores, each covered by an empty
# folder or an empty file (so its name is still there). Not kept from it: the clone's own .git (read-only: its
# configuration, with any remote's address, and what is stashed), the folders named above that a step writes, and
# build/cache. After every run, a .git found in a folder the run could write, other than those of Proton's checkouts
# (read-only in the builder), fails it: git on this machine would take its settings (a program to run) from there.
# What else a build leaves in those folders is not looked at: build with them only what you would run the build for.
#
# The builder image is made once per pin, in podman's store under build/cache (not the user's), and run by the ID this
# script recorded when it made it, outside anything a build can write; an image of another ID is made again from
# nothing. FRESH=1 makes it again regardless.
#
# An interrupt (Ctrl-C), a TERM or a hang-up ends the container, or the making of the image, and this script
# (build/podman.sh).

set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)

mounts=()
network=()
fetch=false
while [ $# -gt 0 ]; do
    case "$1" in
        --mount) mounts+=(-v "${2:?--mount needs host:builder}"); shift 2 ;;
        --offline) network=(--network=none); shift ;;
        --fetch) fetch=true; shift ;;
        --) shift; break ;;
        *) break ;;
    esac
done
[ $# -gt 0 ] || { echo "usage: build/in-builder.sh [--fetch | --offline] [--mount host:builder[:ro]]... <command> [<argument>...]" >&2; exit 2; }
if $fetch && [ "${#network[@]}" -gt 0 ]; then
    echo "error: --fetch (to download) and --offline (without the network) do not go together" >&2
    exit 2
fi

command -v podman >/dev/null || { echo "error: DA Drive is built in a container, with podman, which is not installed (e.g. sudo apt install podman)" >&2; exit 1; }
command -v git >/dev/null || { echo "error: git is not installed: the build needs it, to tell which files to keep from the builder" >&2; exit 1; }
[ -d "$root/.git" ] || { echo "error: $root is not a git clone of its own (a worktree, or sources without their history): the build needs one" >&2; exit 1; }
# Podman takes a mount as host:builder[:options], and would cut such a path in two.
case "$root" in
    *:*) echo "error: the project's path has a colon in it ($root), which podman's mounts cannot take; clone it at a path without one" >&2; exit 1 ;;
esac

# shellcheck source=toolchain.lock
. "$root/build/toolchain.lock"
# shellcheck source=podman.sh
. "$root/build/podman.sh"
podman_for "$root"
podman_runroot

# What this run makes for itself and removes at its end: the image's build context, the empty folder that covers what
# is hidden, the list of what to hide.
work=$(mktemp -d "$runroot/run.XXXXXX")
trap 'rm -rf "${work:?}"' EXIT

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
    context="$work/context"
    mkdir "$context"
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
    # (podman_build: an interrupt ends it, and the step it is running.)
    if ! podman_build --no-cache --pull=never --security-opt label=disable -t "$tag" "${build_args[@]}" "$context" >&2; then
        echo "error: the builder image could not be made (Ubuntu's snapshot or the packages it gave, Rust's or .NET's download, or a checksum)" >&2
        exit 1
    fi
    image=$("${podman[@]}" image inspect --format '{{.Id}}' "$tag")
    printf '%s\n' "$image" > "$record"
    rm -rf "${context:?}"
fi

# What the run may write. A step that downloads: the caches. A step that compiles: Proton's checkouts and the outputs
# of DA Drive's projects, its Rust parts (src/dadrive-docs, src/dadrive-mount) among them (and the lock files of
# Proton's projects when they are made again: build-upstream.sh).
outputs=(upstream src/dadrive-docs/target src/dadrive-mount/target)
for project in "$root"/src/*/*.csproj "$root"/tests/*/*.csproj "$root"/third-party/*.csproj; do
    [ -f "$project" ] || continue
    dir=$(dirname "${project#"$root/"}")
    outputs+=("$dir/bin" "$dir/obj")
done
if $fetch; then
    writable=(build/cache)
else
    writable=("${outputs[@]}")
    [ "${DADRIVE_UPDATE_LOCKS:-}" != 1 ] || writable+=(build/nuget-locks)
fi
mkdir -p "$root/build/cache"
guards=()
for path in "${writable[@]}"; do
    mkdir -p "$root/$path"
    guards+=(-v "$root/$path:/dadrive/$path")
done

# The packages NuGet and cargo downloaded: all that is kept of the builder's home folder, which is otherwise the
# container's own, new for every run and removed with it.
packages=("$root/build/cache/nuget-packages" "$root/build/cache/cargo-registry")
mkdir -p "${packages[@]}"
guards+=(-v "${packages[0]}:/home/builder/.nuget/packages" -v "${packages[1]}:/home/builder/.cargo/registry")

# What is kept from the build: podman's store, and (below) ignored files and folders, each covered by an empty folder,
# read-only, or an empty file. (A bind mount: podman mounts a tmpfs before the project, which then covers it.) The
# histories of Proton's checkouts are read-only even where the checkouts are written: git in the builder only reads
# (GIT_OPTIONAL_LOCKS=0: not even the index's refresh is written), and check-upstream.sh writes what it makes to a
# folder of its own.
empty="$work/empty"
mkdir "$empty"
guards+=(-v "$empty:/dadrive/build/cache/containers:ro")
histories=()
for git_dir in "$root"/upstream/*/.git; do
    [ -d "$git_dir" ] && [ ! -L "$git_dir" ] || continue
    histories+=("$git_dir")
    guards+=(-v "$git_dir:/dadrive/${git_dir#"$root/"}:ro")
done

# Every ignored file or folder is hidden but those a step writes (Proton's checkouts, the outputs of DA Drive's
# projects) and build/cache. The list is written to a file first: if git fails, the build stops here, rather than go
# on with nothing hidden. This clone's own git folder is named, so that a GIT_DIR in the environment is not taken for
# it. The user's own ignore rules count here too: what they ignore is hidden as well.
if ! git --no-optional-locks --git-dir="$root/.git" --work-tree="$root" -C "$root" \
    ls-files -z --others --ignored --exclude-standard --directory > "$work/ignored"; then
    echo "error: git could not list the ignored files of $root, so nothing would be hidden from the build: not started" >&2
    exit 1
fi
hidden=()
while IFS= read -r -d '' path; do
    case "$path" in
        upstream/ | build/cache/) continue ;;
        *:*) echo "error: cannot hide $path from the build (its name has a colon); move it out of the project" >&2; exit 1 ;;
    esac
    for output in "${outputs[@]}"; do
        [ "$path" != "$output/" ] || continue 2
    done
    # Git lists a folder and, in some cases, something inside it too (an untracked folder that holds only ignored
    # files, and an ignored folder in it): what is under a folder already hidden is hidden with it, and a mount
    # there would land in the empty folder.
    for folder in "${hidden[@]}"; do
        case "$path" in "$folder"*) continue 2 ;; esac
    done
    if [ -L "$root/${path%/}" ]; then
        # Links are left: what they point to outside the project is not in the builder.
        continue
    elif [ -d "$root/$path" ]; then
        hidden+=("$path")
        guards+=(-v "$empty:/dadrive/${path%/}:ro")
    else
        guards+=(-v "/dev/null:/dadrive/$path:ro")
    fi
done < "$work/ignored"

# label=disable: the project and the caches are used as they are, without relabelling them for SELinux (on Fedora).
status=0
podman_run --pull=never "${network[@]}" --security-opt label=disable \
    -v "$root:/dadrive:ro" "${guards[@]}" "${mounts[@]}" -w /dadrive \
    -e DADRIVE_IN_BUILDER=1 -e HOME=/home/builder -e TZ=UTC -e LC_ALL=C.UTF-8 \
    -e DADRIVE_HOST_ROOT="$root" -e DADRIVE_HOST_HOME="$HOME" -e DADRIVE_ALLOW_DIRTY="${DADRIVE_ALLOW_DIRTY:-}" \
    -e DADRIVE_UPDATE_LOCKS="${DADRIVE_UPDATE_LOCKS:-}" \
    -e GIT_OPTIONAL_LOCKS=0 -e GIT_CONFIG_NOSYSTEM=1 -e GIT_CONFIG_GLOBAL=/dev/null \
    -e MSBUILDDISABLENODEREUSE=1 -e DOTNET_CLI_USE_MSBUILD_SERVER=0 -e DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=1 \
    "$image" "$@" || status=$?

# A .git that the run left where it could write: git on this machine, started in or below that folder (by an editor,
# a prompt), would take its settings from it, and a setting can name a program to run. Those of Proton's checkouts
# were read-only in the builder. Podman's store is not looked into: it was not in the builder.
written=("${writable[@]/#/$root/}")
$fetch || written+=("${packages[@]}")
if ! find "${written[@]}" \
    \( -path "$root/build/cache/containers" -o -name .git \) -prune -name .git -print0 > "$work/found"; then
    echo "error: could not look through what the run wrote (above): something in it cannot be read" >&2
    [ "$status" -ne 0 ] || status=1
fi
strays=()
while IFS= read -r -d '' path; do
    for git_dir in "${histories[@]}"; do
        [ "$path" != "$git_dir" ] || continue 2
    done
    strays+=("$path")
done < "$work/found"
if [ "${#strays[@]}" -gt 0 ]; then
    echo "error: the build left a .git where none belongs (git on this machine would take its settings from it); look at it, and remove it:" >&2
    printf '  %s\n' "${strays[@]}" >&2
    [ "$status" -ne 0 ] || status=1
fi
exit "$status"
