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

DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 "$root/.dotnet/dotnet" publish \
    "$root/tests/Stowage.Sync.Linux.Tests/Stowage.Sync.Linux.Tests.csproj" \
    -c Debug -r linux-x64 --self-contained true -o "$out" -v q -clp:ErrorsOnly

timeout 180 rsync -a --delete -e 'ssh -o ConnectTimeout=10' "$out/" "$host:stowage-tests/"

# bash is named explicitly: the login shell on the other side may be something else.
timeout 600 ssh -o ConnectTimeout=10 "$host" bash -s -- "$remote_test_dir" <<'REMOTE'
set -euo pipefail
cd "$HOME/stowage-tests"
if [ -n "${1:-}" ]; then export STOWAGE_TEST_DIR=$1; fi
target=${STOWAGE_TEST_DIR:-$PWD}
echo "host: $(uname -n), kernel $(uname -r), file system: $(findmnt -no FSTYPE -T "$target")"
chmod +x Stowage.Sync.Linux.Tests
DOTNET_CLI_TELEMETRY_OPTOUT=1 timeout 540 ./Stowage.Sync.Linux.Tests 2>&1 | grep -v '^\[+' | grep -v '^$' | tail -60
REMOTE
