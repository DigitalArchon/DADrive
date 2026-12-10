# SPDX-License-Identifier: GPL-3.0-or-later
#
# Sourced by build/in-builder.sh, build/build-dolphin-plugin.sh and build/check-appimage.sh: podman as the builds use
# it, with a store of the clone's own and a record of the images made in it.

# Sets store, runroot and podman (the command, as an array) for the clone at $1. The store is under build/cache, not the
# user's, and is hidden from every build (build/in-builder.sh). Podman refuses a long run folder, and its store
# remembers the one it was made with: a short one, the same for a store every time (named after it), and another for
# another store (a second clone's, in build/check-appimage.sh). In the user's own run folder, where no one else can
# make it first; else in /tmp, and then only if it is this user's alone.
podman_for() {
    store="$1/build/cache/containers"
    local name
    name="dadrive-podrun-$(printf '%s' "$store" | sha256sum | cut -c1-12)"
    if [ -n "${XDG_RUNTIME_DIR:-}" ] && [ -d "$XDG_RUNTIME_DIR" ] && [ -O "$XDG_RUNTIME_DIR" ]; then
        runroot="$XDG_RUNTIME_DIR/$name"
    else
        runroot="/tmp/$name-$(id -u)"
    fi
    podman=(podman --root "$store" --runroot "$runroot")
}

# Makes the run folder podman_for named, or checks the one there: a folder (not a link) of this user's, closed to others.
podman_runroot() {
    mkdir -p -m 700 "$runroot"
    if [ -L "$runroot" ] || [ ! -O "$runroot" ] || [ "$(stat -c %a "$runroot")" != 700 ]; then
        echo "error: podman's run folder $runroot is not this user's alone (owner $(stat -c %U "$runroot"), mode $(stat -c %a "$runroot")); remove it" >&2
        exit 1
    fi
}

# The file that records the ID an image was given when a script made it: outside the store and the project, so that
# nothing a build writes can change it. An image is used only while its ID is the recorded one.
image_record() {
    local state="${XDG_STATE_HOME:-$HOME/.local/state}/dadrive-builder"
    mkdir -p "$state"
    printf '%s/%s-%s.id\n' "$state" "$1" "$(printf '%s' "$store" | sha256sum | cut -c1-12)"
}

# Prints the ID of image $1 if it is the one recorded in $2; removes it if it is there and not that one.
recorded_image() {
    local have
    have=$("${podman[@]}" image inspect --format '{{.Id}}' "$1" 2>/dev/null || true)
    if [ -n "$have" ] && [ "$have" != "$(cat "$2" 2>/dev/null || true)" ]; then
        echo "The image $1 is not the one this project's scripts made: making it again, from nothing." >&2
        "${podman[@]}" image rm -f "$1" >/dev/null
        have=""
    fi
    printf '%s' "$have"
}
