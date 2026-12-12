#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Builds the upstream chain on Linux, bottom to top:
#   1. Proton's Rust crypto library        (cargo, dependencies locked by checksum)
#   2. Proton.Cryptography, its .NET wrapper, and Proton's test suite for it
#   3. the Drive SDK, packed into upstream/feed
#   4. the Windows app's sync engine and app logic
#   5. DA Drive's own Rust parts, their crates locked by checksum in their Cargo.lock: the reader of Proton Docs
#      (src/dadrive-docs) and the mount of folders with files on demand (src/dadrive-mount)
#
# Run build/fetch-upstream.sh first. Runs itself in the builder (build/in-builder.sh: podman), which has the pinned
# Rust, .NET SDK and C compiler: the crypto library goes into a package the lock files pin by hash, so it must be the
# same wherever it is built. Twice: first with the network, to download what the lock files pin (Rust's crates by
# build/proton-crypto-ffi.Cargo.lock, NuGet's packages by build/nuget-locks), with nothing of the project to write but
# build/cache; then without it, to build from that alone.
#
# DADRIVE_UPDATE_LOCKS=1 writes the lock files of Proton's projects in build/nuget-locks again, from what they restore
# now (after a new pin or a patch that changes their packages; review the change before committing it). That build has
# the network throughout, and a hard limit of two hours.

set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
# In the builder only where build/in-builder.sh says so and it is so (see build/build-appimage.sh).
if [ -n "${DADRIVE_IN_BUILDER:-}" ] && { [ "$root" != /dadrive ] || [ ! -f /etc/dadrive-builder ]; }; then
    echo "error: DADRIVE_IN_BUILDER is set, but this is not DA Drive's builder (build/in-builder.sh sets it, there); unset it" >&2
    exit 1
fi
if [ -z "${DADRIVE_IN_BUILDER:-}" ]; then
    # With DADRIVE_UPDATE_LOCKS=1 the build step's restores download what they will: the step as a whole then has a
    # hard limit (one attempt), as every download has.
    build_step=("$root/build/in-builder.sh" --offline)
    [ "${DADRIVE_UPDATE_LOCKS:-}" != 1 ] || build_step=("$root/build/retry.sh" 1 7200 "$root/build/in-builder.sh")
    "$root/build/in-builder.sh" --fetch env DADRIVE_STEP=fetch build/build-upstream.sh
    # (FRESH=1 has made the builder image again in the step before: once per build.)
    FRESH=0 "${build_step[@]}" env DADRIVE_STEP=build build/build-upstream.sh
    exit
fi

up="$root/upstream"
dotnet="${DADRIVE_DOTNET:-$root/.dotnet/dotnet}"
feed="$up/feed"

export DOTNET_CLI_TELEMETRY_OPTOUT=1
export AVALONIA_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1

# global.json (SDK version, test runner) is found from the working directory.
cd "$root"

# Proton's sources must be exactly the pinned commits with this project's patches: never build a security fix's absence.
"$root/build/check-upstream.sh"

ffi="$up/dotnet-crypto/src/rust/proton-crypto-ffi"
docs="$root/src/dadrive-docs"
mount="$root/src/dadrive-mount"

# Every restore of Proton's projects: their lock files (build/msbuild/dadrive-build.targets puts them in
# build/nuget-locks), in locked mode, so that a package other than the one pinned by hash is refused; and NuGet's audit
# off, as an advisory published after a release would otherwise fail its rebuild (build/audit-packages.sh looks).
dotnet_options=(-p:NuGetAudit=false "-p:CustomAfterDirectoryBuildTargets=$root/build/msbuild/dadrive-build.targets")
if [ "${DADRIVE_UPDATE_LOCKS:-}" = 1 ]; then
    dotnet_options+=(-p:RestoreLockedMode=false)
else
    dotnet_options+=(-p:RestoreLockedMode=true)
fi

if [ "${DADRIVE_STEP:-}" = fetch ]; then
    echo "== Downloading the pinned crates and packages"
    # Each with a hard limit and a fixed number of attempts (build/retry.sh), as every download of the build.
    "$root/build/retry.sh" 5 900 cargo fetch --locked --manifest-path "$ffi/Cargo.toml" --config "$ffi/.cargo/config.toml"
    "$root/build/retry.sh" 5 900 cargo fetch --locked --manifest-path "$docs/Cargo.toml" --target x86_64-unknown-linux-gnu
    "$root/build/retry.sh" 5 900 cargo fetch --locked --manifest-path "$mount/Cargo.toml" --target x86_64-unknown-linux-gnu
    mapfile -d '' locks < <(find "$root/build/nuget-locks" -name packages.lock.json -print0 2>/dev/null | LC_ALL=C sort -z)
    # And the runtime packs pinned in build/toolchain.lock: the engine is restored for linux-x64 (step 4), which asks
    # for them.
    # shellcheck source=toolchain.lock
    . "$root/build/toolchain.lock"
    # shellcheck disable=SC2046 # one pack per word
    "$root/build/fetch-packages.sh" "${locks[@]}" --also $(printf '%s\n' "$RUNTIME_PACKS" | sed -n 's/^\([^=]*\)=.*/\1/p')
    exit
fi

echo "== 1/5 Rust crypto library"
# The toolchain is the builder's (build/toolchain.lock pins it by checksum), and the build paths are mapped away (cargo
# joins these flags to the crate's own): the library is shipped, and must hold neither the builder's home folder nor a
# compiler that differs per machine. --offline: only the crates fetched before, by the lock file's checksums.
rust_toolchain=1.99.0
case "$(rustc --version)" in
    "rustc $rust_toolchain "*) ;;
    *) echo "Rust $rust_toolchain is needed, found: $(rustc --version)" >&2; exit 1 ;;
esac
cargo_offline=(--offline)
[ "${DADRIVE_UPDATE_LOCKS:-}" != 1 ] || cargo_offline=()
cargo_home=${CARGO_HOME:-$HOME/.cargo}
cargo build --release --locked "${cargo_offline[@]}" --target x86_64-unknown-linux-gnu \
    --manifest-path "$ffi/Cargo.toml" --config "$ffi/.cargo/config.toml" \
    --config "build.rustflags=['--remap-path-prefix=$cargo_home/registry/src=/cargo/registry/src', '--remap-path-prefix=$root=/dadrive']"

# Which crates went into it, with their licences: the AppImage's third-party notices are made from this.
cargo metadata --format-version 1 --locked "${cargo_offline[@]}" --manifest-path "$ffi/Cargo.toml" --config "$ffi/.cargo/config.toml" \
    --filter-platform x86_64-unknown-linux-gnu > "$up/proton-crypto-ffi.metadata.json"

native="$up/dotnet-crypto/bin/runtimes/linux-x64/native"
mkdir -p "$native"
cp "$ffi/target/x86_64-unknown-linux-gnu/release/libproton_crypto.so" \
   "$ffi/target/x86_64-unknown-linux-gnu/release/libproton_crypto.a" "$native/"

echo "== 2/5 Proton.Cryptography and its tests"
# Its results go to a folder of their own: the project is read-only in the builder.
results=$(mktemp -d)
"$dotnet" test --project "$up/dotnet-crypto/tests/dotnet/Proton.Cryptography.Tests.csproj" "${dotnet_options[@]}" \
    --results-directory "$results"
rm -rf "$results"
"$dotnet" pack "$up/dotnet-crypto/src/dotnet/Proton.Cryptography.csproj" "${dotnet_options[@]}" \
    -c Release -p:Version=0.40.1 -p:ContinuousIntegrationBuild=true --output "$feed" -v q
# Fixed before the SDK is packed: the SDK restores it, and the copy NuGet unpacks is the one the lock files pin.
"$dotnet" run "$root/build/normalize-nupkg.cs" -- "$feed"/Proton.Cryptography.*.nupkg

# This project's patches change these packages but not their versions, and NuGet keeps every package it has unpacked
# by version alone: a copy unpacked before a patch changed would go on being used. Dropped before the SDK is packed: it
# is compiled against Proton.Cryptography from that cache, and was compiled against the copy unpacked before the crypto
# library's update of 8 December (same version, other content). Its packages then differed from a clean machine's, and
# the lock files pinned this machine's: a build from a fresh clone stopped at the restore.
packages=${NUGET_PACKAGES:-$HOME/.nuget/packages}
drop_unpacked() {
    rm -rf -- "$packages/proton.cryptography/0.40.1" "$packages/proton.sdk/0.32.1-rust" \
        "$packages/proton.drive.sdk/0.32.1-rust" "$packages/proton.drive.sdk.account/0.32.1-rust"
}
drop_unpacked

# Nor is the SDK's own earlier output kept: the packages' files carry fixed times, so a Proton.Cryptography of other
# content looks no newer than the one compiled against, and MSBuild left the SDK as it was.
find "$up/sdk" -type d \( -name bin -o -name obj \) -prune -exec rm -rf -- {} +

echo "== 3/5 Drive SDK"
# CryptoBackend=rust selects Proton.Cryptography 0.40.1 (the default is still the Go build).
# The version suffix matches the package name windows-drive 3.1.0 references.
for project in \
    client/cs/src/Proton.Sdk/Proton.Sdk.csproj \
    client/cs/src/Proton.Drive.Sdk/Proton.Drive.Sdk.csproj \
    incubating/account/cs/src/Proton.Drive.Sdk.Account/Proton.Drive.Sdk.Account.csproj; do
    "$dotnet" pack "$up/sdk/$project" "${dotnet_options[@]}" \
        -c Release -p:Version=0.32.1-rust -p:CryptoBackend=rust -p:ContinuousIntegrationBuild=true --output "$feed" -v q
done

# The same build must give the same packages, or the lock files (which pin each package's hash) refuse them: build paths
# are mapped away above, and the packages' own time stamps are fixed here.
"$dotnet" run "$root/build/normalize-nupkg.cs" -- "$feed"/*.nupkg

# And after: whatever the SDK's packing unpacked is dropped, so that DA Drive restores the packages as they are now.
drop_unpacked

# The normalized package files have fixed timestamps. MSBuild's copy-if-newer would otherwise leave
# assemblies from a previous patch in the application or test output, even after a successful restore.
find "$root/src" "$root/tests" -type f -path '*/bin/*' \
    \( -name Proton.Cryptography.dll -o -name Proton.Sdk.dll -o -name Proton.Drive.Sdk.dll -o -name Proton.Drive.Sdk.Account.dll \) -delete

# The compiler server keeps what it read of an assembly by its path, so it would go on compiling against the old one.
# Only the pinned SDK's own servers are stopped (their names come from its path): other .NET installations' are not.
"$dotnet" build-server shutdown >/dev/null

echo "== 4/5 Sync engine and app logic"
# For linux-x64, as build-appimage.sh publishes it: the engine's lock files hold what it restores for that runtime too.
"$dotnet" build "$up/windows-drive/src/Proton.Drive.App/Proton.Drive.App.csproj" "${dotnet_options[@]}" \
    -p:RuntimeIdentifiers=linux-x64 -c Debug -v q

echo "== 5/5 DA Drive's Rust parts: the reader of Proton Docs, the mount"
# Built as the crypto library is: the builder's pinned Rust, offline from the crates fetched by each lock file's
# checksums, the build paths mapped away. Copied next to DA Drive's programs by DADrive.Core.csproj.
for crate in "$docs" "$mount"; do
    cargo build --release --locked "${cargo_offline[@]}" --target x86_64-unknown-linux-gnu --manifest-path "$crate/Cargo.toml" \
        --config "build.rustflags=['--remap-path-prefix=$cargo_home/registry/src=/cargo/registry/src', '--remap-path-prefix=$root=/dadrive']"
    cargo metadata --format-version 1 --locked "${cargo_offline[@]}" --manifest-path "$crate/Cargo.toml" \
        --filter-platform x86_64-unknown-linux-gnu > "$crate/target/$(basename "$crate").metadata.json"
    # What it was built from, and what was built, for build-appimage.sh to see that both are still so.
    "$root/build/crate-sources.sh" "$crate" > "$crate/target/$(basename "$crate").sources"
    "$root/build/crate-sources.sh" --built "$crate" > "$crate/target/$(basename "$crate").built"
done

echo "upstream chain built"
