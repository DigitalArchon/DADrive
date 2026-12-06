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

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Start(desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// One app per user. Started again while one runs (from the menu, while it sits in the tray), it asks that one to
    /// show its window, and leaves. With <c>--tray</c> (at login) it starts without a window, in the tray; where there is
    /// no tray, it starts the sync service, says so in a notification, and leaves.
    /// </summary>
    private void Start(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var runtime = Path.GetDirectoryName(SocketPath())!;
        Directory.CreateDirectory(runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _instance = ServiceOverride is null ? SingleInstanceLock.TryAcquire(Path.Combine(runtime, "app.lock")) : null;
        var appSocket = Path.Combine(runtime, "app.sock");

        // "dadrive show <path>" (a file manager's "Show in DA Drive") starts it with this: the Drive page, at that item.
        // "dadrive share <path>" (a file manager's "Share…"): the same, with the item's share box open.
        var copyLink = desktop.Args?.Contains(ShowCommand.CopyLinkOption) == true;
        var share = copyLink || desktop.Args?.Contains(ShowCommand.ShareOption) == true;
        var option = copyLink ? ShowCommand.CopyLinkOption : share ? ShowCommand.ShareOption : ShowCommand.Option;
        var showPath = desktop.Args is { } given && Array.IndexOf(given, option) is var at and >= 0 && at + 1 < given.Length ? given[at + 1] : null;
        if (ServiceOverride is null && _instance is null)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = ShowOtherAsync(appSocket, desktop, showPath, share, copyLink);

            return;
        }

        IServiceClient service = ServiceOverride ?? new ServiceConnection(SocketPath(), ServiceConnection.FindDaemon());
        var inTray = desktop.Args?.Contains("--tray") == true;
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        desktop.Exit += (_, _) =>
        {
            _tray?.Dispose();
            _ = _showServer?.DisposeAsync().AsTask();
            _instance?.Dispose();
        };

        var model = new MainWindowViewModel(service, () => desktop.Shutdown(), SessionDesktop.NotifyAsync);
        _ = model.Settings.KeepDocumentTypesCurrentAsync();
        _ = model.Settings.KeepNemoCurrentAsync();
        _ = model.Settings.KeepFilesCurrentAsync();
        _ = model.Settings.KeepDolphinCurrentAsync();
        MainWindow? window = null;

        void Open()
        {
            if (window is null)
            {
                window = new MainWindow { DataContext = model };
                desktop.MainWindow = window;

                // With a tray, closing the window puts DA Drive in the tray; without one, it ends the app. Syncing goes on
                // either way: the service runs on its own.
                window.Closing += (_, e) =>
                {
                    if (_tray is not null && e.CloseReason == WindowCloseReason.WindowClosing && !e.IsProgrammatic)
                    {
                        e.Cancel = true;
                        window.Hide();
                        model.WindowPutAway();
                    }
                };
                window.Closed += (_, _) =>
                {
                    model.WindowPutAway();
                    window = null;
                    if (_tray is null)
                    {
                        desktop.Shutdown();
                    }
                };
            }

            window.Show();
            window.Activate();
        }

        if (!inTray)
        {
            Open();
        }

        if (ServiceOverride is null)
        {
            _showServer = new IpcServer(appSocket, (method, parameters, _unused) =>
            {
                if (method == "show")
                {
                    // Only a path, and only shown (its share box opened, at most): whatever another program of the user's
                    // sends here, it opens a page, and nothing is shared without the user.
                    var path = parameters?["path"]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? parameters["path"]!.GetValue<string>() : null;
                    var toShare = parameters?["share"]?.GetValueKind() == System.Text.Json.JsonValueKind.True;
                    var toCopy = parameters?["copyLink"]?.GetValueKind() == System.Text.Json.JsonValueKind.True;
                    Dispatcher.UIThread.Post(() =>
                    {
                        Open();
                        if (path is not null)
                        {
                            _ = model.ShowLocalPathAsync(path, toShare || toCopy, toCopy);
                        }
                    });
                }

                return Task.FromResult<System.Text.Json.Nodes.JsonNode?>(null);
            }, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            _showServer.Start();
        }

        var connecting = service.ConnectAsync();
        if (showPath is not null)
        {
            _ = ShowWhenConnectedAsync();
        }

        async Task ShowWhenConnectedAsync()
        {
            await connecting;
            Dispatcher.UIThread.Post(() =>
            {
                Open();
                _ = model.ShowLocalPathAsync(showPath, share, copyLink);
            });
        }
        _ = SetUpTrayAsync();

        async Task SetUpTrayAsync()
        {
            var hasTray = ServiceOverride is null
                && await SessionDesktop.WaitForTrayHostAsync(inTray, SessionDesktop.TrayHostLookFor, TimeSpan.FromSeconds(2));
            if (hasTray)
            {
                Dispatcher.UIThread.Post(() => _tray = new Tray(model, Open, () =>
                {
                    Open();
                    model.AskToQuitCommand.Execute(null);
                }));

                return;
            }

            if (inTray)
            {
                // Nowhere to sit: the service is started, the user told, and the app leaves.
                await connecting;
                await SessionDesktop.NotifyAsync(
                    "DA Drive is syncing in the background",
                    "There is no system tray here to show it in. Start DA Drive again to open its window.");
                Dispatcher.UIThread.Post(() => desktop.Shutdown());
            }
        }
    }

    /// <summary>
    /// Asks the app already running to show its window (at an item of a sync folder, if one is given), and leaves;
    /// within a few seconds whatever happens.
    /// </summary>
    private static async Task ShowOtherAsync(string appSocket, IClassicDesktopStyleApplicationLifetime desktop, string? path, bool share, bool copyLink)
    {
        // The other one may have only just started: it holds the lock a moment before its socket is open. Asked again
        // for a while; it ended here without a word.
        var asking = System.Diagnostics.Stopwatch.StartNew();
        var shown = false;
        while (!shown && asking.Elapsed < OtherInstanceWait)
        {
            try
            {
                await using var other = await IpcClient.ConnectAsync(appSocket, TimeSpan.FromSeconds(3), CancellationToken.None);
                await other.CallAsync("show", path is null ? null : new ShowRequest(path, share, copyLink), timeout: TimeSpan.FromSeconds(3));
                shown = true;
            }
            catch (Exception)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250));
            }
        }

        if (!shown)
        {
            await SessionDesktop.NotifyAsync("DA Drive", "DA Drive is already running, but did not answer. Try again in a moment.");
        }

        Dispatcher.UIThread.Post(() => desktop.Shutdown());
    }

    /// <summary>How long a second start asks the app that is running to show itself.</summary>
    private static readonly TimeSpan OtherInstanceWait = TimeSpan.FromSeconds(10);

    private SingleInstanceLock? _instance;
    private IpcServer? _showServer;
    private Tray? _tray;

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
