#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Runs the test suite on another machine over ssh. Kept for its name: tests/run-all.sh does the work, and takes
# several machines at once (and this one, as "here").
#
#   tests/run-on-host.sh <ssh-host> [<folder on that host to test in>]

set -euo pipefail

host=${1:?usage: tests/run-on-host.sh <ssh-host> [<remote test folder>]}
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)

if [ -n "${2:-}" ]; then
    exec "$here/run-all.sh" --test-dir "$2" "$host"
fi

exec "$here/run-all.sh" "$host"
