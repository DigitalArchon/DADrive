// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using Avalonia;
using DADrive.App;

// The window takes the password as it is typed (and hands it to the sync service), and "dadrive decrypt" the DA Drive
// code: if the app crashes, its memory must not be written out as a core file, or handed to the system's crash collector.
Program.KeepOutOfCoreDumps();

// "dadrive decrypt": opens a downloaded encrypted folder in the terminal, without the window or the sync service.
if (args is [DecryptCommand.Name, ..])
{
    return DecryptCommand.Run(args[1..]);
}

return AppBuilder.Configure<App>()
    .UsePlatformDetect()
    .WithInterFont()
    .StartWithClassicDesktopLifetime(args);

internal static partial class Program
{
    private const int RLIMIT_CORE = 4;

    /// <summary>
    /// Sets this process's core-file limit to nothing, for good (the hard limit too). The kernel then writes no core
    /// file, and systemd-coredump, which is given the limit of the process that crashed, stores no core either.
    /// </summary>
    /// <remarks>
    /// Not <c>PR_SET_DUMPABLE</c>, which the sync service uses: it also hides the process's <c>/proc</c> entries from
    /// the desktop portal, which looks the calling app up there before it opens a file dialog or a link for it.
    /// </remarks>
    internal static bool KeepOutOfCoreDumps()
    {
        var none = new RLimit { Current = 0, Maximum = 0 };

        return SetRLimit(RLIMIT_CORE, in none) == 0;
    }

    [LibraryImport("libc", EntryPoint = "setrlimit", SetLastError = true)]
    private static partial int SetRLimit(int resource, in RLimit limit);

    [StructLayout(LayoutKind.Sequential)]
    private struct RLimit
    {
        public ulong Current;
        public ulong Maximum;
    }
}
