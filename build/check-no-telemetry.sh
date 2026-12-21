#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Fails if a folder (what goes into the AppImage, or an AppImage unpacked) holds a telemetry or crash-reporting library,
# or programs' settings that name one: Sentry (Proton's engine is built with it), Application Insights, OpenTelemetry,
# or any .NET library with "Telemetry" in its name. DA Drive sends no telemetry and no crash reports (TECHNICAL.md,
# "No telemetry"), and carries no code that could. Run by build/build-appimage.sh on every image before it is made, so
# that no build of it gets out (build/check-appimage.sh's two included), and by check-appimage.sh on the image it built.
#
#   build/check-no-telemetry.sh FOLDER

set -euo pipefail

folder=${1:?usage: build/check-no-telemetry.sh FOLDER}
[ -d "$folder" ] || { echo "error: $folder is not a folder" >&2; exit 2; }
cd "$folder"

# By name, whatever the case: libraries, native ones, and folders of them.
found=$(find . \( -iname '*sentry*' -o -iname '*applicationinsights*' -o -iname '*opentelemetry*' -o -iname '*telemetry*.dll' \) -print | LC_ALL=C sort)

# The .NET programs' lists of what they load, and their runtime settings (Sentry's build files put
# Sentry.Native.IsEnabled there). A file that cannot be read stops the check, rather than passing as naming nothing.
while IFS= read -r -d '' list; do
    status=0
    LC_ALL=C command grep -qiE 'sentry|applicationinsights|opentelemetry' "$list" || status=$?
    case $status in
        0) found+="${found:+$'\n'}$list (names one)" ;;
        1) ;;
        *) echo "error: could not read $folder/$list" >&2; exit 2 ;;
    esac
done < <(find . \( -name '*.deps.json' -o -name '*.runtimeconfig.json' \) -print0 | LC_ALL=C sort -z)

if [ -n "$found" ]; then
    echo "error: telemetry or crash reporting in $folder:" >&2
    sed 's/^/  /' <<<"$found" >&2
    exit 1
fi
