// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Proton.Drive.Sdk.Sync.Agent;
using Proton.Drive.Sdk.Sync.Agent.Account;
using Proton.Drive.Sdk.Sync.Agent.Devices;
using Proton.Drive.Sdk.Sync.Agent.FileSystem.Local;
using Proton.Drive.Sdk.Sync.Agent.FileSystem.Remote;
using Proton.Drive.Sdk.Sync.Agent.Health.FileConsistency;
using Proton.Drive.Sdk.Sync.Agent.Mapping;
using Proton.Drive.Sdk.Sync.Agent.Settings;
using Proton.Drive.Sdk.Sync.Client.Configuration;
using Proton.Drive.Sdk.Sync.Shared;
using Proton.Drive.Sdk.Sync.Shared.Diagnostics.TemporaryFiles;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Integration;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;
using Proton.Drive.Sdk.Sync.Shared.SyncActivity;
using Proton.Drive.Sdk.Sync.Shared.Trees;
using Proton.Drive.Shared;
using Proton.Drive.Shared.Configuration;
using Proton.Drive.Shared.Features;
using Proton.Drive.Shared.Reporting;
using Proton.Drive.Shared.Telemetry;
using Proton.Drive.Shared.Threading;
using Stowage.Sync.Linux.FileSystem;
using Stowage.Sync.Linux.FileSystem.Client;
using Stowage.Sync.Journal;
using Stowage.Sync.Linux.Tests;
using Stowage.Sync.Safety;

namespace Stowage.Sync.EngineTests;

/// <summary>
/// Runs Proton's real sync agent (both adapters, the engine and its databases) between a local folder,
/// through Stowage's Linux file layer, and a <see cref="FakeDrive"/>.
/// </summary>
/// <remarks>
/// The agent is put together the way Proton's own factory does it, with one mapping of the kind used
/// for "sync a folder I chose" on Windows. Everything about the account (sign-in, quota, devices,
/// telemetry) is replaced by inert stand-ins.
/// </remarks>
internal sealed class EngineHarness : IAsyncDisposable
{
    /// <summary>How long both sides must agree, with the engine idle, before they count as converged.</summary>
    private static readonly TimeSpan AgreementTime = TimeSpan.FromSeconds(2);

    /// <summary>How long to wait when asserting that nothing happens. Longer than the engine's own delay before it acts on a change.</summary>
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(9);

    private const int LocalVolumeId = 1;

    private readonly TestFolder _folder = new();
    private readonly MemoryLoggerFactory _log = new();
    private readonly long _rootFolderId;
    private SyncAgent? _agent;

    private EngineHarness(RemovalBrakeOptions? brakeOptions, bool journal)
    {
        LocalRoot = _folder.Combine("sync");
        TrashPath = _folder.Combine("Trash");
        Directory.CreateDirectory(LocalRoot);
        Directory.CreateDirectory(_folder.Combine("appdata"));

        // Recorded once, as the app does when a sync folder is set up. It is what "the folder that was set up" means later.
        _rootFolderId = TestFolder.IdOf(LocalRoot);

        Gate = new RemovalGate(
            () => [new SyncRootIdentity(LocalRoot, _rootFolderId)],
            new LinuxRootInspector(),
            _log.CreateLogger<RemovalGate>(),
            brakeOptions);

        if (journal)
        {
            Journal = new ChangeJournal(_folder.Combine("journal"), System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), new ChangeJournalOptions(), _log.CreateLogger<ChangeJournal>());
            JournalOn = true;
        }
    }

    /// <summary>The change journal, when the test turned it on.</summary>
    public ChangeJournal? Journal { get; }

    /// <summary>Whether the journal records; switching it off stops recording at once, as the setting will.</summary>
    public bool JournalOn { get; set; }

    /// <summary>The safety gate in front of removals on either side.</summary>
    public RemovalGate Gate { get; }

    public FakeDrive Drive { get; } = new();

    /// <summary>The local folder being synced.</summary>
    public string LocalRoot { get; }

    /// <summary>The desktop Trash used for this test.</summary>
    public string TrashPath { get; }

    /// <summary>Mappings the engine reported as having lost their root folder.</summary>
    public List<int> RootsReportedDeleted { get; } = [];

    public SyncStatus Status => _agent?.Status ?? SyncStatus.Terminated;

    /// <summary>Creates the folders, lets <paramref name="prepare"/> fill either side, then starts syncing.</summary>
    /// <param name="brakeOptions">When the mass-removal brake engages; the app's defaults if not given.</param>
    /// <param name="journal">Whether to keep a change journal.</param>
    public static async Task<EngineHarness> StartAsync(Action<EngineHarness>? prepare = null, RemovalBrakeOptions? brakeOptions = null, bool journal = false)
    {
        var harness = new EngineHarness(brakeOptions, journal);
        try
        {
            prepare?.Invoke(harness);
            await harness.StartAgentAsync();

            return harness;
        }
        catch
        {
            await harness.DisposeAsync();
            throw;
        }
    }

    public string Local(params string[] parts) => Path.Combine([LocalRoot, .. parts]);

    /// <summary>
    /// Writes a local file as if it had been saved half a minute ago. The engine does not upload a file
    /// written in the last few seconds (it may still be changing) and, when a sync pass meets one, retries
    /// only a minute later. A test that prepares files and starts syncing at once would sit out that minute.
    /// </summary>
    public void WriteLocal(string relativePath, string content)
    {
        File.WriteAllText(Local(relativePath), content);
        File.SetLastWriteTimeUtc(Local(relativePath), DateTime.UtcNow.AddSeconds(-30));
    }

    public async Task StartAgentAsync()
    {
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "ProtonDrive.config.json"))
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AppDataPath"] = _folder.Combine("appdata"),
                ["AppVersion"] = "0.0.1",

                // Proton waits four seconds after a file was last written before uploading it. Shortened so tests finish.
                ["MinDelayBeforeFileUpload"] = "00:00:01",
            })
            .Build();

        var appConfig = configuration.Get<AppConfig>(options => options.BindNonPublicProperties = true)!;
        var driveApiConfig = configuration.GetSection("DriveApi").Get<DriveApiConfig>(options => options.BindNonPublicProperties = true)!;

        var remote = new FakeRemoteFactories(Drive);
        ChangeJournal? CurrentJournal() => JournalOn ? Journal : null;
        var journalingRemote = new JournalingRemoteFileSystemClientFactory(remote, CurrentJournal);
        var journalingEvents = new JournalingRemoteEventLogClientFactory(remote, CurrentJournal);
        var guardedRemote = new GuardedRemoteFileSystemClientFactory(journalingRemote, Gate);

        var userService = Substitute.For<IUserService>();
        userService.GetUserAsync(default).ReturnsForAnyArgs(new UserState { MaxSpace = 1L << 40 });

        var volumeEvents = Substitute.For<ISwitchingToVolumeEventsHandler>();
        volumeEvents.HasSwitched.Returns(true);
        volumeEvents.TrySwitchAsync(null!, default).ReturnsForAnyArgs(true);

        var rootDeletionHandler = Substitute.For<IRootDeletionHandler>();
        rootDeletionHandler
            .When(handler => handler.HandleRootDeletion(Arg.Any<IEnumerable<int>>()))
            .Do(call =>
            {
                lock (RootsReportedDeleted)
                {
                    RootsReportedDeleted.AddRange(call.Arg<IEnumerable<int>>());
                }
            });

        var protector = Substitute.For<ISyncFolderStructureProtector>();
        protector.ProtectFolder(null!, default).ReturnsForAnyArgs(true);
        protector.UnprotectFolder(null!, default).ReturnsForAnyArgs(true);
        protector.ProtectFile(null!, default).ReturnsForAnyArgs(true);
        protector.UnprotectFile(null!, default).ReturnsForAnyArgs(true);
        protector.UnprotectBranch(null!, default, default).ReturnsForAnyArgs(true);

        var nothing = new NoExtras();

        var factory = new SyncAgentFactory(
            appConfig,
            new RemoteDecoratedFileSystemClientFactory(guardedRemote, userService, volumeEvents, _log),
            new RemoteDecoratedEventLogClientFactory(
                driveApiConfig,
                journalingEvents,
                new RemoteRootMapForDeletionDetectionFactory(),
                volumeEvents,
                rootDeletionHandler,
                Substitute.For<IRemoteDeviceEventsAware>(),
                _log),
            new LocalRootMapForDeletionDetectionFactory(),
            new LinuxVolumeInfoProvider(_log.CreateLogger<LinuxVolumeInfoProvider>()),
            new GuardedLocalFileSystemClientFactory(
                new LinuxFileSystemClientFactory(nothing, nothing, nothing, new DesktopTrash(TrashPath), _log),
                Gate,
                LocalTreeCounter.Count),
            new LinuxEventLogClientFactory(_log, new RemovalWitness(this)),
            rootDeletionHandler,
            protector,
            Substitute.For<IFileConsistencyGuardFactory>(),
            new ThreadPoolScheduler(),
            new SystemClock(),
            _log,
            Substitute.For<IErrorCounter>(),
            Substitute.For<IExcelTemporaryFileDetectionCounter>(),
            Substitute.For<IFeatureFlagProvider>(),
            Substitute.For<IErrorReporting>());

        var mapping = new RemoteToLocalMapping
        {
            Id = 1,
            Type = MappingType.HostDeviceFolder,
            SyncMethod = SyncMethod.Classic,
            Status = MappingStatus.Complete,
            HasSetupSucceeded = true,
            Remote =
            {
                VolumeId = FakeDrive.VolumeId,
                ShareId = FakeDrive.ShareId,
                RootLinkId = Drive.RootId,
                RootItemName = "sync",
                InternalVolumeId = 1,
            },
            Local =
            {
                Path = LocalRoot,
                RootFolderId = _rootFolderId,
                VolumeSerialNumber = 1,
                InternalVolumeId = LocalVolumeId,
            },
        };

        _agent = await factory.GetSyncAgentAsync([mapping], TestContext.Current.CancellationToken);

        if (!await _agent.StartAsync(TestContext.Current.CancellationToken))
        {
            throw new InvalidOperationException("The sync agent did not start.\n" + _log.Tail(80));
        }
    }

    public async Task StopAgentAsync()
    {
        if (_agent is null)
        {
            return;
        }

        var agent = _agent;
        _agent = null;

        await agent.StopAsync().WaitAsync(TimeSpan.FromSeconds(60));
        agent.Dispose();
    }

    /// <summary>What is in the local sync folder: relative path to file content, or null for a folder. The engine's own working files are left out.</summary>
    public SortedDictionary<string, string?> LocalSnapshot()
    {
        var result = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        Collect(LocalRoot, string.Empty, result);

        return result;
    }

    /// <summary>
    /// Waits until the local folder and the Drive hold the same thing, have done so for a moment, and the engine is idle.
    /// Fails, with both listings and the engine's recent log, if that does not happen in time.
    /// </summary>
    public async Task ConvergeAsync(int timeoutSeconds = 90)
    {
        var start = Stopwatch.GetTimestamp();
        long? equalSince = null;

        while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(timeoutSeconds))
        {
            if (SnapshotsEqual(LocalSnapshot(), Drive.Snapshot()))
            {
                equalSince ??= Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(equalSince.Value) >= AgreementTime && Status == SyncStatus.Idle)
                {
                    return;
                }
            }
            else
            {
                equalSince = null;
            }

            await Task.Delay(200, TestContext.Current.CancellationToken);
        }

        Assert.Fail(
            $"Local folder and Drive did not converge within {timeoutSeconds} s (status {Status}).\n" +
            $"LOCAL:\n{Describe(LocalSnapshot())}\nDRIVE:\n{Describe(Drive.Snapshot())}\nENGINE LOG (tail):\n{_log.Tail(120)}");
    }

    /// <summary>Waits until <paramref name="condition"/> holds, failing with the engine's recent log if it does not in time.</summary>
    public async Task WaitUntilAsync(Func<bool> condition, string description, int timeoutSeconds = 150)
    {
        var start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(start) > TimeSpan.FromSeconds(timeoutSeconds))
            {
                Assert.Fail($"Timed out after {timeoutSeconds} s waiting for: {description} (status {Status}).\nENGINE LOG (tail):\n{_log.Tail(120)}");
            }

            await Task.Delay(200, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Waits the settle time, for tests asserting that something does not happen.</summary>
    public Task SettleAsync() => Task.Delay(SettleTime, TestContext.Current.CancellationToken);

    public string LogTail(int lines = 120) => _log.Tail(lines);

    public async ValueTask DisposeAsync()
    {
        try
        {
            await StopAgentAsync();

            if (Journal is not null)
            {
                await Journal.DisposeAsync();
            }
        }
        finally
        {
            _folder.Dispose();
        }
    }

    internal static string Describe(SortedDictionary<string, string?> snapshot)
    {
        var builder = new StringBuilder();
        foreach (var (path, content) in snapshot)
        {
            builder.Append("  ").Append(path).AppendLine(content is null ? "/" : $"  [{content.Length} chars] {Shorten(content)}");
        }

        return builder.Length == 0 ? "  (empty)\n" : builder.ToString();

        static string Shorten(string text) => text.Length <= 40 ? text : text[..40] + "…";
    }

    private static bool SnapshotsEqual(SortedDictionary<string, string?> a, SortedDictionary<string, string?> b)
    {
        return a.Count == b.Count && a.Zip(b).All(pair => pair.First.Key == pair.Second.Key && pair.First.Value == pair.Second.Value);
    }

    private static void Collect(string directory, string prefix, SortedDictionary<string, string?> result)
    {
        foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            // The engine's working folders at the top, and its temporary download files anywhere.
            if ((prefix.Length == 0 && entry.Name is "$Temp" or "$Backup") || entry.Name.StartsWith(".~", StringComparison.Ordinal))
            {
                continue;
            }

            var path = prefix + entry.Name;

            if (entry.LinkTarget is not null)
            {
                continue;
            }

            if (entry is DirectoryInfo)
            {
                result[path] = null;
                Collect(entry.FullName, path + "/", result);
            }
            else
            {
                try
                {
                    result[path] = File.ReadAllText(entry.FullName);
                }
                catch (IOException)
                {
                    // Gone or being replaced at this instant; the next look will see it.
                }
            }
        }
    }

    /// <summary>
    /// Connects the watcher's "I saw this folder being removed" to the gate, which thinks in Drive IDs: the
    /// engine is asked, there and then, which Drive folder the local folder is synced with.
    /// </summary>
    private sealed class RemovalWitness(EngineHarness harness) : ILocalFolderRemovalWitness
    {
        public void OnFolderRemoved(string syncRootPath, long folderId)
        {
            var agent = harness._agent;
            if (agent is null)
            {
                return;
            }

            try
            {
                var lookup = agent.GetRemoteIdFromLocalIdOrDefaultAsync((LocalVolumeId, folderId), CancellationToken.None);
                if (lookup.Wait(TimeSpan.FromSeconds(5)) && lookup.Result is { ItemId: { } remoteFolderId })
                {
                    harness.Gate.RecordWitnessedRemoval(remoteFolderId);
                }
            }
            catch (AggregateException)
            {
            }
        }
    }

    private sealed class NoExtras : IThumbnailGenerator, IFileMetadataGenerator, IPhotoTagsGenerator
    {
        public Task<ReadOnlyMemory<byte>?> TryGenerateThumbnailAsync(string filePath, int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken)
            => Task.FromResult<ReadOnlyMemory<byte>?>(null);

        public Task<FileMetadata?> GetMetadataAsync(string filePath) => Task.FromResult<FileMetadata?>(null);

        public Task<IReadOnlySet<PhotoTag>> GetPhotoTagsAsync(string filePath, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlySet<PhotoTag>>(new HashSet<PhotoTag>());
    }

    /// <summary>Keeps the engine's log in memory so a failing test can show what the engine was doing.</summary>
    private sealed class MemoryLoggerFactory : ILoggerFactory
    {
        private const int MaxLines = 20_000;
        private static readonly LogLevel MinimumLevel =
            Environment.GetEnvironmentVariable("STOWAGE_ENGINE_LOG") == "debug" ? LogLevel.Debug : LogLevel.Information;

        private static readonly string? LogFile = Environment.GetEnvironmentVariable("STOWAGE_ENGINE_LOG_FILE");

        private readonly Queue<string> _lines = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        public ILogger CreateLogger(string categoryName) => new MemoryLogger(this, categoryName[(categoryName.LastIndexOf('.') + 1)..]);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        public string Tail(int count)
        {
            lock (_lines)
            {
                return string.Join('\n', _lines.Skip(Math.Max(0, _lines.Count - count)));
            }
        }

        private void Add(string line)
        {
            lock (_lines)
            {
                line = $"{_clock.Elapsed.TotalSeconds,8:F3} {line}";

                // For looking at one test by hand: STOWAGE_ENGINE_LOG_FILE=/some/file collects the log as it is written.
                if (LogFile is not null)
                {
                    File.AppendAllText(LogFile, line + "\n");
                }

                _lines.Enqueue(line);
                if (_lines.Count > MaxLines)
                {
                    _lines.Dequeue();
                }
            }
        }

        private sealed class MemoryLogger(MemoryLoggerFactory owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= MinimumLevel;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (!IsEnabled(logLevel))
                {
                    return;
                }

                owner.Add($"{logLevel,-11} {category}: {formatter(state, exception)}{(exception is null ? string.Empty : " | " + exception.GetType().Name + ": " + exception.Message)}");
            }
        }
    }
}
