#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Runs fanprobe against a scratch directory and performs a fixed set of file
# operations, so the output shows what the kernel reports for each one.
#
# Usage: run-probe.sh <fanprobe-binary> <scratch-parent-dir>
# The scratch parent decides which filesystem is tested.

set -euo pipefail

probe=$(realpath "$1")
parent=$2

root=$(mktemp -d "$parent/fanprobe.XXXXXX")
trap 'rm -rf "$root"' EXIT

mkdir "$root/a" "$root/b"
echo seed > "$root/a/existing.txt"

echo "# filesystem: $(findmnt -no FSTYPE -T "$root")  kernel: $(uname -r)"

fifo=$(mktemp -u "$parent/fanprobe-fifo.XXXXXX")
mkfifo "$fifo"
"$probe" "$root" "$root/a" "$root/b" < "$fifo" &
pid=$!
exec 3> "$fifo"
rm -f "$fifo"
sleep 0.5

step() {
    echo "## $*"
    sleep 0.2
}

step "create file a/new.txt";            echo one > "$root/a/new.txt"
step "handle of a/new.txt (for comparison with the events above)"
stat -c 'STAT a/new.txt ino=%i' "$root/a/new.txt"
step "append to a/new.txt";              echo two >> "$root/a/new.txt"
step "rename a/new.txt -> a/renamed.txt"; mv "$root/a/new.txt" "$root/a/renamed.txt"
step "move a/renamed.txt -> b/moved.txt"; mv "$root/a/renamed.txt" "$root/b/moved.txt"
step "delete b/moved.txt";               rm "$root/b/moved.txt"
step "replace a/existing.txt by rename-over (how editors save)"
echo replacement > "$root/a/.tmp"; mv "$root/a/.tmp" "$root/a/existing.txt"
step "mkdir a/sub";                      mkdir "$root/a/sub"
step "create a/sub/inner.txt (a/sub is NOT marked: expect no event)"
echo x > "$root/a/sub/inner.txt"
step "move dir a/sub -> b/sub";          mv "$root/a/sub" "$root/b/sub"
step "rm -r b/sub";                      rm -r "$root/b/sub"
step "inode reuse: create, delete, create again in a/"
echo 1 > "$root/a/reuse1.txt"; stat -c 'STAT reuse1 ino=%i' "$root/a/reuse1.txt"; rm "$root/a/reuse1.txt"
echo 2 > "$root/a/reuse2.txt"; stat -c 'STAT reuse2 ino=%i' "$root/a/reuse2.txt"
step "done"

exec 3>&-
wait "$pid"
