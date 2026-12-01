#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Checks that every checkout under ./upstream is exactly what build/fetch-upstream.sh makes of it: the commit pinned in
# build/upstream.lock with this project's patches (build/patches/<name>-*.patch) applied, nothing else changed and
# nothing added; and that the Rust crate has the committed Cargo.lock. Both build scripts run it first.
#
# Without it, a build after pulling a commit that adds a patch, but before fetching again, compiles Proton's code
# without that patch; and patch 0005 only removes a catch, so the build would look the same and accept downloads that
# fail their check.
#
# Compares trees, not texts: the tree the pinned commit and the patches give, made in a scratch index, against the tree
# the checkout holds (tracked files as they are, plus any file that is not ignored). Build outputs are ignored by each
# upstream's own rules, so they do not count.

set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
lock="$root/build/upstream.lock"
status=0
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

while read -r name _ commit _; do
    case "$name" in '' | '#'*) continue ;; esac

    dir="$root/upstream/$name"
    if [ ! -d "$dir/.git" ]; then
        echo "error: upstream/$name is not there; run build/fetch-upstream.sh" >&2
        status=1
        continue
    fi

    head=$(git -C "$dir" rev-parse HEAD)
    if [ "$head" != "$commit" ]; then
        echo "error: upstream/$name is at $head, not the pinned $commit; run build/fetch-upstream.sh" >&2
        status=1
        continue
    fi

    expected_index="$scratch/$name.expected"
    GIT_INDEX_FILE=$expected_index git -C "$dir" read-tree "$commit"
    for patch in "$root"/build/patches/"$name"-*.patch; do
        [ -e "$patch" ] || continue
        GIT_INDEX_FILE=$expected_index git -C "$dir" apply --cached "$patch"
    done
    expected=$(GIT_INDEX_FILE=$expected_index git -C "$dir" write-tree)

    actual_index="$scratch/$name.actual"
    GIT_INDEX_FILE=$actual_index git -C "$dir" read-tree "$commit"
    GIT_INDEX_FILE=$actual_index git -C "$dir" add --all
    actual=$(GIT_INDEX_FILE=$actual_index git -C "$dir" write-tree)

    if [ "$expected" != "$actual" ]; then
        echo "error: upstream/$name is not its pinned commit with exactly this project's patches; run build/fetch-upstream.sh" >&2
        git -C "$dir" diff --stat "$expected" "$actual" | tail -n 20 >&2
        status=1
    fi
done < "$lock"

if ! cmp -s "$root/build/proton-crypto-ffi.Cargo.lock" "$root/upstream/dotnet-crypto/src/rust/proton-crypto-ffi/Cargo.lock"; then
    echo "error: the Rust crate's Cargo.lock is not the committed one; run build/fetch-upstream.sh" >&2
    status=1
fi

exit $status
