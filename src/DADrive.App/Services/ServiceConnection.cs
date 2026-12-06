// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using Avalonia.Threading;
using DADrive.Ipc;

namespace DADrive.App.Services;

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
    /// <exception cref="OperationCanceledException">Given up through <paramref name="cancellationToken"/>: the service is told, and gives the request up too.</exception>
    Task<T?> CallAsync<T>(string method, object? parameters = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="CallAsync{T}"/>
    Task CallAsync(string method, object? parameters = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default);

    /// <summary>Asks the service to stop; if it does not answer within a couple of seconds, ends it.</summary>
    Task QuitServiceAsync();
}

/// <summary>
/// The app's connection to the sync service. It starts the service if it is not running, reconnects when the
/// connection is lost, notices when the service stops answering, and never lets a call wait without limit.
/// </summary>
public sealed class ServiceConnection : IServiceClient, IAsyncDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StartupWait = TimeSpan.FromSeconds(20);

    /// <summary>How many times in <see cref="RestartWindow"/> a service that went away is started again by itself.</summary>
    private const int RestartsAllowed = 3;

    private static readonly TimeSpan RestartWindow = TimeSpan.FromMinutes(5);

    private readonly List<long> _restarts = [];
    private static readonly TimeSpan QuitLimit = TimeSpan.FromSeconds(2);

    /// <summary>How long a service of another build is given to quit before it is ended. Shorter in tests.</summary>
    internal TimeSpan ReplaceWait { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a call waits for the service's answer, unless it names its own limit. Shorter in tests.</summary>
    internal TimeSpan AnswerLimit { get; set; } = IpcClient.DefaultTimeout;

    private readonly string _socketPath;
    private readonly DaemonCommand? _daemon;
    private readonly SemaphoreSlim _connecting = new(1, 1);
    private IpcClient? _client;

    /// <summary>The service's process, as the kernel said when the app last connected: what Quit ends if it does not answer.</summary>
    private ProcessIdentity? _service;
    private volatile bool _quitting;

    /// <summary>
    /// When this app last started a service (a timestamp), 0 for never: one started that has not been reached yet may
    /// still be starting when the app quits, with no ID known to end it by.
    /// </summary>
    private long _startedAt;

    /// <summary>The folder the service's socket, ID file and the app's word to it are in.</summary>
    private string RunDirectory => Path.GetDirectoryName(_socketPath)!;
    private bool _replacedForVersion;
    private ServiceState? _pendingState;
    private readonly Action<Action> _onUiThread;

    /// <param name="onUiThread">Runs something on the window's thread, where everything the connection shows changes.</param>
    public ServiceConnection(string socketPath, DaemonCommand? daemon, Action<Action>? onUiThread = null)
    {
        _socketPath = socketPath;
        _daemon = daemon;
        _onUiThread = onUiThread ?? OnAvaloniaUiThread;
    }

    /// <summary>
    /// How long after the service was found unavailable (not answering, not starting, stopping again and again) the
    /// app tries by itself again, one wait after the other; the last is kept to. Null (tests) for never.
    /// </summary>
    /// <remarks>
    /// Seen on a real account: a service frozen for a minute missed one ping, was shown as "not answering", and was
    /// never looked at again, though it went on syncing; killed later, it was not started again, and nothing said so.
    /// </remarks>
    internal TimeSpan[]? RetryAfter { get; init; } =
        [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)];

    /// <summary>How often the service is asked whether it is still there, and how long it has to answer. Shorter in tests.</summary>
    internal TimeSpan PingEvery { get; init; } = TimeSpan.FromSeconds(10);

    /// <inheritdoc cref="PingEvery"/>
    internal TimeSpan PingLimit { get; init; } = TimeSpan.FromSeconds(5);

    private int _retries;
    private int _retrying;

    /// <summary>How many tries were made by themselves since the user last asked (for tests: that they went on).</summary>
    internal int Retries => Volatile.Read(ref _retries);

    /// <summary>
    /// The service stopped more often than it may be started again by itself (<see cref="RestartsAllowed"/>): from
    /// then on a service that is there is still found, but none is started until the user asks ("Try again"). The
    /// tries that go on by themselves started one every ten seconds otherwise, each a mount of the app's image, a
    /// question to the keyring and an engine start, for as long as the app sat in the tray.
    /// </summary>
    private volatile bool _keepsStopping;

    /// <summary>When the connection in use was made: one that did not last is no reason to start the waits over.</summary>
    private long _connectedAt;

    /// <summary>How long a connection must have lasted for the waits between tries to start over.</summary>
    internal TimeSpan StayedUpAfter { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Tries again by itself for as long as the service stays unavailable: connects to it if it is there (a service
    /// that was only slow is found again), and starts it if it is not. One of these runs at a time.
    /// </summary>
    private async Task RetryWhileUnavailableAsync()
    {
        if (RetryAfter is not { Length: > 0 } waits || Interlocked.Exchange(ref _retrying, 1) != 0)
        {
            return;
        }

        try
        {
            while (!_quitting && _client is null && _unavailable)
            {
                await Task.Delay(waits[Math.Min(_retries, waits.Length - 1)]).ConfigureAwait(false);
                if (_quitting || _client is not null)
                {
                    break;
                }

                _retries++;
                await ConnectCoreAsync(byItself: true).ConfigureAwait(false);
            }
        }
        finally
        {
            Volatile.Write(ref _retrying, 0);
        }

        if (_client is null && !_quitting && _unavailable)
        {
            // Became unavailable again between the last look and the end of this run.
            _ = Task.Run(RetryWhileUnavailableAsync);
        }
    }

    /// <summary>Whether the last word on the connection is that the service is unavailable (set where the status is).</summary>
    private volatile bool _unavailable;

    private static void OnAvaloniaUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.Post(action);
        }
    }

    public event EventHandler? Changed;

    public ConnectionStatus Status { get; private set; } = ConnectionStatus.Connecting;

    public string? Problem { get; private set; }

    public ServiceState? State { get; private set; }

    /// <summary>
    /// How to start the service: through the AppImage the app runs from, or the program next to the app, or where
    /// DADRIVE_DAEMON says (during development).
    /// </summary>
    public static DaemonCommand? FindDaemon() =>
        FindDaemon(Environment.GetEnvironmentVariable, AppContext.BaseDirectory, File.Exists);

    internal static DaemonCommand? FindDaemon(Func<string, string?> environment, string appDirectory, Func<string, bool> exists)
    {
        if (environment("DADRIVE_DAEMON") is { Length: > 0 } given && exists(given))
        {
            return new DaemonCommand(given, []);
        }

        // Inside an AppImage the app's files exist only while the app runs, so the service is started through
        // the AppImage itself: it gets a mount of its own and outlives the window. Only if this app is the one inside
        // it: a program started from another AppImage (a terminal, an editor) inherits these two, and that program must
        // not be started with "--daemon".
        if (environment("APPIMAGE") is { Length: > 0 } appImage && environment("APPDIR") is { Length: > 0 } appDir
            && IsInside(appDirectory, appDir) && exists(appImage))
        {
            return new DaemonCommand(appImage, ["--daemon"]);
        }

        // Copied out of the AppImage (see its AppRun), the app starts the service from the same copy, below, without a
        // mount: the copy stays while anything runs from it.

        // The app and the service live in sibling folders (app/ and daemon/): they use different versions of
        // some of the same libraries, so they cannot share one.
        string[] candidates =
        [
            Path.Combine(appDirectory, "..", "daemon", "dadrive-daemon"),
            Path.Combine(appDirectory, "dadrive-daemon"),
        ];

        return candidates.Select(Path.GetFullPath).Where(exists).Select(path => new DaemonCommand(path, [])).FirstOrDefault();
    }

    /// <summary>
    /// The AppImage this app was copied out of, when it runs from that copy (DADRIVE_UNPACKED, set by the AppImage's
    /// AppRun, is the copy's folder): what the desktop is to start, since the copy goes when another version replaces
    /// it. Null otherwise, and for the two variables inherited by a program started from the app.
    /// </summary>
    internal static string? UnpackedFrom(Func<string, string?> environment, string appDirectory) =>
        environment("DADRIVE_APPIMAGE") is { Length: > 0 } appImage && environment("DADRIVE_UNPACKED") is { Length: > 0 } unpacked
            && Path.IsPathRooted(appImage) && Path.IsPathRooted(unpacked) && IsInside(appDirectory, unpacked)
            ? appImage
            : null;

    private static bool IsInside(string directory, string root)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + "/";
        var top = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + "/";

        return full.StartsWith(top, StringComparison.Ordinal);
    }

    /// <summary>Connects to the service, starting it if need be; never on the window's thread (it starts a process).</summary>
    public Task ConnectAsync() => Task.Run(() => ConnectCoreAsync(byItself: false));

    /// <param name="byItself">Not asked for by the user: the count of tries goes on, and so do the waits between them.</param>
    private async Task ConnectCoreAsync(bool byItself)
    {
        if (!byItself)
        {
            // Asked for: tried in full, starting the service too.
            _retries = 0;
            _keepsStopping = false;
        }

        await _connecting.WaitAsync().ConfigureAwait(false);
        if (_quitting)
        {
            // Quit came first: nothing is started or connected to as the app goes.
            _connecting.Release();

            return;
        }

        // Kept only once it has answered: a service that takes the connection but never answers is let go of, so that
        // trying again really tries again.
        IpcClient? client = null;
        try
        {
            if (_client is { IsConnected: true })
            {
                return;
            }

            SetStatus(ConnectionStatus.Connecting, null);

            ServiceState? state;
            while (true)
            {
                client = await ReachServiceAsync(startIfAbsent: !(byItself && _keepsStopping)).ConfigureAwait(false);
                if (client is null)
                {
                    return;
                }

                // No state, nothing to show: said, with Try again, rather than waiting on a spinner for good.
                state = await client.CallAsync<ServiceState>(Methods.GetState).ConfigureAwait(false)
                    ?? throw new ServiceUnavailableException("The sync service did not say how things stand. Try again.");
                if (state.ServiceVersion == BuildInfo.Version || _replacedForVersion || _daemon is null)
                {
                    break;
                }

                // A service of another build: the app was updated while the old one kept running. It is asked to quit,
                // and the one that came with this app is started in its place, once: if that does not help, it is said.
                _replacedForVersion = true;
                _service = IdentifyService(client.PeerProcessId) ?? _service;
                await ReplaceServiceAsync(client).ConfigureAwait(false);
                client = null;
            }

            _service = IdentifyService(client.PeerProcessId) ?? _service;
            if (_quitting)
            {
                // Reached as the app quits: Quit has dealt with it (by its ID, or by the word left for one starting).
                return;
            }

            Interlocked.Exchange(ref _startedAt, 0);
            var connected = client;
            // Only the latest state counts: if the window is busy when states come in quick succession, those in between
            // are dropped rather than each shown in turn.
            connected.StateReceived += (_, received) =>
            {
                if (Interlocked.Exchange(ref _pendingState, received) is not null)
                {
                    return;
                }

                _onUiThread(() =>
                {
                    var latest = Interlocked.Exchange(ref _pendingState, null);
                    if (connected == _client && latest is not null)
                    {
                        State = latest;
                        Changed?.Invoke(this, EventArgs.Empty);
                    }
                });
            };
            connected.Disconnected += (_, _) => OnDisconnected(connected);

            Volatile.Write(ref _connectedAt, Stopwatch.GetTimestamp());
            _client = connected;
            client = null;
            var mismatch = state?.ServiceVersion == BuildInfo.Version
                ? null
                : $"The sync service running is of another build ({state?.ServiceVersion ?? "older"}) than this app ({BuildInfo.Version}). Quit DA Drive and start it again.";

            _onUiThread(() =>
            {
                State = state;
                SetStatus(ConnectionStatus.Connected, mismatch);
            });

            _ = WatchAsync(connected);
        }
        catch (Exception ex)
        {
            SetStatus(
                ConnectionStatus.Unavailable,
                ex is ServiceUnavailableException or ServiceException ? ex.Message : $"The sync service could not be reached ({ex.GetType().Name}).");
        }
        finally
        {
            if (client is not null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }

            _connecting.Release();
        }
    }

    /// <summary>Connects to the service, starting it first if it is not running; null (with the status set) if it cannot be.</summary>
    /// <param name="startIfAbsent">Whether a service that is not there is started: not by a try made by itself once it keeps stopping.</param>
    private async Task<IpcClient?> ReachServiceAsync(bool startIfAbsent = true)
    {
        var client = await TryConnectAsync().ConfigureAwait(false);
        if (client is not null)
        {
            return client;
        }

        if (!startIfAbsent)
        {
            SetStatus(ConnectionStatus.Unavailable, KeepsStoppingText);

            return null;
        }

        // Said before Quit is looked at, as Quit says it is quitting before it looks at this: either Quit sees that a
        // service is being started (and leaves it word to stop), or this sees that the app is quitting.
        Interlocked.Exchange(ref _startedAt, Stopwatch.GetTimestamp());
        if (_quitting)
        {
            return null;
        }

        // A word left by an earlier quit is old news to the service started now.
        ServiceProcessFile.TakeBackQuitWhileStarting(RunDirectory);
        if (!StartDaemon())
        {
            SetStatus(ConnectionStatus.Unavailable, "The sync service program was not found next to the app.");

            return null;
        }

        var start = Stopwatch.GetTimestamp();
        while (client is null && !_quitting && Stopwatch.GetElapsedTime(start) < StartupWait)
        {
            await Task.Delay(250).ConfigureAwait(false);
            client = await TryConnectAsync().ConfigureAwait(false);
        }

        if (client is null && !_quitting)
        {
            SetStatus(ConnectionStatus.Unavailable, $"The sync service did not start. Its log is in ~/.local/state/{AppFolders.Name}/daemon.log.");
        }

        return client;
    }

    /// <summary>
    /// Has a running service quit, and waits a few seconds for it to be gone, so that the next one can start (only one
    /// runs at a time); one that does not go is ended.
    /// </summary>
    private async Task ReplaceServiceAsync(IpcClient client)
    {
        try
        {
            await client.CallAsync(Methods.Quit, timeout: QuitLimit).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ServiceUnavailableException or ServiceException)
        {
            // Not answered: ended below if it does not go.
        }

        await client.DisposeAsync().ConfigureAwait(false);

        if (_service is not { } old)
        {
            // Not known for what it is: given the time to go all the same.
            await Task.Delay(ReplaceWait).ConfigureAwait(false);
        }
        else if (!await GoneAsync(old, ReplaceWait).ConfigureAwait(false))
        {
            await EndServiceAsync(old).ConfigureAwait(false);
        }
    }

    public async Task<T?> CallAsync<T>(string method, object? parameters = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var client = _client is { IsConnected: true } connected ? connected : throw new ServiceUnavailableException("Not connected to the sync service");

        return await client.CallAsync<T>(method, parameters, timeout, cancellationToken).ConfigureAwait(false);
    }

    public async Task CallAsync(string method, object? parameters = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var client = _client is { IsConnected: true } connected ? connected : throw new ServiceUnavailableException("Not connected to the sync service");

        await client.CallAsync(method, parameters, timeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Quits the service. One that answers stops by itself, within limits of its own; one that does not (or has not
    /// started answering yet) is ended before this returns, so that nothing is left running when the app is gone.
    /// </summary>
    public async Task QuitServiceAsync()
    {
        _quitting = true;
        Thread.MemoryBarrier();

        // A service this app started and has not reached yet may be anywhere in its start, with or without its ID
        // written: it is left word to stop, before its ID is looked for. One that has not looked for the word yet stops
        // on it; one that has looked had written its ID before, and is found by it below.
        var startedAt = Interlocked.Read(ref _startedAt);
        if (startedAt != 0
            && Stopwatch.GetElapsedTime(startedAt) < ServiceProcessFile.QuitWhileStartingHolds
            && _client is not { IsConnected: true })
        {
            ServiceProcessFile.AskStartingToQuit(RunDirectory);
        }

        // Known before the call, from the connection or, before the service answers, from the file it writes at start.
        var service = _service is { } known && known.IsAlive ? known : ServiceProcessFile.Read(Path.Combine(RunDirectory, ServiceProcessFile.Name));
        try
        {
            if (_client is { IsConnected: true } client)
            {
                await client.CallAsync(Methods.Quit, timeout: QuitLimit).ConfigureAwait(false);

                return;
            }
        }
        catch (ServiceUnavailableException)
        {
            // It did not answer: ended below.
        }
        catch (ServiceException)
        {
            return;
        }

        if (service is not null)
        {
            await EndServiceAsync(service).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ends a service that does not answer: asked to stop (SIGTERM), then made to (SIGKILL) if it is still there a few
    /// seconds later. Never waits long: one stuck on a dead disk cannot even be killed until the disk lets go, and is left.
    /// </summary>
    private async Task EndServiceAsync(ProcessIdentity service)
    {
        if (!service.IsAlive)
        {
            return;
        }

        Signal(service.Pid, "TERM");
        if (await GoneAsync(service, KillAfter).ConfigureAwait(false))
        {
            return;
        }

        Signal(service.Pid, "KILL");
        await GoneAsync(service, TimeSpan.FromSeconds(1)).ConfigureAwait(false);
    }

    /// <summary>Waits for the process to be gone, up to <paramref name="limit"/>.</summary>
    /// <returns>Whether it is gone.</returns>
    private static async Task<bool> GoneAsync(ProcessIdentity process, TimeSpan limit)
    {
        var start = Stopwatch.GetTimestamp();
        while (process.IsAlive)
        {
            if (Stopwatch.GetElapsedTime(start) >= limit)
            {
                return false;
            }

            await Task.Delay(100).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// The process at the other end of the connection, if it is DA Drive's service: the program its command line names
    /// is <c>dadrive-daemon</c> (also inside the AppImage, whose start script runs it in its own place). Not a test of
    /// "daemon" anywhere in the command line, which <c>gnome-keyring-daemon --daemonize</c> passes too.
    /// </summary>
    internal static ProcessIdentity? IdentifyService(int? pid) =>
        pid is { } id && ProcessIdentity.Of(id) is { } found && Path.GetFileName(found.Program) == "dadrive-daemon" ? found : null;

    /// <summary>Sends a signal with <c>kill</c>, waiting a second at most for it to run.</summary>
    private static void Signal(int pid, string signal)
    {
        try
        {
            using var kill = Process.Start(new ProcessStartInfo("kill", [$"-{signal}", pid.ToString(System.Globalization.CultureInfo.InvariantCulture)]) { UseShellExecute = false });
            kill?.WaitForExit(1000);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // No kill program: nothing more can be done from here.
        }
    }

    /// <summary>How long a service asked to stop (SIGTERM) is given before it is made to.</summary>
    internal TimeSpan KillAfter { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Asks the service now and then whether it is still there. One that stops answering is shown as not answering, with
    /// Try again and Quit, instead of the window going on as if all were well.
    /// </summary>
    private async Task WatchAsync(IpcClient client)
    {
        while (!_quitting && client == _client && client.IsConnected)
        {
            await Task.Delay(PingEvery).ConfigureAwait(false);
            if (_quitting || client != _client)
            {
                return;
            }

            try
            {
                await client.CallAsync(Methods.Ping, timeout: PingLimit).ConfigureAwait(false);
            }
            catch (ServiceException)
            {
                // It answered.
            }
            catch (ServiceUnavailableException)
            {
                if (_quitting || client != _client)
                {
                    return;
                }

                _client = null;
                SetStatus(ConnectionStatus.Unavailable, "The sync service is not answering. Try again, or quit DA Drive.");
                await client.DisposeAsync().ConfigureAwait(false);

                return;
            }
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
            var client = await IpcClient.ConnectAsync(_socketPath, ConnectTimeout, CancellationToken.None).ConfigureAwait(false);
            client.AnswerLimit = AnswerLimit;

            return client;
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

    private static string KeepsStoppingText => $"The sync service keeps stopping. Its log is in ~/.local/state/{AppFolders.Name}/daemon.log.";

    private void OnDisconnected(IpcClient client)
    {
        if (_quitting || client != _client)
        {
            return;
        }

        _client = null;

        // A service that keeps stopping is not started again and again: after a few times it is said, with Try again.
        var now = Stopwatch.GetTimestamp();
        _restarts.RemoveAll(t => Stopwatch.GetElapsedTime(t, now) > RestartWindow);
        _restarts.Add(now);
        // A connection that lasted starts the waits between tries over; one that did not leaves them growing.
        if (Stopwatch.GetElapsedTime(Volatile.Read(ref _connectedAt), now) >= StayedUpAfter)
        {
            _retries = 0;
        }

        if (_restarts.Count > RestartsAllowed)
        {
            _keepsStopping = true;
            SetStatus(ConnectionStatus.Unavailable, KeepsStoppingText);

            return;
        }

        SetStatus(ConnectionStatus.Connecting, "The connection to the sync service was lost; reconnecting…");

        // The service went away: start it again, as on startup. As a try of its own, not as the user's "Try again":
        // that starts the waits between tries over, and they then started over at every reconnect, not only after a
        // connection that lasted.
        _ = Task.Run(async () =>
        {
            await Task.Delay(1000).ConfigureAwait(false);
            await ConnectCoreAsync(byItself: true).ConfigureAwait(false);
        });
    }

    private void SetStatus(ConnectionStatus status, string? problem)
    {
        _unavailable = status == ConnectionStatus.Unavailable;
        if (_unavailable && !_quitting)
        {
            _ = Task.Run(RetryWhileUnavailableAsync);
        }

        _onUiThread(() =>
        {
            Status = status;
            Problem = problem;
            Changed?.Invoke(this, EventArgs.Empty);
        });
    }
}
