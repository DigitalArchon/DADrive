// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using Avalonia.Threading;
using Stowage.Ipc;

namespace Stowage.App.Services;

public enum ConnectionStatus
{
    Connecting,
    Connected,

    /// <summary>The service is not running and could not be started, or stopped answering.</summary>
    Unavailable,
}

/// <summary>A program to run, with its arguments, to start the sync service.</summary>
public sealed record DaemonCommand(string File, IReadOnlyList<string> Arguments);

/// <summary>What the app's screens use to reach the sync service. A fake one stands in for it in tests.</summary>
public interface IServiceClient
{
    ConnectionStatus Status { get; }

    /// <summary>Why the service cannot be reached, in words for the user.</summary>
    string? Problem { get; }

    ServiceState? State { get; }

    /// <summary>The connection or the state changed. Raised on the UI thread.</summary>
    event EventHandler? Changed;

    Task ConnectAsync();

    /// <exception cref="ServiceException">The service refused, with a message for the user.</exception>
    /// <exception cref="ServiceUnavailableException">No answer in time.</exception>
    Task<T?> CallAsync<T>(string method, object? parameters = null, TimeSpan? timeout = null);

    Task CallAsync(string method, object? parameters = null, TimeSpan? timeout = null);

    /// <summary>Asks the service to stop. Gives up waiting after a couple of seconds.</summary>
    Task QuitServiceAsync();
}

/// <summary>
/// The app's connection to the sync service. It starts the service if it is not running, reconnects when the
/// connection is lost, and never lets a call wait without limit.
/// </summary>
public sealed class ServiceConnection : IServiceClient, IAsyncDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StartupWait = TimeSpan.FromSeconds(20);

    private readonly string _socketPath;
    private readonly DaemonCommand? _daemon;
    private readonly SemaphoreSlim _connecting = new(1, 1);
    private IpcClient? _client;
    private bool _quitting;

    public ServiceConnection(string socketPath, DaemonCommand? daemon)
    {
        _socketPath = socketPath;
        _daemon = daemon;
    }

    public event EventHandler? Changed;

    public ConnectionStatus Status { get; private set; } = ConnectionStatus.Connecting;

    public string? Problem { get; private set; }

    public ServiceState? State { get; private set; }

    /// <summary>
    /// How to start the service: through the AppImage the app runs from, or the program next to the app, or where
    /// STOWAGE_DAEMON says (during development).
    /// </summary>
    public static DaemonCommand? FindDaemon() =>
        FindDaemon(Environment.GetEnvironmentVariable, AppContext.BaseDirectory, File.Exists);

    internal static DaemonCommand? FindDaemon(Func<string, string?> environment, string appDirectory, Func<string, bool> exists)
    {
        if (environment("STOWAGE_DAEMON") is { Length: > 0 } given && exists(given))
        {
            return new DaemonCommand(given, []);
        }

        // Inside an AppImage the app's files exist only while the app runs, so the service is started through
        // the AppImage itself: it gets a mount of its own and outlives the window.
        if (environment("APPIMAGE") is { Length: > 0 } appImage && environment("APPDIR") is { Length: > 0 } && exists(appImage))
        {
            return new DaemonCommand(appImage, ["--daemon"]);
        }

        // The app and the service live in sibling folders (app/ and daemon/): they use different versions of
        // some of the same libraries, so they cannot share one.
        string[] candidates =
        [
            Path.Combine(appDirectory, "..", "daemon", "stowage-daemon"),
            Path.Combine(appDirectory, "stowage-daemon"),
        ];

        return candidates.Select(Path.GetFullPath).Where(exists).Select(path => new DaemonCommand(path, [])).FirstOrDefault();
    }

    public async Task ConnectAsync()
    {
        await _connecting.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_client is { IsConnected: true })
            {
                return;
            }

            SetStatus(ConnectionStatus.Connecting, null);

            var client = await TryConnectAsync().ConfigureAwait(false);
            if (client is null)
            {
                if (!StartDaemon())
                {
                    SetStatus(ConnectionStatus.Unavailable, "The sync service program was not found next to the app.");

                    return;
                }

                var start = Stopwatch.GetTimestamp();
                while (client is null && Stopwatch.GetElapsedTime(start) < StartupWait)
                {
                    await Task.Delay(250).ConfigureAwait(false);
                    client = await TryConnectAsync().ConfigureAwait(false);
                }

                if (client is null)
                {
                    SetStatus(ConnectionStatus.Unavailable, "The sync service did not start. Its log is in ~/.local/state/stowage/daemon.log.");

                    return;
                }
            }

            client.StateReceived += (_, state) => Dispatcher.UIThread.Post(() =>
            {
                State = state;
                Changed?.Invoke(this, EventArgs.Empty);
            });
            client.Disconnected += (_, _) => OnDisconnected(client);
            _client = client;

            var state = await client.CallAsync<ServiceState>(Methods.GetState).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                State = state;
                SetStatus(ConnectionStatus.Connected, null);
            });
        }
        catch (Exception ex) when (ex is ServiceUnavailableException or ServiceException)
        {
            SetStatus(ConnectionStatus.Unavailable, ex.Message);
        }
        finally
        {
            _connecting.Release();
        }
    }

    public async Task<T?> CallAsync<T>(string method, object? parameters = null, TimeSpan? timeout = null)
    {
        var client = _client is { IsConnected: true } connected ? connected : throw new ServiceUnavailableException("Not connected to the sync service");

        return await client.CallAsync<T>(method, parameters, timeout).ConfigureAwait(false);
    }

    public async Task CallAsync(string method, object? parameters = null, TimeSpan? timeout = null)
    {
        var client = _client is { IsConnected: true } connected ? connected : throw new ServiceUnavailableException("Not connected to the sync service");

        await client.CallAsync(method, parameters, timeout).ConfigureAwait(false);
    }

    public async Task QuitServiceAsync()
    {
        _quitting = true;
        try
        {
            if (_client is { IsConnected: true } client)
            {
                await client.CallAsync(Methods.Quit, timeout: TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is ServiceUnavailableException or ServiceException)
        {
            // Quitting goes ahead regardless.
        }
    }

    public async ValueTask DisposeAsync()
    {
        _quitting = true;
        if (_client is not null)
        {
            await _client.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<IpcClient?> TryConnectAsync()
    {
        try
        {
            return await IpcClient.ConnectAsync(_socketPath, ConnectTimeout, CancellationToken.None).ConfigureAwait(false);
        }
        catch (ServiceUnavailableException)
        {
            return null;
        }
    }

    /// <summary>
    /// Starts the service in a session of its own, so that it keeps running when the app (or the terminal it was
    /// started from) goes away.
    /// </summary>
    private bool StartDaemon()
    {
        if (_daemon is null)
        {
            return false;
        }

        try
        {
            var info = new ProcessStartInfo("setsid", ["-f", _daemon.File, .. _daemon.Arguments])
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
            };

            using var process = Process.Start(info);

            return process is not null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private void OnDisconnected(IpcClient client)
    {
        if (_quitting || client != _client)
        {
            return;
        }

        Dispatcher.UIThread.Post(() => SetStatus(ConnectionStatus.Connecting, "The connection to the sync service was lost; reconnecting…"));

        // The service went away: start it again, as on startup.
        _ = Task.Run(async () =>
        {
            await Task.Delay(1000).ConfigureAwait(false);
            await ConnectAsync().ConfigureAwait(false);
        });
    }

    private void SetStatus(ConnectionStatus status, string? problem)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetStatus(status, problem));

            return;
        }

        Status = status;
        Problem = problem;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
