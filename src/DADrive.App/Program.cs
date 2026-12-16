// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;
using Avalonia;
using DADrive.App;
using DADrive.App.Services;

if (args is [VideoPlayer.Command, var format, var size, ..])
{
    return ProcessProtection.DisableCoreDumps() ? VideoHost.Run(format, size, args is [_, _, _, "--headless"]) : 1;
}

// This helper lets the desktop identify it before protecting itself and reading the URL from a pipe.
if (args is [BrowserPortal.Command])
{
    return BrowserPortal.RunAsync().GetAwaiter().GetResult();
}

// The window's look, asked of the desktop portal while the portal can still look this process up: once it is protected
// below, the portal refuses it. Nothing private is in the process yet. Only for the window; the commands have no look.
if (args is not [DecryptCommand.Name or OpenCommand.Name or StateCommand.Name, ..] && !ControlCommand.Handles(args) && !AvailabilityCommand.Handles(args))
{
    App.DesktopTheme = DesktopTheme.Read();
}

if (!ProcessProtection.DisableCoreDumps())
{
    Console.Error.WriteLine("DA Drive could not disable crash dumps. Stopping before opening your data.");
    return 1;
}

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

// "dadrive keep|free|auto <path>…": keep items of a folder with files on demand here, or free their space (a file manager's menu).
if (AvailabilityCommand.Handles(args))
{
    return AvailabilityCommand.Run(args);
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

// The invitations said on the desktop are kept across starts: each is said once, not at every start.
DesktopNotices.Current.KeepIn(DesktopNotices.DefaultFile(), TimeSpan.FromSeconds(2));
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

// Clicked, a notice that something was shared with the user opens the window on Shared with me.
DesktopNotices.Current.SayShared = (summary, body) => ClickableNotices.Session.NotifyAsync(summary, body, () => instance.Request(new(SharedWithMe: true)));
DesktopNotices.Current.SayRefused = (summary, body) => ClickableNotices.Session.NotifyAsync(summary, body);

// Clicked, a notice that a program waits for the user's answer opens the window, where the question is.
DesktopNotices.Current.SayHeld = (summary, body) => ClickableNotices.Session.NotifyAsync(summary, body, () => instance.Request(new()));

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
            // The portal cannot inspect this protected process. Use the local file picker.
            .With(new X11PlatformOptions { UseDBusFilePicker = false })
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
