#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Builds the upstream chain on Linux, bottom to top:
#   1. Proton's Rust crypto library        (cargo, dependencies locked by checksum)
#   2. Proton.Cryptography, its .NET wrapper, and Proton's test suite for it
#   3. the Drive SDK, packed into upstream/feed
#   4. the Windows app's sync engine and app logic
#
# Run build/fetch-upstream.sh first. Needs cargo and the .NET SDK in ./.dotnet
# (the version in global.json).

set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
up="$root/upstream"
dotnet="$root/.dotnet/dotnet"
feed="$up/feed"

export DOTNET_CLI_TELEMETRY_OPTOUT=1
export AVALONIA_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1

# global.json (SDK version, test runner) is found from the working directory.
cd "$root"

ffi="$up/dotnet-crypto/src/rust/proton-crypto-ffi"

echo "== 1/4 Rust crypto library"
cargo build --release --locked --target x86_64-unknown-linux-gnu \
    --manifest-path "$ffi/Cargo.toml" --config "$ffi/.cargo/config.toml"

native="$up/dotnet-crypto/bin/runtimes/linux-x64/native"
mkdir -p "$native"
cp "$ffi/target/x86_64-unknown-linux-gnu/release/libproton_crypto.so" \
   "$ffi/target/x86_64-unknown-linux-gnu/release/libproton_crypto.a" "$native/"

echo "== 2/4 Proton.Cryptography and its tests"
"$dotnet" test --project "$up/dotnet-crypto/tests/dotnet/Proton.Cryptography.Tests.csproj"
"$dotnet" pack "$up/dotnet-crypto/src/dotnet/Proton.Cryptography.csproj" \
    -c Release -p:Version=0.40.1 --output "$feed" -v q

echo "== 3/4 Drive SDK"
# CryptoBackend=rust selects Proton.Cryptography 0.40.1 (the default is still the Go build).
# The version suffix matches the package name windows-drive 3.1.0 references.
for project in \
    client/cs/src/Proton.Sdk/Proton.Sdk.csproj \
    client/cs/src/Proton.Drive.Sdk/Proton.Drive.Sdk.csproj \
    incubating/account/cs/src/Proton.Drive.Sdk.Account/Proton.Drive.Sdk.Account.csproj; do
    "$dotnet" pack "$up/sdk/$project" \
        -c Release -p:Version=0.32.1-rust -p:CryptoBackend=rust \
        --output "$feed" -v q
done

echo "== 4/4 Sync engine and app logic"
"$dotnet" build "$up/windows-drive/src/Proton.Drive.App/Proton.Drive.App.csproj" -c Debug -v q

echo "upstream chain built"
