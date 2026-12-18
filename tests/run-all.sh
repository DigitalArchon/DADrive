#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Runs the whole test suite, on this machine and on others over ssh, with as little waiting as it can:
#   - the tests are built once (published with the .NET runtime included, so no machine needs anything installed)
#     and the same binaries run everywhere;
#   - every machine runs at the same time as the others;
#   - on each machine the suites run side by side, with concurrent classes inside each suite.
# The tests spend nearly all their time waiting on the sync engine's own timers, not computing, so a machine is
# barely loaded by all of them together.
#
#   tests/run-all.sh [options] [<where>...]
#
#   <where>             "here" (this machine), or an ssh host. Default: here. The suite must pass on both ext4 and
#                       btrfs: name a machine of each, e.g.  tests/run-all.sh here my-btrfs-host
#   --serial            one suite after another on each machine (to tell a real failure from one caused by load)
#   --suite <name>      only this suite (may be given several times), e.g. --suite DADrive.Core.Tests
#   --test-dir <dir>    where the tests make their files on a remote machine (default: next to the copied binaries)
#   --slowest <n>       how many of the slowest test classes and tests to list for each suite (default 5; 0 for none)
#
# Every step has a time limit. The exit status is 0 only if every suite passed everywhere.

set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)

# The suites: the file layer on its own, Proton's sync engine running on top of it, the secrets store (its keyring
# tests are skipped here; tests/run-keyring-tests.sh runs them on a private keyring), the sync service (including the
# service program itself, published beside them), and the app's screens.
all_suites=(DADrive.Sync.Linux.Tests DADrive.Sync.EngineTests DADrive.Secrets.Tests DADrive.Core.Tests DADrive.App.Tests)

serial=false
slowest=5
remote_test_dir=
suites=()
places=()
while [ $# -gt 0 ]; do
    case $1 in
        --serial) serial=true ;;
        --suite) suites+=("${2:?--suite needs a name}"); shift ;;
        --test-dir) remote_test_dir=${2:?--test-dir needs a folder}; shift ;;
        --slowest) slowest=${2:?--slowest needs a number}; shift ;;
        -*) echo "unknown option: $1" >&2; exit 2 ;;
        *) places+=("$1") ;;
    esac
    shift
done
[ ${#suites[@]} -gt 0 ] || suites=("${all_suites[@]}")
[ ${#places[@]} -gt 0 ] || places=(here)

out=$(mktemp -d)
trap 'rm -rf "$out"' EXIT
started=$(date +%s)

# Proton's sources must be exactly the pinned commits with this project's patches: tests of anything else say nothing
# about what is built from them.
"$root/build/check-upstream.sh"

# Built once, for everywhere.
for suite in "${suites[@]}"; do
    DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 AVALONIA_TELEMETRY_OPTOUT=1 "$root/.dotnet/dotnet" publish \
        "$root/tests/$suite/$suite.csproj" \
        -c Debug -r linux-x64 --self-contained true -o "$out/bin/$suite" -v q -clp:ErrorsOnly
done

DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 "$root/.dotnet/dotnet" publish \
    "$root/src/DADrive.Daemon/DADrive.Daemon.csproj" \
    -c Debug -r linux-x64 --self-contained true -o "$out/bin/daemon" -v q -clp:ErrorsOnly

# The app's own program, for the test that runs "dadrive decrypt" as a terminal does.
DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 AVALONIA_TELEMETRY_OPTOUT=1 "$root/.dotnet/dotnet" publish \
    "$root/src/DADrive.App/DADrive.App.csproj" \
    -c Debug -r linux-x64 --self-contained true -o "$out/bin/app" -v q -clp:ErrorsOnly

echo "built in $(( $(date +%s) - started )) s; running on: ${places[*]}"

# What runs on each machine: $1 is the folder the binaries are in, the rest are the suites. The settings come first,
# written into the script that is sent (an empty argument would not survive the trip through ssh).
read -r -d '' steps <<'STEPS' || true
set -uo pipefail
bin=$1
shift
if [ -n "$test_dir" ]; then export DADRIVE_TEST_DIR=$test_dir; fi
export DADRIVE_DAEMON=$bin/daemon/dadrive-daemon DADRIVE_APP=$bin/app/dadrive DOTNET_CLI_TELEMETRY_OPTOUT=1 AVALONIA_TELEMETRY_OPTOUT=1 LC_ALL=C
target=${DADRIVE_TEST_DIR:-$bin}
echo "host: $(uname -n), kernel $(uname -r), $(nproc) CPUs, file system: $(findmnt -no FSTYPE -T "$target")"
results=$(mktemp -d)
begun=$(date +%s)

run_suite() {
    local suite=$1 at
    at=$(date +%s)
    cd "$bin/$suite" || return 1
    chmod +x "$suite"
    local threads=unlimited
    # Core classes each run several sync engines and real cryptography: all of them at once (hundreds) starved even
    # the daemon answering a local IPC request on a four-CPU VM. They still mostly wait, so twice as many as there
    # are CPUs run at once (a cap of one per CPU made a run take over 25 minutes).
    if [[ $suite == DADrive.Core.Tests ]]; then
        threads=$(( $(nproc) * 2 ))
    fi
    # A last-resort limit for the whole suite, beside the tests' own bounded waits.
    # A test running more than five minutes is named in the log as it goes (no test should take that long): a suite cut
    # off at its limit then says which test it was waiting for.
    timeout 1500 "./$suite" --max-threads "$threads" --long-running 300 --xunit-diagnostics on --no-progress --no-ansi \
        --report-xunit --report-xunit-filename "$suite.xml" --results-directory "$results" > "$results/$suite.log" 2>&1
    echo $? > "$results/$suite.status"
    echo $(( $(date +%s) - at )) > "$results/$suite.seconds"
}

for suite in "$@"; do
    if $serial; then run_suite "$suite"; else run_suite "$suite" & fi
done
wait

status=0
for suite in "$@"; do
    log=$results/$suite.log
    [ "$(cat "$results/$suite.status" 2>/dev/null)" = 0 ] || status=1
    echo "== $suite ($(cat "$results/$suite.seconds" 2>/dev/null) s): $(grep -E '^ +(total|failed|succeeded|skipped):' "$log" | tr -s ' \n' ' ')"
    # On failure: which tests, and the start of what each said; and any test still running after five minutes.
    # A test's line can follow another program's message on the same line (a test's own "ln: failed to create hard
    # link" without its line end): found wherever it starts, or a failure was counted and never named.
    grep -oE 'failed DADrive\..*' "$log"
    grep -F '[Long Running Test]' "$log" | awk -F"'" '{ last[$2] = $0 } END { for (t in last) print "   " last[t] }' | cut -c1-240 | head -20
    # What each failure said, from the results file: in the log, the messages of two tests that failed together are
    # mixed, and one of them was lost (the full run of 18 December).
    if [ -f "$results/$suite.xml" ] && command -v python3 >/dev/null; then
        python3 - "$results/$suite.xml" <<'FAILURES' || true
import sys
import xml.etree.ElementTree as ET
for test in ET.parse(sys.argv[1]).iter("test"):
    if test.get("result") == "Fail":
        print("   " + (test.get("name") or "?")[:300])
        said = [line for line in (test.findtext("failure/message") or "").splitlines() if " Information " not in line]
        for line in said[:12]:
            print("     " + line[:2000])
FAILURES
    else
        grep -m1 -A40 -E 'failed DADrive\.' "$log" | grep -v ' Information ' | cut -c1-240 | tail -n +2 | head -30
    fi
    if [ "$slowest" -gt 0 ] && [ -f "$results/$suite.xml" ]; then
        # A class's tests run one after another, so the slowest class is how long the suite takes at best.
        grep -o '<collection [^>]*' "$results/$suite.xml" \
            | sed -E 's/.*name="Test collection for ([^" ]*)[^"]*".* time="([0-9.]*)".*/\2 \1/; t; s/.*name="([^"]*)".* time="([0-9.]*)".*/\2 \1/' \
            | sort -rn | head -n "$slowest" | awk '{ printf "   class %7.1f s  %s\n", $1, $2 }'
        grep -o '<test [^>]*' "$results/$suite.xml" \
            | sed -E 's/.*name="([^"]*)".* time="([0-9.]*)".*/\2 \1/' \
            | sort -rn | head -n "$slowest" | awk '{ t = $1; $1 = ""; printf "   test  %7.1f s %s\n", t, $0 }' | cut -c1-200
    fi
done
echo "all suites: $(( $(date +%s) - begun )) s"
rm -rf "$results"
exit $status
STEPS

settings=$(printf 'test_dir=%q\nserial=%q\nslowest=%q\n' "$remote_test_dir" "$serial" "$slowest")

# The logs a test keeps of a wait that timed out (in "wait-timeouts", beside its binary) are brought to
# TestResults/wait-timeouts/<machine>/<when>/, in a folder git ignores. Where they are kept, the next run clears them:
# a failure that does not come again when it is looked for was then left with nothing to read (three such on
# 15 December 2026, each found only by reading the code).
keep_wait_logs() {
    local machine=$1 from=$2 kept
    kept=$root/TestResults/wait-timeouts/$machine/$run_stamp
    mkdir -p "$kept"
    timeout 120 rsync -a --prune-empty-dirs --include='*/' --include='wait-timeouts/***' --exclude='*' -e 'ssh -o ConnectTimeout=10' "$from" "$kept/" 2>/dev/null || true
    if [ -n "$(find "$kept" -type f -print -quit 2>/dev/null)" ]; then
        echo "logs of waits that timed out: $kept"
    else
        rm -rf "$kept"
        rmdir --ignore-fail-on-non-empty "$root/TestResults/wait-timeouts/$machine" "$root/TestResults/wait-timeouts" 2>/dev/null || true
    fi
}
run_stamp=$(date +%Y%m%d-%H%M%S)

run_here() {
    # Real files on the project's own file system (a RAM disk will not do), in a folder git ignores.
    local place=$root/TestResults/run-all status
    rm -rf "$place"
    mkdir -p "$place"
    cp -r "$out/bin/." "$place/"
    { printf 'test_dir=\nserial=%q\nslowest=%q\n' "$serial" "$slowest"; echo "$steps"; } | timeout 3200 bash -s -- "$place" "${suites[@]}" && status=0 || status=$?
    keep_wait_logs here "$place/"

    return $status
}

run_there() {
    local host=$1 status
    # Rebuilt packages can contain different DLLs with the same size and reproducible timestamp.
    timeout 600 rsync -a --checksum --delete --mkpath -e 'ssh -o ConnectTimeout=10' "$out/bin/" "$host:dadrive-tests/" || return 1
    # bash is named explicitly: the login shell on the other side may be something else.
    { echo "$settings"; echo 'set -- "$HOME/dadrive-tests" "$@"'; echo "$steps"; } \
        | timeout 3200 ssh -o ConnectTimeout=10 "$host" bash -s -- "${suites[@]}" && status=0 || status=$?
    keep_wait_logs "$host" "$host:dadrive-tests/"

    return $status
}

# Every machine at once; what each says is shown whole when it is done, in the order given.
failed=0
pids=()
for i in "${!places[@]}"; do
    place=${places[$i]}
    if [ "$place" = here ]; then run_here > "$out/$i.txt" 2>&1 & else run_there "$place" > "$out/$i.txt" 2>&1 & fi
    pids+=($!)
done

for i in "${!places[@]}"; do
    wait "${pids[$i]}" || failed=1
    echo
    echo "=== ${places[$i]}"
    cat "$out/$i.txt"
done

echo
echo "whole run: $(( $(date +%s) - started )) s"
exit $failed
