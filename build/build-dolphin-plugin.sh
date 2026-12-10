#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Builds DA Drive's Dolphin plugin (src/DADrive.Dolphin: the marks on the items of the sync folders), reproducibly, and
# tests it. Dolphin loads only compiled plugins, so this is the build's one piece of C++. It is built against an old,
# pinned Debian (Qt and KDE Frameworks as that Debian has them): Qt loads a plugin built against its own version or an
# older one, so the plugin works with every Plasma 6 whose Qt is at least that version.
#
#   build/build-dolphin-plugin.sh <output folder>
#
# In a container (podman), with everything pinned in build/toolchain.lock: the base image by digest, and Debian's
# packages by a date of snapshot.debian.org, fetched over HTTPS only. A builder image is made from those once per pin
# (with network), and only if the packages then installed, each with its version, are those pinned by one hash
# (DOLPHIN_PACKAGES_SHA256); it is run by the ID recorded when it was made (an image of another ID is made again); the
# plugin is then built and tested in it without network. Podman keeps its own store under build/cache, not the user's.

set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
out=${1:?usage: build/build-dolphin-plugin.sh <output folder>}
mkdir -p "$out"
out=$(cd "$out" && pwd)

# shellcheck source=toolchain.lock
. "$root/build/toolchain.lock"

command -v podman >/dev/null || { echo "error: the Dolphin plugin is built with podman, which is not installed" >&2; exit 1; }

# shellcheck source=podman.sh
. "$root/build/podman.sh"
podman_for "$root"
podman_runroot

# The system's certificates, for apt's HTTPS in a base image that has none yet. Never fetched over plain HTTP.
ca=""
for candidate in /etc/ssl/certs/ca-certificates.crt /etc/pki/tls/certs/ca-bundle.crt /etc/ssl/cert.pem; do
    if [ -f "$candidate" ]; then
        ca=$candidate
        break
    fi
done
[ -n "$ca" ] || { echo "error: no CA certificate bundle found for the builder's HTTPS" >&2; exit 1; }

# Each download with a hard limit and a fixed number of attempts (build/retry.sh, mounted for it): apt downloads first,
# then installs without the network. apt-get update must have every list (Error-Mode=any: left to itself it only warns
# when one could not be fetched), and the packages installed must be exactly those pinned.
[ -n "${DOLPHIN_PACKAGES_SHA256:-}" ] || { echo "error: DOLPHIN_PACKAGES_SHA256 is not pinned in build/toolchain.lock" >&2; exit 1; }
setup='set -euo pipefail
rm -f /etc/apt/sources.list.d/debian.sources
echo "deb [check-valid-until=no] https://snapshot.debian.org/archive/debian/'"$DOLPHIN_SNAPSHOT"'/ trixie main" > /etc/apt/sources.list
printf "%s\n" "Acquire::https::CaInfo \"/etc/ssl/certs/dadrive-ca.crt\";" "Acquire::Retries \"3\";" "Acquire::https::Timeout \"60\";" "APT::Install-Recommends \"false\";" > /etc/apt/apt.conf.d/90dadrive
/retry.sh 5 600 apt-get -o APT::Update::Error-Mode=any update -qq
packages="'"$(printf '%s ' $DOLPHIN_PACKAGES)"'"
DEBIAN_FRONTEND=noninteractive /retry.sh 5 900 apt-get install -y -qq --download-only $packages >/dev/null
DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-download $packages >/dev/null
apt-get clean
rm -rf /var/lib/apt/lists/*
list() { dpkg-query -W -f "\${Package} \${Version} \${Architecture}\n" | LC_ALL=C sort; }
installed=$(list | sha256sum | cut -d" " -f1)
if [ "$installed" != "'"$DOLPHIN_PACKAGES_SHA256"'" ]; then
    echo "the packages installed are not those pinned (DOLPHIN_PACKAGES_SHA256 in build/toolchain.lock); they are, with the hash $installed:" >&2
    list >&2
    exit 1
fi'

# Named after what it is made from, the script that makes it (and retry.sh) included.
builder="localhost/dadrive-dolphin-builder:$( { printf '%s\n' "$DOLPHIN_IMAGE" "$setup"; cat "$root/build/retry.sh"; } | sha256sum | cut -c1-16)"
record=$(image_record "dolphin-${builder##*:}")
image=$(recorded_image "$builder" "$record")
if [ -z "$image" ]; then
    "${podman[@]}" image exists "$DOLPHIN_IMAGE" || "$root/build/retry.sh" 5 600 "${podman[@]}" pull -q "$DOLPHIN_IMAGE" >/dev/null
    # label=disable: on an SELinux host (Fedora) the container may not read the system's bundle otherwise, and it is not
    # relabelled for it.
    container=$("${podman[@]}" create --pull=never --security-opt label=disable -v "$ca:/etc/ssl/certs/dadrive-ca.crt:ro" \
        -v "$root/build/retry.sh:/retry.sh:ro" "$DOLPHIN_IMAGE" bash -c "$setup")
    # (podman_attached: an interrupt ends the container, removes it, and ends this script.)
    podman_container=$container
    if ! podman_attached start -a "$container"; then
        "${podman[@]}" rm -f "$container" >/dev/null
        echo "error: the Dolphin plugin's builder could not be made (Debian's snapshot, or the packages it gave)" >&2
        exit 1
    fi
    "${podman[@]}" commit -q "$container" "$builder" >/dev/null
    "${podman[@]}" rm -f "$container" >/dev/null
    image=$("${podman[@]}" image inspect --format '{{.Id}}' "$builder")
    printf '%s\n' "$image" > "$record"
fi

# (podman_run: an interrupt ends the container, and this script.)
podman_run --pull=never --network=none --security-opt label=disable \
    -e SOURCE_DATE_EPOCH="${SOURCE_DATE_EPOCH:-0}" -e TZ=UTC -e LC_ALL=C.UTF-8 \
    -v "$root/src/DADrive.Dolphin:/src:ro" \
    -v "$root/tests/DADrive.App.Tests/Desktop:/standin:ro" \
    -v "$out:/out" \
    "$image" bash /src/build-in-container.sh
