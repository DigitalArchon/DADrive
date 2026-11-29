// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Stowage.Core;
using Stowage.Core.Backend;
using Stowage.Core.Configuration;
using Stowage.Daemon;
using Stowage.Ipc;
using Stowage.Secrets;

// The sync service: runs in the background from login, so syncing goes on with the window closed. The app
// talks to it over a private socket. Quitting the app quits this too.
//
// STOWAGE_BACKEND=test runs it against the in-memory stand-in Drive, for development; nothing leaves the computer.

var paths = StowagePaths.FromEnvironment();
paths.EnsureExist();

using var instance = SingleInstanceLock.TryAcquire(Path.Combine(paths.RuntimeDirectory, "daemon.lock"));
if (instance is null)
{
    Console.Error.WriteLine("stowage-daemon: the sync service is already running");

    return 0;
}

var stateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
if (string.IsNullOrEmpty(stateHome) || !Path.IsPathRooted(stateHome))
{
    stateHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");
}

using var log = new FileLoggerProvider(
    Path.Combine(stateHome, "stowage", "daemon.log"),
    Environment.GetEnvironmentVariable("STOWAGE_LOG") == "debug" ? LogLevel.Debug : LogLevel.Information);
var logger = log.CreateLogger("Daemon");

var backendKind = Environment.GetEnvironmentVariable("STOWAGE_BACKEND") ?? "proton";
IBackendProvider provider = backendKind == "test"
    ? new TestBackendProvider(paths.DataDirectory, log.CreateLogger("TestDrive"))
    : new NotYetConnectedProvider();

logger.LogInformation("Starting, backend {Backend}", provider.Kind);

var service = new StowageService(paths, provider, new KeyringSecretStore("default", log.CreateLogger("Keyring")), log);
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

/// <summary>
/// Stands in for the Proton account until the connection to Proton's servers is built: it says so, rather than
/// pretending.
/// </summary>
internal sealed class NotYetConnectedProvider : IBackendProvider
{
    public string Kind => "proton";

    public Task<IDriveBackend?> RestoreAsync(SecretVault? vault, CancellationToken cancellationToken) => Task.FromResult<IDriveBackend?>(null);

    public Task<SignInStart> BeginSignInAsync(SecretVault? vault, CancellationToken cancellationToken) =>
        throw new ServiceException("Signing in to Proton is not built yet. Start Stowage with STOWAGE_BACKEND=test to try it with a stand-in Drive.");

    public Task SignOutAsync(IDriveBackend backend, SecretVault? vault, CancellationToken cancellationToken) => Task.CompletedTask;
}
