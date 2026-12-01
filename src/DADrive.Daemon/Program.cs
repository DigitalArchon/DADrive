// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using DADrive.Core;
using DADrive.Core.Backend;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Core.Configuration;
using DADrive.Core.Logging;
using DADrive.Ipc;
using DADrive.Secrets;

// The sync service: runs in the background from login, so syncing goes on with the window closed. The app
// talks to it over a private socket. Quitting the app quits this too.
//
// DADRIVE_BACKEND=test runs it against the in-memory stand-in Drive, for development; nothing leaves the computer. It
// then keeps to folders of its own ("dadrive-test"), so it can never touch a real setup.

// It holds the session, the key password and the unlocked keys in memory: a crash must not write them to a core file
// (systemd-coredump keeps those by default on several distributions), and no other process of the user's may read its
// memory. Not dumpable does both.
if (ProcessGuard.SetNotDumpable() != 0)
{
    Console.Error.WriteLine("dadrive-daemon: could not keep its memory out of crash dumps");
}

var paths = DADrivePaths.FromEnvironment();
paths.EnsureExist();

using var instance = SingleInstanceLock.TryAcquire(Path.Combine(paths.RuntimeDirectory, "daemon.lock"));
if (instance is null)
{
    Console.Error.WriteLine("dadrive-daemon: the sync service is already running");

    return 0;
}

// Before anything that can take long (the keyring): Quit in the app can then end this even before it answers.
File.WriteAllText(paths.ProcessIdFile, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));

var stateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
if (string.IsNullOrEmpty(stateHome) || !Path.IsPathRooted(stateHome))
{
    stateHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");
}

// The detailed log (Settings) goes to a file of its own, deleted when it is turned off.
using var log = new FileLoggerProvider(Path.Combine(stateHome, AppFolders.Name, "daemon.log"), Path.Combine(stateHome, AppFolders.Name, "daemon-detailed.log"));
var logger = log.CreateLogger("Daemon");

var backendKind = Environment.GetEnvironmentVariable("DADRIVE_BACKEND") ?? "proton";
IBackendProvider provider = backendKind == "test"
    ? new TestBackendProvider(paths.DataDirectory, log.CreateLogger("TestDrive"))
    : new ProtonBackendProvider(log);

logger.LogInformation("Starting, backend {Backend}", provider.Kind);

var service = new DADriveService(paths, provider, new KeyringSecretStore("default", log.CreateLogger("Keyring")), log, detailedLog: log);
var shutdown = new TaskCompletionSource();
var requests = new RequestDispatcher(service, () => shutdown.TrySetResult());

await using var server = new IpcServer(paths.SocketPath, requests.HandleAsync, log.CreateLogger("Ipc"));
server.Start();

// State goes to the app at most five times a second, however often it changes.
var stateDue = 0;
service.Changed += (_, _) =>
{
    if (Interlocked.Exchange(ref stateDue, 1) == 0)
    {
        _ = Task.Delay(200).ContinueWith(
            _ =>
            {
                Interlocked.Exchange(ref stateDue, 0);
                server.Broadcast(Protocol.StateEvent, Protocol.ToNode(service.GetState()));
            },
            TaskScheduler.Default);
    }
};

using var onTerminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
{
    context.Cancel = true;
    shutdown.TrySetResult();
});
using var onInterrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, context =>
{
    context.Cancel = true;
    shutdown.TrySetResult();
});

// Quit and SIGTERM are acted on at once, even while starting: opening the keyring alone can wait minutes for the user.
using var starting = new CancellationTokenSource();
var started = Task.Run(async () =>
{
    try
    {
        await service.StartAsync(starting.Token);
    }
    catch (OperationCanceledException) when (starting.IsCancellationRequested)
    {
        logger.LogInformation("Starting was given up: the service is quitting");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Starting failed");
    }
});

await shutdown.Task;
logger.LogInformation("Stopping");
await starting.CancelAsync();
if (!started.IsCompleted)
{
    // Given a moment to let go; whatever it is stuck on is left behind with the rest.
    await Task.WhenAny(started, Task.Delay(TimeSpan.FromSeconds(2)));
}

// Quitting always ends the service: whatever has not stopped within the limit is left behind.
var stopped = service.StopAsync().WaitAsync(TimeSpan.FromSeconds(15));
try
{
    await stopped;
}
catch (TimeoutException)
{
    logger.LogWarning("Not everything stopped in time; quitting anyway");
}

logger.LogInformation("Stopped");
File.Delete(paths.ProcessIdFile);

return 0;

/// <summary>Keeps the service's memory to itself.</summary>
internal static partial class ProcessGuard
{
    private const int PR_SET_DUMPABLE = 4;

    /// <summary>No core file is written for the process, and other processes of the user's cannot attach to it.</summary>
    /// <returns>0, or -1 if it could not be set.</returns>
    public static int SetNotDumpable() => Prctl(PR_SET_DUMPABLE, 0, 0, 0, 0);

    [LibraryImport("libc", EntryPoint = "prctl", SetLastError = true)]
    private static partial int Prctl(int option, ulong arg2, ulong arg3, ulong arg4, ulong arg5);
}
