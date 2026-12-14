# SPDX-License-Identifier: GPL-3.0-or-later
#
# DA Drive for Nemo and for Files (GNOME's file manager, Nautilus): a mark on each item of a sync folder (synced,
# syncing, waiting for your answer, not synced, a problem), and a "DA Drive" menu.
#
# Written into ~/.local/share/nemo-python/extensions/ (or nautilus-python/extensions/) by DA Drive (Settings, Desktop),
# which also takes it out again; which of the two it is for is filled in then (HOST), so that it never loads the other
# file manager's library into this one, where both are installed.
# It asks DA Drive's sync service over the service's own socket, in a folder only this user can enter, and never makes
# Nemo wait for it: Nemo is answered at once from what is remembered (or with no mark), and the service is asked in
# turns of Nemo's own main loop, over a socket that is never waited on. What the service sends is read when it is
# there, and an answer that is not there within a short limit is given up. A mark says only what the service said;
# what it did not say gets none.
#
# There is no thread of its own: Nemo's Python support, as Mint 22 and others ship it, keeps Python to itself between
# its calls, so a thread of the extension's would run only now and then, when Nemo happens to call in.
#
# The parts that do not need Nemo (the link to the service, what is remembered) are tested on their own, against a
# stand-in service, by importing this file where Nemo is not there, with a loop of their own (SelectLoop).

import itertools
import json
import os
import select
import socket
import stat
import subprocess
import time
from collections import OrderedDict, deque

# Filled in when DA Drive writes this file: the program to run for the menu, the name of DA Drive's folders
# ("dadrive", or "dadrive-test" for the stand-in Drive), and the app's icon file for the menu.
APP = "@DADRIVE_APP@"
FOLDER_NAME = "@DADRIVE_FOLDER_NAME@"
ICON = "@DADRIVE_ICON@"
HOST = "@DADRIVE_HOST@"

ANSWER_LIMIT = 2.0
FOLDERS_REMEMBERED = 256
LONGEST_WAIT = 60.0
LONGEST_LINE = 8 * 1024 * 1024
READ_AT_ONCE = 1024 * 1024

EMBLEMS = {
    "Synced": "dadrive-synced",
    "Syncing": "dadrive-syncing",
    "Held": "dadrive-held",
    "NotSynced": "dadrive-not-synced",
    "Problem": "dadrive-problem",
}

# In a folder with files on demand, where an item's content is: on the Drive only, or kept on this computer (an item
# merely downloaded has no mark of this kind).
AVAILABILITY_EMBLEMS = {
    "away": "dadrive-away",
    "kept": "dadrive-kept",
}


def socket_path(env=None):
    """Where the service listens: the same rule as DA Drive's own."""
    env = os.environ if env is None else env
    runtime = env.get("XDG_RUNTIME_DIR")
    if not runtime or not os.path.isabs(runtime):
        data = env.get("XDG_DATA_HOME")
        if not data or not os.path.isabs(data):
            data = os.path.join(os.path.expanduser("~"), ".local", "share")
        return os.path.join(data, FOLDER_NAME, "run", "daemon.sock")
    return os.path.join(runtime, FOLDER_NAME, "daemon.sock")


def is_own_folder(path):
    """Whether the socket's folder is this user's, and nobody else's to enter: whoever could put a socket there could
    tell Nemo anything."""
    try:
        st = os.lstat(os.path.dirname(path))
    except OSError:
        return False
    return stat.S_ISDIR(st.st_mode) and st.st_uid == os.getuid() and (st.st_mode & 0o077) == 0


class SelectLoop:
    """A loop for where Nemo's is not (the tests): the sockets watched with select(), and timers. In Nemo, GLibLoop.
    Either calls back on the thread that runs it, one callback at a time."""

    def __init__(self, clock=time.monotonic):
        self._clock = clock
        self._ids = itertools.count(1)
        self._watches = {}
        self._timers = {}

    def now(self):
        return self._clock()

    def watch(self, fd, callback):
        """Calls back whenever fd has something to read, or has been closed at the other end, until cancelled."""
        handle = next(self._ids)
        self._watches[handle] = (fd, callback)
        return handle

    def later(self, seconds, callback):
        """Calls back once, in a turn of the loop at least this many seconds from now."""
        handle = next(self._ids)
        self._timers[handle] = (self._clock() + max(0.0, seconds), handle, callback)
        return handle

    def cancel(self, handle):
        self._watches.pop(handle, None)
        self._timers.pop(handle, None)

    def run_once(self, longest=0.05):
        due = sorted(t for t in self._timers.values() if t[0] <= self._clock())
        for _, handle, callback in due:
            if self._timers.pop(handle, None) is not None:
                callback()
        wait = 0.0 if due else longest
        if self._timers:
            wait = min(wait, max(0.0, min(t[0] for t in self._timers.values()) - self._clock()))
        watched = {fd: handle for handle, (fd, _) in self._watches.items()}
        if watched:
            ready = select.select(list(watched), [], [], wait)[0]
        else:
            time.sleep(wait)
            ready = []
        for fd in ready:
            entry = self._watches.get(watched[fd])
            if entry is not None:
                entry[1]()

    def run_until(self, condition, limit):
        """Runs the loop until condition() holds, or the limit is over; whether it holds."""
        end = time.monotonic() + limit
        while not condition():
            if time.monotonic() >= end:
                return False
            self.run_once()
        return True


class Link:
    """One connection to the service, kept open, on a socket that is never waited on: what is sent goes at once or the
    connection is let go of, and what comes is read when the loop says it is there. Its events are handed on; a request
    is answered within a limit, or given up. While the service is away it is looked for again after a wait that doubles,
    up to a minute. It calls back from the loop only, never from within a call made to it."""

    def __init__(self, loop, path_of=socket_path, on_items=None, on_connected=None, on_lost=None):
        self._loop = loop
        self._path_of = path_of
        self._on_items = on_items
        self._on_connected = on_connected
        self._on_lost = on_lost
        self._sock = None
        self._watch = None
        self._buffer = bytearray()
        self._next_id = 0
        self._waiting = {}
        self._retry_at = 0.0
        self._wait = 1.0
        # How many connections have been made: the one now is the last. "Connected" is told with its number.
        self.connections = 0

    @property
    def connected(self):
        return self._sock is not None

    def connect(self):
        """Connects now if not connected and its wait is over; whether it is connected. A local socket takes the
        connection at once or not at all: nothing is waited for."""
        if self._sock is not None:
            return True
        if self._loop.now() < self._retry_at:
            return False
        path = self._path_of()
        sock = None
        try:
            if not is_own_folder(path):
                raise OSError("not this user's own folder")
            sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
            sock.setblocking(False)
            sock.connect(path)
        except OSError:
            if sock is not None:
                sock.close()
            self._away()
            return False
        self._sock = sock
        self._buffer = bytearray()
        self._wait = 1.0
        self._watch = self._loop.watch(sock.fileno(), self._readable)
        # Only what changes among the items is to be sent unasked, not everything the app is sent.
        if not self._send({"id": 0, "method": "watchItems"}):
            return False
        self.connections += 1
        if self._on_connected is not None:
            number = self.connections
            self._loop.later(0, lambda: self._on_connected(number))
        return True

    def retry_in(self):
        """How long until it may look for the service again."""
        return max(0.0, self._retry_at - self._loop.now())

    def request(self, method, params, on_answer, limit=ANSWER_LIMIT):
        """Asks the service. on_answer is called once, from the loop: with the result, or with None if there is none
        within the limit (the service slow, refusing, or gone). False, and no call, if it could not be asked."""
        if not self.connect():
            return False
        self._next_id += 1
        ident = self._next_id
        message = {"id": ident, "method": method}
        if params is not None:
            message["params"] = params
        if not self._send(message):
            return False
        self._waiting[ident] = (on_answer, self._loop.later(limit, lambda: self._expire(ident)))
        return True

    def close(self):
        """Lets go of the connection, telling nobody."""
        self._waiting.clear()
        self._drop()

    def _expire(self, ident):
        waiting = self._waiting.pop(ident, None)
        if waiting is None:
            return
        # Given up: the service is told, so that it does not go on with it for nobody.
        if self._sock is not None:
            self._send({"givenUp": ident})
        waiting[0](None)

    def _send(self, message):
        """Sends all of it at once, or the connection is let go of: a service that takes nothing more is stuck."""
        data = (json.dumps(message) + "\n").encode("utf-8")
        try:
            sent = self._sock.send(data, socket.MSG_NOSIGNAL)
        except OSError:
            sent = -1
        if sent != len(data):
            self._lost()
            return False
        return True

    def _readable(self):
        sock = self._sock
        if sock is None:
            return
        taken = 0
        while taken < READ_AT_ONCE:
            try:
                chunk = sock.recv(65536)
            except BlockingIOError:
                break
            except OSError:
                self._lost()
                return
            if not chunk:
                self._lost()
                return
            taken += len(chunk)
            self._buffer += chunk
        lines = []
        if b"\n" in self._buffer:
            lines = bytes(self._buffer).split(b"\n")
            self._buffer = bytearray(lines.pop())
        if len(self._buffer) > LONGEST_LINE:
            self._lost()
            return
        for line in lines:
            if self._sock is not sock:
                # Let go of while what came was handed on.
                return
            self._take(line)

    def _take(self, line):
        try:
            message = json.loads(line)
        except ValueError:
            return
        if not isinstance(message, dict):
            return
        if message.get("event") == "items":
            if self._on_items is not None and isinstance(message.get("data"), dict):
                self._on_items(message["data"])
            return
        ident = message.get("id")
        waiting = self._waiting.pop(ident, None) if isinstance(ident, int) else None
        if waiting is None:
            return
        on_answer, timer = waiting
        self._loop.cancel(timer)
        on_answer(None if "error" in message else message.get("result"))

    def _lost(self):
        """The connection is gone, or let go of: what waits on it is answered None, and on_lost told, from the loop."""
        if self._sock is None:
            return
        self._drop()
        self._away()
        waiting = list(self._waiting.values())
        self._waiting.clear()
        for on_answer, timer in waiting:
            self._loop.cancel(timer)
            self._loop.later(0, lambda on_answer=on_answer: on_answer(None))
        if self._on_lost is not None:
            self._loop.later(0, self._on_lost)

    def _drop(self):
        sock, self._sock = self._sock, None
        if self._watch is not None:
            self._loop.cancel(self._watch)
            self._watch = None
        if sock is not None:
            try:
                sock.close()
            except OSError:
                pass

    def _away(self):
        self._retry_at = self._loop.now() + self._wait
        self._wait = min(self._wait * 2, LONGEST_WAIT)


# What is being asked of the service now: nothing.
_NOTHING = object()


class Marks:
    """What is remembered of the folders Nemo has shown: each item's state, by folder, for the last few hundred
    folders. Asked for at once; what is not remembered is asked of the service, one request at a time, in the loop's
    turns (never within a call from Nemo), and on_folder_ready is told when it has come, so that Nemo can ask again.
    The sync folders are asked for as None."""

    def __init__(self, loop, on_folder_ready=None, link=None):
        self._loop = loop
        self._link = link if link is not None else Link(loop, on_items=self.items_changed, on_connected=self.forget, on_lost=self.lost)
        self._on_folder_ready = on_folder_ready
        self._folders = OrderedDict()
        self._availability = {}
        self._on_demand = set()
        self._stale = set()
        self._queue = deque()
        self._queued = set()
        # The last connection whose start has been dealt with (see forget).
        self._forgot_for = 0
        self._roots = None
        self._roots_stale = True
        self._before_roots = OrderedDict()
        self._shown = OrderedDict()
        self._looking = False
        self._asking = _NOTHING
        self._turn = None
        self._look = None

    def state(self, folder, name):
        """(state, why) for an item, from what is remembered; None for no mark. Never waits for the service."""
        self._shown[folder] = None
        self._shown.move_to_end(folder)
        while len(self._shown) > FOLDERS_REMEMBERED:
            self._shown.popitem(last=False)
        items = self._folders.get(folder)
        if (items is None and self._asking != folder) or folder in self._stale:
            self._ask(folder)
        if items is None:
            return None
        self._folders.move_to_end(folder)
        return items.get(name)

    def availability(self, folder, name):
        """Where an item of a folder with files on demand is ("away", "here", "kept"), as remembered; None if not said."""
        return (self._availability.get(folder) or {}).get(name)

    def on_demand(self, path):
        """Whether a path is in a folder with files on demand."""
        root = self.root_of(path)
        return root is not None and root in self._on_demand

    def concerns(self, folder):
        """Whether items of this folder may get a mark: it is in a sync folder, or holds one. While the sync folders are
        not known yet, so that they are asked for."""
        if self._roots_stale:
            self._ask(None)
        if self._roots is None:
            # Shown before the sync folders were known: looked at again once they are.
            self._before_roots[folder] = None
            while len(self._before_roots) > FOLDERS_REMEMBERED:
                self._before_roots.popitem(last=False)
            return False
        return self._concerns(folder, self._roots)

    @staticmethod
    def _concerns(folder, roots):
        return any(folder == r or folder.startswith(r + "/") or os.path.dirname(r) == folder for r in roots)

    def root_of(self, path):
        """The sync folder a path is in, if it is in one that is known."""
        return next((r for r in self._roots or [] if path == r or path.startswith(r + "/")), None)

    def items_changed(self, data):
        """The service says what to ask again: the folders named, and every folder at or below those under "below"."""
        folders = [f for f in data.get("folders", []) if isinstance(f, str)]
        below = [b for b in data.get("below", []) if isinstance(b, str)]
        if below:
            self._roots_stale = True
            self._ask(None)
        for folder in list(self._folders):
            if folder in folders or any(folder == b or folder.startswith(b + "/") for b in below):
                self._stale.add(folder)
                self._ask(folder)

    def _clear_marks(self):
        folders = list(self._folders.items())
        self._folders.clear()
        self._availability.clear()
        self._stale.clear()
        self._roots = None
        self._on_demand.clear()
        return folders

    def forget(self, connection=None):
        """The service is (back) on a new connection: nothing remembered from before is certain, and what Nemo has
        shown is asked for again (but for what is being asked on this connection already). Told with the connection's
        number a turn after it was made; a connection whose start was dealt with when it was made (see _next) is not
        forgotten again then: what was learned on it in between is the service's word on it, and stays (the sync folders
        learned on it were dropped, and a folder's marks shown without them: seen on a CachyOS VM, 14 December)."""
        if connection is not None:
            if connection <= self._forgot_for:
                return
            self._forgot_for = connection
        folders = self._clear_marks()
        self._looking = False
        if self._asking is not None:
            self._roots_stale = True
            # The sync folders first: what Nemo has shown is marked by them.
            self._ask(None, first=True)
        for shown in self._shown:
            if shown != self._asking:
                self._ask(shown)
        for folder, items in folders:
            self._ready(folder, sorted(items))

    def lost(self):
        """The service is gone: no mark stays (nothing says what changes meanwhile), and it is looked for again."""
        folders = self._clear_marks()
        self._looking = True
        self._look_later()
        for folder, items in folders:
            self._ready(folder, sorted(items))

    def _ask(self, folder, first=False):
        if folder not in self._queued:
            self._queued.add(folder)
            if first:
                self._queue.appendleft(folder)
            else:
                self._queue.append(folder)
        elif first and self._queue and self._queue[0] != folder:
            self._queue.remove(folder)
            self._queue.appendleft(folder)
        self._take_turn()

    def _take_turn(self):
        if self._turn is None and self._asking is _NOTHING and self._queue:
            self._turn = self._loop.later(0, self._next)

    def _next(self):
        self._turn = None
        if self._asking is not _NOTHING or not self._queue:
            return
        made = self._link.connections
        if not self._link.connect():
            # Away: looked for again once its wait is over.
            self._look_later()
            return
        if self._link.connections != made:
            # Made just now: what was remembered from before goes before anything is asked on it, and the question it
            # queues (the sync folders first) is asked at the next turn.
            self.forget(self._link.connections)
            return
        folder = self._queue[0]
        if folder is None:
            sent = self._link.request("syncRoots", None, self._roots_came)
        else:
            sent = self._link.request("itemStates", {"path": folder}, lambda answer: self._states_came(folder, answer))
        if not sent:
            self._look_later()
            return
        self._queue.popleft()
        self._queued.discard(folder)
        self._asking = folder
        if folder is None:
            self._roots_stale = False
        else:
            self._stale.discard(folder)

    def _roots_came(self, roots):
        self._asking = _NOTHING
        if isinstance(roots, list):
            self._roots = [r["localPath"] for r in roots if isinstance(r, dict) and isinstance(r.get("localPath"), str)]
            self._on_demand = {r["localPath"] for r in roots if isinstance(r, dict) and isinstance(r.get("localPath"), str) and r.get("onDemand") is True}
            # Asked for now; their answers name the items Nemo is to look at again.
            for waited in [f for f in self._before_roots if self._concerns(f, self._roots)]:
                self._ask(waited)
            self._before_roots.clear()
        else:
            # Asked again when Nemo next shows a folder.
            self._roots_stale = True
        self._take_turn()

    def _states_came(self, folder, answer):
        self._asking = _NOTHING
        self._take_turn()
        if not isinstance(answer, dict) or not isinstance(answer.get("items"), dict):
            # Nothing to go by: the folder keeps no marks it may have had, and is asked again when Nemo next shows it.
            known = self._folders.pop(folder, None)
            self._availability.pop(folder, None)
            self._stale.discard(folder)
            if known:
                self._ready(folder, sorted(known))
            return
        items = {}
        available = {}
        for name, item in answer["items"].items():
            if isinstance(item, dict) and item.get("state") in EMBLEMS:
                items[name] = (item["state"], item.get("why"))
                if item.get("availability") in ("away", "here", "kept"):
                    available[name] = item["availability"]
        before = self._folders.get(folder) or {}
        was_available = self._availability.get(folder) or {}
        # Only the items whose mark is not what it was: handing on every one, while a large folder synced, kept Nemo's
        # loop busy with lookups for as long as it went on. (Why an item is marked so is read when the menu opens.)
        names = sorted(n for n in set(before) | set(items)
                       if (before.get(n) or (None,))[0] != (items.get(n) or (None,))[0] or was_available.get(n) != available.get(n))
        self._folders[folder] = items
        self._availability[folder] = available
        self._folders.move_to_end(folder)
        while len(self._folders) > FOLDERS_REMEMBERED:
            gone, _ = self._folders.popitem(last=False)
            self._availability.pop(gone, None)
            self._stale.discard(gone)
        if names:
            self._ready(folder, names)

    def _look_later(self):
        if self._look is None:
            self._look = self._loop.later(max(0.05, self._link.retry_in()), self._look_again)

    def _look_again(self):
        self._look = None
        if self._link.connect():
            self._take_turn()
        elif self._looking or self._queue:
            self._look_later()

    def _ready(self, folder, names):
        """Tells Nemo's side which items of a folder to look at again."""
        if self._on_folder_ready is not None:
            self._on_folder_ready(folder, names)


Nemo = None
Nautilus = None
try:
    import gi

    if HOST == "nautilus":
        # Files 43 and later (its extension interface 4.0; 4.1 from Files 47).
        try:
            gi.require_version("Nautilus", "4.1")
        except ValueError:
            gi.require_version("Nautilus", "4.0")
        from gi.repository import GLib, GObject, Nautilus
    else:
        gi.require_version("Nemo", "3.0")
        gi.require_version("Gtk", "3.0")
        from gi.repository import GLib, GObject, Gtk, Nemo
except (ImportError, ValueError):
    # Not inside the file manager (the tests): the parts above are all there is.
    Nemo = None
    Nautilus = None


if Nemo is not None or Nautilus is not None:
    from urllib.parse import quote

    try:
        gi.require_version("GLibUnix", "2.0")
        from gi.repository import GLibUnix

        _add_fd_watch = GLibUnix.fd_add_full
    except (ImportError, ValueError):
        # GLib before 2.80.
        _add_fd_watch = GLib.unix_fd_add_full

    class GLibLoop:
        """Nemo's own main loop: all the extension does is done in its turns, on Nemo's thread."""

        @staticmethod
        def now():
            return time.monotonic()

        @staticmethod
        def watch(fd, callback):
            condition = GLib.IOCondition.IN | GLib.IOCondition.HUP | GLib.IOCondition.ERR
            return _add_fd_watch(GLib.PRIORITY_DEFAULT, fd, condition, GLibLoop._fd_ready, callback)

        @staticmethod
        def _fd_ready(_fd, _condition, callback):
            callback()
            return True

        @staticmethod
        def later(seconds, callback):
            return GLib.timeout_add(max(0, int(seconds * 1000)), GLibLoop._once, callback)

        @staticmethod
        def _once(callback):
            callback()
            return False

        @staticmethod
        def cancel(handle):
            source = GLib.MainContext.default().find_source_by_id(handle)
            if source is not None and not source.is_destroyed():
                source.destroy()

if Nemo is not None:
    class DADriveExtension(GObject.GObject, Nemo.InfoProvider, Nemo.MenuProvider):
        def __init__(self):
            super().__init__()
            self._marks = Marks(GLibLoop(), on_folder_ready=self._look_again)

        # --- Marks

        def update_file_info(self, file):
            path = self._path(file)
            if path is None:
                return Nemo.OperationResult.COMPLETE
            folder, name = os.path.split(path)
            if self._marks.concerns(folder):
                state = self._marks.state(folder, name)
                if state is not None:
                    file.add_emblem(EMBLEMS[state[0]])
                available = self._marks.availability(folder, name)
                if available in AVAILABILITY_EMBLEMS:
                    file.add_emblem(AVAILABILITY_EMBLEMS[available])
            return Nemo.OperationResult.COMPLETE

        @staticmethod
        def _look_again(folder, names):
            # In a turn of Nemo's loop; the folder itself is never read (it may be on a share that has gone). Items are
            # looked up by address, not kept: Nemo lets go of what it no longer shows.
            parent = Nemo.FileInfo.lookup_for_uri("file://" + quote(folder))
            if parent is not None:
                parent.invalidate_extension_info()
            for name in names[:10000]:
                item = Nemo.FileInfo.lookup_for_uri("file://" + quote(os.path.join(folder, name)))
                if item is not None:
                    item.invalidate_extension_info()

        # --- The menu

        def get_file_items(self, window, files):
            paths = [self._path(f) for f in files]
            if not paths or any(p is None or self._marks.root_of(p) is None for p in paths):
                return []
            menu = Nemo.Menu()
            top = Nemo.MenuItem(name="DADrive::Menu", label="DA Drive", tip="", icon=ICON)
            top.set_submenu(menu)
            if len(paths) == 1:
                # Not looked at on the disk here, on Nemo's thread (the program may be on a share that has gone): one
                # that cannot be started says so when chosen.
                show = Nemo.MenuItem(name="DADrive::Show", label="Show in DA Drive", tip="Opens DA Drive at this item", icon=None)
                show.connect("activate", lambda _item: self._run("show", paths[0]))
                menu.append_item(show)
                share = Nemo.MenuItem(name="DADrive::Share", label="Share…", tip="Opens this item's share box in DA Drive: a link, or people", icon=None)
                share.connect("activate", lambda _item: self._run("share", paths[0]))
                menu.append_item(share)
                copy = Nemo.MenuItem(name="DADrive::CopyLink", label="Copy link", tip="Copies this item's public link, made if it has none, and shows it in DA Drive", icon=None)
                copy.connect("activate", lambda _item: self._run("copy-link", paths[0]))
                menu.append_item(copy)
                folder, name = os.path.split(paths[0])
                state = self._marks.state(folder, name)
                if state is not None and state[1]:
                    why = Nemo.MenuItem(name="DADrive::Why", label="Why is it marked so?", tip="", icon=None)
                    why.connect("activate", lambda _item: self._say(name, state[1]))
                    menu.append_item(why)
            if all(self._marks.on_demand(p) for p in paths):
                keep = Nemo.MenuItem(name="DADrive::Keep", label="Keep on this computer", tip="Downloads it, and keeps it here", icon=None)
                keep.connect("activate", lambda _item: self._run_all(["keep", "--notify", *paths]))
                menu.append_item(keep)
                free = Nemo.MenuItem(name="DADrive::Free", label="Free up space", tip="Lets go of what was downloaded: it stays listed, and is downloaded again when opened", icon=None)
                free.connect("activate", lambda _item: self._run_all(["free", "--notify", *paths]))
                menu.append_item(free)
            return [top]

        def _run_all(self, arguments):
            try:
                child = subprocess.Popen([APP, *arguments], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, start_new_session=True)
                GLib.child_watch_add(GLib.PRIORITY_DEFAULT, child.pid, lambda _pid, _status: None)
            except OSError:
                self._say("DA Drive", "DA Drive could not be started from here. Is it where it was when its Nemo extension was set up? Settings, Desktop, in DA Drive, sets it up again.")

        def _run(self, command, path):
            try:
                child = subprocess.Popen([APP, command, path], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, start_new_session=True)
                # Reaped by Nemo's loop when it ends, not left until the next one is started.
                GLib.child_watch_add(GLib.PRIORITY_DEFAULT, child.pid, lambda _pid, _status: None)
            except OSError:
                self._say("DA Drive", "DA Drive could not be started from here. Is it where it was when its Nemo extension was set up? Settings, Desktop, in DA Drive, sets it up again.")

        @staticmethod
        def _say(title, text):
            dialog = Gtk.MessageDialog(message_type=Gtk.MessageType.INFO, buttons=Gtk.ButtonsType.CLOSE, text=title)
            dialog.format_secondary_text(text)
            dialog.run()
            dialog.destroy()

        @staticmethod
        def _path(file):
            if file.get_uri_scheme() != "file":
                return None
            location = file.get_location()
            return None if location is None else location.get_path()


if Nautilus is not None:
    class DADriveFilesExtension(GObject.GObject, Nautilus.InfoProvider, Nautilus.MenuProvider):
        """The same as Nemo's, through Files' own interface: its menu provider is not handed the window, and "Why is it
        marked so?" is said in a desktop notification (by DA Drive's command), as a dialog of GTK 4 cannot be shown
        and waited for from here."""

        def __init__(self):
            super().__init__()
            self._marks = Marks(GLibLoop(), on_folder_ready=self._look_again)

        def update_file_info(self, file):
            path = self._path(file)
            if path is None:
                return Nautilus.OperationResult.COMPLETE
            folder, name = os.path.split(path)
            if self._marks.concerns(folder):
                state = self._marks.state(folder, name)
                if state is not None:
                    file.add_emblem(EMBLEMS[state[0]])
                available = self._marks.availability(folder, name)
                if available in AVAILABILITY_EMBLEMS:
                    file.add_emblem(AVAILABILITY_EMBLEMS[available])
            return Nautilus.OperationResult.COMPLETE

        @staticmethod
        def _look_again(folder, names):
            parent = Nautilus.FileInfo.lookup_for_uri("file://" + quote(folder))
            if parent is not None:
                parent.invalidate_extension_info()
            for name in names[:10000]:
                item = Nautilus.FileInfo.lookup_for_uri("file://" + quote(os.path.join(folder, name)))
                if item is not None:
                    item.invalidate_extension_info()

        def get_file_items(self, *arguments):
            # Files 43 and later hand over the files only; earlier, the window first.
            files = arguments[-1]
            paths = [self._path(f) for f in files]
            if not paths or any(p is None or self._marks.root_of(p) is None for p in paths):
                return []
            menu = Nautilus.Menu()
            top = Nautilus.MenuItem(name="DADrive::Menu", label="DA Drive", tip="")
            top.set_submenu(menu)
            if len(paths) == 1:
                show = Nautilus.MenuItem(name="DADrive::Show", label="Show in DA Drive", tip="Opens DA Drive at this item")
                show.connect("activate", lambda _item: self._run(["show", paths[0]]))
                menu.append_item(show)
                share = Nautilus.MenuItem(name="DADrive::Share", label="Share…", tip="Opens this item's share box in DA Drive: a link, or people")
                share.connect("activate", lambda _item: self._run(["share", paths[0]]))
                menu.append_item(share)
                copy = Nautilus.MenuItem(name="DADrive::CopyLink", label="Copy link", tip="Copies this item's public link, made if it has none, and shows it in DA Drive")
                copy.connect("activate", lambda _item: self._run(["copy-link", paths[0]]))
                menu.append_item(copy)
                folder, name = os.path.split(paths[0])
                state = self._marks.state(folder, name)
                if state is not None and state[1]:
                    why = Nautilus.MenuItem(name="DADrive::Why", label="Why is it marked so?", tip="")
                    why.connect("activate", lambda _item: self._run(["state", "--notify", paths[0]]))
                    menu.append_item(why)
            if all(self._marks.on_demand(p) for p in paths):
                keep = Nautilus.MenuItem(name="DADrive::Keep", label="Keep on this computer", tip="Downloads it, and keeps it here")
                keep.connect("activate", lambda _item: self._run(["keep", "--notify", *paths]))
                menu.append_item(keep)
                free = Nautilus.MenuItem(name="DADrive::Free", label="Free up space", tip="Lets go of what was downloaded: it stays listed, and is downloaded again when opened")
                free.connect("activate", lambda _item: self._run(["free", "--notify", *paths]))
                menu.append_item(free)
            return [top]

        @staticmethod
        def _run(arguments):
            try:
                child = subprocess.Popen([APP, *arguments], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, start_new_session=True)
                GLib.child_watch_add(GLib.PRIORITY_DEFAULT, child.pid, lambda _pid, _status: None)
            except OSError:
                # Nothing here can show a dialog; DA Drive's Settings says when the program has moved.
                pass

        @staticmethod
        def _path(file):
            if file.get_uri_scheme() != "file":
                return None
            location = file.get_location()
            return None if location is None else location.get_path()
