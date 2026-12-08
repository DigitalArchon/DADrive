#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Runs the keyring tests against a keyring made for the purpose, never the user's own:
#   1. a private D-Bus session with its own GNOME Keyring daemon, in a temporary home folder;
#   2. a session bus address that leads to a socket which accepts and never answers, to check
#      that a keyring that hangs is given up on in time.
#
#   tests/run-keyring-tests.sh             on this machine
#   tests/run-keyring-tests.sh <ssh-host>  on another machine (the tests are copied there with the
#                                          .NET runtime included)
#
# Needs dbus-run-session and gnome-keyring-daemon where the tests run. Every step has a time limit.

set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
project="$root/tests/DADrive.Secrets.Tests/DADrive.Secrets.Tests.csproj"
host=${1:-}

# What runs where the tests are: $1 is the test program.
read -r -d '' steps <<'STEPS' || true
set -uo pipefail
exe=$1
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
status=0

echo "== private keyring ($(uname -n))"
mkdir -p "$work/home" "$work/run"
chmod 700 "$work/run"
# No display, so no keyring prompt can appear on anyone's screen; no gvfs, so nothing is mounted under the
# temporary folder.
env -u DISPLAY -u WAYLAND_DISPLAY GIO_USE_VFS=local \
    OUTER_BUS="${DBUS_SESSION_BUS_ADDRESS:-none}" HOME="$work/home" XDG_DATA_HOME="$work/home/.local/share" XDG_RUNTIME_DIR="$work/run" \
    timeout 300 dbus-run-session -- bash -c '
        set -e
        # Refuse to go on unless this really is a bus of its own: the tests write to whatever keyring answers.
        if [ -z "${DBUS_SESSION_BUS_ADDRESS:-}" ] || [ "$DBUS_SESSION_BUS_ADDRESS" = "$OUTER_BUS" ]; then
            echo "not on a private session bus; stopping" >&2
            exit 1
        fi
        # The throwaway keyring is created with this password and unlocked at once.
        printf "dadrive-test" | gnome-keyring-daemon --unlock --components=secrets >/dev/null
        DADRIVE_TEST_PRIVATE_KEYRING=1 "$1" --filter-class "*KeyringSecretStoreTests" 2>&1 | grep -v "^\[+" | grep -v "^$" | tail -15
        exit "${PIPESTATUS[0]}"
    ' _ "$exe" || status=1

echo "== keyring that never answers"
env -u DBUS_SESSION_BUS_ADDRESS \
    DBUS_SESSION_BUS_ADDRESS="unix:path=$work/silent.sock" DADRIVE_TEST_HANGING_BUS_SOCKET="$work/silent.sock" \
    timeout 120 "$exe" --filter-class "*KeyringSecretStoreTests" 2>&1 | grep -v "^\[+" | grep -v "^$" | tail -15
[ "${PIPESTATUS[0]}" -eq 0 ] || status=1

exit $status
STEPS

export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 AVALONIA_TELEMETRY_OPTOUT=1

if [ -z "$host" ]; then
    "$root/.dotnet/dotnet" build "$project" -v q -clp:ErrorsOnly
    export DOTNET_ROOT="$root/.dotnet"
    bash -c "$steps" _ "$root/tests/DADrive.Secrets.Tests/bin/Debug/net10.0/linux-x64/DADrive.Secrets.Tests"
else
    out=$(mktemp -d)
    trap 'rm -rf "$out"' EXIT
    "$root/.dotnet/dotnet" publish "$project" -c Debug -r linux-x64 --self-contained true -o "$out" -v q -clp:ErrorsOnly
    timeout 300 rsync -a --checksum --delete --mkpath -e 'ssh -o ConnectTimeout=10' "$out/" "$host:dadrive-tests/DADrive.Secrets.Tests/"
    # bash is named explicitly: the login shell on the other side may be something else.
    printf '%s\n' "$steps" | timeout 600 ssh -o ConnectTimeout=10 "$host" \
        bash -s -- '"$HOME/dadrive-tests/DADrive.Secrets.Tests/DADrive.Secrets.Tests"'
fi
