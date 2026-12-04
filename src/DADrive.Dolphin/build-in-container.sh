#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Builds the Dolphin plugin and its test host, and runs the plugin's tests, inside the builder container made by
# build/build-dolphin-plugin.sh (no network). The sources are in /src (read-only), the stand-in service in /standin,
# and the plugin is written to /out. The same inputs give the same file: fixed paths, no dates, a build ID from content.

set -euo pipefail

work=/tmp/dolphin
rm -rf "$work"
mkdir -p "$work"
cp /src/dadrive_overlay.cpp /src/dadrive_overlay.json /src/test/overlay_host.cpp "$work/"
cd "$work"

moc=/usr/lib/qt6/libexec/moc
kio=/usr/include/KF6/KIOCore
flags=(-std=c++20 -O2 -g0 -fPIC -fstack-protector-strong -D_FORTIFY_SOURCE=2 -fvisibility=hidden -fvisibility-inlines-hidden
    -ffile-prefix-map="$work"=. -Wall -Wextra -Werror
    -I"$kio" -I/usr/include/KF6/KIO -I/usr/include/KF6 $(pkg-config --cflags Qt6Core Qt6Network))
links=(-Wl,-z,relro -Wl,-z,now -Wl,--as-needed -Wl,--build-id=sha1 $(pkg-config --libs Qt6Core Qt6Network) -lKF6KIOCore)

"$moc" dadrive_overlay.cpp -o dadrive_overlay.moc
g++ "${flags[@]}" -shared dadrive_overlay.cpp -o dadrive_overlay.so "${links[@]}"
strip --strip-unneeded --remove-section=.comment dadrive_overlay.so

g++ "${flags[@]}" overlay_host.cpp -o overlay_host "${links[@]}"

# The plugin as Dolphin loads it, against a stand-in service: it must pass before it is handed out.
python3 -I /src/test/overlay_test.py "$work/dadrive_overlay.so" "$work/overlay_host" /standin/standin.py

install -m 755 dadrive_overlay.so /out/dadrive_overlay.so
