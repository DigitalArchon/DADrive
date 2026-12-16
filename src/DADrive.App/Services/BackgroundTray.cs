// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.App.ViewModels;
using DADrive.Ipc;

namespace DADrive.App.Services;

internal static class BackgroundTray
{
    internal static void RefreshDesktopIntegrations()
    {
        if (ViewModels.SettingsViewModel.IsTestDrive)
        {
            return;
        }

        var data = DocumentFileTypes.DataHome(Environment.GetEnvironmentVariable);
        var program = Autostart.Program(Environment.GetEnvironmentVariable, AppContext.BaseDirectory, Environment.ProcessPath);
        Autostart.KeepCurrent(Autostart.EntryPath(Environment.GetEnvironmentVariable), program, data);
        new DocumentFileTypes(data).KeepCurrent(program);
        new NemoExtension(data).KeepCurrent(program);
        new NemoExtension(data, files: true).KeepCurrent(program);
        DolphinExtension.ForThisUser(Environment.GetEnvironmentVariable).KeepCurrent(program);
    }

    internal static async Task<bool> WaitForWindowAsync(DesktopInstance instance)
    {
        var gate = new Lock();
        await using var service = new ServiceConnection(App.SocketPath(), ServiceConnection.FindDaemon(),
            action => { lock (gate) action(); });
        var connecting = service.ConnectAsync();
        _ = connecting.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

        return await StayAsync(instance, service, gate, BackgroundDesktop.Session).ConfigureAwait(false);
    }

    /// <summary>The first notice where there is no tray: said once on this computer.</summary>
    internal const string NoTrayTitle = "DA Drive syncs in the background";

    internal const string NoTrayBody =
        "There is no system tray here to show it in. DA Drive tells you on the desktop when something needs you. " +
        "To open its window, start DA Drive again from your applications.";

    /// <summary>
    /// Until the window is asked for (true) or the process is to end (false): what needs the user is said on the desktop,
    /// and where there is a tray, DA Drive's icon is in it.
    /// </summary>
    /// <remarks>
    /// Without a tray (stock GNOME has none without an extension, and a panel can be restarted) this process used to say
    /// that DA Drive syncs in the background, and end: with the window closed, nothing said anything on the desktop any
    /// more, not a program held waiting for the user's answer to open files on demand (it waited up to ten minutes, then
    /// got "permission denied"), nor a refused deletion, nor anything shared. Now it stays, without an icon, says what
    /// needs the user as it does with one, keeps looking for a tray, and puts the icon in one that comes (a panel started
    /// late, or back after a restart). It ends with the window's "Quit DA Drive", or for another build of DA Drive.
    /// </remarks>
    internal static async Task<bool> StayAsync(DesktopInstance instance, IServiceClient service, Lock gate, BackgroundDesktop desktop)
    {
        ITrayIcon? tray = null;

        // What each status message left behind is given back once they stop coming for a while.
        using var memory = new QuietMemory();
        void Refresh(object? sender, EventArgs e)
        {
            memory.Touch();
            tray?.Update(Describe(service), Badge(service));
            if (service.State is { } state)
                desktop.Notices.Update(state, desktop.Notify, desktop.Notify);
        }

        lock (gate)
        {
            service.Changed += Refresh;
            Refresh(null, EventArgs.Empty);
        }

        try
        {
            var lookFor = desktop.LookAtStartFor;
            var lookEvery = desktop.LookAtStartEvery;
            while (true)
            {
                using var search = new CancellationTokenSource();
                var looking = SessionDesktop.WaitForTrayHostAsync(true, lookFor, lookEvery, desktop.HasTrayHost, search.Token);
                if (await Task.WhenAny(looking, instance.OpenRequested).ConfigureAwait(false) == instance.OpenRequested)
                {
                    await search.CancelAsync().ConfigureAwait(false);
                    return true;
                }

                if (await looking.ConfigureAwait(false))
                {
                    ITrayIcon? icon = null;
                    try
                    {
                        icon = await desktop.RegisterTray(quit => instance.Request(new(AskToQuit: quit))).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (StatusNotifier.IsUnavailable(ex))
                    {
                        // A panel can disappear between discovering it and registering with it.
                    }

                    if (icon is not null)
                    {
                        lock (gate)
                        {
                            tray = icon;
                            Refresh(null, EventArgs.Empty);
                        }

                        try
                        {
                            await Task.WhenAny(instance.OpenRequested, icon.Disconnected).ConfigureAwait(false);
                        }
                        finally
                        {
                            lock (gate) tray = null;
                            icon.Dispose();
                        }

                        if (instance.OpenRequested.IsCompleted)
                            return !instance.CloseUnlessRequested();

                        // The panel went away (restarted, most often): what needs the user is still said, and the icon
                        // goes back in a panel that comes, looked for often at first, as one restarting comes back soon.
                        lookFor = desktop.LookAtStartFor;
                        lookEvery = desktop.LookAtStartEvery;
                        continue;
                    }
                }

                if (!desktop.NoTraySaid())
                {
                    desktop.NoteNoTraySaid();
                    _ = desktop.Notify(NoTrayTitle, NoTrayBody);
                }

                // A tray may come later (the extension turned on, another panel started): looked for now and then.
                lookFor = TimeSpan.MaxValue;
                lookEvery = desktop.LookLaterEvery;
            }
        }
        finally
        {
            lock (gate) service.Changed -= Refresh;
        }
    }

    /// <summary>The badge for the tray icon: what the service's state comes to at a glance.</summary>
    internal static TrayBadge Badge(IServiceClient service)
    {
        if (service.Status != ConnectionStatus.Connected || service.State is not { } state)
            return TrayBadge.Offline;
        if (!state.Account.SignedIn)
            return state.Account.Starting ? TrayBadge.Syncing : TrayBadge.Attention;
        return state.Status switch
        {
            // A folder paused is not synced: the others up to date do not make it so (review of 16 December, A1).
            OverallStatus.UpToDate => state.Folders.Any(f => f.Status == FolderStatus.Paused) ? TrayBadge.Paused : TrayBadge.Synced,
            OverallStatus.Syncing or OverallStatus.Starting => TrayBadge.Syncing,
            OverallStatus.Paused => TrayBadge.Paused,
            OverallStatus.NeedsAttention or OverallStatus.Failed => TrayBadge.Attention,
            OverallStatus.Offline => TrayBadge.Offline,
            _ => TrayBadge.None,
        };
    }

    internal static string Describe(IServiceClient service)
    {
        if (service.Status != ConnectionStatus.Connected || service.State is not { } state)
            return "Not connected to the sync service";
        if (!state.Account.SignedIn)
            return state.Account.Starting ? "Starting…" : "Signed out";
        return MainWindowViewModel.StatusOf(state);
    }
}

/// <summary>DA Drive's icon in a tray: <see cref="StatusNotifier"/>, or a stand-in in tests.</summary>
internal interface ITrayIcon : IDisposable
{
    void Update(string status, TrayBadge badge);

    /// <summary>Completed when the panel showing it went away.</summary>
    Task Disconnected { get; }
}

/// <summary>What the background process asks of the desktop session: the session's own, unless a test gives others.</summary>
internal sealed class BackgroundDesktop
{
    public required Func<Task<bool>> HasTrayHost { get; init; }

    public required Func<Action<bool>, Task<ITrayIcon>> RegisterTray { get; init; }

    public required Func<string, string, Task> Notify { get; init; }

    /// <summary>Whether DA Drive said before, on this computer, that it goes on without a tray.</summary>
    public required Func<bool> NoTraySaid { get; init; }

    public required Action NoteNoTraySaid { get; init; }

    public DesktopNotices Notices { get; init; } = DesktopNotices.Current;

    /// <summary>How long a tray is looked for, often, at login: the panel can come up after DA Drive.</summary>
    public TimeSpan LookAtStartFor { get; init; } = SessionDesktop.TrayHostLookFor;

    public TimeSpan LookAtStartEvery { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How often a tray is looked for after that: one asks the bus a question, given three seconds at most.</summary>
    public TimeSpan LookLaterEvery { get; init; } = TimeSpan.FromSeconds(30);

    public static BackgroundDesktop Session { get; } = new()
    {
        HasTrayHost = SessionDesktop.HasTrayHostAsync,
        RegisterTray = async open => await StatusNotifier.RegisterAsync(open).ConfigureAwait(false),
        Notify = SessionDesktop.NotifyAsync,
        NoTraySaid = () => NoTrayMark.Said(TimeSpan.FromSeconds(2)),
        NoteNoTraySaid = NoTrayMark.Note,
    };
}

/// <summary>
/// That DA Drive said on this computer that it goes on without a tray: an empty file beside the invitations said
/// (<c>$XDG_STATE_HOME/dadrive/no-tray-said</c>). Looked at off the caller's thread, for a limited time: a home folder that
/// does not answer counts as said (better not said than said at every login).
/// </summary>
internal static class NoTrayMark
{
    private static string File => Path.Combine(Path.GetDirectoryName(DesktopNotices.DefaultFile())!, "no-tray-said");

    public static bool Said(TimeSpan limit)
    {
        var looking = Task.Run(() => System.IO.File.Exists(File));
        _ = looking.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        try
        {
            return !looking.Wait(limit) || looking.Result;
        }
        catch (AggregateException)
        {
            return true;
        }
    }

    public static void Note()
    {
        var writing = Task.Run(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File)!);
            System.IO.File.WriteAllBytes(File, []);
        });
        _ = writing.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }
}
