#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Fetches the pinned upstream sources into ./upstream and prepares them for building:
#   - checks out exactly the commit named in build/upstream.lock, and fails on any other;
#   - applies this project's patches from build/patches/<name>-*.patch;
#   - puts the committed Cargo.lock next to the crypto crate, so every Rust dependency
#     is the one already recorded by checksum;
#   - writes upstream/NuGet.Config so that Proton.* packages can only come from the
#     local folder they are built into, never from a public feed.
#
# It only fetches and checks out. Building is build/build-upstream.sh.
# Safe to run again: build outputs inside the checkouts are kept.

set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
lock="$root/build/upstream.lock"
dest="$root/upstream"

mkdir -p "$dest/feed"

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
        git -C "$dir" fetch --quiet --depth 1 origin "$commit"
    fi

    # Discards changes to tracked files (a previously applied patch), keeps build outputs.
    git -C "$dir" checkout --quiet --detach "$commit"
    git -C "$dir" reset --quiet --hard "$commit"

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

cat > "$dest/NuGet.Config" <<'EOF'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="Proton" value="feed" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="Proton">
      <package pattern="Proton.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
EOF

echo "upstream sources ready in $dest"
