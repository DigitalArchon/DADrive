#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Looks for published security advisories against the NuGet packages the builds use: those of every project restored
# so far, DA Drive's and Proton's (run it after build/build-upstream.sh and build/build-appimage.sh, or the tests).
# Lists each project's vulnerable packages, those it takes through others included, and exits 1 if there are any.
#
# The release builds do not look (NuGetAudit=false), so that an advisory published after a release cannot stop anyone
# rebuilding it to compare; this is where they are looked for. Runs in the builder, with the network and nothing of
# the project to write, and changes nothing: a package with an advisory is replaced by a change to its pin, as any
# other.
#
#   build/audit-packages.sh

set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
if [ -z "${DADRIVE_IN_BUILDER:-}" ]; then
    exec "$root/build/in-builder.sh" --fetch build/audit-packages.sh "$@"
fi

dotnet="${DADRIVE_DOTNET:-$root/.dotnet/dotnet}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

# global.json (SDK version) is found from the working directory.
cd "$root"

projects=()
while IFS= read -r -d '' assets; do
    for project in "$(dirname "$(dirname "$assets")")"/*.csproj; do
        [ -f "$project" ] && projects+=("$project")
    done
done < <(find "$root/src" "$root/tests" "$root/third-party" "$root/upstream" -path '*/obj/project.assets.json' -print0 | LC_ALL=C sort -z)
[ "${#projects[@]}" -gt 0 ] || { echo "error: no project has been restored yet: build first" >&2; exit 1; }

found=0
for project in "${projects[@]}"; do
    # As restored (--no-restore: a restore here would not have the build's settings).
    if ! report=$("$root/build/retry.sh" 3 600 "$dotnet" list "$project" package --vulnerable --include-transitive --no-restore 2>&1); then
        echo "error: could not look at ${project#"$root/"}:" >&2
        printf '%s\n' "$report" >&2
        exit 1
    fi
    if command grep -q 'has the following vulnerable packages' <<<"$report"; then
        found=1
        printf '%s\n' "$report"
    fi
done

if [ "$found" = 1 ]; then
    echo "advisories found (above); the build itself does not stop for them" >&2
    exit 1
fi
echo "no advisories against the packages of ${#projects[@]} projects"
