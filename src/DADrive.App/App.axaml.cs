// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using DADrive.App.Services;
using DADrive.App.ViewModels;
using DADrive.App.Views;
using DADrive.Ipc;

namespace DADrive.App;

public sealed class App : Application
{
    /// <summary>Set before startup in tests and screenshots, to show the app with a stand-in for the service.</summary>
    internal static IServiceClient? ServiceOverride { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    /// <summary>Dark or light as the desktop asked for it at the start (<see cref="Services.DesktopTheme"/>); null to leave it to the toolkit.</summary>
    internal static Avalonia.Styling.ThemeVariant? DesktopTheme { get; set; }

    public override void OnFrameworkInitializationCompleted()
    {
        if (DesktopTheme is { } theme)
        {
            RequestedThemeVariant = theme;
        }

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Start(desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }

    internal static DesktopInstance? Instance { get; set; }

    private void Start(IClassicDesktopStyleApplicationLifetime desktop)
    {
        IServiceClient service = ServiceOverride ?? new ServiceConnection(SocketPath(), ServiceConnection.FindDaemon());
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var quitting = false;
        var model = new MainWindowViewModel(service, () => { quitting = true; desktop.Shutdown(); }, SessionDesktop.NotifyAsync, DesktopNotices.Current);
        if (Instance is not null) model.Settings.AfterTrayMaintenance(Instance.DesktopMaintenance);
        _ = model.Settings.KeepDocumentTypesCurrentAsync();
        _ = model.Settings.KeepNemoCurrentAsync();
        _ = model.Settings.KeepFilesCurrentAsync();
        _ = model.Settings.KeepDolphinCurrentAsync();

        var window = new MainWindow { DataContext = model };
        desktop.MainWindow = window;
        StatusNotifier? tray = null;
        var checkingTray = ServiceOverride is null;
        bool closing = false;
        desktop.Exit += (_, _) =>
        {
            closing = true;
            Instance?.Closing();
            tray?.Dispose();
        };
        window.Closing += (_, e) =>
        {
            if (quitting || e.IsProgrammatic || e.CloseReason != WindowCloseReason.WindowClosing) return;
            var returnToTray = (tray is not null || checkingTray) && Instance is not null;
            if (!returnToTray && !model.HasAppLock) return;
            e.Cancel = true;
            if (closing) return;
            closing = true;
            window.Hide();
            model.WindowPutAway();
            Instance?.Closing();
            _ = ReturnToTrayAsync(returnToTray ? Instance : null);
        };

        async Task ReturnToTrayAsync(DesktopInstance? instance)
        {
            try
            {
                await model.LockAppAsync();
                if (instance is null)
                {
                    quitting = true;
                    desktop.Shutdown();
                    return;
                }
                await instance.DisposeAsync();
                TrayHandoff.ReplaceWindow();
            }
            catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
            {
                await SessionDesktop.NotifyAsync("DA Drive", ex.Message + " Syncing continues in the background.");
                desktop.Shutdown();
            }
        }
        window.Closed += (_, _) =>
        {
            model.WindowPutAway();
            if (!quitting)
            {
                desktop.Shutdown();
            }
        };
        window.Show();
        var connecting = service.ConnectAsync();
        Instance?.OnWindowReady(request => Dispatcher.UIThread.Post(async () =>
        {
            window.Show();
            window.Activate();
            if (request.AskToQuit)
                model.AskToQuitCommand.Execute(null);
            if (request.Path is { } path)
            {
                await connecting;
                await model.ShowLocalPathAsync(path, request.Share || request.CopyLink, request.CopyLink);
            }
            else if (request.SharedWithMe)
            {
                await connecting;
                await model.ShowSharedWithMeAsync();
            }
        }));
        // A DA Drive of another build was started: this one ends, the sync service left to it (it replaces it).
        Instance?.MakeWayRequested.ContinueWith(_ => Dispatcher.UIThread.Post(() =>
        {
            quitting = true;
            desktop.Shutdown();
        }), TaskScheduler.Default);
        if (ServiceOverride is null)
            _ = SetUpTrayAsync();

        async Task SetUpTrayAsync()
        {
            try
            {
                if (!await SessionDesktop.HasTrayHostAsync()) return;
                var icon = await StatusNotifier.RegisterAsync(quit =>
                    Dispatcher.UIThread.Post(() =>
                    {
                        window.Show();
                        window.Activate();
                        if (quit) model.AskToQuitCommand.Execute(null);
                    }));
                if (closing)
                {
                    icon.Dispose();
                    return;
                }
                tray = icon;
                void Update(object? sender, EventArgs e) => icon.Update(BackgroundTray.Describe(service), BackgroundTray.Badge(service));
                service.Changed += Update;
                Update(null, EventArgs.Empty);
                desktop.Exit += (_, _) => service.Changed -= Update;
            }
            catch (Exception ex) when (StatusNotifier.IsUnavailable(ex))
            {
                // The desktop panel went away while the window was opening.
            }
            finally
            {
                checkingTray = false;
            }
        }
    }

    /// <summary>Where the service listens; the same rule as the service uses.</summary>
    internal static string SocketPath()
    {
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (string.IsNullOrEmpty(runtime) || !Path.IsPathRooted(runtime))
        {
            var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (string.IsNullOrEmpty(dataHome) || !Path.IsPathRooted(dataHome))
            {
                dataHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
            }

            return Path.Combine(dataHome, AppFolders.Name, "run", "daemon.sock");
        }

        return Path.Combine(runtime, AppFolders.Name, "daemon.sock");
    }
}
