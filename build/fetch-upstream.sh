#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Fetches the pinned upstream sources into ./upstream and prepares them for building:
#   - checks out exactly the commit named in build/upstream.lock, and fails on any other;
#   - applies this project's patches from build/patches/<name>-*.patch;
#   - puts the committed Cargo.lock next to the crypto crate, so every Rust dependency
#     is the one already recorded by checksum.
#
# The nuget.config at the project root makes upstream/feed the only source of Proton.*
# packages; it applies to everything under ./upstream as well.
#
# It only fetches and checks out. Building is build/build-upstream.sh.
# Safe to run again: build outputs inside the checkouts are kept.

set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)

# Git's settings on this machine are not read, nor the user's attributes and ignore files (build/git-plain.sh): some
# change files as they are checked out (core.autocrlf, a line-end rule or a filter in ~/.config/git/attributes), and so
# what is built. build/check-upstream.sh compares the checkouts without them too.
# shellcheck source=git-plain.sh
. "$root/build/git-plain.sh"
plain_git
lock="$root/build/upstream.lock"
dest="$root/upstream"

mkdir -p "$dest/feed"

# A patch is named after the checkout it is for; one named after none would never be applied, unseen.
for patch in "$root"/build/patches/*.patch; do
    owner=$(basename "$patch"); owner=${owner%%-[0-9][0-9][0-9][0-9]-*}
    if ! grep -qE "^$owner[[:space:]]" "$lock"; then
        echo "error: $(basename "$patch") is for no checkout in build/upstream.lock" >&2
        exit 1
    fi
done

while read -r name url commit _; do
    case "$name" in '' | '#'*) continue ;; esac

    case "$url" in
        https://*) ;;
        *) echo "error: $name: refusing non-HTTPS url $url" >&2; exit 1 ;;
    esac

    dir="$dest/$name"
    if [ ! -d "$dir/.git" ]; then
        git init --quiet "$dir"
        git -C "$dir" remote add origin "$url"
    fi

    if ! git -C "$dir" cat-file -e "$commit^{commit}" 2>/dev/null; then
        echo "fetching $name at $commit"
        # With a hard limit and a fixed number of attempts (build/retry.sh), and cut off if it stalls for a minute.
        "$root/build/retry.sh" 5 900 git -C "$dir" -c http.lowSpeedLimit=1000 -c http.lowSpeedTime=60 \
            fetch --quiet --depth 1 origin "$commit"
    fi

    # Discards a previously applied patch: changes to tracked files, and files a patch added (untracked, so a plain
    # reset leaves them, and applying that patch again then fails). Build outputs are ignored files and are kept.
    git -C "$dir" checkout --quiet --force --detach "$commit"
    git -C "$dir" reset --quiet --hard "$commit"
    git -C "$dir" clean --quiet --force -d

    actual=$(git -C "$dir" rev-parse HEAD)
    if [ "$actual" != "$commit" ]; then
        echo "error: $name is at $actual, expected $commit" >&2
        exit 1
    fi

    for patch in "$root"/build/patches/"$name"-*.patch; do
        [ -e "$patch" ] || continue
        git -C "$dir" apply --check "$patch"
        git -C "$dir" apply "$patch"
        echo "applied $(basename "$patch")"
    done

    echo "ok $name $commit"
done < "$lock"

cp "$root/build/proton-crypto-ffi.Cargo.lock" "$dest/dotnet-crypto/src/rust/proton-crypto-ffi/Cargo.lock"

echo "upstream sources ready in $dest"
