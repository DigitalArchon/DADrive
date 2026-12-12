#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Prints a digest of the sources of one of DA Drive's own Rust crates (src/dadrive-docs, src/dadrive-mount): its
# Cargo.toml, its Cargo.lock, everything under src/, and what else decides what cargo builds from them, should the
# crate ever have it (a build script, cargo's own settings for the crate), by name and content.
# build/build-upstream.sh keeps it beside what it built (target/<crate>.sources), and build/build-appimage.sh refuses
# to package a crate whose sources have changed since: it takes what build-upstream.sh built and does not build it
# again, and once shipped a mount program from before a change to it (found on 12 December 2026, before it was
# released).
#
#   build/crate-sources.sh <crate folder>             the digest of the sources
#   build/crate-sources.sh --built <crate folder>     the digests of what was built from them: the crate's programs
#                                                     and libraries, as they are in its target folder now
#
# The second is kept too (target/<crate>.built), and checked when packaging: the sources' digest alone says nothing
# of the programs beside it, and a build made by hand since (cargo build, for a test) left other programs under an
# unchanged digest.

set -euo pipefail

if [ "${1:-}" = --built ]; then
    crate=${2:?usage: build/crate-sources.sh --built <crate folder>}
    cd "$crate/target/x86_64-unknown-linux-gnu/release"
    # What cargo leaves at the top of its release folder: the crate's own programs and libraries, by what they are.
    find . -maxdepth 1 -type f \( -name '*.so' -o -perm -u+x \) ! -name '*.d' -print0 | LC_ALL=C sort -z | xargs -0 sha256sum
    exit 0
fi

crate=${1:?usage: build/crate-sources.sh <crate folder>}
cd "$crate"
extra=()
[ ! -f build.rs ] || extra+=(build.rs)
[ ! -d .cargo ] || extra+=(.cargo)
[ ! -f rust-toolchain.toml ] || extra+=(rust-toolchain.toml)
find Cargo.toml Cargo.lock src "${extra[@]}" -type f -print0 | LC_ALL=C sort -z | xargs -0 sha256sum | sha256sum | cut -d' ' -f1
