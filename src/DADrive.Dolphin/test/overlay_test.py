# SPDX-License-Identifier: GPL-3.0-or-later
#
# DA Drive's Dolphin plugin, loaded as Dolphin loads it (overlay_host), against a stand-in service on a socket of its
# own. Run by build/build-dolphin-plugin.sh after each build:
#   python3 -I overlay_test.py <dadrive_overlay.so> <overlay_host> <standin.py>

import importlib.util
import json
import os
import queue
import subprocess
import sys
import tempfile
import threading
import time
import unittest

PLUGIN, HOST, STANDIN = sys.argv[1:4]
del sys.argv[1:4]
_spec = importlib.util.spec_from_file_location("standin", STANDIN)
standin = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(standin)

ANSWER_LIMIT = 2.0


class Host:
    """The plugin in a process of its own, as in Dolphin: asked with "get", and what it says read back."""

    def __init__(self, runtime, data):
        env = dict(os.environ, XDG_RUNTIME_DIR=runtime, XDG_DATA_HOME=data, QT_QPA_PLATFORM="offscreen")
        env.pop("DADRIVE_BACKEND", None)
        self.process = subprocess.Popen([HOST, PLUGIN], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=env)
        self.lines = queue.Queue()
        self.changed = []
        threading.Thread(target=self._read, daemon=True).start()

    def _read(self):
        for raw in self.process.stdout:
            what, _, rest = raw.decode().rstrip("\n").partition(" ")
            data = json.loads(rest)
            if what == "changed":
                self.changed.append((data["path"], data["overlays"]))
            else:
                self.lines.put(data)

    def get(self, path):
        self.process.stdin.write(("get " + path + "\n").encode())
        self.process.stdin.flush()
        return self.lines.get(timeout=5)

    def close(self):
        try:
            self.process.stdin.close()
        except OSError:
            pass
        try:
            self.process.wait(timeout=5)
        except subprocess.TimeoutExpired:
            self.process.kill()
            self.process.wait()
        self.process.stdout.close()
        self.process.stderr.close()


def until(condition, limit=5.0):
    end = time.monotonic() + limit
    while time.monotonic() < end:
        if condition():
            return True
        time.sleep(0.01)
    return condition()


class PluginTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.runtime = os.path.join(self.temp.name, "run")
        self.data = os.path.join(self.temp.name, "data")
        os.makedirs(os.path.join(self.runtime, "dadrive"))
        self.root = "/home/u/Sync"
        self.service = self.stand_in()
        self.host = Host(self.runtime, self.data)

    def tearDown(self):
        self.host.close()
        self.service.close()
        self.temp.cleanup()

    def stand_in(self):
        service = standin.StandIn(os.path.join(self.runtime, "dadrive"))
        service.roots = [self.root]
        service.items = {
            self.root: {"notes.txt": {"state": "Synced", "why": None}, "Papers": {"state": "Syncing", "why": None}, "link": {"state": "NotSynced", "why": "a link"}},
            "/home/u": {"Sync": {"state": "Synced", "why": None}},
        }
        return service

    def emblem(self, name):
        return os.path.join(self.data, "dadrive", "emblems", "dadrive-" + name + ".svg")

    def has_changed(self, path, overlays):
        return (path, overlays) in self.host.changed

    def test_dolphin_is_answered_at_once_and_told_the_marks_once_the_service_has_said(self):
        first = self.host.get(self.root + "/notes.txt")
        self.assertEqual([], first["overlays"], "no mark before the service has said")
        self.assertLess(first["micros"], 50000, "Dolphin waited")
        self.assertTrue(until(lambda: self.has_changed(self.root + "/notes.txt", [self.emblem("synced")])), self.host.changed)
        self.assertTrue(self.has_changed(self.root + "/Papers", [self.emblem("syncing")]))
        self.assertTrue(self.has_changed(self.root + "/link", [self.emblem("not-synced")]))
        self.assertEqual([self.emblem("synced")], self.host.get(self.root + "/notes.txt")["overlays"])
        self.assertEqual([self.emblem("syncing")], self.host.get(self.root + "/Papers/")["overlays"])
        # The folder that holds a sync folder: the sync folder as a whole.
        self.host.get("/home/u/Sync")
        self.assertTrue(until(lambda: self.has_changed("/home/u/Sync", [self.emblem("synced")])))
        # Each folder asked once.
        self.assertEqual(1, len(self.service.asked("syncRoots")))
        self.assertEqual(1, len([c for c in self.service.asked("itemStates") if c["params"]["path"] == self.root]))

    def test_outside_the_sync_folders_nothing_is_asked(self):
        self.host.get(self.root + "/notes.txt")
        self.assertTrue(until(lambda: self.service.asked("itemStates")))
        asked = len(self.service.asked("itemStates"))
        for path in ("/etc/hostname", "/home/u/Elsewhere/a.txt", "/home/u/Syncing/b.txt", "/"):
            self.assertEqual([], self.host.get(path)["overlays"])
        time.sleep(0.3)
        self.assertEqual(asked, len(self.service.asked("itemStates")))

    def test_what_the_service_says_changed_is_asked_again_and_dolphin_told(self):
        self.host.get(self.root + "/Papers")
        self.assertTrue(until(lambda: self.has_changed(self.root + "/Papers", [self.emblem("syncing")])))
        self.host.changed.clear()
        self.service.items[self.root]["Papers"] = {"state": "Synced", "why": None}
        self.service.event(folders=[self.root])
        self.assertTrue(until(lambda: self.has_changed(self.root + "/Papers", [self.emblem("synced")])), self.host.changed)
        # Only the item whose mark changed: Dolphin is not told of the others again.
        self.assertEqual([self.root + "/Papers"], [path for path, _ in self.host.changed])

    def test_a_service_that_does_not_answer_never_keeps_dolphin_waiting_and_its_marks_go(self):
        self.host.get(self.root + "/notes.txt")
        self.assertTrue(until(lambda: self.has_changed(self.root + "/notes.txt", [self.emblem("synced")])))
        self.service.silent = True
        self.service.event(folders=[self.root])
        self.assertTrue(until(lambda: len(self.service.asked("itemStates")) >= 2))
        for _ in range(50):
            self.assertLess(self.host.get(self.root + "/notes.txt")["micros"], 50000)
        # Given up after its limit, and told the service so: what the folder had is let go of, not kept as if certain.
        self.assertTrue(until(lambda: self.has_changed(self.root + "/notes.txt", []), ANSWER_LIMIT + 3), self.host.changed)
        self.assertTrue(until(lambda: self.service.given_up))

    def test_the_marks_go_with_the_service_and_come_back_with_it(self):
        self.host.get(self.root + "/notes.txt")
        self.assertTrue(until(lambda: self.has_changed(self.root + "/notes.txt", [self.emblem("synced")])))
        self.host.changed.clear()
        self.service.close()
        self.assertTrue(until(lambda: self.has_changed(self.root + "/notes.txt", [])), self.host.changed)

        self.service = self.stand_in()
        self.service.items[self.root]["notes.txt"] = {"state": "Problem", "why": "refused"}
        self.assertTrue(until(lambda: self.has_changed(self.root + "/notes.txt", [self.emblem("problem")]), 5), self.host.changed)

    def test_a_socket_in_a_folder_others_may_enter_is_not_talked_to(self):
        os.chmod(os.path.join(self.runtime, "dadrive"), 0o755)
        self.assertEqual([], self.host.get(self.root + "/notes.txt")["overlays"])
        time.sleep(1.5)
        self.assertEqual([], self.service.connections)


if __name__ == "__main__":
    unittest.main()
