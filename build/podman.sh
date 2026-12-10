# SPDX-License-Identifier: GPL-3.0-or-later
#
# Sourced by build/in-builder.sh, build/build-dolphin-plugin.sh and build/check-appimage.sh: podman as the builds use
# it, with a store of the clone's own and a record of the images made in it, and containers and image builds that an
# interrupt ends.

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

# Runs a container to its end: podman run --rm with the arguments given, and returns its exit status. An interrupt
# (Ctrl-C), a TERM or a hang-up ends the container and then the script, with the signal's usual status (130, 143, 129).
# Podman alone passes such a signal to the container's first process, which as that process does not get it, or
# (a shell waiting for a compiler) notes it and goes on: the container ran to its end, and the script that started it
# went on to its next step. So the container is killed here, by name, with a fixed limit on every wait: some ten
# seconds for podman to know the container and kill it, ten for podman to go, ten to remove what is left.
podman_run() {
    podman_container="dadrive-$$-$RANDOM"
    podman_attached run --rm --name "$podman_container" "$@"
}

# The same for any podman command that stays attached to the container named in podman_container until it ends
# (start -a, for a container made before).
podman_attached() {
    local status=0
    podman_client=
    trap 'podman_stopped 130' INT
    trap 'podman_stopped 143' TERM
    trap 'podman_stopped 129' HUP
    "${podman[@]}" "$@" &
    podman_client=$!
    wait "$podman_client" || status=$?
    podman_client=
    trap - INT TERM HUP
    return "$status"
}

podman_stopped() {
    trap '' INT TERM HUP
    local i
    if [ -n "$podman_client" ]; then
        local deadline=$((SECONDS + 10))
        until timeout --kill-after=2 5 "${podman[@]}" kill "$podman_container" >/dev/null 2>&1; do
            kill -0 "$podman_client" 2>/dev/null || break
            [ "$SECONDS" -lt "$deadline" ] || break
            sleep 0.5
        done
        for ((i = 0; i < 20; i++)); do
            kill -0 "$podman_client" 2>/dev/null || break
            sleep 0.5
        done
        kill "$podman_client" 2>/dev/null || true
        timeout --kill-after=2 10 "${podman[@]}" rm -f "$podman_container" >/dev/null 2>&1 || true
    fi
    echo "stopped: the container was ended" >&2
    exit "$1"
}

# Makes an image to its end: podman build with the arguments given, and returns its exit status. An interrupt, a TERM
# or a hang-up ends it and then the script, as above. Podman build itself ends at once on such a signal and leaves
# the step it was running (a download, with hours as its limit) going on in the background: so it runs in a session
# of its own, where a Ctrl-C at the terminal does not reach it first, and at a signal everything started under it is
# killed with it.
podman_build() {
    local status=0
    podman_client=
    trap 'podman_build_stopped 130' INT
    trap 'podman_build_stopped 143' TERM
    trap 'podman_build_stopped 129' HUP
    setsid --wait "${podman[@]}" build "$@" &
    podman_client=$!
    wait "$podman_client" || status=$?
    podman_client=
    trap - INT TERM HUP
    return "$status"
}

podman_build_stopped() {
    trap '' INT TERM HUP
    if [ -n "$podman_client" ]; then
        local pids
        pids="$podman_client $(process_tree "$podman_client")"
        # (Let go of first: the shell then says nothing of its end. Killed, not waited for.)
        disown "$podman_client" 2>/dev/null || true
        # shellcheck disable=SC2086 # one process per word
        kill -KILL $pids 2>/dev/null || true
    fi
    echo "stopped: the making of the image was ended" >&2
    exit "$1"
}

# Prints the processes started under process $1, and under those.
process_tree() {
    local child
    for child in $(pgrep -P "$1"); do
        printf '%s ' "$child"
        process_tree "$child"
    done
}
