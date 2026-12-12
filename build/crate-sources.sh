#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Prints a digest of the sources of one of DA Drive's own Rust crates (src/dadrive-docs, src/dadrive-mount): its
# Cargo.toml, its Cargo.lock and everything under src/, by name and content. build/build-upstream.sh keeps it beside
# what it built (target/<crate>.sources), and build/build-appimage.sh refuses to package a crate whose sources have
# changed since: it takes what build-upstream.sh built and does not build it again, and once shipped a mount program
# from before a change to it (found on 12 December 2026, before it was released).
#
#   build/crate-sources.sh <crate folder>

set -euo pipefail

crate=${1:?usage: build/crate-sources.sh <crate folder>}
cd "$crate"
find Cargo.toml Cargo.lock src -type f -print0 | LC_ALL=C sort -z | xargs -0 sha256sum | sha256sum | cut -d' ' -f1
