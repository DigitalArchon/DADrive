// SPDX-License-Identifier: GPL-3.0-or-later

using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DADrive.App.Services;

/// <summary>Replace the Linux process image. The kernel drops every window mapping, and the sync daemon keeps running.</summary>
internal static partial class TrayHandoff
{
    internal static void ReplaceWindow()
    {
        // AppRun keeps a copy in use while a process runs from it. Executing the same apphost preserves that
        // guarantee across the handoff, even if the original AppImage has since been moved or updated.
        var appHost = Environment.ProcessPath ?? throw new IOException("Could not locate the running DA Drive program.");
        // Preserve notification deduplication without putting the reminder text in the process arguments.
        string notices = DesktopNotices.Current.Export();
        string[] args = Path.GetFileName(appHost) == "dotnet"
            ? [appHost, typeof(TrayHandoff).Assembly.Location, "--tray", notices]
            : [appHost, "--tray", notices];
        var strings = args.Select(Marshal.StringToCoTaskMemUTF8).ToArray();
        try
        {
            unsafe
            {
                nint* argv = stackalloc nint[strings.Length + 1];
                for (var i = 0; i < strings.Length; i++)
                {
                    argv[i] = strings[i];
                }

                argv[strings.Length] = 0;
                Exec(appHost, argv);
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not return DA Drive to the tray.");
            }
        }
        finally
        {
            foreach (var value in strings)
            {
                Marshal.FreeCoTaskMem(value);
            }
        }
    }

    [LibraryImport("libc", EntryPoint = "execv", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static unsafe partial int Exec(string file, nint* arguments);
}
