# SPDX-License-Identifier: GPL-3.0-or-later
#
# DA Drive for Nemo: a mark on each item of a sync folder (synced, syncing, waiting for your answer, not synced, a
# problem), and a "DA Drive" menu.
#
# Written into ~/.local/share/nemo-python/extensions/ by DA Drive (Settings, Desktop), which also takes it out again.
# It asks DA Drive's sync service over the service's own socket, in a folder only this user can enter, and never makes
# Nemo wait for it: Nemo is answered at once from what is remembered (or with no mark), and the service is asked on a
# thread of the extension's own, within short limits. A mark says only what the service said; what it did not say
# gets none.
#
# The parts that do not need Nemo (the link to the service, what is remembered) are tested on their own, against a
# stand-in service, by importing this file where Nemo is not there.

import json
import os
import select
import socket
import stat
import subprocess
import threading
import time
from collections import OrderedDict, deque

# Filled in when DA Drive writes this file: the program to run for the menu, and the name of DA Drive's folders
# ("dadrive", or "dadrive-test" for the stand-in Drive).
APP = "@DADRIVE_APP@"
FOLDER_NAME = "@DADRIVE_FOLDER_NAME@"

CONNECT_LIMIT = 0.5
ANSWER_LIMIT = 2.0
FOLDERS_REMEMBERED = 256
LONGEST_WAIT = 60.0
LONGEST_LINE = 8 * 1024 * 1024

EMBLEMS = {
    "Synced": "dadrive-synced",
    "Syncing": "dadrive-syncing",
    "Held": "dadrive-held",
    "NotSynced": "dadrive-not-synced",
    "Problem": "dadrive-problem",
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


class Link:
    """One connection to the service, kept open. Its events are handed on; a request is answered within a limit, or
    not at all. While the service is away it is looked for again after a wait that doubles, up to a minute."""

    def __init__(self, path_of=socket_path, on_items=None, on_connected=None, on_lost=None, clock=time.monotonic):
        self._path_of = path_of
        self._on_items = on_items
        self._on_connected = on_connected
        self._on_lost = on_lost
        self._clock = clock
        self._lock = threading.Lock()
        self._sock = None
        self._next_id = 0
        self._waiting = {}
        self._retry_at = 0.0
        self._wait = 1.0

    def request(self, method, params=None, limit=ANSWER_LIMIT):
        """The result, or None if there is none within the limit (the service away, slow, or refusing)."""
        sock = self._connected()
        if sock is None:
            return None
        with self._lock:
            self._next_id += 1
            ident = self._next_id
            slot = [threading.Event(), None]
            self._waiting[ident] = slot
        message = {"id": ident, "method": method}
        if params is not None:
            message["params"] = params
        if not self._send(sock, message):
            return None
        answered = slot[0].wait(limit)
        with self._lock:
            self._waiting.pop(ident, None)
        if not answered:
            # Given up: the service is told, so that it does not go on with it for nobody.
            self._send(sock, {"givenUp": ident})
            return None
        reply = slot[1]
        if not isinstance(reply, dict) or "error" in reply:
            return None
        return reply.get("result")

    def connect(self):
        """Connects now if not connected and its wait is over; whether it is connected."""
        return self._connected() is not None

    def retry_in(self):
        """How long until it may look for the service again."""
        with self._lock:
            return max(0.0, self._retry_at - self._clock())

    def close(self):
        with self._lock:
            sock, self._sock = self._sock, None
        if sock is not None:
            self._drop(sock)

    def _connected(self):
        with self._lock:
            if self._sock is not None:
                return self._sock
            if self._clock() < self._retry_at:
                return None
        path = self._path_of()
        sock = None
        try:
            if not is_own_folder(path):
                raise OSError("not this user's own folder")
            sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
            sock.settimeout(CONNECT_LIMIT)
            sock.connect(path)
            sock.settimeout(None)
        except OSError:
            if sock is not None:
                sock.close()
            with self._lock:
                self._retry_at = self._clock() + self._wait
                self._wait = min(self._wait * 2, LONGEST_WAIT)
            return None
        with self._lock:
            if self._sock is not None:
                sock.close()
                return self._sock
            self._sock = sock
            self._wait = 1.0
        threading.Thread(target=self._read, args=(sock,), name="dadrive-link", daemon=True).start()
        # Only what changes among the items is to be sent unasked, not everything the app is sent.
        self._send(sock, {"id": 0, "method": "watchItems"})
        if self._on_connected is not None:
            self._on_connected()
        return sock

    def _send(self, sock, message):
        data = (json.dumps(message) + "\n").encode("utf-8")
        deadline = self._clock() + ANSWER_LIMIT
        try:
            while data:
                left = deadline - self._clock()
                if left <= 0 or not select.select([], [sock], [], left)[1]:
                    raise OSError("the service takes nothing")
                sent = sock.send(data, socket.MSG_DONTWAIT)
                data = data[sent:]
            return True
        except OSError:
            self._lost(sock)
            return False

    def _read(self, sock):
        buffer = b""
        try:
            while True:
                chunk = sock.recv(65536)
                if not chunk:
                    break
                buffer += chunk
                while b"\n" in buffer:
                    line, buffer = buffer.split(b"\n", 1)
                    self._take(line)
                if len(buffer) > LONGEST_LINE:
                    break
        except OSError:
            pass
        self._lost(sock)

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
        with self._lock:
            slot = self._waiting.get(message.get("id"))
        if slot is not None:
            slot[1] = message
            slot[0].set()

    def _lost(self, sock):
        with self._lock:
            was = self._sock is sock
            if was:
                self._sock = None
                self._retry_at = self._clock() + self._wait
                self._wait = min(self._wait * 2, LONGEST_WAIT)
            waiting = list(self._waiting.values())
        for slot in waiting:
            slot[0].set()
        self._drop(sock)
        if was and self._on_lost is not None:
            self._on_lost()

    @staticmethod
    def _drop(sock):
        try:
            sock.close()
        except OSError:
            pass


class Marks:
    """What is remembered of the folders Nemo has shown: each item's state, by folder, for the last few hundred
    folders. Asked for at once; what is not remembered is asked of the service on the worker thread, and
    on_folder_ready is told when it has come, so that Nemo can ask again."""

    def __init__(self, link=None, on_folder_ready=None, start=True):
        self._link = link if link is not None else Link(on_items=self.items_changed, on_connected=self.forget, on_lost=self.lost)
        self._on_folder_ready = on_folder_ready
        self._cv = threading.Condition()
        self._folders = OrderedDict()
        self._stale = set()
        self._queue = deque()
        self._queued = set()
        self._roots = None
        self._roots_stale = True
        self._before_roots = OrderedDict()
        self._shown = OrderedDict()
        self._looking = False
        if start:
            threading.Thread(target=self._work, name="dadrive-marks", daemon=True).start()

    def state(self, folder, name):
        """(state, why) for an item, from what is remembered; None for no mark. Never waits for the service."""
        with self._cv:
            self._shown[folder] = None
            self._shown.move_to_end(folder)
            while len(self._shown) > FOLDERS_REMEMBERED:
                self._shown.popitem(last=False)
            items = self._folders.get(folder)
            if items is None or folder in self._stale:
                self._ask(folder)
            if items is None:
                return None
            self._folders.move_to_end(folder)
            return items.get(name)

    def concerns(self, folder):
        """Whether items of this folder may get a mark: it is in a sync folder, or holds one. While the sync folders are
        not known yet, so that they are asked for."""
        with self._cv:
            roots = self._roots
            if roots is None or self._roots_stale:
                self._ask(None)
            if roots is None:
                # Shown before the sync folders were known: looked at again once they are.
                self._before_roots[folder] = None
                while len(self._before_roots) > FOLDERS_REMEMBERED:
                    self._before_roots.popitem(last=False)
                return False
        return self._concerns(folder, roots)

    @staticmethod
    def _concerns(folder, roots):
        return any(folder == r or folder.startswith(r + "/") or os.path.dirname(r) == folder for r in roots)

    def root_of(self, path):
        """The sync folder a path is in, if it is in one that is known."""
        with self._cv:
            roots = self._roots or []
        return next((r for r in roots if path == r or path.startswith(r + "/")), None)

    def items_changed(self, data):
        """The service says what to ask again: the folders named, and every folder at or below those under "below"."""
        folders = [f for f in data.get("folders", []) if isinstance(f, str)]
        below = [b for b in data.get("below", []) if isinstance(b, str)]
        with self._cv:
            if below:
                self._roots_stale = True
                self._ask(None)
            for folder in list(self._folders):
                if folder in folders or any(folder == b or folder.startswith(b + "/") for b in below):
                    self._stale.add(folder)
                    self._ask(folder)

    def forget(self):
        """The service is (back) on a new connection: nothing remembered from before is certain, and what Nemo has
        shown is asked for again."""
        with self._cv:
            folders = list(self._folders.items())
            self._folders.clear()
            self._stale.clear()
            self._roots_stale = True
            self._looking = False
            self._ask(None)
            for shown in self._shown:
                self._ask(shown)
        for folder, items in folders:
            self._ready(folder, sorted(items))

    def lost(self):
        """The service is gone: no mark stays (nothing says what changes meanwhile), and it is looked for again."""
        with self._cv:
            folders = list(self._folders.items())
            self._folders.clear()
            self._stale.clear()
            self._looking = True
            self._cv.notify()
        for folder, items in folders:
            self._ready(folder, sorted(items))

    def _ask(self, folder):
        # Called with the condition held.
        if folder not in self._queued:
            self._queued.add(folder)
            self._queue.append(folder)
            self._cv.notify()

    def _work(self):
        while True:
            with self._cv:
                look = False
                while not self._queue:
                    if self._looking:
                        # Looked for again once its wait is over; on finding it, everything shown is asked for anew.
                        self._cv.wait(max(0.05, self._link.retry_in()))
                        if not self._queue and self._looking and self._link.retry_in() <= 0:
                            look = True
                            break
                    else:
                        self._cv.wait()
                if not look:
                    folder = self._queue.popleft()
                    self._queued.discard(folder)
            if look:
                self._link.connect()
                continue
            if folder is None:
                roots = self._link.request("syncRoots")
                if isinstance(roots, list):
                    with self._cv:
                        self._roots = [r["localPath"] for r in roots if isinstance(r, dict) and isinstance(r.get("localPath"), str)]
                        self._roots_stale = False
                        # Asked for now; their answers name the items Nemo is to look at again.
                        for waited in [f for f in self._before_roots if self._concerns(f, self._roots)]:
                            self._ask(waited)
                        self._before_roots.clear()
                continue
            answer = self._link.request("itemStates", {"path": folder})
            if not isinstance(answer, dict) or not isinstance(answer.get("items"), dict):
                # Nothing to go by: the folder keeps no marks it may have had, and is asked again when Nemo next shows it.
                with self._cv:
                    known = self._folders.pop(folder, None)
                    self._stale.discard(folder)
                if known:
                    self._ready(folder, sorted(known))
                continue
            items = {}
            for name, item in answer["items"].items():
                if isinstance(item, dict) and item.get("state") in EMBLEMS:
                    items[name] = (item["state"], item.get("why"))
            with self._cv:
                before = self._folders.get(folder)
                changed = before != items
                # Every item whose mark may differ now: those it had before and those it has.
                names = sorted(set(before or {}) | set(items))
                self._folders[folder] = items
                self._folders.move_to_end(folder)
                self._stale.discard(folder)
                while len(self._folders) > FOLDERS_REMEMBERED:
                    gone, _ = self._folders.popitem(last=False)
                    self._stale.discard(gone)
            if changed:
                self._ready(folder, names)

    def _ready(self, folder, names):
        """Tells Nemo's side which items of a folder to look at again."""
        if self._on_folder_ready is not None:
            self._on_folder_ready(folder, names)


try:
    import gi

    gi.require_version("Nemo", "3.0")
    gi.require_version("Gtk", "3.0")
    from gi.repository import GLib, GObject, Gtk, Nemo
except (ImportError, ValueError):
    # Not inside Nemo (the tests): the parts above are all there is.
    Nemo = None


if Nemo is not None:
    from urllib.parse import quote

    class DADriveExtension(GObject.GObject, Nemo.InfoProvider, Nemo.MenuProvider):
        def __init__(self):
            super().__init__()
            self._marks = Marks(on_folder_ready=self._folder_ready)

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
            return Nemo.OperationResult.COMPLETE

        def _folder_ready(self, folder, names):
            # On Nemo's own thread; the folder itself is never read there (it may be on a share that has gone). Items
            # are looked up by address, not kept: Nemo lets go of what it no longer shows.
            GLib.idle_add(self._look_again, folder, names)

        def _look_again(self, folder, names):
            parent = Nemo.FileInfo.lookup_for_uri("file://" + quote(folder))
            if parent is not None:
                parent.invalidate_extension_info()
            for name in names[:10000]:
                item = Nemo.FileInfo.lookup_for_uri("file://" + quote(os.path.join(folder, name)))
                if item is not None:
                    item.invalidate_extension_info()
            return False

        # --- The menu

        def get_file_items(self, window, files):
            paths = [self._path(f) for f in files]
            if not paths or any(p is None or self._marks.root_of(p) is None for p in paths):
                return []
            menu = Nemo.Menu()
            top = Nemo.MenuItem(name="DADrive::Menu", label="DA Drive", tip="", icon="")
            top.set_submenu(menu)
            if len(paths) == 1:
                show = Nemo.MenuItem(name="DADrive::Show", label="Show in DA Drive", tip="Opens DA Drive at this item", icon="")
                show.set_property("sensitive", os.access(APP, os.X_OK))
                show.connect("activate", lambda _item: self._run("show", paths[0]))
                menu.append_item(show)
                folder, name = os.path.split(paths[0])
                state = self._marks.state(folder, name)
                if state is not None and state[1]:
                    why = Nemo.MenuItem(name="DADrive::Why", label="Why is it marked so?", tip="", icon="")
                    why.connect("activate", lambda _item: self._say(name, state[1]))
                    menu.append_item(why)
            return [top]

        def _run(self, command, path):
            try:
                subprocess.Popen([APP, command, path], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, start_new_session=True)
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
