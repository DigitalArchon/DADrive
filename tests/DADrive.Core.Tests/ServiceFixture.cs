// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using DADrive.Core;
using DADrive.Core.Backend;
using DADrive.Core.Configuration;
using DADrive.Core.Logging;
using DADrive.Core.Sync;
using DADrive.Ipc;
using DADrive.Secrets;
using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.Tests;

namespace DADrive.Core.Tests;

/// <summary>
/// The sync service on the stand-in Drive, reached the way the app reaches it: over its socket. Everything it
/// keeps lives in a folder of the test's own.
/// </summary>
internal sealed class ServiceFixture : IAsyncDisposable
{
    private readonly TestFolder _folder = new();
    private readonly List<ServiceState> _states = [];
    private IpcServer? _server;

    private ServiceFixture(TimeSpan minDelayBeforeFileUpload)
    {
        // A socket path must be short (108 bytes), so the runtime folder goes in /tmp.
        RuntimeDirectory = Path.Combine(Path.GetTempPath(), "stw-" + Guid.NewGuid().ToString("N")[..10]);
        Paths = new DADrivePaths(_folder.Combine("config"), _folder.Combine("data"), RuntimeDirectory) { LogDirectory = _folder.Combine("state", "dadrive") };
        TrashPath = _folder.Combine("Trash");
        Home = _folder.Combine("home");
        Directory.CreateDirectory(Home);

        // The log as the service program keeps it, so tests can see what it holds.
        LogPath = _folder.Combine("state", "daemon.log");
        DetailedLogPath = _folder.Combine("state", "daemon-detailed.log");
        Log = new FileLoggerProvider(LogPath, DetailedLogPath);

        Service = new DADriveService(
            Paths,
            new TestBackendProvider(_folder.Path, NullLogger.Instance),
            new UnusedKeyring(),
            Log,
            new FolderSyncOptions { Trash = new DesktopTrash(TrashPath), MinDelayBeforeFileUpload = minDelayBeforeFileUpload, DeleteForGoodAfter = TimeSpan.Zero },
            detailedLog: Log);
    }

    public DADrivePaths Paths { get; }

    public FileLoggerProvider Log { get; }

    public string LogPath { get; }

    public string DetailedLogPath { get; }

    public string RuntimeDirectory { get; }

    public string TrashPath { get; }

    /// <summary>A folder to make local sync folders in.</summary>
    public string Home { get; }

    public DADriveService Service { get; }

    public bool QuitRequested { get; private set; }

    public IpcClient Client { get; private set; } = null!;

    public ServiceState? LatestState
    {
        get
        {
            lock (_states)
            {
                return _states.LastOrDefault();
            }
        }
    }

    /// <param name="minDelayBeforeFileUpload">How long after its last change a file is left alone before it is uploaded.</param>
    public static async Task<ServiceFixture> StartAsync(TimeSpan? minDelayBeforeFileUpload = null)
    {
        var fixture = new ServiceFixture(minDelayBeforeFileUpload ?? TimeSpan.FromSeconds(1));
        await fixture.Service.StartAsync(TestContext.Current.CancellationToken);

        var dispatcher = new RequestDispatcher(fixture.Service, () => fixture.QuitRequested = true);
        fixture._server = new IpcServer(fixture.Paths.SocketPath, dispatcher.HandleAsync, NullLogger.Instance);
        fixture._server.Start();
        fixture.Service.Changed += (_, _) => fixture._server.Broadcast(Protocol.StateEvent, Protocol.ToNode(fixture.Service.GetState()));

        fixture.Client = await IpcClient.ConnectAsync(fixture.Paths.SocketPath, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        fixture.Client.StateReceived += (_, state) =>
        {
            lock (fixture._states)
            {
                fixture._states.Add(state);
            }
        };

        return fixture;
    }

    public async Task<ServiceState> GetStateAsync() =>
        (await Client.CallAsync<ServiceState>(Methods.GetState, cancellationToken: TestContext.Current.CancellationToken))!;

    public async Task<ServiceState> WaitForStateAsync(Func<ServiceState, bool> condition, string description, int timeoutSeconds = 120)
    {
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            var state = await GetStateAsync();
            if (condition(state))
            {
                return state;
            }

            if (Stopwatch.GetElapsedTime(start) > TimeSpan.FromSeconds(timeoutSeconds))
            {
                Assert.Fail($"Timed out waiting for: {description}. Last state: {System.Text.Json.JsonSerializer.Serialize(state, Protocol.Json)}");
            }

            await Task.Delay(200, TestContext.Current.CancellationToken);
        }
    }

    public async Task WaitUntilAsync(Func<bool> condition, string description, int timeoutSeconds = 120)
    {
        var start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(start) > TimeSpan.FromSeconds(timeoutSeconds))
            {
                Assert.Fail($"Timed out waiting for: {description}");
            }

            await Task.Delay(200, TestContext.Current.CancellationToken);
        }
    }

    public async Task<ServiceState> SignInAsync()
    {
        await Client.CallAsync(Methods.SignIn, cancellationToken: TestContext.Current.CancellationToken);

        return await WaitForStateAsync(s => s.Account.SignedIn, "signed in", 30);
    }

    public async Task<IReadOnlyList<DriveItemInfo>> ListAsync(string folderId) =>
        (await Client.CallAsync<List<DriveItemInfo>>(Methods.ListDrive, new RemoteIdRequest(folderId), cancellationToken: TestContext.Current.CancellationToken))!;

    public async Task<DriveItemInfo> DriveItemAsync(string path)
    {
        var id = (await Client.CallAsync<string>(Methods.DriveRoot, cancellationToken: TestContext.Current.CancellationToken))!;
        DriveItemInfo? item = null;
        foreach (var part in path.Split('/'))
        {
            item = (await ListAsync(id)).Single(i => i.Name == part);
            id = item.Id;
        }

        return item!;
    }

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        await Service.StopAsync();
        Log.Dispose();
        _folder.Dispose();
        Directory.Delete(RuntimeDirectory, recursive: true);
    }

    /// <summary>The test backend never opens the keyring; this makes sure of it.</summary>
    private sealed class UnusedKeyring : ISecretStore
    {
        public Task<string?> LookupAsync(string name, CancellationToken cancellationToken) => throw new InvalidOperationException("The keyring was used");

        public Task StoreAsync(string name, string label, string secret, CancellationToken cancellationToken) => throw new InvalidOperationException("The keyring was used");

        public Task<bool> ClearAsync(string name, CancellationToken cancellationToken) => throw new InvalidOperationException("The keyring was used");
    }
}
