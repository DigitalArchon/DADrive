#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Checks that the AppImage build is reproducible: builds twice, each time from clean, and compares the
# SHA-256 of the results. Arguments are passed on to build-appimage.sh (for example --image-only).
#
#   build/check-appimage.sh [--image-only]

set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
first=$(mktemp -d)
second=$(mktemp -d)
trap 'rm -rf "$first" "$second"' EXIT

"$root/build/build-appimage.sh" --clean "$@" "$first" >/dev/null
"$root/build/build-appimage.sh" --clean "$@" "$second" >/dev/null

a=$(cd "$first" && sha256sum -- *)
b=$(cd "$second" && sha256sum -- *)
echo "$a"

if [ "$a" != "$b" ]; then
    echo "NOT reproducible: the second build gave" >&2
    echo "$b" >&2
    exit 1
fi

echo "reproducible: both builds are identical"
