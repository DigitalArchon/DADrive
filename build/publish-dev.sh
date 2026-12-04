#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Publishes the app and the sync service, each with the .NET runtime included, into
#   <out>/app/dadrive           the window app
#   <out>/daemon/dadrive-daemon the sync service
# They are kept apart because they use different versions of some of the same libraries.
#
# For trying DA Drive out and for the tests; the reproducible AppImage is built by build/build-appimage.sh.
#
#   build/publish-dev.sh <out>

set -euo pipefail

out=${1:?usage: build/publish-dev.sh <output folder>}
root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 AVALONIA_TELEMETRY_OPTOUT=1

# Proton's sources must be exactly the pinned commits with this project's patches: never build a security fix's absence.
"$root/build/check-upstream.sh"

rm -rf "$out/app" "$out/daemon"
"$root/.dotnet/dotnet" publish "$root/src/DADrive.App/DADrive.App.csproj" -c Release -r linux-x64 --self-contained true -o "$out/app" -v q -clp:ErrorsOnly
"$root/.dotnet/dotnet" publish "$root/src/DADrive.Daemon/DADrive.Daemon.csproj" -c Release -r linux-x64 --self-contained true -o "$out/daemon" -v q -clp:ErrorsOnly

echo "published to $out (app $(du -sh "$out/app" | cut -f1), service $(du -sh "$out/daemon" | cut -f1))"
