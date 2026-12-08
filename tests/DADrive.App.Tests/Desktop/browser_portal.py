# SPDX-License-Identifier: GPL-3.0-or-later
"""A private test portal checks its caller before and after the link enters process memory."""
import os
from pathlib import Path
import subprocess
import sys

try:
    import dbus
    import dbus.service
    from dbus.mainloop.glib import DBusGMainLoop
    from gi.repository import GLib
except ImportError:
    sys.exit(77)

DBusGMainLoop(set_as_default=True)
bus = dbus.SessionBus()
name = dbus.service.BusName("org.freedesktop.portal.Desktop", bus)
uri = "https://example.invalid/#synthetic-check"
seen = []


class Request(dbus.service.Object):
    @dbus.service.signal("org.freedesktop.portal.Request", signature="ua{sv}")
    def Response(self, code, results):
        pass


class Portal(dbus.service.Object):
    @dbus.service.method("org.freedesktop.portal.Settings", in_signature="as", out_signature="a{sa{sv}}")
    def ReadAll(self, namespaces):
        os.readlink(f"/proc/{child.pid}/root")
        seen.append("identified")
        return {}

    @dbus.service.method("org.freedesktop.portal.OpenURI", in_signature="ssa{sv}", out_signature="o", sender_keyword="sender")
    def OpenURI(self, parent, url, options, sender):
        assert str(url) == uri
        assert uri.encode() not in Path(f"/proc/{child.pid}/cmdline").read_bytes()
        caps = int(next(line.split()[1] for line in Path("/proc/self/status").read_text().splitlines()
                        if line.startswith("CapEff:")), 16)
        if not caps & (1 << 19):  # CAP_SYS_PTRACE can inspect a protected child.
            try:
                os.readlink(f"/proc/{child.pid}/root")
            except PermissionError:
                pass
            else:
                raise AssertionError("Portal could still inspect the helper when it received the URL")
        seen.append("opened")
        path = "/org/freedesktop/portal/desktop/request/" + sender[1:].replace(".", "_") + "/" + options["handle_token"]
        self.request = Request(bus, path)

        def accept():
            self.request.Response(0, {})
            seen.append("confirmed")
            return False

        # A browser chooser can take longer than the five-second timeout for an unresponsive bus.
        GLib.timeout_add(6500, accept)
        return path


portal = Portal(name, "/org/freedesktop/portal/desktop")
child = subprocess.Popen([sys.argv[1], "--open-browser-portal"], stdin=subprocess.PIPE)
child.stdin.write(uri.encode() + b"\n")
child.stdin.close()
loop = GLib.MainLoop()


def finished(pid, status):
    loop.quit()
    child.returncode = os.waitstatus_to_exitcode(status)


GLib.child_watch_add(GLib.PRIORITY_DEFAULT, child.pid, finished)
loop.run()
assert child.returncode == 0 and seen == ["identified", "opened", "confirmed"], (child.returncode, seen)
