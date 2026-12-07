// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using Avalonia;
using DADrive.App;
using DADrive.App.Services;

// The window shows the DA Drive code and takes it when it is pasted, and "dadrive decrypt" takes it too: if the app
// crashes, its memory must not be written out as a core file, or handed to the system's crash collector.
Program.KeepOutOfCoreDumps();

// "dadrive decrypt": opens a downloaded encrypted folder in the terminal, without the window or the sync service.
if (args is [DecryptCommand.Name, ..])
{
    return DecryptCommand.Run(args[1..]);
}

// "dadrive open <file>": opens the Proton Doc or Sheet a placeholder file stands for, without the window.
if (args is [OpenCommand.Name, ..])
{
    return OpenCommand.Run(args[1..]);
}

// "dadrive state <path>": what DA Drive knows of an item, and why, without the window (a file manager's "Why is it marked so?").
if (args is [StateCommand.Name, ..])
{
    return StateCommand.Run(args[1..]);
}

// "dadrive status", "dadrive pause [<path>]", "dadrive resume [<path>]": how syncing stands, and pausing or resuming it, without the window.
if (ControlCommand.Handles(args))
{
    return ControlCommand.Run(args);
}

// "dadrive show <path>": the window, on the Drive page at an item of a sync folder (a file manager's "Show in DA Drive").
if (args is [ShowCommand.Name or ShowCommand.ShareName or ShowCommand.CopyLinkName, ..])
{
    if (ShowCommand.WindowArguments(args) is not { } shown)
    {
        Console.Error.WriteLine(ShowCommand.Usage);

        return 2;
    }

    args = shown;
}

// The window needs a desktop session. Without one (a plain SSH login, a service started before the desktop) there is
// nothing to show it on: said in a line, instead of the stack trace the window toolkit ends with.
const string NoDesktop = "DA Drive's window needs a desktop session, and none was found. Start it from the desktop's menu, or from a terminal inside the desktop session.";
if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
{
    Console.Error.WriteLine(NoDesktop);

    return 1;
}

var trayOnly = args is ["--tray"] or ["--tray", _];
if (trayOnly && args.Length == 2)
{
    DesktopNotices.Current.Restore(args[1]);
}

var request = WindowRequest.FromArgs(args);
var runtime = Path.GetDirectoryName(App.SocketPath())!;
var instance = DesktopInstance.StartAsync(runtime, trayOnly, request).GetAwaiter().GetResult();
if (instance is null)
{
    return 0;
}

try
{
    if (trayOnly)
    {
        if (args.Length == 1)
        {
            instance.DesktopMaintenance = Task.Run(BackgroundTray.RefreshDesktopIntegrations);
        }

        // Ends, too, to make way for a DA Drive of another build started meanwhile.
        var waiting = BackgroundTray.WaitForWindowAsync(instance);
        if (Task.WhenAny(waiting, instance.MakeWayRequested).GetAwaiter().GetResult() != waiting || !waiting.Result)
        {
            return 0;
        }
    }
    else
    {
        instance.Request(request);
    }
    App.Instance = instance;
    return ShowDesktop(args);
}
finally
{
    instance.DisposeAsync().AsTask().GetAwaiter().GetResult();
}


static int ShowDesktop(string[] arguments)
{
    try
    {
        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .StartWithClassicDesktopLifetime(arguments);
    }
    catch (Exception ex) when (ex.Message.Contains("XOpenDisplay", StringComparison.Ordinal))
    {
        // A display is named, and cannot be opened (the session it belonged to has ended, or is another user's).
        Console.Error.WriteLine(NoDesktop);

        return 1;
    }
}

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
