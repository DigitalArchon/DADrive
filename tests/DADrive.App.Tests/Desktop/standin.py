# SPDX-License-Identifier: GPL-3.0-or-later
#
# A stand-in for DA Drive's sync service, for the tests of what file managers run: Nemo's extension (nemo_core_test.py)
# and Dolphin's plugin (src/DADrive.Dolphin/test/overlay_test.py). It speaks the service's protocol on a socket of its
# own: JSON lines, syncRoots, itemStates and watchItems, and "items" events when told.

import json
import os
import socket
import threading
import time

STAND_IN = "stand-in"


class StandIn:
    """A service that answers as the test says: at once, late, never, in pieces; and sends events when told. Its threads
    are its own, as a service's would be in another process."""

    def __init__(self, folder, mode=0o700):
        self.folder = folder
        os.chmod(folder, mode)
        self.path = os.path.join(folder, "daemon.sock")
        self.calls = []
        self.given_up = []
        self.delay = 0.0
        self.silent = False
        self.in_pieces = False
        self.reading = True
        self.roots = []
        self.items = {}
        self.connections = []
        # One answer at a time on the socket, whole, as the service writes them.
        self._writing = threading.Lock()
        self._server = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        self._server.bind(self.path)
        self._server.listen(4)
        threading.Thread(target=self._accept, name=STAND_IN, daemon=True).start()

    def _accept(self):
        while True:
            try:
                conn, _ = self._server.accept()
            except OSError:
                return
            self.connections.append(conn)
            if self.reading:
                threading.Thread(target=self._serve, args=(conn,), name=STAND_IN, daemon=True).start()

    def _serve(self, conn):
        buffer = b""
        while True:
            try:
                chunk = conn.recv(65536)
            except OSError:
                return
            if not chunk:
                return
            buffer += chunk
            while b"\n" in buffer:
                line, buffer = buffer.split(b"\n", 1)
                message = json.loads(line)
                if "givenUp" in message:
                    self.given_up.append(message["givenUp"])
                    continue
                self.calls.append(message)
                threading.Thread(target=self._answer, args=(conn, message), name=STAND_IN, daemon=True).start()

    def _answer(self, conn, message):
        method = message.get("method")
        if method == "watchItems":
            self._send(conn, {"id": message["id"], "result": None})
            return
        if self.silent:
            return
        time.sleep(self.delay)
        if method == "syncRoots":
            result = [{"id": i, "localPath": r, "name": os.path.basename(r), "encrypted": False, "state": "Synced", "onDemand": r in getattr(self, "on_demand", ())} for i, r in enumerate(self.roots)]
        elif method == "itemStates":
            folder = message["params"]["path"]
            result = {"folder": folder, "items": self.items.get(folder, {})}
        else:
            self._send(conn, {"id": message["id"], "error": "The request was not understood"})
            return
        self._send(conn, {"id": message["id"], "result": result})

    def event(self, folders=(), below=()):
        for conn in list(self.connections):
            self._send(conn, {"event": "items", "data": {"folders": list(folders), "below": list(below)}})

    def _send(self, conn, message):
        data = (json.dumps(message) + "\n").encode()
        try:
            with self._writing:
                self._write(conn, data)
        except OSError:
            pass

    def _write(self, conn, data):
        if self.in_pieces:
            half = len(data) // 2
            conn.sendall(data[:half])
            time.sleep(0.05)
            conn.sendall(data[half:])
        else:
            conn.sendall(data)

    def close(self):
        self._server.close()
        try:
            os.unlink(self.path)
        except OSError:
            pass
        for conn in self.connections:
            try:
                conn.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
            conn.close()

    def asked(self, method):
        return [c for c in self.calls if c.get("method") == method]
