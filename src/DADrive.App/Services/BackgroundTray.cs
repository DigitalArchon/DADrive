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
        using var search = new CancellationTokenSource();
        var watching = SessionDesktop.WaitForTrayHostAsync(true, SessionDesktop.TrayHostLookFor, TimeSpan.FromSeconds(2), cancellationToken: search.Token);
        if (await Task.WhenAny(watching, instance.OpenRequested) == instance.OpenRequested)
        {
            await search.CancelAsync();
            return true;
        }

        if (await watching)
        {
            try
            {
                using var tray = await StatusNotifier.RegisterAsync(quit => instance.Request(new(AskToQuit: quit)));

                // What each status message left behind is given back once they stop coming for a while.
                using var memory = new QuietMemory();
                void Refresh(object? sender, EventArgs e)
                {
                    memory.Touch();
                    tray.Update(Describe(service), Badge(service));
                    if (service.State is { } state)
                        DesktopNotices.Current.Update(state, SessionDesktop.NotifyAsync, SessionDesktop.NotifyAsync);
                }
                lock (gate)
                {
                    service.Changed += Refresh;
                    Refresh(null, EventArgs.Empty);
                }
                try { await Task.WhenAny(instance.OpenRequested, tray.Disconnected); }
                finally { lock (gate) service.Changed -= Refresh; }
                return !instance.CloseUnlessRequested();
            }
            catch (Exception ex) when (StatusNotifier.IsUnavailable(ex))
            {
                // A panel can disappear between discovering it and registering with it.
            }
        }

        if (await Task.WhenAny(connecting, instance.OpenRequested) == instance.OpenRequested)
            return true;
        await SessionDesktop.NotifyAsync("DA Drive is syncing in the background",
            "There is no system tray here to show it in. Start DA Drive again to open its window.");
        return !instance.CloseUnlessRequested();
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
            OverallStatus.UpToDate => TrayBadge.Synced,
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
