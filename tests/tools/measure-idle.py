#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""Measure a published Linux daemon, optionally with its background tray, on the test Drive.

Needs Python 3. The optional tray test also uses dbus-daemon, dbus-python and PyGObject.
The profile, socket and tray host are private. No desktop session or Proton credentials are used.
"""
import argparse
from contextlib import ExitStack
import json
import os
from pathlib import Path
import socket
import subprocess
import threading
import time
from tempfile import TemporaryDirectory


def sample(pid):
    proc = Path("/proc") / str(pid)
    status = {line.split(":")[0]: int(line.split()[1])
              for line in (proc / "status").read_text().splitlines()
              if line.startswith(("RssAnon:", "VmRSS:", "Threads:"))}
    ticks = (proc / "stat").read_text().rsplit(")", 1)[1].split()
    status["cpuSeconds"] = sum(map(int, ticks[11:13])) / os.sysconf("SC_CLK_TCK")
    return status


def stop(child):
    child.terminate()
    try:
        child.wait(timeout=10)
    except subprocess.TimeoutExpired:
        child.kill()
        child.wait(timeout=5)


def tray_host(stack, address):
    import dbus.service
    from dbus.mainloop.glib import DBusGMainLoop
    from gi.repository import GLib

    ready = threading.Event()

    class Watcher(dbus.service.Object):
        @dbus.service.method("org.freedesktop.DBus.Properties", in_signature="ss", out_signature="v")
        def Get(self, interface, prop):
            return dbus.Boolean(prop == "IsStatusNotifierHostRegistered")

        @dbus.service.method("org.kde.StatusNotifierWatcher", in_signature="s", out_signature="")
        def RegisterStatusNotifierItem(self, item):
            ready.set()

    bus = dbus.bus.BusConnection(address, mainloop=DBusGMainLoop())
    stack.callback(bus.close)
    name = dbus.service.BusName("org.kde.StatusNotifierWatcher", bus=bus)
    watcher = Watcher(name, "/StatusNotifierWatcher")
    stack.callback(watcher.remove_from_connection)
    loop = GLib.MainLoop()
    thread = threading.Thread(target=loop.run, daemon=True)
    thread.start()
    stack.callback(thread.join, 2)
    stack.callback(loop.quit)
    return ready


def run(args):
    with TemporaryDirectory(prefix="da-idle-", dir="/tmp") as tmp, ExitStack() as stack:
        home = Path(tmp)
        env = dict(PATH=os.environ["PATH"], HOME=tmp, MALLOC_ARENA_MAX="2", DADRIVE_BACKEND="test",
                   DBUS_SESSION_BUS_ADDRESS="unix:path=" + tmp + "/no-bus", LANG="C.UTF-8")
        for part in ("CONFIG_HOME", "DATA_HOME", "CACHE_HOME", "STATE_HOME", "RUNTIME_DIR"):
            directory = home / part
            directory.mkdir(mode=0o700)
            env["XDG_" + part] = str(directory)

        children = []

        def start(*command, **overrides):
            child = subprocess.Popen(command, cwd=home, env={**env, **overrides})
            stack.callback(stop, child)
            children.append(child)
            return child

        def until(check, timeout, description):
            deadline = time.monotonic() + timeout
            while not check():
                if time.monotonic() >= deadline or any(c.poll() is not None for c in children):
                    raise RuntimeError("Did not reach " + description)
                time.sleep(.25)

        endpoint = home / "RUNTIME_DIR/dadrive-test/daemon.sock"
        daemon = start(args.daemon.resolve())
        until(endpoint.exists, 15, "daemon startup")
        sock = stack.enter_context(socket.socket(socket.AF_UNIX))
        sock.settimeout(20)
        sock.connect(str(endpoint))
        stream = stack.enter_context(sock.makefile("rb"))
        request = 0

        def call(method, params=None):
            nonlocal request
            request += 1
            sock.sendall((json.dumps(dict(method=method, id=request, params=params)) + "\n").encode())
            deadline = time.monotonic() + 25
            while time.monotonic() < deadline:
                msg = json.loads(stream.readline(16777216))
                if msg.get("id") == request:
                    if msg.get("error"):
                        raise RuntimeError(method + ": " + str(msg["error"]))
                    return msg.get("result")
            raise TimeoutError(method)

        processes = {"daemon": daemon}
        if args.tray:
            bus = home / "bus"
            address = "unix:path=" + str(bus)
            # No service directories. In particular there is no portal or keyring activation.
            config = home / "bus.conf"
            config.write_text(f"""<busconfig>
                <type>session</type><listen>{address}</listen><auth>EXTERNAL</auth>
                <policy context="default">
                    <allow user="*"/><allow own="*"/><allow send_destination="*"/><allow receive_sender="*"/>
                </policy>
            </busconfig>""")
            start("dbus-daemon", "--nofork", "--config-file=" + str(config))
            until(bus.exists, 5, "private bus startup")
            ready = tray_host(stack, address)
            # The command checks for a desktop before starting. The tray uses only D-Bus.
            processes["tray"] = start(args.tray.resolve(), "--tray", WAYLAND_DISPLAY="test-only",
                                      DBUS_SESSION_BUS_ADDRESS=address, DADRIVE_DAEMON=str(args.daemon.resolve()))
            until(ready.is_set, 15, "tray registration")

        def measure():
            return {key: sample(proc.pid) for key, proc in processes.items()}

        def emit(stage, **values):
            print(json.dumps(dict(stage=stage, **values)), flush=True)

        def quiet(stage):
            before = call("memoryInfo")
            base = measure()
            started = time.monotonic()
            peak = sum(row["RssAnon"] for row in base.values())
            elapsed = 0
            while elapsed < args.seconds:
                time.sleep(1)
                data = measure()
                elapsed = time.monotonic() - started
                peak = max(peak, sum(row["RssAnon"] for row in data.values()))
            after = call("memoryInfo")
            for key, row in data.items():
                row["cpuSeconds"] = round(row["cpuSeconds"] - base[key]["cpuSeconds"], 3)
            emit(stage, wallSeconds=round(elapsed, 2), peakPrivateMiB=round(peak / 1024, 2),
                 privateMiB=round(sum(row["RssAnon"] for row in data.values()) / 1024, 2),
                 allocatedByDaemon=after["totalAllocatedBytes"] - before["totalAllocatedBytes"], **data)
            return peak

        time.sleep(1)
        emit("empty", **measure())
        call("signIn")
        until(lambda: call("getState")["account"]["signedIn"], 20, "test sign-in")
        folder = next(item for item in call("listDrive", {"id": call("driveRoot")}) if item["name"] == "Documents")
        local = home / "work"
        local.mkdir()
        expected = set()
        for i in range(args.files):
            path = local / ("test-%05d.txt" % i)
            expected.add(path.name)
            path.write_bytes((str(i) + "\n").encode() * 64)
            os.utime(path, (time.time() - 3600,) * 2)
        call("addFolder", dict(localPath=str(local), remoteFolderId=folder["id"], remoteFolderName=folder["name"]))

        def synced():
            if call("getState")["status"] != "UpToDate":
                return False
            remote = call("listDrive", {"id": folder["id"]})
            return expected.issubset(item["name"] for item in remote)

        until(synced, 120, "sync completion")
        emit("synced", **measure())
        quiet("settling")
        peak = quiet("idle")
        if peak >= args.max_private_mib * 1024:
            raise SystemExit(f"Idle private memory reached the {args.max_private_mib} MiB limit")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("daemon", type=Path)
    parser.add_argument("--tray", type=Path, help="published dadrive executable from the same build")
    parser.add_argument("--files", type=int, default=128)
    parser.add_argument("--seconds", type=int, default=90, help="length of each of the settling and idle windows")
    parser.add_argument("--max-private-mib", type=int, default=90, help="combined peak allowed during the idle window")
    args = parser.parse_args()
    if min(args.files, args.seconds, args.max_private_mib) < 1:
        parser.error("files, seconds and max-private-mib must be positive")
    run(args)
