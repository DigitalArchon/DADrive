#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Checks that ./upstream holds exactly what build/fetch-upstream.sh and build/build-upstream.sh make of it: each
# checkout the commit pinned in build/upstream.lock with this project's patches (build/patches/<name>-*.patch)
# applied, nothing else changed and nothing added; the Rust crate with the committed Cargo.lock; and beside the
# checkouts only the packages built from them (feed/) and the list of the crates that went in. Both build scripts run
# it first.
#
# Without it, a build after pulling a commit that adds a patch, but before fetching again, compiles Proton's code
# without that patch; and patch 0005 only removes a catch, so the build would look the same and accept downloads that
# fail their check. And a file left beside the checkouts (a Directory.Build.targets, a nuget.config) would be taken by
# every project of Proton's below it, unseen: the main repository ignores upstream/ whole.
#
# Compares trees, not texts: the tree the pinned commit and the patches give, made in a scratch index, against the tree
# the checkout holds (every file of the commit as it is on disk, plus any file that is not ignored). Build outputs are
# ignored by each upstream's own rules, so they do not count; a .gitignore that is not the commit's and hides itself is
# refused. Nothing of a checkout's own repository is used but its objects, and nothing of this machine's git settings
# (build/git-plain.sh): the files are compared as they are. What the comparison makes goes to a scratch folder: in the
# builder the checkouts' histories are read-only.

set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
# shellcheck source=git-plain.sh
. "$root/build/git-plain.sh"
plain_git

lock="$root/build/upstream.lock"
status=0
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

names=()
while read -r name _ commit _; do
    case "$name" in '' | '#'*) continue ;; esac
    names+=("$name")

    dir="$root/upstream/$name"
    if [ -L "$dir" ] || [ ! -d "$dir/.git" ] || [ -L "$dir/.git" ]; then
        echo "error: upstream/$name is not there (as a checkout of its own); run build/fetch-upstream.sh" >&2
        status=1
        continue
    fi

    head=$(git -C "$dir" rev-parse --verify HEAD)
    if [ "$head" != "$commit" ]; then
        echo "error: upstream/$name is at $head, not the pinned $commit; run build/fetch-upstream.sh" >&2
        status=1
        continue
    fi

    mkdir "$scratch/$name"
    compare_setup "$dir" "$scratch/$name"

    compare_git expected read-tree "$commit"
    for patch in "$root"/build/patches/"$name"-*.patch; do
        [ -e "$patch" ] || continue
        compare_git expected apply --cached "$patch"
    done
    expected=$(compare_git expected write-tree)
    actual=$(compare_tree "$commit")

    if [ "$expected" != "$actual" ]; then
        echo "error: upstream/$name is not its pinned commit with exactly this project's patches; run build/fetch-upstream.sh" >&2
        compare_git actual diff --stat "$expected" "$actual" | tail -n 20 >&2
        status=1
    fi
    compare_no_hidden_ignore || status=1
done < "$lock"

if ! cmp -s "$root/build/proton-crypto-ffi.Cargo.lock" "$root/upstream/dotnet-crypto/src/rust/proton-crypto-ffi/Cargo.lock"; then
    echo "error: the Rust crate's Cargo.lock is not the committed one; run build/fetch-upstream.sh" >&2
    status=1
fi

# Beside the checkouts: the packages build-upstream.sh packs (feed/, files only) and its list of the crates. MSBuild
# and NuGet look for their settings in every folder above a project, so anything else here could change the build.
if [ -L "$root/upstream" ]; then
    echo "error: upstream is a link, not a folder" >&2
    status=1
fi
while IFS= read -r -d '' path; do
    entry=${path#"$root/upstream/"}
    case "$entry" in
        feed) [ -d "$path" ] && [ ! -L "$path" ] && continue ;;
        feed/*.nupkg | feed/*.snupkg | proton-crypto-ffi.metadata.json) [ -f "$path" ] && [ ! -L "$path" ] && continue ;;
        *)
            for name in "${names[@]}"; do
                [ "$entry" != "$name" ] || continue 2
            done
            ;;
    esac
    echo "error: upstream/$entry does not belong there (only the pinned checkouts, feed/ with its packages and proton-crypto-ffi.metadata.json do); remove it" >&2
    status=1
done < <(find "$root/upstream" -mindepth 1 -maxdepth 1 -print0; find "$root/upstream/feed" -mindepth 1 -print0 2>/dev/null)

exit $status
