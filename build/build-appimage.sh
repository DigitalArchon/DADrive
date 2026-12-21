#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Builds DA Drive-<version>-x86_64.AppImage, reproducibly: the same commit gives the same file, byte for byte.
#
#   build/build-appimage.sh [--clean] [--image-only] [<output folder>]   (default output: ./out)
#
#   --clean        build DA Drive's own projects from nothing (their bin/ and obj/ are removed first)
#   --image-only   stop at the file system image, without the AppImage runtime in front of it
#
# Only a build from clean (--clean) of a committed tree, with the packages its lock files pin, gives a file named as a
# release, with its .sha256 beside it; any other (of uncommitted changes with DADRIVE_ALLOW_DIRTY=1, or with
# DADRIVE_UPDATE_LOCKS=1, which builds with the network and writes Proton's lock files again) is named
# DADrive-<version>-trial-x86_64.AppImage, and has none. The result is moved into the output folder at the end: the
# builder does not have that folder.
#
# How it stays reproducible:
#   - every tool is pinned: the .NET SDK (global.json), NuGet packages (lock files: DA Drive's beside its projects,
#     Proton's in build/nuget-locks), Proton's sources (build/upstream.lock), mksquashfs (exact version, below) and
#     the AppImage runtime (version and SHA-256, build/appimage/runtime.lock);
#   - SOURCE_DATE_EPOCH is the last commit's time; every file in the image gets it, root as owner and fixed
#     permissions, and mksquashfs sorts the entries;
#   - the build folder is mapped away (PathMap, ContinuousIntegrationBuild) and no debug files are shipped.
# build/check-appimage.sh builds twice from clean and compares the results.
#
# Needs: the upstream chain built (build/build-upstream.sh) and podman. The build runs in the builder
# (build/in-builder.sh: Ubuntu 24.04 by digest, its packages from a dated snapshot, Rust and .NET by checksum), so that
# it does not depend on the distribution it is started on; the Dolphin plugin first, in its own pinned container
# (build/build-dolphin-plugin.sh). In the builder twice: first with the network, to download the packages the lock
# files pin and the AppImage runtime, with nothing of the project to write but build/cache; then without it, to build
# from those alone.

set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
dotnet="${DADRIVE_DOTNET:-$root/.dotnet/dotnet}"

MKSQUASHFS_VERSION="4.6.1"

clean=false
image_only=false
out="$root/out"
for arg in "$@"; do
    case "$arg" in
        --clean) clean=true ;;
        --image-only) image_only=true ;;
        -*) echo "unknown option: $arg" >&2; exit 2 ;;
        *) out=$arg ;;
    esac
done

# In the builder only where build/in-builder.sh says so and it is so: the project at /dadrive, in the image that has
# the builder's mark. With the variable set on another machine, this script would build with that machine's tools.
if [ -n "${DADRIVE_IN_BUILDER:-}" ] && { [ "$root" != /dadrive ] || [ ! -f /etc/dadrive-builder ]; }; then
    echo "error: DADRIVE_IN_BUILDER is set, but this is not DA Drive's builder (build/in-builder.sh sets it, there); unset it" >&2
    exit 1
fi

# Started outside the builder: the Dolphin plugin is built in its own container, then this script runs in the builder,
# with the plugin given to it and a new, empty folder for the result. Not the output folder itself: the builder would
# have all of it to write (the home folder, with "--clean ~").
if [ -z "${DADRIVE_IN_BUILDER:-}" ]; then
    mkdir -p "$out"
    out=$(cd "$out" && pwd)
    dolphin=$(mktemp -d)
    staged=$(mktemp -d)
    trap 'rm -rf "${dolphin:?}" "${staged:?}"' EXIT
    "$root/build/build-dolphin-plugin.sh" "$dolphin" >&2
    options=()
    $clean && options+=(--clean)
    $image_only && options+=(--image-only)
    # With DADRIVE_UPDATE_LOCKS=1 the build step has the network, and its restores download what they will: the step
    # as a whole then has a hard limit (two hours, one attempt), as every download has.
    build_step=("$root/build/in-builder.sh" --offline)
    [ "${DADRIVE_UPDATE_LOCKS:-}" != 1 ] || build_step=("$root/build/retry.sh" 1 7200 "$root/build/in-builder.sh")
    "$root/build/in-builder.sh" --fetch -- env DADRIVE_STEP=fetch build/build-appimage.sh "${options[@]}" /out
    # (FRESH=1 has made the builder image again in the step before: once per build.)
    FRESH=0 "${build_step[@]}" --mount "$staged:/out" --mount "$dolphin:/dolphin:ro" -- \
        env DADRIVE_STEP=build DADRIVE_DOLPHIN_BUILT=/dolphin build/build-appimage.sh "${options[@]}" /out
    # Only now, the builder's run over without complaint, does the result get its place: copied beside it, then renamed.
    for file in "$staged"/*; do
        [ -f "$file" ] && [ ! -L "$file" ] || continue
        cp -p -- "$file" "$out/$(basename "$file").part"
        mv -- "$out/$(basename "$file").part" "$out/$(basename "$file")"
    done
    exit
fi

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 AVALONIA_TELEMETRY_OPTOUT=1
export TZ=UTC LC_ALL=C
# Git without the settings of the machine or the user (the builder has none anyway), and not following replaced objects.
# shellcheck source=git-plain.sh
. "$root/build/git-plain.sh"
plain_git
SOURCE_DATE_EPOCH=$(git -C "$root" log -1 --format=%ct)
export SOURCE_DATE_EPOCH

work=$(mktemp -d)
trap 'rm -rf "${work:?}"' EXIT

# Proton's sources must be exactly the pinned commits with this project's patches: never build a security fix's absence.
"$root/build/check-upstream.sh"

# Which of Proton's sources went in, for the About page: the pins, every patch, and the Rust crates' lock.
source_digest=$(cat "$root/build/upstream.lock" "$root"/build/patches/*.patch "$root/build/proton-crypto-ffi.Cargo.lock" | sha256sum | cut -c1-16)

# The result must be that of a commit: what is changed or added and not committed is refused, not built with a note.
# (DADRIVE_ALLOW_DIRTY=1 builds anyway, for trying a change out; such a file is not a release.) Compared as
# check-upstream.sh compares Proton's checkouts (build/git-plain.sh): the tree of the files as they are on disk, each
# read again, against the commit's, through a new repository that has nothing of the clone's but its objects. Not
# `git status`, which goes by the clone's index and settings: it passed a changed file marked skip-worktree or
# assume-unchanged, an added file with status.showUntrackedFiles=no, and its own failure. Any step failing stops the
# build. (Ignored files are not compared: build/in-builder.sh hides them, or they are outputs.)
release=$clean
# A build that writes Proton's lock files again has the network on and takes what NuGet resolves now: never a release.
[ "${DADRIVE_UPDATE_LOCKS:-}" != 1 ] || release=false
mkdir "$work/compare"
compare_setup "$root" "$work/compare"
head=$(git -C "$root" rev-parse --verify HEAD)
head_tree=$(compare_git actual rev-parse --verify "$head^{tree}")
actual_tree=$(compare_tree "$head")
if [ "$actual_tree" != "$head_tree" ]; then
    if [ "${DADRIVE_ALLOW_DIRTY:-}" != 1 ]; then
        echo "error: the working tree is not the commit's: files are changed, removed or added (below; A added, M changed, D removed). Commit them, or set DADRIVE_ALLOW_DIRTY=1 for a trial build:" >&2
        compare_git actual diff-tree -r --name-status "$head_tree" "$actual_tree" | head -n 40 >&2
        exit 1
    fi
    [ "${DADRIVE_STEP:-}" = fetch ] || echo "note: the working tree has uncommitted changes; the result is not that of any commit" >&2
    release=false
fi

version=$(sed -n 's|.*<Version>\([0-9][0-9A-Za-z.-]*\)</Version>.*|\1|p' "$root/src/Directory.Build.props")
[ -n "$version" ] || { echo "no <Version> in src/Directory.Build.props" >&2; exit 1; }

# The .NET SDK, and later the runtime packs, must be exactly those pinned by checksum (build/toolchain.lock).
# shellcheck source=toolchain.lock
. "$root/build/toolchain.lock"
dotnet_files_sha256() {
    (cd -P "$(dirname "$dotnet")" && find dotnet host shared "sdk/$DOTNET_SDK_VERSION" packs -type f -print0 | LC_ALL=C sort -z | xargs -0 sha256sum) | sha256sum | cut -d' ' -f1
}
if [ "$(dotnet_files_sha256)" != "$DOTNET_FILES_SHA256" ]; then
    echo "error: the .NET SDK in $(dirname "$dotnet") is not the one pinned in build/toolchain.lock (SDK $DOTNET_SDK_VERSION, checked by its files)" >&2
    exit 1
fi

found=$(mksquashfs -version 2>/dev/null | head -1 || true)
case "$found" in
    "mksquashfs version $MKSQUASHFS_VERSION "*) ;;
    *) echo "mksquashfs $MKSQUASHFS_VERSION is needed, found: ${found:-none}" >&2; exit 1 ;;
esac

# shellcheck source=appimage/runtime.lock
. "$root/build/appimage/runtime.lock"
if ! $image_only && { [ -z "$RUNTIME_URL" ] || [ -z "$RUNTIME_SHA256" ]; }; then
    echo "The AppImage runtime is not pinned yet (build/appimage/runtime.lock). Use --image-only, or pin it." >&2
    exit 1
fi
runtime="$root/build/cache/appimage-runtime-$RUNTIME_VERSION-x86_64"

# The runtime packs pinned in build/toolchain.lock, as id/version; and the compiler pack the app is compiled with ahead
# of time.
pinned_packs=$(printf '%s\n' "$RUNTIME_PACKS" | sed -n 's/^\([^=]*\)=.*/\1/p' | LC_ALL=C sort)
compiler_packs=$(printf '%s\n' "$COMPILER_PACKS" | sed -n 's/^\([^=]*\)=.*/\1/p' | LC_ALL=C sort)

# With the network: what the build needs from outside, and nothing else. The packages DA Drive's lock files pin, and
# those of Proton's engine, which is compiled with it; the runtime packs; the AppImage runtime (checked against its
# hash on every build, below).
if [ "${DADRIVE_STEP:-}" = fetch ]; then
    # The lock files of the tree just compared (the commit's; with DADRIVE_ALLOW_DIRTY=1, an added one too): never one
    # found lying in a bin/ or obj/, which builds write, and whose packages no commit names.
    compare_git actual ls-files -z -- ':(glob)src/**/packages.lock.json' \
        ':(glob)build/nuget-locks/windows-drive/**/packages.lock.json' > "$work/locks"
    mapfile -d '' locks < "$work/locks"
    [ "${#locks[@]}" -gt 0 ] || { echo "error: no lock files found in src and build/nuget-locks/windows-drive" >&2; exit 1; }
    locks=("${locks[@]/#/$root/}")
    # shellcheck disable=SC2086 # one pack per word
    "$root/build/fetch-packages.sh" "${locks[@]}" --also $pinned_packs $compiler_packs
    if ! $image_only && [ ! -f "$runtime" ]; then
        mkdir -p "$root/build/cache"
        # With a hard limit and a fixed number of attempts (build/retry.sh), and cut off if it stalls (a minute under
        # 10 KB/s; at just that speed the runtime, under 1 MB, takes a minute and a half, so the limit never ends a
        # download that works).
        "$root/build/retry.sh" 5 600 curl --fail --location --proto '=https' --tlsv1.2 --silent --show-error \
            --connect-timeout 30 --speed-limit 10240 --speed-time 60 -o "$runtime.part" "$RUNTIME_URL"
        mv "$runtime.part" "$runtime"
    fi
    exit
fi

if $clean; then
    # DA Drive's projects, and the third-party sources built with them (the passphrase estimator and Argon2id). What is
    # in their bin/ and obj/, not the folders: in the builder, they are where the project, read-only, may be written.
    for project in "$root"/src/*/*.csproj "$root"/third-party/*.csproj; do
        for output in "$(dirname "$project")/bin" "$(dirname "$project")/obj"; do
            [ ! -d "$output" ] || find "$output" -mindepth 1 -delete
        done
    done

    # And the Release outputs of Proton's engine, which is compiled again with them: a build of it outside this script
    # (build/publish-dev.sh) leaves outputs that hold the paths it was built at, and MSBuild took them as up to date.
    find "$root/upstream/windows-drive" -type d \( -path '*/bin/Release' -o -path '*/obj/Release' \) -prune -exec rm -rf {} +
fi

# --- DA Drive's Rust parts are packaged as build/build-upstream.sh built them, not built again here: each must have
# been built from the sources as they are now, or the AppImage would ship one from before a change to it.
for crate in "$root/src/dadrive-docs" "$root/src/dadrive-mount"; do
    built="$crate/target/$(basename "$crate").sources"
    if [ ! -f "$built" ] || [ "$(cat "$built")" != "$("$root/build/crate-sources.sh" "$crate")" ]; then
        echo "error: ${crate#"$root"/} has changed since build/build-upstream.sh built it; run build/build-upstream.sh" >&2
        exit 1
    fi

    # And its programs are the ones build-upstream.sh built from them, not ones built since by hand (with another
    # compiler, or other settings): the sources' digest is the same after such a build.
    programs="$crate/target/$(basename "$crate").built"
    if [ ! -s "$programs" ] || [ "$(cat "$programs")" != "$("$root/build/crate-sources.sh" --built "$crate")" ]; then
        echo "error: what is built of ${crate#"$root"/} is not what build/build-upstream.sh built; run build/build-upstream.sh" >&2
        exit 1
    fi
done

# --- The app and the service, each self-contained, in sibling folders (they use different versions of
# some of the same libraries, so they cannot share one).
appdir="$work/AppDir"
lib="$appdir/usr/lib/dadrive"

# Restored in locked mode, DA Drive's projects and Proton's engine alike (dadrive-build.targets gives the engine its lock
# files), and without NuGet's audit: an advisory published after a release must not stop its rebuild
# (build/audit-packages.sh looks for them).
locked=true
[ "${DADRIVE_UPDATE_LOCKS:-}" != 1 ] || locked=false
publish() {
    "$dotnet" publish "$root/src/$1/$1.csproj" -c Release -r linux-x64 --self-contained \
        -p:ContinuousIntegrationBuild=true -p:DebugType=none -p:DebugSymbols=false \
        "-p:PathMap=$root=/dadrive" "-p:SourceDigest=$source_digest" \
        "-p:CustomAfterDirectoryBuildTargets=$root/build/msbuild/dadrive-build.targets" \
        -p:RestoreLockedMode=$locked -p:NuGetAudit=false -o "$2" -v q -nologo "${@:3}"
}

# The app compiled ahead of time (ReadyToRun): its window then opens in about half the time, without compiling its code
# first. The output is the same, byte for byte, from build to build.
publish DADrive.App "$lib/app" -p:PublishReadyToRun=true
publish DADrive.Daemon "$lib/daemon"

# Both programs pass over an assembly named in DOTNET_STARTUP_HOOKS (StartupHookSupport in src/Directory.Build.props),
# which the runtime would otherwise load into them before their own code: their settings must say so.
for settings in "$lib/app/dadrive.runtimeconfig.json" "$lib/daemon/dadrive-daemon.runtimeconfig.json"; do
    if ! command grep -q '"System.StartupHookProvider.IsSupported": false' "$settings"; then
        echo "error: ${settings#"$appdir"/} does not turn off startup hooks (System.StartupHookProvider.IsSupported)" >&2
        exit 1
    fi
done

# The runtime packs published must be exactly those pinned, each by the hash NuGet recorded when it downloaded it.
packages=${NUGET_PACKAGES:-$HOME/.nuget/packages}
# (Each is named with its version among the libraries, and without it among a library's dependencies.)
published_packs=$(command grep -ho '"runtimepack\.[^"/]*/[^"]*"' "$lib"/*/*.deps.json | tr -d '"' | sed 's/^runtimepack\.//' | tr 'A-Z' 'a-z' | LC_ALL=C sort -u)
if [ "$published_packs" != "$pinned_packs" ]; then
    echo "error: the runtime packs published are not those pinned in build/toolchain.lock:" >&2
    diff <(printf '%s\n' "$pinned_packs") <(printf '%s\n' "$published_packs") | sed -n 's/^</  pinned, not published:/p; s/^>/  published, not pinned:/p' >&2
    exit 1
fi
for pack in $published_packs; do
    id=${pack%/*} pack_version=${pack#*/}
    recorded=$(cat "$packages/$id/$pack_version/$id.$pack_version.nupkg.sha512" 2>/dev/null || true)
    if ! printf '%s\n' "$RUNTIME_PACKS" | command grep -qxF "$pack=$recorded"; then
        echo "error: the runtime pack $pack does not have the hash pinned in build/toolchain.lock" >&2
        exit 1
    fi
done

# So must the compiler pack the app was compiled with: its restore records it among the packs it downloaded, each name
# with its version on the line after.
used_compilers=$(command grep -A1 '"name": "Microsoft\.NETCore\.App\.Crossgen2\.' "$root/src/DADrive.App/obj/project.assets.json" \
    | sed -n 's/.*"name": "\([^"]*\)".*/\1/p; s/.*"version": "\[\([^],]*\)[],].*/\1/p' | paste -d/ - - | tr 'A-Z' 'a-z' | LC_ALL=C sort -u)
if [ "$used_compilers" != "$compiler_packs" ]; then
    echo "error: the compiler pack the app was compiled with is not the one pinned in build/toolchain.lock:" >&2
    diff <(printf '%s\n' "$compiler_packs") <(printf '%s\n' "$used_compilers") | sed -n 's/^</  pinned, not used:/p; s/^>/  used, not pinned:/p' >&2
    exit 1
fi
for pack in $used_compilers; do
    id=${pack%/*} pack_version=${pack#*/}
    recorded=$(cat "$packages/$id/$pack_version/$id.$pack_version.nupkg.sha512" 2>/dev/null || true)
    if ! printf '%s\n' "$COMPILER_PACKS" | command grep -qxF "$pack=$recorded"; then
        echo "error: the compiler pack $pack does not have the hash pinned in build/toolchain.lock" >&2
        exit 1
    fi
done

# Not needed to run: the crypto library's static copy (the shared one is used) and .NET's crash dump writer.
rm -f "$lib"/*/libproton_crypto.a "$lib"/*/createdump

# Dolphin's marks: a compiled plugin, built and tested in its own pinned container (before the builder was started). The
# app copies it into the user's plugin folder when they turn the marks on.
mkdir -p "$lib/dolphin"
cp -a "${DADRIVE_DOLPHIN_BUILT:?the Dolphin plugin is built before the builder runs this}/." "$lib/dolphin/"

# Every other component's licence and notices, from what was published and what went into the crypto library.
"$dotnet" run "$root/build/notices.cs" -- "$work/THIRD-PARTY-NOTICES.txt" "$root/upstream/proton-crypto-ffi.metadata.json,$root/src/dadrive-docs/target/dadrive-docs.metadata.json,$root/src/dadrive-mount/target/dadrive-mount.metadata.json" \
    "${NUGET_PACKAGES:-$HOME/.nuget/packages}" "$lib/app/dadrive.deps.json" "$lib/daemon/dadrive-daemon.deps.json"

install -D -m 755 "$root/build/appimage/AppRun" "$appdir/AppRun"
install -D -m 644 "$root/build/appimage/dadrive.desktop" "$appdir/dadrive.desktop"
install -D -m 644 "$root/build/appimage/dadrive.desktop" "$appdir/usr/share/applications/dadrive.desktop"
install -D -m 644 "$root/src/DADrive.App/Assets/dadrive.png" "$appdir/dadrive.png"
install -D -m 644 "$root/src/DADrive.App/Assets/dadrive.png" "$appdir/usr/share/icons/hicolor/256x256/apps/dadrive.png"
ln -s dadrive.png "$appdir/.DirIcon"

# Licences: DA Drive's own, and those of Proton's code it is built on.
doc="$appdir/usr/share/doc/dadrive"
for library in Konscious Zxcvbn; do
    install -D -m 644 "$root/third-party/$library/LICENSE" "$doc/$library/LICENSE"
done
install -D -m 644 "$root/third-party/SOURCES.md" "$doc/passphrase-sources.md"
install -D -m 644 "$root/LICENSE" "$doc/LICENSE"
install -D -m 644 "$work/THIRD-PARTY-NOTICES.txt" "$doc/THIRD-PARTY-NOTICES.txt"
install -D -m 644 "$root/upstream/windows-drive/LICENSE.md" "$doc/windows-drive/LICENSE.md"
install -D -m 644 "$root/upstream/windows-drive/LICENSE-MIT.md" "$doc/windows-drive/LICENSE-MIT.md"
install -D -m 644 "$root/upstream/sdk/LICENSE.md" "$doc/sdk/LICENSE.md"
install -D -m 644 "$root/upstream/dotnet-crypto/LICENSE.txt" "$doc/dotnet-crypto/LICENSE.txt"

# Nothing shipped may say where or by whom it was built: the same commit must give the same file anywhere. Looked for
# as UTF-8 and as UTF-16, as .NET keeps string literals (ASCII paths; a path with other letters is looked for as UTF-8).
utf16() {
    local text=$1 pattern="" c i
    for ((i = 0; i < ${#text}; i++)); do
        c=${text:i:1}
        case "$c" in
            [][\\.*^\$+?\(\){}\|]) pattern+="\\$c" ;;
            *) pattern+="$c" ;;
        esac
        pattern+='\x00'
    done
    printf '%s' "$pattern"
}
# The system's grep (`command`: not a shell function of the same name), on bytes; a grep that fails stops the build,
# as it would otherwise pass as "nothing found".
leaks=()
search() {
    local found status=0
    found=$(LC_ALL=C command grep -rla "$@" "$appdir") || status=$?
    if [ "$status" -gt 1 ]; then
        echo "error: could not look for the builder's paths (grep $*: exit $status)" >&2
        exit 1
    fi
    [ -z "$found" ] || leaks+=("$found")
}
# The project and home folders of the machine it was started on, and the builder's home (where NuGet and cargo are).
# The project is at /dadrive in the builder, which is also what the build's paths are mapped to: not looked for.
host_root=${DADRIVE_HOST_ROOT:-$root} host_home=${DADRIVE_HOST_HOME:-$HOME}
looked_for=("$host_home/" "$HOME/")
[ "$host_root" = "$root" ] || looked_for+=("$host_root")
fixed=()
pattern=""
for text in "${looked_for[@]}"; do
    fixed+=(-e "$text")
    pattern+="${pattern:+|}(?:$(utf16 "$text"))"
done
search -F "${fixed[@]}"
search -P "$pattern"
if [ "${#leaks[@]}" -gt 0 ]; then
    echo "error: these files hold the home folder or the project's path of the machine the build was started on, or the builder's home folder (looked for: ${looked_for[*]}):" >&2
    printf '%s\n' "${leaks[@]}" | sort -u | sed "s|$appdir/||" >&2
    echo "If one of those is a short path that programs name anyway (a clone in /opt or /usr, a home folder of /root), files are found though nothing leaked: build from a clone at a path of its own, as a user with a home folder of their own." >&2
    exit 1
fi

# No telemetry or crash reporting goes into the image: no Sentry (which Proton's engine is built with), Application
# Insights or OpenTelemetry, nor programs' settings that name one.
"$root/build/check-no-telemetry.sh" "$appdir"

# --- What AppRun copies out of the image and runs from there (see build/appimage/AppRun): every file of the programs
# with its SHA-256, to check the copy by, and the copy's name: the version, and a digest of that list, so that two
# builds with the same version and different contents are never taken for each other.
(cd "$lib" && find . -type f -print0 | LC_ALL=C sort -z | xargs -0 sha256sum) > "$work/files.sha256"
mv "$work/files.sha256" "$lib/.files.sha256"
printf '%s-%s\n' "$version" "$(sha256sum "$lib/.files.sha256" | cut -c1-16)" > "$lib/.install-id"

# --- Normalise what mksquashfs does not: permissions and times. Programs and native libraries keep their
# execute bit; everything else is read-only data. A program is told by what it is (an ELF file), not by its name:
# by a list of names, dadrive-mount (new in 1.1.0) was made read-only data, AppRun's copy of it could not be run,
# and no folder with files on demand could be mounted from the AppImage.
find "$appdir" -type d -exec chmod 755 {} +
find "$appdir" -type f -exec chmod 644 {} +
chmod 755 "$appdir/AppRun"
while IFS= read -r -d '' file; do
    if [ "$(head -c 4 "$file" | od -An -tx1 | tr -d ' \n')" = 7f454c46 ]; then
        chmod 755 "$file"
    fi
done < <(find "$appdir" -type f -print0 | LC_ALL=C sort -z)
for program in "$lib/app/dadrive" "$lib/daemon/dadrive-daemon" "$lib/daemon/dadrive-mount" "$lib/daemon/dadrive-docs-reader"; do
    if [ ! -f "$program" ] || [ "$(stat -c %a "$program")" != 755 ]; then
        echo "error: ${program#"$appdir"/} is missing from the image, or is not a program in it" >&2
        exit 1
    fi
done
find "$appdir" -exec touch --no-dereference --date="@$SOURCE_DATE_EPOCH" {} +

# SOURCE_DATE_EPOCH sets the image's time and every entry's.
mksquashfs "$appdir" "$work/image.squashfs" -noappend -quiet -no-progress \
    -all-root -no-xattrs -comp zstd -Xcompression-level 19 -b 1M >/dev/null

# A release's name only for a build from clean of a committed tree.
name="DADrive-$version-x86_64"
$release || name="DADrive-$version-trial-x86_64"
mkdir -p "$out"
if $image_only; then
    target="$out/$name.squashfs"
    cp "$work/image.squashfs" "$target.part"
else
    # The runtime, checked against its pinned hash on every build, not only when it is fetched.
    [ -f "$runtime" ] || { echo "error: the AppImage runtime was not fetched ($runtime)" >&2; exit 1; }
    echo "$RUNTIME_SHA256  $runtime" | sha256sum --check --quiet

    target="$out/$name.AppImage"
    cat "$runtime" "$work/image.squashfs" > "$target.part"
    chmod 755 "$target.part"
fi

touch --date="@$SOURCE_DATE_EPOCH" "$target.part"
mv "$target.part" "$target"
if ! $image_only && $release; then
    (cd "$out" && sha256sum -- "$(basename "$target")") > "$target.sha256.part"
    mv "$target.sha256.part" "$target.sha256"
fi
sha256sum "$target"
