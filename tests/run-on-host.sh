#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Runs the test suite on another machine over ssh, so it can be run on a file system this
# machine does not have (the suite must pass on both ext4 and btrfs).
#
#   tests/run-on-host.sh <ssh-host> [<folder on that host to test in>]
#
# The tests are published with the .NET runtime included, so the other machine needs nothing
# installed. They run in the given folder, or by default next to the copied binaries in the
# remote home directory. Every step has a time limit.

set -euo pipefail

host=${1:?usage: tests/run-on-host.sh <ssh-host> [<remote test folder>]}
remote_test_dir=${2:-}

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
out=$(mktemp -d)
trap 'rm -rf "$out"' EXIT

# The suites: the file layer on its own, Proton's sync engine running on top of it, the secrets store
# (its keyring tests are skipped here; tests/run-keyring-tests.sh runs them on a private keyring), the
# sync service (including the service program itself, published beside them), and the app's screens.
suites=(DADrive.Sync.Linux.Tests DADrive.Sync.EngineTests DADrive.Secrets.Tests DADrive.Core.Tests DADrive.App.Tests)

for suite in "${suites[@]}"; do
    DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 AVALONIA_TELEMETRY_OPTOUT=1 "$root/.dotnet/dotnet" publish \
        "$root/tests/$suite/$suite.csproj" \
        -c Debug -r linux-x64 --self-contained true -o "$out/$suite" -v q -clp:ErrorsOnly
done

DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 "$root/.dotnet/dotnet" publish \
    "$root/src/DADrive.Daemon/DADrive.Daemon.csproj" \
    -c Debug -r linux-x64 --self-contained true -o "$out/daemon" -v q -clp:ErrorsOnly

timeout 300 rsync -a --delete --mkpath -e 'ssh -o ConnectTimeout=10' "$out/" "$host:dadrive-tests/"

# bash is named explicitly: the login shell on the other side may be something else. The test folder
# is written into the script that is sent (an empty argument would not survive the trip through ssh).
{
    printf 'test_dir=%q\n' "$remote_test_dir"
    cat <<'REMOTE'
set -uo pipefail
if [ -n "$test_dir" ]; then export DADRIVE_TEST_DIR=$test_dir; fi
export DADRIVE_DAEMON=$HOME/dadrive-tests/daemon/dadrive-daemon
target=${DADRIVE_TEST_DIR:-$HOME/dadrive-tests}
echo "host: $(uname -n), kernel $(uname -r), file system: $(findmnt -no FSTYPE -T "$target")"
status=0
for suite in "$@"; do
    cd "$HOME/dadrive-tests/$suite" || exit 1
    chmod +x "$suite"
    log=$(mktemp)
    DOTNET_CLI_TELEMETRY_OPTOUT=1 timeout 1500 "./$suite" > "$log" 2>&1 || status=1
    echo "== $suite: $(grep -E '^ +(total|failed|succeeded|duration):' "$log" | tr -s ' \n' ' ')"
    # On failure: which tests, and the start of what the first one said.
    grep -E '^failed ' "$log"
    grep -m1 -A40 -E '^failed ' "$log" | grep -v ' Information ' | cut -c1-240 | tail -n +2 | head -30
    rm -f "$log"
done
exit $status
REMOTE
} | timeout 3200 ssh -o ConnectTimeout=10 "$host" bash -s -- "${suites[@]}"
