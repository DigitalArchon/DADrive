// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;

namespace DADrive.Ipc;

public static partial class ProcessProtection
{
    // RLIMIT_CORE is ignored when the kernel pipes a core to a crash collector.
    // exec resets dumpability, so every executable applies this before reading private data.
    public static bool DisableCoreDumps() => Prctl(4 /* PR_SET_DUMPABLE */, 0, 0, 0, 0) == 0;

    [LibraryImport("libc", EntryPoint = "prctl")]
    private static partial int Prctl(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);
}
