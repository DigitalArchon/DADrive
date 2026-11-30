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
// DADRIVE_BACKEND=test runs it against the in-memory stand-in Drive, for development; nothing leaves the computer.

var paths = DADrivePaths.FromEnvironment();
paths.EnsureExist();

using var instance = SingleInstanceLock.TryAcquire(Path.Combine(paths.RuntimeDirectory, "daemon.lock"));
if (instance is null)
{
    Console.Error.WriteLine("dadrive-daemon: the sync service is already running");

    return 0;
}

var stateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
if (string.IsNullOrEmpty(stateHome) || !Path.IsPathRooted(stateHome))
{
    stateHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");
}

// The detailed log (Settings) goes to a file of its own, deleted when it is turned off.
using var log = new FileLoggerProvider(Path.Combine(stateHome, "dadrive", "daemon.log"), Path.Combine(stateHome, "dadrive", "daemon-detailed.log"));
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

try
{
    await service.StartAsync(CancellationToken.None);
}
catch (Exception ex)
{
    logger.LogError(ex, "Starting failed");
}

await shutdown.Task;
logger.LogInformation("Stopping");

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

return 0;
