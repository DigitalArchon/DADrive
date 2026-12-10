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
# An interrupt (Ctrl-C), a TERM or a hang-up ends it: the signal is passed on to the command, which is given half a
# minute to go (then killed), no further attempt is made, and the exit status is the signal's usual one (130, 143,
# 129). The command's input is empty.
#
# Used on this machine by the build scripts, in the builder (as /dadrive/build/retry.sh) and while the builders are
# made (the Containerfile copies it in; build-dolphin-plugin.sh mounts it).

set -uo pipefail

attempts=${1:?usage: retry.sh <attempts> <seconds> <command>...}
limit=${2:?usage: retry.sh <attempts> <seconds> <command>...}
shift 2
[ $# -gt 0 ] || { echo "usage: retry.sh <attempts> <seconds> <command>..." >&2; exit 2; }

# timeout puts the command in a process group of its own, which a Ctrl-C at the terminal does not reach, and a signal
# to this script alone would leave timeout and the command running. So the command runs in the background, this script
# waits for it, and a signal is passed on: timeout sends it to the command and its group, and kills them 30 seconds
# later if they are still there. Then this script waits for timeout to go, a little longer than that at most.
child=
stopped() {
    trap '' INT TERM HUP
    if [ -n "$child" ]; then
        kill -s "$1" "$child" 2>/dev/null
        for ((i = 0; i < 80; i++)); do
            kill -0 "$child" 2>/dev/null || break
            sleep 0.5
        done
    fi
    exit "$2"
}
trap 'stopped INT 130' INT
trap 'stopped TERM 143' TERM
trap 'stopped HUP 129' HUP

# Waits for the background command; a signal ends the wait at once, and stopped() the script.
run() {
    "$@" &
    child=$!
    wait "$child"
    status=$?
    child=
}

for ((attempt = 1; ; attempt++)); do
    run timeout --kill-after=30 "$limit" "$@"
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
    run sleep $((attempt * 10))
done
