#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Downloads into NuGet's package folder every package that the given lock files pin, and those named after --also, so
# that the build that follows can restore without the network. Run in the builder, with the network, by
# build/build-upstream.sh and build/build-appimage.sh before they build without it. Nothing is taken on trust from
# here: the build's restore, in locked mode, checks each package against the hash its lock file holds (and
# build-appimage.sh the runtime packs against build/toolchain.lock).
#
#   build/fetch-packages.sh <packages.lock.json>... [--also <id>/<version>...]
#
# Proton's packages are not downloaded: they are built here, into upstream/feed (see nuget.config).

set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
dotnet="${DADRIVE_DOTNET:-$root/.dotnet/dotnet}"
if [ -z "${DADRIVE_IN_BUILDER:-}" ] || [ "$root" != /dadrive ] || [ ! -f /etc/dadrive-builder ]; then
    echo "error: build/fetch-packages.sh runs in the builder (build/in-builder.sh)" >&2
    exit 1
fi

locks=()
also=()
while [ $# -gt 0 ] && [ "$1" != --also ]; do
    locks+=("$1")
    shift
done
[ $# -eq 0 ] || { shift; also=("$@"); }

# id/version of every package: in a lock file, each package's name opens its entry, and its "resolved" version follows
# (a project's own entry has none).
wanted=$(
    {
        [ "${#locks[@]}" -eq 0 ] || awk '
            /^ *"[^"]+": \{ *$/ { match($0, /"[^"]+"/); name = substr($0, RSTART + 1, RLENGTH - 2) }
            /^ *"resolved": "/ { match($0, /: "[^"]+"/); print name "/" substr($0, RSTART + 3, RLENGTH - 4) }
        ' "${locks[@]}"
        [ "${#also[@]}" -eq 0 ] || printf '%s\n' "${also[@]}"
    } | awk -F/ 'tolower($1) !~ /^proton\./ { print tolower($1) "/" $2 }' | LC_ALL=C sort -u
)
[ -n "$wanted" ] || { echo "error: no packages to fetch in ${locks[*]:-} ${also[*]:-}" >&2; exit 1; }

# A project that only downloads them (PackageDownload: exact versions, nothing resolved), restored with this project's
# sources.
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
{
    echo '<Project Sdk="Microsoft.NET.Sdk">'
    echo '  <PropertyGroup><TargetFramework>net10.0</TargetFramework><NuGetAudit>false</NuGetAudit></PropertyGroup>'
    echo '  <ItemGroup>'
    printf '%s\n' "$wanted" | awk -F/ '
        $1 != id { if (id != "") print "    <PackageDownload Include=\"" id "\" Version=\"" versions "\" />"; id = $1; versions = "" }
        { versions = versions (versions == "" ? "" : ";") "[" $2 "]" }
        END { if (id != "") print "    <PackageDownload Include=\"" id "\" Version=\"" versions "\" />" }'
    echo '  </ItemGroup>'
    echo '</Project>'
} > "$work/fetch.csproj"

# With a hard limit and a fixed number of attempts (build/retry.sh); what an attempt downloaded is kept for the next.
echo "fetching $(printf '%s\n' "$wanted" | wc -l) NuGet packages"
"$root/build/retry.sh" 5 900 "$dotnet" restore "$work/fetch.csproj" --configfile "$root/nuget.config" -v q -nologo
