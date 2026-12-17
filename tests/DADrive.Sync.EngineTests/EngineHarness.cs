// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.SyncActivity;
using DADrive.Core.Backend;
using DADrive.Core.Configuration;
using DADrive.Core.Encrypted;
using DADrive.Core.Sync;
using DADrive.Encryption;
using DADrive.Sync.Journal;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.FileSystem.OnDemand;
using DADrive.Sync.Linux.Tests;
using DADrive.Sync.Safety;
using DADrive.Sync.TestDrive;

namespace DADrive.Sync.EngineTests;

/// <summary>
/// Runs Proton's real sync agent (both adapters, the engine and its databases) between a local folder,
/// through DA Drive's Linux file layer, and a <see cref="FakeDrive"/>.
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

    private readonly TestFolder _folder = new();
    private readonly MemoryLoggerFactory _log = new();
    private readonly long _rootFolderId;
    private readonly ulong _rootFileSystemId;
    private FolderSync? _sync;

    private EngineHarness(RemovalBrakeOptions? brakeOptions, bool journal, FakeDrive? drive = null, FolderKey? encrypted = null, Action<string>? makeRoot = null, bool onDemand = false)
    {
        Drive = drive ?? new FakeDrive();
        EncryptionKey = encrypted;
        LocalRoot = _folder.Combine("sync");
        TrashPath = _folder.Combine("Trash");
        (makeRoot ?? (path => Directory.CreateDirectory(path)))(LocalRoot);
        Directory.CreateDirectory(_folder.Combine("appdata"));

        // Recorded once, as the app does when a sync folder is set up: its file ID and the file system it is on. They are
        // what "the folder that was set up" means later.
        Assert.True(LinuxRootInspector.TryIdentify(LocalRoot, out var root));
        _rootFolderId = root.FolderId;
        _rootFileSystemId = root.FileSystemId;

        if (onDemand)
        {
            OnDemand = new OnDemandStore(LocalRoot, _log.CreateLogger<OnDemandStore>(), Content);
        }

        Gate = new RemovalGate(
            () => [new SyncRootIdentity(LocalRoot, _rootFolderId, _rootFileSystemId)],
            new LinuxRootInspector(),
            _log.CreateLogger<RemovalGate>(),
            brakeOptions);

        if (journal)
        {
            Journal = new ChangeJournal(_folder.Combine("journal"), System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), new ChangeJournalOptions(), _log.CreateLogger<ChangeJournal>());
            JournalOn = true;
        }
    }

    /// <summary>For a folder with files on demand, its store (the local folder): what was fetched, and how.</summary>
    public OnDemandStore? OnDemand { get; }

    /// <summary>The change journal, when the test turned it on.</summary>
    public ChangeJournal? Journal { get; }

    /// <summary>Whether the journal records; switching it off stops recording at once, as the setting will.</summary>
    public bool JournalOn { get; set; }

    /// <summary>The safety gate in front of removals on either side.</summary>
    public RemovalGate Gate { get; }

    /// <summary>The Drive: this computer's own, or one it shares with another harness (another of the user's computers).</summary>
    public FakeDrive Drive { get; }

    /// <summary>The folder's key when the sync folder is an encrypted one: the Drive then holds only what was encrypted with it.</summary>
    public FolderKey? EncryptionKey { get; }

    /// <summary>What the encryption layer said it found in the folder that DA Drive did not make.</summary>
    public RecordingWitness Witness { get; } = new();

    /// <summary>What passed through the file layer, as the app's content records keep it: a file as synced, by ID.</summary>
    public SyncedContent Content { get; } = new();

    /// <summary>The Drive IDs of the encrypted folders the (plain) sync folder found inside itself.</summary>
    public IReadOnlyCollection<string> EncryptedInside => _sync?.EncryptedInside ?? [];

    /// <summary>The local folder being synced.</summary>
    public string LocalRoot { get; }

    /// <summary>The desktop Trash used for this test.</summary>
    public string TrashPath { get; }

    /// <summary>Mappings the engine reported as having lost their root folder.</summary>
    public List<int> RootsReportedDeleted { get; } = [];

    public SyncStatus Status => _sync?.Status ?? SyncStatus.Terminated;

    /// <summary>Creates the folders, lets <paramref name="prepare"/> fill either side, then starts syncing.</summary>
    /// <param name="brakeOptions">When the mass-removal brake engages; the app's defaults if not given.</param>
    /// <param name="journal">Whether to keep a change journal.</param>
    /// <param name="drive">A Drive shared with another harness; its own if not given.</param>
    /// <param name="encrypted">The key of the encrypted folder the sync folder is; a plain sync folder if not given.</param>
    /// <param name="makeRoot">Makes the sync folder at the path it is given (a btrfs subvolume, say); an ordinary folder if not given.</param>
    public static async Task<EngineHarness> StartAsync(
        Action<EngineHarness>? prepare = null,
        RemovalBrakeOptions? brakeOptions = null,
        bool journal = false,
        FakeDrive? drive = null,
        FolderKey? encrypted = null,
        Action<string>? makeRoot = null,
        bool onDemand = false)
    {
        var harness = new EngineHarness(brakeOptions, journal, drive, encrypted, makeRoot, onDemand);
        try
        {
            prepare?.Invoke(harness);

            // A folder with files on demand starts with its store empty: DA Drive makes it so, and a store that holds
            // anything at the first start is refused. What the test put there is put in once the engine runs, as a program
            // writing through the mount puts it.
            var aside = harness._folder.Combine("staged");
            var staged = onDemand ? MoveTop(harness.LocalRoot, aside) : [];
            await harness.StartAgentAsync();
            MoveTop(aside, harness.LocalRoot, staged);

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
    /// Moves what is at the top of one folder into another (made if need be), as it is: each item keeps its inode, times
    /// and mode (a folder that may not be written is let be written for its move). Only the names given, if any. The
    /// names moved.
    /// </summary>
    private static string[] MoveTop(string from, string to, string[]? names = null)
    {
        names ??= Directory.Exists(from) ? [.. Directory.EnumerateFileSystemEntries(from).Select(Path.GetFileName).OfType<string>()] : [];
        Directory.CreateDirectory(to);
        foreach (var name in names)
        {
            var (source, target) = (Path.Combine(from, name), Path.Combine(to, name));
            var item = new DirectoryInfo(source);
            var locked = item.LinkTarget is null && item.Exists && !item.UnixFileMode.HasFlag(UnixFileMode.UserWrite);
            if (locked)
            {
                File.SetUnixFileMode(source, item.UnixFileMode | UnixFileMode.UserWrite);
            }

            if (Linux.Interop.Libc.RenameAt2(Linux.Interop.Libc.AT_FDCWD, source, Linux.Interop.Libc.AT_FDCWD, target, 0) != 0)
            {
                throw new IOException($"{name} could not be moved ({System.Runtime.InteropServices.Marshal.GetLastPInvokeError()})");
            }

            if (locked)
            {
                File.SetUnixFileMode(target, item.UnixFileMode);
            }
        }

        return names;
    }

    /// <summary>As the service does when the user asks for it, or has answered what something was held for.</summary>
    public void SyncNow() => _sync?.SyncNow();

    /// <summary>How many lines of the engine's log (those still kept) hold the text.</summary>
    public int LogLines(string holding) => _log.Count(holding);

    /// <summary>
    /// Pauses syncing, as the app does (the engine is stopped), the moment the engine first logs a line holding the
    /// text: from inside what the engine logs it from, which goes on only once the engine has been told to stop. So the
    /// pause comes exactly there, between two steps of the engine's own. <see cref="Pausing"/> completes once it stopped.
    /// </summary>
    public void PauseWhenLogged(string holding)
    {
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Pausing = paused.Task;
        _log.When(holding, () =>
        {
            if (_sync is not { } sync)
            {
                paused.SetException(new InvalidOperationException("Not syncing when the line was logged."));

                return;
            }

            using var told = new ManualResetEventSlim();
            void OnStatus(object? sender, SyncStatus status)
            {
                if (status == SyncStatus.Terminating)
                {
                    told.Set();
                }
            }

            sync.StatusChanged += OnStatus;
            _ = Task.Run(async () =>
            {
                try
                {
                    await StopAgentAsync();
                    paused.SetResult();
                }
                catch (Exception ex)
                {
                    paused.SetException(ex);
                }
            });
            told.Wait(TimeSpan.FromSeconds(10));
            sync.StatusChanged -= OnStatus;
        });
    }

    /// <summary>The pause <see cref="PauseWhenLogged"/> is to make: complete once it has stopped the engine.</summary>
    public Task Pausing { get; private set; } = Task.CompletedTask;

    /// <summary>The user's "go ahead" for what is held in one direction, as the app sends it: as many as it shows.</summary>
    public void ConfirmHeld(RemovalDirection direction)
    {
        var held = Gate.HeldMassRemovals.Single(h => h.Direction == direction);
        Gate.ConfirmMassRemoval(direction, held.FolderId, held.ItemsHeld);
    }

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

    /// <summary>Starts syncing, the way the app does: through <see cref="FolderSync"/>.</summary>
    public async Task StartAgentAsync()
    {
        var sync = new FolderSync(
            new SyncFolder(1, LocalRoot, _rootFolderId, Drive.RootId, "sync", LocalFileSystemId: _rootFileSystemId, Encrypted: EncryptionKey is not null),
            new TestDriveBackend(Drive),
            Gate,
            () => JournalOn ? Journal : null,
            _folder.Combine("appdata"),
            _log,
            new FolderSyncOptions
            {
                Trash = new DesktopTrash(TrashPath),

                // Proton waits four seconds after a file was last written before uploading it. Shortened so tests finish.
                MinDelayBeforeFileUpload = MinDelayBeforeFileUpload,
            },
            Content)
        {
            Encrypted = EncryptionKey is null ? null : new EncryptedFolder(Drive.RootId, EncryptionKey),
            EncryptionWitness = Witness,
            OnDemand = OnDemand,
        };

        // What the service does: a copy is kept once the engine reports an item of a name it made for one, or keeps
        // this computer's version beside a download.
        sync.Kept.Kept += (path, why, _) => NoteKept(path.StartsWith(LocalRoot + "/", StringComparison.Ordinal) ? path[(LocalRoot.Length + 1)..] : path, why);
        sync.ActivityChanged += (_, item) =>
        {
            if (item.Status is SyncActivityItemStatus.Succeeded && sync.Kept.Took(item.Name) is { } made)
            {
                NoteKept(item.RelativeParentFolderPath is { Length: > 0 } below ? Path.Combine(below, item.Name) : item.Name, made.Why);
            }
        };

        sync.RootGone += (_, _) =>
        {
            lock (RootsReportedDeleted)
            {
                RootsReportedDeleted.Add(sync.Folder.Id);
            }
        };

        if (!await sync.StartAsync(TestContext.Current.CancellationToken))
        {
            throw new InvalidOperationException("The sync agent did not start.\n" + _log.Tail(80));
        }

        _sync = sync;
    }

    /// <summary>The copies the engine kept under names of its own, as the service lists them: where (from the top), and why.</summary>
    public List<(string Path, KeptCopyWhy Why)> KeptCopies { get; } = [];

    private void NoteKept(string path, KeptCopyWhy why)
    {
        lock (KeptCopies)
        {
            KeptCopies.Add((path, why));
        }
    }

    /// <summary>
    /// How long after a file was last written the engine started next waits before uploading it: Proton's app waits four
    /// seconds; one here, so that tests finish. A test that needs a save to be found too new raises it before starting.
    /// </summary>
    public TimeSpan MinDelayBeforeFileUpload { get; set; } = TimeSpan.FromSeconds(1);

    public async Task StopAgentAsync()
    {
        var sync = Interlocked.Exchange(ref _sync, null);
        if (sync is not null)
        {
            Assert.True(await sync.StopAsync(TimeSpan.FromSeconds(60)), "the engine did not stop within a minute");
        }
    }

    /// <summary>
    /// What is in the local sync folder: relative path to file content, or null for a folder. The engine's own working
    /// files are left out. In a folder with files on demand, a file whose content is on the Drive only is shown by the
    /// size its state gives (<see cref="OnTheDriveOnly"/>): a placeholder is an empty file.
    /// </summary>
    public SortedDictionary<string, string?> LocalSnapshot()
    {
        var result = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        Collect(LocalRoot, string.Empty, result, IsOnDemand);

        return result;
    }

    /// <summary>Whether the folder is one with files on demand: the engine syncs its store, in its on-demand mode.</summary>
    public bool IsOnDemand => OnDemand is not null;

    /// <summary>How <see cref="LocalSnapshot"/> shows a file whose content is on the Drive only, by the Drive's size its state gives.</summary>
    public static string OnTheDriveOnly(long size) => $"(on the Drive only, {size} bytes)";

    /// <summary>Whether a file of a folder with files on demand is a placeholder: its content on the Drive only.</summary>
    public bool IsOnTheDriveOnly(string relativePath) => DriveSizeOf(Local(relativePath)) is not null;

    /// <summary>
    /// The content of a file here as a program opening it is given it: in a folder with files on demand, a file whose
    /// content is on the Drive only is fetched first, as the mount has it fetched (it is here from then on).
    /// </summary>
    public async Task<string> ReadLocalAsync(string relativePath)
    {
        if (OnDemand is { } store && IsOnTheDriveOnly(relativePath))
        {
            await store.FetchAsync(relativePath, InodeOf(relativePath), null, TestContext.Current.CancellationToken);
        }

        return File.ReadAllText(Local(relativePath));
    }

    /// <summary>
    /// <see cref="LocalSnapshot"/> with every file's content, as programs opening them are given it: in a folder with
    /// files on demand, every file whose content is on the Drive only is fetched first.
    /// </summary>
    public async Task<SortedDictionary<string, string?>> LocalContentAsync()
    {
        foreach (var (path, content) in LocalSnapshot())
        {
            if (content is not null && IsOnDemand && IsOnTheDriveOnly(path))
            {
                await ReadLocalAsync(path);
            }
        }

        return LocalSnapshot();
    }

    /// <summary>The Drive's size a placeholder's state gives; null for any other file (or one whose state cannot be read).</summary>
    private static long? DriveSizeOf(string path)
    {
        using var fd = LinuxFs.Open(Linux.Interop.Libc.AT_FDCWD, path, Linux.Interop.Libc.O_RDONLY | Linux.Interop.Libc.O_NOFOLLOW | Linux.Interop.Libc.O_NONBLOCK, "open");

        return OnDemandState.TryRead(fd.Value, out var state) ? state.DriveSize : null;
    }

    /// <summary>
    /// The inode number of what is at a place in the local folder. The same number at a new place means the same file
    /// or folder moved there, not one written anew (as a download, or a removal and a copy, would make).
    /// </summary>
    public ulong InodeOf(string relativePath)
    {
        using var fd = LinuxFs.OpenPath(Linux.Interop.Libc.AT_FDCWD, Local(relativePath));

        return LinuxFs.StatRaw(fd).Inode;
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
            if (SnapshotsAgree(LocalSnapshot(), DriveSnapshot()))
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
            $"LOCAL:\n{Describe(LocalSnapshot())}\nDRIVE:\n{Describe(DriveSnapshot())}\nENGINE LOG (tail):\n{_log.Tail(120)}");
    }

    /// <summary>
    /// What is on the Drive as the user's computers mean it: for an encrypted folder, names and content decrypted with
    /// the folder's key and the header left out. An item that does not decrypt is listed as it is on the Drive, marked
    /// "(not ours)", so that it is seen to be there and never taken for a plain item.
    /// </summary>
    public SortedDictionary<string, string?> DriveSnapshot()
    {
        if (EncryptionKey is not { } key)
        {
            return Drive.Snapshot();
        }

        using var names = new NameCipher(key);
        var result = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        Collect(Drive.RootId, string.Empty);

        return result;

        void Collect(string folderId, string prefix)
        {
            foreach (var item in Drive.ListFolder(folderId))
            {
                if (folderId == Drive.RootId && !item.IsFolder && item.Name == FolderHeader.FileName)
                {
                    continue;
                }

                if (!names.TryDecrypt(item.Name, out var name))
                {
                    result[prefix + item.Name + " (not ours)"] = null;
                    continue;
                }

                if (item.IsFolder)
                {
                    result[prefix + name] = null;
                    Collect(item.Id, prefix + name + "/");
                    continue;
                }

                try
                {
                    using var plain = new DecryptingReadStream(new MemoryStream(Drive.ReadContent(item.Id)), key);
                    using var reader = new StreamReader(plain);
                    result[prefix + name] = reader.ReadToEnd();
                }
                catch (ContentNotOpenedException)
                {
                    result[prefix + name + " (content not ours)"] = null;
                }
            }
        }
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

    /// <summary>
    /// Whether the local folder holds what the Drive does: the same items, each file with the same content; or, for a file
    /// whose content is on the Drive only, with the Drive's size.
    /// </summary>
    private static bool SnapshotsAgree(SortedDictionary<string, string?> local, SortedDictionary<string, string?> drive)
    {
        return local.Count == drive.Count && local.Zip(drive).All(pair => pair.First.Key == pair.Second.Key && Agree(pair.First.Value, pair.Second.Value));

        static bool Agree(string? here, string? there) =>
            here == there || (here is not null && there is not null && here == OnTheDriveOnly(Encoding.UTF8.GetByteCount(there)));
    }

    private static void Collect(string directory, string prefix, SortedDictionary<string, string?> result, bool onDemand)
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
                Collect(entry.FullName, path + "/", result, onDemand);
            }
            else
            {
                try
                {
                    result[path] = onDemand && DriveSizeOf(entry.FullName) is { } size ? OnTheDriveOnly(size) : File.ReadAllText(entry.FullName);
                }
                catch (IOException)
                {
                    // Gone or being replaced at this instant; the next look will see it.
                }
            }
        }
    }

    /// <summary>Keeps what the encryption layer reports, as the service will to tell the user.</summary>
    /// <summary>The app's content records in short: each file's size and time as its content last passed through.</summary>
    public sealed class SyncedContent : DADrive.Sync.Linux.FileSystem.Client.IContentWitness
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, (long Size, DateTime LastWriteTimeUtc, byte[] Sha256, long At)> _seen = new();

        public void Saw(long fileId, long size, DateTime lastWriteTimeUtc, DADrive.Sync.Linux.FileSystem.Client.ContentHashes hashes) =>
            _seen[fileId] = (size, lastWriteTimeUtc, hashes.Sha256, hashes.ObservedUtc.Ticks);

        public bool? IsAsSynced(long fileId, long size, DateTime lastWriteTimeUtc) =>
            _seen.TryGetValue(fileId, out var seen) && (seen.Size, seen.LastWriteTimeUtc) == (size, lastWriteTimeUtc);

        // What the content was, as the app's records keep it: freeing space and stopping a folder compare with it.
        public (long RecordedTicks, byte[] Sha256)? RecordedContent(long fileId, long size, DateTime lastWriteTimeUtc) =>
            _seen.TryGetValue(fileId, out var seen) && (seen.Size, seen.LastWriteTimeUtc) == (size, lastWriteTimeUtc) ? (seen.At, seen.Sha256) : null;

        // As synced, for a folder removed on the Drive: what was recorded, and when (a file written since is read again).
        public (byte[] Sha256, DateTime SeenUtc)? SyncedRecord(long fileId, long size, DateTime lastWriteTimeUtc) =>
            _seen.TryGetValue(fileId, out var seen) && (seen.Size, seen.LastWriteTimeUtc) == (size, lastWriteTimeUtc) ? (seen.Sha256, new DateTime(seen.At, DateTimeKind.Utc)) : null;

        public void Checked(long fileId, byte[] sha256, DateTime observedUtc)
        {
            if (_seen.TryGetValue(fileId, out var seen) && ReferenceEquals(sha256, seen.Sha256))
            {
                _seen.TryUpdate(fileId, seen with { At = observedUtc.Ticks }, seen);
            }
        }
    }

    internal sealed class RecordingWitness : IEncryptionWitness
    {
        private readonly List<(string Id, ForeignReason Reason)> _foreign = [];

        public IReadOnlyList<(string Id, ForeignReason Reason)> ForeignSeen
        {
            get
            {
                lock (_foreign)
                {
                    return [.. _foreign];
                }
            }
        }

        public int HeadersListed { get; private set; }

        public void Foreign(string rootId, string id, string? parentId, ForeignReason reason, bool inFolderForSure)
        {
            lock (_foreign)
            {
                if (!_foreign.Contains((id, reason)))
                {
                    _foreign.Add((id, reason));
                }
            }
        }

        public void Passed(string rootId, string id, bool content)
        {
            // As the service keeps it: a name that reads right says nothing of content that did not open.
            lock (_foreign)
            {
                _foreign.RemoveAll(f => f.Id == id && (content || f.Reason != ForeignReason.Content));
            }
        }

        public void Header(string rootId, string headerId, bool listed)
        {
            if (listed)
            {
                HeadersListed++;
            }
        }

        public void Root(string rootId, string? parentId)
        {
        }
    }

    /// <summary>Keeps the engine's log in memory so a failing test can show what the engine was doing.</summary>
    private sealed class MemoryLoggerFactory : ILoggerFactory
    {
        private const int MaxLines = 20_000;
        private static readonly LogLevel MinimumLevel =
            Environment.GetEnvironmentVariable("DADRIVE_ENGINE_LOG") == "debug" ? LogLevel.Debug : LogLevel.Information;

        private static readonly string? LogFile = Environment.GetEnvironmentVariable("DADRIVE_ENGINE_LOG_FILE");

        private readonly Queue<string> _lines = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private (string Holding, Action Action)? _when;

        public ILogger CreateLogger(string categoryName) => new MemoryLogger(this, categoryName[(categoryName.LastIndexOf('.') + 1)..]);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }

        /// <summary>Runs <paramref name="action"/> once, the first time a line holding the text is logged, as it is logged.</summary>
        public void When(string holding, Action action)
        {
            lock (_lines)
            {
                _when = (holding, action);
            }
        }

        public int Count(string holding)
        {
            lock (_lines)
            {
                return _lines.Count(line => line.Contains(holding, StringComparison.Ordinal));
            }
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
            Action? now = null;
            lock (_lines)
            {
                if (_when is { } when && line.Contains(when.Holding, StringComparison.Ordinal))
                {
                    _when = null;
                    now = when.Action;
                }

                line = $"{_clock.Elapsed.TotalSeconds,8:F3} {line}";

                // For looking at one test by hand: DADRIVE_ENGINE_LOG_FILE=/some/file collects the log as it is written.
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

            now?.Invoke();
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
