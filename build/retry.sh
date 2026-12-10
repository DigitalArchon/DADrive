#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Runs a command that uses the network with a hard limit, and again, a fixed number of times, when it fails or runs
# over it. A connection that stalls without failing (apt-get once sat on one for half an hour, its own timeouts never
# firing) is then ended and tried again, rather than waited on for ever. The limit is for one attempt: generous for a
# slow link that works, short beside forever.
#
#   build/retry.sh <attempts> <seconds per attempt> <command> [<argument>...]
#
# Used on this machine by the build scripts, in the builder (as /dadrive/build/retry.sh) and while the builders are
# made (the Containerfile copies it in; build-dolphin-plugin.sh mounts it).

set -uo pipefail

attempts=${1:?usage: retry.sh <attempts> <seconds> <command>...}
limit=${2:?usage: retry.sh <attempts> <seconds> <command>...}
shift 2
[ $# -gt 0 ] || { echo "usage: retry.sh <attempts> <seconds> <command>..." >&2; exit 2; }

for ((attempt = 1; ; attempt++)); do
    timeout --kill-after=30 "$limit" "$@"
    status=$?
    [ "$status" -ne 0 ] || exit 0
    case "$status" in
        124 | 137) why="no end within ${limit}s" ;;
        *) why="exit $status" ;;
    esac
    if [ "$attempt" -ge "$attempts" ]; then
        echo "error: $1 failed $attempts times (the last: $why)" >&2
        exit "$status"
    fi
    echo "note: $1 failed ($why); trying again, $((attempt + 1)) of $attempts" >&2
    sleep $((attempt * 10))
done
