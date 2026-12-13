# SPDX-License-Identifier: GPL-3.0-or-later
#
# The parts of DA Drive's Nemo extension that do not need Nemo: the link to the service and what is remembered,
# against a stand-in service on a socket of its own, with the extension's SelectLoop standing in for Nemo's main loop.
# Run by NemoExtensionTests with the extension as DA Drive writes it: python3 -I nemo_core_test.py <extension.py>

import importlib.util
import json
import os
import socket
import sys
import tempfile
import threading
import time
import unittest

EXTENSION = sys.argv.pop(1)
spec = importlib.util.spec_from_file_location("dadrive_nemo", EXTENSION)
ext = importlib.util.module_from_spec(spec)
spec.loader.exec_module(ext)

# The stand-in service, beside this file (loaded by its path: -I keeps this folder off the module path).
_standin_spec = importlib.util.spec_from_file_location("standin", os.path.join(os.path.dirname(os.path.abspath(__file__)), "standin.py"))
standin = importlib.util.module_from_spec(_standin_spec)
_standin_spec.loader.exec_module(standin)
StandIn = standin.StandIn
STAND_IN = standin.STAND_IN


class MarksTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.run_folder = os.path.join(self.temp.name, "run")
        os.mkdir(self.run_folder)
        self.service = StandIn(self.run_folder)
        self.loop = ext.SelectLoop()
        self.ready = []
        self.root = "/home/u/Sync"
        self.service.roots = [self.root]
        self.service.items = {
            self.root: {"notes.txt": {"state": "Synced", "why": None}, "Papers": {"state": "Syncing", "why": None}},
            "/home/u": {"Sync": {"state": "Synced", "why": None}},
        }

    def tearDown(self):
        self.service.close()
        self.temp.cleanup()

    def link(self, **kwargs):
        link = ext.Link(kwargs.pop("loop", self.loop), **kwargs)
        self.addCleanup(link.close)
        return link

    def marks(self, path=None):
        link = self.link(path_of=lambda: path or self.service.path)
        marks = ext.Marks(self.loop, on_folder_ready=lambda folder, names: self.ready.append((folder, names)), link=link)
        link._on_items = marks.items_changed
        link._on_connected = marks.forget
        link._on_lost = marks.lost
        return marks, link

    def until(self, condition, limit=5.0):
        return self.loop.run_until(condition, limit)

    def test_answers_at_once_and_marks_once_the_service_has_said(self):
        marks, _ = self.marks()
        # Shown before the sync folders are known: no mark, and looked at again once they are.
        self.assertFalse(marks.concerns(self.root))
        self.assertTrue(self.until(lambda: (self.root, ["Papers", "notes.txt"]) in self.ready), self.ready)
        self.assertTrue(marks.concerns(self.root))
        self.assertTrue(marks.concerns("/home/u"))
        self.assertFalse(marks.concerns("/home/u/Elsewhere"))
        self.assertEqual(("Synced", None), marks.state(self.root, "notes.txt"))
        self.assertEqual(("Syncing", None), marks.state(self.root, "Papers"))
        self.assertIsNone(marks.state(self.root, "not said of"))
        self.assertEqual(self.root, marks.root_of(self.root + "/Papers/tax.txt"))
        self.assertIsNone(marks.root_of("/home/u/Syncing"))
        # Each asked once, however often Nemo asked meanwhile.
        self.assertEqual(1, len(self.service.asked("syncRoots")))
        self.assertEqual(1, len(self.service.asked("itemStates")))

    def test_nemo_s_calls_neither_send_nor_wait_the_loop_does_it_all_on_its_own_thread(self):
        before = set(threading.enumerate())
        marks, link = self.marks()
        for _ in range(1000):
            marks.concerns(self.root)
            marks.state(self.root, "notes.txt")
        # Asked of no one yet: Nemo's calls only say what is wanted, and the loop's turns ask.
        self.assertFalse(link.connected)
        self.assertTrue(self.until(lambda: marks.state(self.root, "notes.txt") is not None))
        self.assertEqual([], [t.name for t in set(threading.enumerate()) - before if t.name != STAND_IN], "the extension started a thread")

    def test_asks_again_what_the_service_says_changed_and_tells_which_items_to_look_at(self):
        marks, _ = self.marks()
        marks.concerns(self.root)
        self.assertTrue(self.until(lambda: marks.state(self.root, "Papers") is not None))
        asked = len(self.service.asked("itemStates"))
        self.service.items[self.root] = {"notes.txt": {"state": "Synced", "why": None}, "Papers": {"state": "Synced", "why": None}}
        self.ready.clear()
        self.service.event(folders=[self.root, "/home/u/Elsewhere"])
        self.assertTrue(self.until(lambda: marks.state(self.root, "Papers") == ("Synced", None)))
        self.assertEqual(asked + 1, len(self.service.asked("itemStates")), "only the folder remembered is asked again")
        # Only the item whose mark changed is handed on to Nemo: notes.txt was synced already.
        self.assertIn((self.root, ["Papers"]), self.ready)
        self.assertNotIn("notes.txt", [n for _, names in self.ready for n in names])

        # "Below": every remembered folder at or under it, and the sync folders again.
        roots = len(self.service.asked("syncRoots"))
        self.service.event(below=["/home/u"])
        self.assertTrue(self.until(lambda: len(self.service.asked("syncRoots")) > roots and len(self.service.asked("itemStates")) >= asked + 2))

    def test_a_folder_with_files_on_demand_says_where_each_items_content_is(self):
        drive = "/home/u/Drive"
        self.service.roots = [self.root, drive]
        self.service.on_demand = {drive}
        self.service.items[drive] = {
            "film.mkv": {"state": "Synced", "why": None, "availability": "away"},
            "notes.txt": {"state": "Synced", "why": None, "availability": "here"},
            "Kept": {"state": "Synced", "why": None, "availability": "kept"},
        }
        marks, _ = self.marks()
        marks.concerns(drive)
        self.assertTrue(self.until(lambda: marks.state(drive, "film.mkv") is not None))
        self.assertEqual("away", marks.availability(drive, "film.mkv"))
        self.assertEqual("here", marks.availability(drive, "notes.txt"))
        self.assertEqual("kept", marks.availability(drive, "Kept"))
        self.assertTrue(marks.on_demand(drive + "/film.mkv"))
        self.assertFalse(marks.on_demand(self.root + "/notes.txt"))

        # Fetched: the item is handed on to Nemo again, though its sync state is the same.
        self.service.items[drive]["film.mkv"] = {"state": "Synced", "why": None, "availability": "here"}
        self.ready.clear()
        self.service.event(folders=[drive])
        self.assertTrue(self.until(lambda: marks.availability(drive, "film.mkv") == "here"))
        self.assertIn((drive, ["film.mkv"]), self.ready)

    def test_availability_is_forgotten_with_the_marks_and_on_demand_roots_with_the_connection(self):
        marks, _ = self.marks()
        item = {"items": {"notes.txt": {"state": "Synced", "availability": "kept"}}}
        for clear in (marks.forget, marks.lost):
            marks._roots_came([{"localPath": self.root, "onDemand": True}])
            marks._states_came(self.root, item)
            self.assertEqual("kept", marks.availability(self.root, "notes.txt"))
            self.assertTrue(marks.on_demand(self.root))
            clear()
            self.assertIsNone(marks.availability(self.root, "notes.txt"))
            self.assertFalse(marks.on_demand(self.root))
        marks._states_came(self.root, item)
        marks._states_came(self.root, None)
        self.assertIsNone(marks.availability(self.root, "notes.txt"))

    def test_an_answer_that_comes_in_pieces_is_read_whole(self):
        self.service.in_pieces = True
        marks, _ = self.marks()
        marks.concerns(self.root)
        self.assertTrue(self.until(lambda: (self.root, ["Papers", "notes.txt"]) in self.ready), self.ready)

    def test_never_keeps_nemo_waiting_on_a_service_that_does_not_answer(self):
        marks, _ = self.marks()
        marks.concerns(self.root)
        self.assertTrue(self.until(lambda: marks.state(self.root, "notes.txt") is not None))
        self.service.silent = True
        self.service.event(folders=[self.root])
        self.assertTrue(self.until(lambda: len(self.service.asked("itemStates")) >= 2))
        started = time.monotonic()
        for _ in range(1000):
            marks.state(self.root, "notes.txt")
            marks.concerns(self.root)
        self.assertLess(time.monotonic() - started, 0.5, "Nemo's side waited")

        # Given up after its limit: what the folder had is let go of, not kept as if certain.
        self.assertTrue(self.until(lambda: marks.state(self.root, "notes.txt") is None, ext.ANSWER_LIMIT + 3))

    def test_a_request_is_given_up_at_its_limit_and_the_service_told(self):
        link = self.link(path_of=lambda: self.service.path)
        self.service.delay = ext.ANSWER_LIMIT + 2
        answers = []
        started = time.monotonic()
        self.assertTrue(link.request("syncRoots", None, answers.append))
        self.assertTrue(self.until(lambda: answers, ext.ANSWER_LIMIT + 2))
        self.assertEqual([None], answers)
        self.assertLess(time.monotonic() - started, ext.ANSWER_LIMIT + 1)
        ident = self.service.asked("syncRoots")[0]["id"]
        self.assertTrue(self.until(lambda: ident in self.service.given_up))

    def test_a_service_that_takes_nothing_more_is_let_go_of_not_waited_for(self):
        self.service.reading = False
        link = self.link(path_of=lambda: self.service.path)
        self.assertTrue(link.connect())
        # Set the back-pressure explicitly. Checking the nonblocking socket and the disconnection
        # tests what Nemo relies on even when the test process is descheduled during the call.
        self.assertFalse(link._sock.getblocking())
        link._sock.setsockopt(socket.SOL_SOCKET, socket.SO_SNDBUF, 4096)
        path = "x" * (2 * link._sock.getsockopt(socket.SOL_SOCKET, socket.SO_SNDBUF))
        self.assertFalse(link.request("itemStates", {"path": path}, lambda _: None))
        self.assertFalse(link.connected)
        self.assertGreater(link.retry_in(), 0)

    def test_does_not_talk_to_a_socket_in_a_folder_others_may_enter(self):
        os.chmod(self.run_folder, 0o755)
        link = self.link(path_of=lambda: self.service.path)
        self.assertFalse(link.connect())
        self.assertFalse(link.request("syncRoots", None, lambda _: None))
        self.assertEqual([], self.service.connections)

    def test_waits_longer_and_longer_for_a_service_that_is_away(self):
        now = [100.0]
        missing = os.path.join(self.run_folder, "not-there.sock")
        link = self.link(loop=ext.SelectLoop(clock=lambda: now[0]), path_of=lambda: missing)
        self.assertFalse(link.connect())
        self.assertEqual(101.0, link._retry_at)
        now[0] = 100.5
        self.assertFalse(link.connect())
        self.assertEqual(101.0, link._retry_at, "not looked for again before its wait is over")
        now[0] = 101.0
        self.assertFalse(link.connect())
        self.assertEqual(103.0, link._retry_at)
        for _ in range(10):
            now[0] = link._retry_at
            link.connect()
        self.assertEqual(ext.LONGEST_WAIT, link._wait)

    def test_starts_afresh_when_the_service_comes_back(self):
        marks, _ = self.marks()
        marks.concerns(self.root)
        self.assertTrue(self.until(lambda: marks.state(self.root, "notes.txt") is not None))
        self.ready.clear()
        self.service.close()

        # Gone: no mark stays, and Nemo is told to look again at what had one.
        self.assertTrue(self.until(lambda: (self.root, ["Papers", "notes.txt"]) in self.ready))
        self.assertIsNone(marks.state(self.root, "notes.txt"))

        # Back: found again by itself (within its first wait), and what Nemo showed is marked as the service now says.
        self.service = StandIn(self.run_folder)
        self.service.roots = [self.root]
        self.service.items = {self.root: {"notes.txt": {"state": "Problem", "why": "Not synced: why"}}}
        self.assertTrue(self.until(lambda: (self.root, ["notes.txt"]) in self.ready, 5))
        self.assertEqual(("Problem", "Not synced: why"), marks.state(self.root, "notes.txt"))
        # The sync folders, forgotten with the connection, are known again too (asked for on the new one), and which
        # of them have files on demand is as the service now says.
        self.assertTrue(self.until(lambda: marks.concerns(self.root), 5))
        self.assertEqual(self.root, marks.root_of(self.root + "/notes.txt"))
        self.assertFalse(marks.on_demand(self.root + "/notes.txt"))

    def test_the_sync_folders_asked_for_as_the_connection_is_made_are_still_learned(self):
        # The first request is sent in the same turn as the connection is made, and "connected" is told a turn later:
        # what was forgotten then must not be the answer on its way.
        self.service.on_demand = {self.root}
        marks, link = self.marks()
        marks.concerns(self.root)
        self.assertTrue(self.until(lambda: marks.state(self.root, "notes.txt") is not None))
        self.assertTrue(marks.concerns(self.root))
        self.assertTrue(marks.on_demand(self.root + "/notes.txt"))

        # Told of a new connection while the sync folders are being asked for on it: asked once, and learned. The
        # answer is held back a moment, so that the request is still out when the connection is renewed. (Without it,
        # the answer could be read in the same turn of the loop as the request was sent, and the test, which looked
        # for the request in flight, never saw it: it failed so on a loaded machine, 13 December.)
        asked = len(self.service.asked("syncRoots"))
        self.service.delay = 1.0
        self.service.event(below=["/home/u"])
        self.assertTrue(self.until(lambda: marks._asking is None))
        marks.forget()
        self.service.delay = 0.0
        self.assertTrue(self.until(lambda: marks.concerns(self.root) and marks.on_demand(self.root + "/notes.txt")))
        self.assertEqual(asked + 1, len(self.service.asked("syncRoots")))


if __name__ == "__main__":
    unittest.main(verbosity=2)
