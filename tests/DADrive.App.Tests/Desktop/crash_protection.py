# SPDX-License-Identifier: GPL-3.0-or-later
"""Check Linux crash protection without crashing any process or giving it secrets."""
import ctypes
import ctypes.util
import errno
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time


def can_inspect(pid):
    try:
        os.readlink(f"/proc/{pid}/root")
        return True
    except PermissionError:
        return False


def check_running_reader(app):
    # Establish what the test's own user can normally read of a child on this system.
    caps = int(next(line.split()[1] for line in Path("/proc/self/status").read_text().splitlines()
                    if line.startswith("CapEff:")), 16)
    if caps & (1 << 19):  # CAP_SYS_PTRACE bypasses the protection being observed here.
        return
    with subprocess.Popen(["cat"], stdin=subprocess.PIPE, stdout=subprocess.DEVNULL) as control:
        assert can_inspect(control.pid)
        control.stdin.close()

    with subprocess.Popen([app, "decrypt", "absent", "unused"],
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE) as reader:
        try:
            deadline = time.monotonic() + 10
            while can_inspect(reader.pid):
                assert reader.poll() is None, "Reader exited before input"
                assert time.monotonic() < deadline, "Reader still allows inspection"
                time.sleep(.02)
        finally:
            reader.stdin.close()
            reader.wait(timeout=5)


def check_guard_refusal(app):
    # Block only PR_SET_DUMPABLE in the child. Other runtime and kernel calls proceed normally.
    library = ctypes.util.find_library("seccomp")
    if not library:
        return
    seccomp = ctypes.CDLL(library)
    seccomp.seccomp_init.argtypes = [ctypes.c_uint32]
    seccomp.seccomp_init.restype = ctypes.c_void_p
    seccomp.seccomp_syscall_resolve_name.argtypes = [ctypes.c_char_p]
    seccomp.seccomp_load.argtypes = [ctypes.c_void_p]

    class ArgCompare(ctypes.Structure):
        _fields_ = [("arg", ctypes.c_uint), ("op", ctypes.c_int),
                    ("a", ctypes.c_uint64), ("b", ctypes.c_uint64)]

    seccomp.seccomp_rule_add_array.argtypes = [ctypes.c_void_p, ctypes.c_uint32, ctypes.c_int,
                                               ctypes.c_uint, ctypes.POINTER(ArgCompare)]
    def refuse():
        ctx = seccomp.seccomp_init(0x7fff0000)  # SCMP_ACT_ALLOW
        nr = seccomp.seccomp_syscall_resolve_name(b"prctl")
        rule = ArgCompare(0, 4, 4, 0)  # argument 0 equals PR_SET_DUMPABLE
        if not ctx or seccomp.seccomp_rule_add_array(ctx, 0x50000 | errno.EPERM, nr, 1, ctypes.byref(rule)) or seccomp.seccomp_load(ctx):
            os._exit(125)

    commands = [[app, "decrypt", "--help"], [app]]
    if daemon := os.environ.get("DADRIVE_DAEMON"):
        commands.append([daemon])
    with tempfile.TemporaryDirectory() as home:
        env = dict(os.environ, HOME=home, XDG_DATA_HOME=home, XDG_CONFIG_HOME=home, XDG_RUNTIME_DIR=home,
                   XDG_STATE_HOME=home, DADRIVE_BACKEND="test", DBUS_SESSION_BUS_ADDRESS="unix:path=/nonexistent")
        for command in commands:
            result = subprocess.run(command, env=env, preexec_fn=refuse, stdin=subprocess.DEVNULL,
                                    capture_output=True, timeout=5)
            assert result.returncode == 1 and b"disable crash dumps" in result.stderr, (command, result.returncode, result.stderr)
        assert not list(Path(home).iterdir()), "Private state was opened after guard failure"


check_running_reader(sys.argv[1])
check_guard_refusal(sys.argv[1])
