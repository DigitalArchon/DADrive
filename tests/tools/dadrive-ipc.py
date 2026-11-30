#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""Sends one request to the DA Drive sync service and prints the reply: for scripting tests.

    dadrive-ipc.py getState
    dadrive-ipc.py addFolder '{"localPath": "/home/me/Docs", "remoteFolderId": "...", "remoteFolderName": "Docs"}'

The socket is $XDG_RUNTIME_DIR/dadrive/daemon.sock (DADRIVE_SOCKET overrides it). Gives up after 30 seconds.
"""

import json
import os
import socket
import sys


def main() -> int:
    if len(sys.argv) < 2:
        print(__doc__, file=sys.stderr)
        return 2

    path = os.environ.get("DADRIVE_SOCKET") or os.path.join(os.environ["XDG_RUNTIME_DIR"], "dadrive", "daemon.sock")
    request = {"id": 1, "method": sys.argv[1], "params": json.loads(sys.argv[2]) if len(sys.argv) > 2 else None}

    with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as connection:
        connection.settimeout(30)
        connection.connect(path)
        connection.sendall(json.dumps(request).encode() + b"\n")
        buffer = b""
        while True:
            chunk = connection.recv(65536)
            if not chunk:
                print("connection closed", file=sys.stderr)
                return 1
            buffer += chunk
            while b"\n" in buffer:
                line, buffer = buffer.split(b"\n", 1)
                message = json.loads(line)
                if message.get("id") == 1:
                    if "error" in message and message["error"] is not None:
                        print(message["error"], file=sys.stderr)
                        return 1
                    print(json.dumps(message.get("result"), indent=2))
                    return 0


if __name__ == "__main__":
    sys.exit(main())
