// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Agent;
using Proton.Drive.Sdk.Sync.Agent.FileSystem.Local;
using Proton.Drive.Sdk.Sync.Agent.FileSystem.Remote;
using Proton.Drive.Sdk.Sync.Agent.Settings;
using Proton.Drive.Sdk.Sync.Client.Configuration;
using Proton.Drive.Sdk.Sync.Shared;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;
using Proton.Drive.Sdk.Sync.Shared.SyncActivity;
using Proton.Drive.Shared;
using Proton.Drive.Shared.Configuration;
using Proton.Drive.Shared.Threading;
using DADrive.Core.Backend;
using DADrive.Core.Encrypted;
using DADrive.Core.Configuration;
using DADrive.Sync.Journal;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.FileSystem.OnDemand;
using DADrive.Sync.Safety;

namespace DADrive.Core.Sync;

/// <summary>How one folder's sync is set up, beyond the folder itself.</summary>
public sealed record FolderSyncOptions
{
    /// <summary>The desktop Trash to move local removals to; the user's own if not given.</summary>
    public DesktopTrash? Trash { get; init; }

    /// <summary>How long a file must have been left alone before it is uploaded. Proton's four seconds if not given.</summary>
    public TimeSpan? MinDelayBeforeFileUpload { get; init; }

    /// <summary>How often the Drive's change feed is looked at. Proton's 90 seconds if not given (tests shorten it).</summary>
    public TimeSpan? EventsPollingInterval { get; init; }

    /// <summary>
    /// The least time between two readings of the Drive's change feed, whatever asks for one. Proton's 20 seconds if
    /// not given (tests shorten it).
    /// </summary>
    public TimeSpan? EventsThrottleInterval { get; init; }

    /// <summary>
    /// How soon after a change made through the Drive page the sync folders look at the Drive, so that the change
    /// reaches them without waiting for the next reading of the change feed: two seconds if not given.
    /// </summary>
    public TimeSpan? LookAfterOwnChange { get; init; }

    /// <summary>The background check for silent corruption; its defaults if not given (tests shorten them).</summary>
    public Integrity.IntegrityCheckOptions? Integrity { get; init; }

    /// <summary>How long after a change a sync folder's record of its files' content is saved; half a minute if not given (tests shorten it).</summary>
    public TimeSpan? ContentRecordsSaveDelay { get; init; }

    /// <summary>How long after a change what is held for the user's answer is saved; a second if not given (tests shorten it).</summary>
    public TimeSpan? SafetySaveDelay { get; init; }

    /// <summary>The change records' timings; their defaults if not given (tests shorten them).</summary>
    public RecordsTimings? Records { get; init; }

    /// <summary>How long a sync folder's disk is given to answer while its engine starts; half a minute if not given.</summary>
    public TimeSpan? StartLimit { get; init; }

    /// <summary>How often a sync folder that is not where it was is looked for again; ten seconds if not given.</summary>
    public TimeSpan? MissingLookEvery { get; init; }

    /// <summary>
    /// How long after a sync folder's engine failed to start, with the folder in place, it is tried again: every time,
    /// if given (tests shorten it); else a minute, then five, a quarter of an hour, and every hour.
    /// </summary>
    public TimeSpan? StartAgainAfter { get; init; }

    /// <summary>
    /// How long a first comparison that could not be finished waits before it goes on, the first time; twice as long
    /// each time after, up to five minutes. Ten seconds if not given (tests shorten it).
    /// </summary>
    public TimeSpan? CompareAgainAfter { get; init; }

    /// <summary>How often a folder that is syncing is asked how much it has left. Every three seconds if not given (tests shorten it).</summary>
    public TimeSpan? ProgressEvery { get; init; }

    /// <summary>
    /// How long everything must have been quiet (nothing syncing, nothing transferring) before the service gives back the
    /// memory its work left behind; a minute if not given (tests shorten it). Looked at every half of it.
    /// </summary>
    public TimeSpan? TrimAfterQuiet { get; init; }

    /// <summary>How often the Drive is asked whether a sync folder's Drive folder, found gone from the Drive, is back; two minutes if not given.</summary>
    public TimeSpan? DriveFolderLookEvery { get; init; }

    /// <summary>How often each syncing folder's Drive folder is asked whether a folder above it is in the trash; ten minutes if not set.</summary>
    public TimeSpan? DriveFolderAboveLookEvery { get; init; }

    /// <summary>How often the Drive is asked whether it still has each archive that is not being updated; an hour if not set.</summary>
    public TimeSpan? ArchiveCopyLookEvery { get; init; }

    /// <summary>Runs before a folder's engine starts, given the folder's path: tests put a disk that does not answer here.</summary>
    internal Func<string, Task>? BeforeEngineStart { get; init; }

    /// <summary>Run when a folder's engine has started (or failed to), before it is taken into use; for tests of what happens in between.</summary>
    internal Func<string, Task>? AfterEngineStart { get; init; }

    /// <summary>How long after an encrypted folder was found moved away from the top of the Drive it is looked at again; two minutes if not given.</summary>
    public TimeSpan? EncryptedPlaceRecheck { get; init; }

    /// <summary>How often an encrypted folder's header on the Drive is looked at with no reason to; six hours if not given.</summary>
    public TimeSpan? EncryptedHeaderRecheck { get; init; }

    /// <summary>How long after a header could not be looked at or put back it is tried again, and how soon a header put back is looked at; five minutes if not given.</summary>
    public TimeSpan? EncryptedHeaderRetry { get; init; }

    /// <summary>
    /// How long an item must have been in the Drive's trash before it is deleted for good; three days if not given
    /// (<see cref="DADrive.Ipc.TrashRules.DeleteForGoodAfter"/>). Tests of anything else set it to nothing; the user cannot.
    /// </summary>
    public TimeSpan? DeleteForGoodAfter { get; init; }

    /// <summary>
    /// How long a video opened on a mount waits for a part of it from the Drive before it is given up as too slow to
    /// play from there; <see cref="DADrive.Core.OnDemand.MountedVideo.Limit"/> if not given.
    /// </summary>
    public TimeSpan? StreamLimit { get; init; }
}

/// <summary>
/// How long the change records wait, for one service. Not shared by the whole process: tests that shorten them run
/// alongside others that do not.
/// </summary>
public sealed record RecordsTimings
{
    /// <summary>How long after a change this computer's record files are written.</summary>
    public TimeSpan WriteDelay { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long after the change feed shows another computer's write its records are read.</summary>
    public TimeSpan ReadDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How long after the sync folders could not all be read on the Drive DA Drive first tries again (then longer each time).</summary>
    public TimeSpan StartingRetryDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a held change waits for a DA Drive's record before it is shown to the user.</summary>
    public TimeSpan HeldChangeGrace { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>How often the other computers' records are read while a change is held (a write they made may have been missed).</summary>
    public TimeSpan ReReadInterval { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How long one go at passing accepted changes on to the engines may take; what it has not got to waits for the next.</summary>
    public TimeSpan ReleaseLimit { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long an Accept waits for its change to be passed on before it answers; the passing on goes on after that.
    /// Well within the app's own wait for an answer.
    /// </summary>
    public TimeSpan AcceptWait { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long after a stop the Drive's answer to a short request (a folder made, a move, a removal) is still waited for,
    /// so that what it did is recorded. Within the time a stopped transfer, or a sync folder's engine, is given to end.
    /// </summary>
    public TimeSpan AnswerWait { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How long after an upload was stopped as it ended the Drive is first asked whether it has it (then longer each time).</summary>
    public TimeSpan StoppedUploadAskedAfter { get; init; } = TimeSpan.FromSeconds(1);
}

/// <summary>
/// Runs Proton's sync engine for one sync folder: the Linux file layer on the local side, the backend on the
/// other, the removal gate in front of removals on both, and the change journal reading along.
/// </summary>
/// <remarks>
/// Each sync folder has an engine of its own, with its own records, so that a problem with one folder does
/// not stop the others, and removing a folder is a matter of stopping its engine and deleting its records.
/// </remarks>
public sealed class FolderSync : IAsyncDisposable
{
    /// <summary>Each engine has one sync folder, so both sides can use the same small volume numbers.</summary>
    internal const int LocalVolumeId = 1;
    internal const int RemoteVolumeId = 1;
    private const int MappingId = 1;

    private readonly SyncFolder _folder;
    private readonly IDriveBackend _backend;
    private readonly RemovalGate _gate;
    private readonly Func<ChangeJournal?> _journal;
    private readonly string _stateDirectory;
    private readonly ILoggerFactory _loggerFactory;
    private readonly FolderSyncOptions _options;
    private readonly IContentWitness? _contentWitness;
    private readonly Func<long, string, string?>? _uploadRefusal;
    private readonly Func<IRemoteFileSystemClientFactory, IRemoteFileSystemClientFactory>? _filesLayer;
    private readonly Func<IRemoteEventLogClientFactory, IRemoteEventLogClientFactory>? _eventsLayer;
    private readonly ILogger _logger;
    private SyncAgent? _agent;
    private BackendUserService? _userService;
    private SkippedEntries? _skipped;
    private string? _excludedExample;
    private volatile Ipc.MovedExclusionInfo? _movedExclusion;

    public Ipc.MovedExclusionInfo? MovedExclusion => _movedExclusion;
    private EncryptedFolderGuard? _encryptedInside;
    private LateAdoption? _lateAdoption;

    public FolderSync(
        SyncFolder folder,
        IDriveBackend backend,
        RemovalGate gate,
        Func<ChangeJournal?> journal,
        string stateDirectory,
        ILoggerFactory loggerFactory,
        FolderSyncOptions? options = null,
        IContentWitness? contentWitness = null,
        Func<long, string, string?>? uploadRefusal = null,
        Func<IRemoteFileSystemClientFactory, IRemoteFileSystemClientFactory>? filesLayer = null,
        Func<IRemoteEventLogClientFactory, IRemoteEventLogClientFactory>? eventsLayer = null)
    {
        _filesLayer = filesLayer;
        _eventsLayer = eventsLayer;
        _contentWitness = contentWitness;
        _uploadRefusal = uploadRefusal;
        _folder = folder;
        _backend = backend;
        _gate = gate;
        _gate.SetLateWitness(folder.Id, WasSeenRemovedBeforeKnown);
        _journal = journal;
        _stateDirectory = stateDirectory;
        _loggerFactory = loggerFactory;
        _options = options ?? new FolderSyncOptions();
        _logger = loggerFactory.CreateLogger<FolderSync>();
        _writingEnded = new AskedTogether(WritingEndedTogether, () =>
        {
            _agent?.ForgetRetryDelays();
            _agent?.Synchronize();
        });
    }

    public event EventHandler<SyncStatus>? StatusChanged;

    public event EventHandler<SyncActivityItem<long>>? ActivityChanged;

    /// <summary>A file here taken for the Drive's, or found unchanged though written over (see <see cref="LateAdoption.Matched"/>): path, size, unchanged.</summary>
    public event Action<string, long, bool>? FileMatched;

    /// <summary>The engine reported that the sync folder itself is gone (deleted, moved, or replaced).</summary>
    public event EventHandler? RootGone;

    /// <summary>
    /// The folder on the Drive that this one is synced with is gone from the Drive: deleted there, or moved to the
    /// Drive's trash. Said by Proton's engine, which does nothing more with the pair from then on.
    /// </summary>
    public event EventHandler? DriveFolderGone;

    /// <summary>
    /// Raised when changes in the folder stop being noticed (watching it failed), with why; and with null when
    /// watching it has started again.
    /// </summary>
    public event EventHandler<string?>? WatchingProblem;

    /// <summary>Raised when what the folder's listings leave out, that the user would expect synced, changes.</summary>
    public event EventHandler? SkippedChanged;

    /// <summary>Raised when a comparison with the Drive begins or ends (see <see cref="CompareWithDrive"/>).</summary>
    public event EventHandler? ComparingWithDriveChanged;

    /// <summary>Capture work for this comparison only. Discard it if the engine stops before listing finishes.</summary>
    internal Func<Action?>? BeginListing { get; set; }

    /// <summary>A comparison with the Drive has listed the folder whole: not one ended by the engine's stop.</summary>
    public event EventHandler? ComparedWithDrive;

    /// <summary>A file in the folder was written to, as the watcher saw it: its full path.</summary>
    public event EventHandler<string>? FileWritten;

    /// <summary>
    /// Before a sync folder's first sync, while what is on both sides already is being compared: how far that is, about
    /// once a second; null when it is over.
    /// </summary>
    public event EventHandler<AdoptionProgress?>? Comparing;

    /// <summary>Raised when an encrypted folder is found inside this (plain) sync folder: it is not synced through it.</summary>
    public event EventHandler? EncryptedInsideChanged;

    /// <summary>
    /// Raised, with its link ID, when a listing of the Drive reached the Drive folder of another sync folder, moved into
    /// this one's on the web or by another computer. Nothing of it is synced through this folder.
    /// </summary>
    public event EventHandler<string>? OtherSyncFolderInside;

    /// <summary>Says whether a Drive folder is the one another sync folder is synced with. Set before the engine starts.</summary>
    public Func<string, bool>? IsOtherSyncFolder { get; init; }

    internal Func<string, string?>? FolderRemovalRefusal { get; init; }

    public SyncFolder Folder => _folder;

    /// <summary>The encrypted Drive folder this sync folder is, with its key; null for a plain sync folder. Set before the engine starts.</summary>
    internal EncryptedFolder? Encrypted { get; init; }

    /// <summary>Told what the encryption layer finds in the folder that DA Drive did not make.</summary>
    internal IEncryptionWitness? EncryptionWitness { get; init; }

    /// <summary>
    /// For a folder with files on demand: its store, which is the folder's local path (DA Drive's own folder, shown by its
    /// mount where the user chose). The engine then runs in Proton's on-demand mode: what arrives from the Drive is made
    /// as a placeholder, and fetched when opened. Null for a folder with real files. Set before the engine starts.
    /// </summary>
    public OnDemandStore? OnDemand { get; init; }

    /// <summary>What the engine keeps of this folder under names of its own (conflict copies), told from what it does.</summary>
    public DADrive.Sync.Linux.FileSystem.KeptCopies Kept { get; } = new();

    /// <summary>
    /// Looks at the Drive's change feed as Proton gives it, before anything of DA Drive's leaves a change out: an
    /// encrypted sync folder's own layer passes on only what is that folder's. It may look, and must pass on all of it.
    /// </summary>
    internal Func<IRemoteEventLogClientFactory, IRemoteEventLogClientFactory>? DriveEventsWatch { get; init; }

    /// <summary>The Drive IDs of the encrypted folders found inside this plain sync folder, which are not synced through it.</summary>
    public Task ForgetEncryptedInsideAsync(string id, CancellationToken ct) =>
        _encryptedInside?.ForgetAsync(id, ct) ?? throw new InvalidOperationException("The folder is not running");

    public IReadOnlyCollection<string> EncryptedInside => _encryptedInside?.Found ?? [];

    /// <summary>What the folder's listings leave out that the user would expect synced, in words; null if nothing.</summary>
    public string? Skipped => _folder.Archive is null ? _skipped?.Describe() : _skipped?.ArchiveSummary();

    /// <summary>Whether a folder in it is left out because it cannot be read.</summary>
    public bool HasUnreadable => _skipped?.HasUnreadable == true;

    /// <summary>
    /// Synced files here not compared with the Drive yet, by their path from the sync folder (see
    /// <see cref="LateAdoption.Unverified"/>): the folder is not up to date while there are any.
    /// </summary>
    public IReadOnlyList<string> Unverified => Volatile.Read(ref _lateAdoption)?.Unverified ?? [];

    /// <summary>Raised when <see cref="Unverified"/> changes.</summary>
    public event EventHandler? UnverifiedChanged;

    public SyncStatus Status => _agent?.Status ?? SyncStatus.Terminated;

    /// <summary>
    /// For a plain sync folder: says whether a name on the Drive is one that an encrypted folder this computer has the
    /// key of encrypted. An encrypted folder found inside a plain sync folder is then known by its names too, not only
    /// by a header the server may leave out.
    /// </summary>
    public Func<string, bool>? IsNameOfAnEncryptedFolder { get; init; }

    private readonly Lock _progressCountLock = new();
    private Task<(int Found, bool ToRead)>? _progressCount;

    /// <summary>
    /// How many items still have a change to be synced, counted up to <paramref name="most"/>: what the engine has found
    /// changed on either side and not yet carried over (a DA Drive patch lets it be asked); at least one while either
    /// side still has something to read, as after every start, since more may then come. Null if the engine is not
    /// running, or does not answer within the limit; it is then not waited for.
    /// </summary>
    public async Task<int?> CountLeftAsync(int most, TimeSpan limit)
    {
        if (_agent is not { } agent)
        {
            return null;
        }

        try
        {
            using var deadline = new CancellationTokenSource(limit);
            Task<(int Found, bool ToRead)> count;
            lock (_progressCountLock)
            {
                // A timed-out tree walk can still be finishing on the engine scheduler.
                if (_progressCount is { IsCompleted: false })
                {
                    return null;
                }

                _progressCount = count = LeftOfAsync(agent, most, deadline.Token);
            }

            var (found, toRead) = await count.WaitAsync(deadline.Token).ConfigureAwait(false);

            return toRead ? Math.Max(found, 1) : found;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Starts the engine. Returns false if it could not start (the folder is missing or not the one set up, for example).</summary>
    /// <param name="whileWanted">
    /// Cancelled when the folder is no longer to be started (paused, removed, signed out). Looked at up to the moment
    /// the engine itself is made: the comparison before a first sync, which can take hours, ends with it, and no
    /// engine is started for a folder that is no longer wanted. Once the engine is being started, it is stopped as an
    /// engine is.
    /// </param>
    public async Task<bool> StartAsync(CancellationToken cancellationToken, CancellationToken whileWanted = default)
    {
        if (_agent is not null)
        {
            return true;
        }

        using var wanted = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, whileWanted);

        // Not made again for a folder no longer wanted (removed meanwhile, its state folder with it).
        wanted.Token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_stateDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var (appConfig, driveApiConfig) = LoadEngineConfiguration(_stateDirectory, _options.MinDelayBeforeFileUpload, _options.EventsPollingInterval, _options.EventsThrottleInterval);
        _writersClosedQuiet = appConfig.MinDelayBeforeFileUpload + WritersClosedMargin;

        // The journal reads what the Drive says as it says it; the change records' layer (when given) sits above it, so
        // the engine sees only what a DA Drive recorded, and what the engine changes is recorded.
        //
        // (What must see the Drive's change feed whole looks at it first, below the encryption: see DriveEventsWatch.)
        //
        // Right on the Drive's own clients, below all of that: for an encrypted sync folder, the second layer of
        // encryption, so that everything above works with plain names and content; for any other, the guard that keeps
        // it out of an encrypted folder found inside it.
        var driveFiles = _backend.FileSystemClients;
        var driveEvents = DriveEventsWatch?.Invoke(_backend.EventLogClients) ?? _backend.EventLogClients;
        driveEvents = new FeedReadWatch(driveEvents, () => Volatile.Write(ref _driveFeedRead, true));
        if (_folder.Encrypted != (Encrypted is not null) || (Encrypted is not null && Encrypted.RootId != _folder.RemoteFolderId) || Encrypted is { Locked: true })
        {
            // Never the one for the other: a folder set up as encrypted is not synced as a plain one, whoever asks.
            throw new InvalidOperationException("A sync folder set up as encrypted is synced with its own key, and no other folder with one");
        }

        // An independent archive code also protects names and hashes from the account's change records.
        // Record and verify the actual ciphertext in this case, including on machines without the archive key.
        var recordCiphertext = _folder.Archive is { OwnCode: true };
        if (recordCiphertext)
        {
            LayerRecords();
        }

        if (Encrypted is { } encrypted)
        {
            driveFiles = new EncryptedFileSystemClientFactory(driveFiles, new OneEncryptedFolder(encrypted), EncryptionWitness);
            driveEvents = new EncryptedEventLogClientFactory(driveEvents, encrypted, EncryptionWitness);
        }
        else
        {
            // Whether the engine has synced this folder before is asked now, before it makes its own files here.
            var guardFile = Path.Combine(_stateDirectory, "encrypted-inside.json");
            var syncedBefore = Directory.EnumerateFileSystemEntries(_stateDirectory).Any(entry => !entry.StartsWith(guardFile, StringComparison.Ordinal) && !Adoption.IsItsFile(entry));
            _encryptedInside = new EncryptedFolderGuard(guardFile, _logger, _folder.RemoteFolderId, syncedBefore) { IsOwnName = IsNameOfAnEncryptedFolder };
            _encryptedInside.Changed += (_, _) => EncryptedInsideChanged?.Invoke(this, EventArgs.Empty);
            driveFiles = _encryptedInside.Wrap(driveFiles);
            driveEvents = _encryptedInside.Wrap(driveEvents);
        }

        // Another sync folder's Drive folder, moved into this one's, is not synced through this one as well.
        if (IsOtherSyncFolder is { } isOther)
        {
            driveFiles = new OtherSyncFoldersGuard(driveFiles, isOther, id => OtherSyncFolderInside?.Invoke(this, id));
        }

        if (!recordCiphertext)
        {
            LayerRecords();
        }

        void LayerRecords()
        {
            driveFiles = new JournalingRemoteFileSystemClientFactory(driveFiles, _journal);
            driveEvents = new JournalingRemoteEventLogClientFactory(driveEvents, _journal);
            driveFiles = _filesLayer?.Invoke(driveFiles) ?? driveFiles;
            driveEvents = _eventsLayer?.Invoke(driveEvents) ?? driveEvents;
        }

        var remoteEvents = driveEvents;
        var rules = FolderRules.Parse(_folder.Exclusions);
        Func<string, bool, bool>? exclude = rules is null ? null : (path, isFolder) => rules.Of(path, isFolder) is not null;
        var guardedRemote = new GuardedRemoteFileSystemClientFactory(driveFiles, _gate, _folder.Id) { Exclude = exclude };

        // Which names of files with several (hard links) are left out: decided by the watcher, used by the file client.
        var nothing = new NoFileExtras();
        var furtherNames = new FurtherNames(Path.Combine(_stateDirectory, "own-names.json"));

        // Whether changes here are noticed just now: decided by the watcher, used by the file client before it removes a folder.
        var watching = new WatchingState
        {
            ReadOnly = _folder.Archive is not null,
            Exclude = exclude,
            WritersClosed = OnWritersClosed,
            FolderRemovalRefusal = FolderRemovalRefusal,
            FileHold = _uploadRefusal,
        };
        _skipped = new SkippedEntries(_folder.LocalPath)
        {
            ReadOnly = watching.ReadOnly,
            Exclude = rules is null ? null : rules.IsExcluded,
        };
        _skipped.Changed += (_, _) => SkippedChanged?.Invoke(this, EventArgs.Empty);

        ILocalFileSystemClientFactory localFiles = new GuardedLocalFileSystemClientFactory(
            new LinuxFileSystemClientFactory(_folder.Encrypted ? nothing : DesktopThumbnailer.Instance, nothing, nothing, _options.Trash ?? new DesktopTrash(), _loggerFactory, _contentWitness, _folder.LocalFolderId, furtherNames, _skipped, _folder.LocalPath, watching, _folder.LocalFileSystemId, OnDemand) { Kept = Kept },
            _gate,
            _folder.Id,
            LocalTreeCounter.Count,
            _uploadRefusal,
            readOnly: _folder.Archive is not null ? GuardedLocalFileSystemClientFactory.ArchiveReadOnly : null);
        IRemoteFileSystemClientFactory engineRemote = guardedRemote;

        // Before the engine first looks at the folder: what is on both sides already, and the same, is found out, so
        // that the engine takes each such pair for one file. Made once for a sync folder; what it found is kept with
        // the folder's records and used again should the first sync be interrupted.
        // A comparison that was made and whose result cannot be read (a damaged file) is made again: nothing else says
        // which files the engine may take for one.
        // Once the folder has been in sync, the engine knows every pair itself: the comparison's result is not
        // needed any more, and one that can no longer be read (an earlier build wrote it without making sure it
        // reached the disk) is no reason to compare a folder again that has synced for months, with nothing synced
        // meanwhile.
        // An encrypted folder is never compared: it is added only with one side empty. One that an earlier build of
        // DA Drive added over a copy of its files may have been, before its first sync was done: what that found is
        // used still. One that cannot be read, or was not finished, cannot be made again, and without it the engine
        // would take every file on both sides for two: the folder does not start, and says why.
        var firstStart = !Directory.EnumerateFiles(_stateDirectory, "*.sqlite").Any();
        Adoption? adoption = null;
        _hasBeenInSync = !firstStart && File.Exists(Path.Combine(_stateDirectory, InSyncOnceName));
        if (OnDemand is not null)
        {
            if (OnDemand.StorePath != Path.TrimEndingDirectorySeparator(_folder.LocalPath))
            {
                throw new InvalidOperationException("A folder with files on demand is synced through its own store, and no other folder");
            }

            // Its store is made new and empty when the folder is added, and is DA Drive's alone: nothing is ever compared or
            // adopted there. One found with something in it at the very first start was not made by this computer's DA Drive
            // as it is, and its files would be taken for the user's: the folder does not start.
            if (firstStart && Directory.EnumerateFileSystemEntries(_folder.LocalPath).Any())
            {
                throw new FolderStartRefusedException(OnDemandStoreNotEmpty);
            }
        }
        else if (Encrypted is not null)
        {
            if (!_hasBeenInSync && (Adoption.WasMade(_stateDirectory) ? !Adoption.TryLoad(_stateDirectory, out adoption) : Adoption.WasStarted(_stateDirectory)))
            {
                throw new FolderStartRefusedException(EncryptedComparisonLost);
            }

            // One side was empty when the folder was added; at its engine's very first start it is asked again. Another
            // computer may have put files into the Drive folder meanwhile, over its own copy, while this one had not
            // started yet: both sides then hold files that are never compared.
            if (firstStart && adoption is null && await BothSidesHoldFilesAsync(guardedRemote, wanted.Token).ConfigureAwait(false))
            {
                throw new FolderStartRefusedException(EncryptedBothSidesAtStart);
            }
        }
        else if (!_hasBeenInSync && (Adoption.WasMade(_stateDirectory) ? !Adoption.TryLoad(_stateDirectory, out adoption) : firstStart))
        {
            adoption = await CompareUntilDoneAsync(localFiles, guardedRemote, wanted.Token).ConfigureAwait(false);
        }

        // From here on the folder is watched: which of a file's several names is the synced one is waited for.
        furtherNames.ExpectScan();
        _furtherNames = furtherNames;

        if (adoption is not null)
        {
            localFiles = new AdoptingLocalFactory(localFiles, adoption);
            engineRemote = new AdoptingRemoteFactory(guardedRemote, adoption);
        }

        // What turns up here later, the same as the Drive's file of its name in its place, is taken for that file too
        // (copied in while the folder was paused, say). In an encrypted folder too: there the Drive's file is fetched to
        // be compared, its SHA-1 on the Drive being of its encrypted content (see LateAdoption).
        //
        // Not in a folder with files on demand: what appears in its store is the engine's own placeholder, or a file made
        // through the mount, never a copy of the Drive's file put there by hand. Kept back to be judged, a placeholder's
        // later marks ("keep on this computer") were lost with it.
        ILocalEventLogClientFactory localEvents = new LinuxEventLogClientFactory(_loggerFactory, new RemovalWitness(this), furtherNames, new WatchingReporter(this), watching.ReadOnly ? null : DateTime.UtcNow, watching, _folder.LocalFileSystemId, OnDemand);
        if (OnDemand is null)
        {
            var records = _contentWitness as Integrity.ContentRecords;
            var late = new LateAdoption(
                () => guardedRemote.CreateClient(new FileSystemClientParameters(_backend.VolumeId, _folder.ComputerShare ?? _backend.ShareId)),
                _folder.RemoteFolderId,
                _folder.LocalPath,
                // Known by a record a transfer or the Drive made, or one from before 1.3 in a folder synced in full. One the
                // damage check made from the bytes here alone vouches for nothing: after Delete checksums it recorded an
                // edit the Drive never had, and the file was taken for synced from then on (review of ec1169c).
                (id, size, lastWriteTimeUtc) => records is not null && records.TryGet(id, out var record)
                    && (record.Verified || (record.Earlier && !watching.ReadOnly)) && record.Size == size && record.LastWriteTimeUtc == lastWriteTimeUtc,
                _contentWitness,
                _logger,
                byContent: Encrypted is not null,
                unrecorded: _backend.UnrecordedUploads,
                seenBefore: id => records is not null && records.TryGet(id, out _),
                recordOf: id => records is not null && records.TryGet(id, out var record) && record.Verified ? record : null)
            {
                Exclude = rules,
                VerifyArchive = watching.ReadOnly && !firstStart,
            };
            late.Matched = (path, size, unchanged) => FileMatched?.Invoke(path, size, unchanged);
            late.UnverifiedChanged += () => UnverifiedChanged?.Invoke(this, EventArgs.Empty);
            Interlocked.Exchange(ref _lateAdoption, late)?.Dispose();

            // A folder removed on the Drive stays here while what is new in it is still on its way to the engine.
            watching.AlsoHeldBy(late.HoldsChangesIn);
            localFiles = late.OverHere(localFiles);
            localEvents = late.OverHere(localEvents);
            engineRemote = late.OverDrive(engineRemote);
            remoteEvents = late.OverDrive(remoteEvents);
        }

        // On top, what the engine takes from the Drive's change feed: where it can be asked to list the folder again.
        var comparison = new DriveComparison(remoteEvents);
        comparison.TakenIn += (_, _) =>
        {
            // Only an answer about a later idle counts: one asked before may say "nothing to read" of the time before.
            lock (_idleLock)
            {
                if (_comparisonRun is { } run && ReferenceEquals(comparison, _comparison))
                {
                    run.TakenInAtIdle = _idleSeen;
                }
            }
        };
        remoteEvents = comparison;

        // Still wanted? From here on an engine exists, and syncs.
        wanted.Token.ThrowIfCancellationRequested();
        var userService = _userService = new BackendUserService(_backend);
        var volumeEvents = new VolumeEvents();
        var rootDeletion = new RootDeletionReporter(_ => DriveFolderGone?.Invoke(this, EventArgs.Empty));
        var none = new NoTelemetry();

        var factory = new SyncAgentFactory(
            appConfig,
            new RemoteDecoratedFileSystemClientFactory(engineRemote, userService, volumeEvents, _loggerFactory),
            new RemoteDecoratedEventLogClientFactory(
                driveApiConfig,
                remoteEvents,
                new RemoteRootMapForDeletionDetectionFactory(),
                volumeEvents,
                rootDeletion,
                none,
                _loggerFactory),
            new LocalRootMapForDeletionDetectionFactory(),
            new LinuxVolumeInfoProvider(_loggerFactory.CreateLogger<LinuxVolumeInfoProvider>()),
            localFiles,
            // Unfinished downloads from before this moment were left by an earlier run (one that was killed): removed.
            localEvents,
            rootDeletion,
            new NoFolderProtection(),
            new NoFileConsistencyGuard(),
            new ThreadPoolScheduler(),
            new SystemClock(),
            _loggerFactory,
            none,
            none,
            new FeatureFlagsOff(),
            none)
        {
            Exclude = watching.Exclude,
            KeptCopyNamed = (own, made, nameClash) => Kept.Named(own, made, nameClash ? DADrive.Sync.Linux.FileSystem.KeptCopyWhy.NameClash : DADrive.Sync.Linux.FileSystem.KeptCopyWhy.DeleteConflict),
            // Only path rules can change for a child whose immediate name and parent stayed the same.
            ExcludedByParentMove = rules?.HasPathRules == true
                ? path => Interlocked.CompareExchange(ref _excludedExample, path, null)
                : null,
        };

        var mapping = new RemoteToLocalMapping
        {
            Id = MappingId,
            Type = MappingType.HostDeviceFolder,
            SyncMethod = OnDemand is null ? SyncMethod.Classic : SyncMethod.OnDemand,
            Status = MappingStatus.Complete,
            HasSetupSucceeded = true,
            Remote =
            {
                VolumeId = _backend.VolumeId,
                ShareId = _folder.ComputerShare ?? _backend.ShareId,
                RootLinkId = _folder.RemoteFolderId,
                RootItemName = _folder.RemoteFolderName,
                InternalVolumeId = RemoteVolumeId,
            },
            Local =
            {
                Path = _folder.LocalPath,
                RootFolderId = _folder.LocalFolderId,
                VolumeSerialNumber = 1,
                InternalVolumeId = LocalVolumeId,
            },
        };

        var agent = await factory.GetSyncAgentAsync([mapping], cancellationToken).ConfigureAwait(false);
        agent.StatusChanged += (_, status) =>
        {
            if (status == SyncStatus.DetectingUpdates)
            {
                var scan = furtherNames.Scanned;
                _scanAtDetection = scan.IsCompleted ? scan : null;
            }

            if (status == SyncStatus.Idle)
            {
                // Taken to have something left until the engine says otherwise: never "up to date" before it has.
                var idle = InvalidateIdleAnswer();
                _reconciledScan = _scanAtDetection;

                StatusChanged?.Invoke(this, status);
                _ = NoteIdleAsync(agent, idle);
            }
            else
            {
                // Set already while it works, so that the moment it is idle (before the line above runs) never reads as
                // "nothing left".
                InvalidateIdleAnswer();
                StatusChanged?.Invoke(this, status);
            }
        };
        agent.SyncActivityChanged += (_, args) =>
        {
            // The engine's refusals to put a Drive file in the place of one here that is being judged against it: not
            // failures, and gone once it is judged (LateAdoption.IsWaiting).
            if (args.Item is { ActivityType: SyncActivityType.Download, Status: SyncActivityItemStatus.Failed, ErrorCode: FileSystemErrorCode.DuplicateName } refused
                && _lateAdoption is { } late
                && late.IsWaiting(string.IsNullOrEmpty(refused.RelativeParentFolderPath) ? refused.Name : refused.RelativeParentFolderPath + "/" + refused.Name))
            {
                return;
            }

            ActivityChanged?.Invoke(this, args.Item);
        };

        // The Drive's files of uploads an earlier run may not have recorded are put in the change feed's next answer, as
        // they are: so that the engine, which may have taken in such a file's new version with a number of its own
        // before that run ended, is given the one it shares with the file here (LateAdoption) before it compares the
        // two. Without that, a new version was kept twice after all, one as "… (# Edit conflict …)". Within a limit:
        // the engine starts all the same.
        if (_lateAdoption is { } adopting && _backend.UnrecordedUploads.Count > 0)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                // Only those that went up from the file now here: one edited here since stays an edit, as before.
                if (await adopting.ConfirmUnrecordedAsync(limit.Token).ConfigureAwait(false) is { Count: > 0 } confirmed)
                {
                    await _backend.ReleaseAsync([.. confirmed.Select(link => (link, false))], limit.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogInformation("The Drive's files of unfinished uploads could not be read again in time");
            }
        }

        // The adapter can start listing files before StartAsync returns. Wait for this run's
        // engine to be published so a mapping lookup is counted like any other query at stop.
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!firstStart && _lateAdoption is { } resumed)
        {
            // Each asked within a limit, once this run's engine is published.
            async Task<T> AskAsync<T>(Func<SyncAgent, CancellationToken, Task<T>> query, CancellationToken token)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromSeconds(10));
                var bounded = limit.Token;
                await published.Task.WaitAsync(bounded).ConfigureAwait(false);
                var answer = await QueryAsync(agent, a => query(a, bounded)).WaitAsync(bounded).ConfigureAwait(false);
                bounded.ThrowIfCancellationRequested();
                return answer;
            }

            resumed.MappedLink = async (id, token) =>
                (await AskAsync((a, t) => a.GetRemoteIdFromLocalIdOrDefaultAsync((LocalVolumeId, id), t), token).ConfigureAwait(false))?.ItemId;
            resumed.KnownPlace = async (id, token) =>
                await AskAsync((a, t) => a.GetLocalPlaceOrDefaultAsync((LocalVolumeId, id), t), token).ConfigureAwait(false) is { } place
                    ? (place.Name, place.ParentAltId.ItemId)
                    : null;
            resumed.SyncedRevision = (id, size, time, token) =>
                AskAsync((a, t) => a.GetSameContentRevisionAsync((LocalVolumeId, id), size, time, t), token);
        }

        if (!await agent.StartAsync(cancellationToken).ConfigureAwait(false))
        {
            published.TrySetCanceled();
            agent.Dispose();
            _logger.LogWarning("The sync engine for sync folder {FolderId} did not start", _folder.Id);

            return false;
        }

        _comparison = comparison;
        Volatile.Write(ref _agent, agent);
        published.TrySetResult();

        _ = furtherNames.Scanned.ContinueWith(_ => OnScanned(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        if (OnDemand is not null)
        {
            // A file written through the mount was not uploaded while it was open: it is, once it is closed.
            OnDemand.WritingEnded += OnWritingEnded;
        }

        return true;
    }

    /// <summary>
    /// Stops the engine, waiting at most <paramref name="limit"/>. An engine that does not stop in time is let go
    /// of; it is never waited on without limit.
    /// </summary>
    /// <returns>Whether it stopped in time.</returns>
    public async Task<bool> StopAsync(TimeSpan limit)
    {
        if (OnDemand is not null)
        {
            OnDemand.WritingEnded -= OnWritingEnded;
        }

        // No query of the engine's records begins from now on, and those under way are waited for before its databases
        // are closed (see TryBeginQuery).
        SyncAgent? agent;
        Task queriesEnded;
        lock (_queryGate)
        {
            agent = Interlocked.Exchange(ref _agent, null);
            if (agent is null)
            {
                return true;
            }

            _comparison = null;

            queriesEnded = _queriesInFlight == 0 ? Task.CompletedTask : (_queriesEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }

        // A comparison under way ends with the engine (it is asked for again at the next start, or by the user).
        bool comparing;
        lock (_idleLock)
        {
            comparing = _comparisonRun is not null;
            Volatile.Write(ref _comparisonRun, null);
        }

        if (comparing)
        {
            ComparingWithDriveChanged?.Invoke(this, EventArgs.Empty);
        }

        // Whatever of the engine's was waiting on the guard's reading of the Drive is let go.
        _encryptedInside?.Dispose();

        // And whatever was being judged against the Drive's copy, or kept back to be.
        Interlocked.Exchange(ref _lateAdoption, null)?.Dispose();

        // Not between an upload reaching the Drive and the engine recording it: that leaves the file there twice
        // after the next start. Briefly, within fixed limits; uploads may finish again once the engine has stopped.
        using var quiet = await _backend.QuietUploadsAsync().ConfigureAwait(false);

        var stopping = StopWhenQueriesEndedAsync(agent, queriesEnded);
        try
        {
            await stopping.WaitAsync(limit).ConfigureAwait(false);
            agent.Dispose();

            return true;
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("The sync engine for sync folder {FolderId} did not stop in time and was let go of", _folder.Id);
            StillStopping = stopping.ContinueWith(_ => agent.Dispose(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

            return false;
        }
    }

    /// <summary>The engine stopped (its databases closed) once no query of its records is under way.</summary>
    private static async Task<bool> StopWhenQueriesEndedAsync(SyncAgent agent, Task queriesEnded)
    {
        await queriesEnded.ConfigureAwait(false);

        return await agent.StopAsync().ConfigureAwait(false);
    }

    private readonly Lock _queryGate = new();
    private int _queriesInFlight;
    private TaskCompletionSource? _queriesEnded;

    /// <summary>
    /// Counts a query of the engine's records made from outside its own work (which items are synced, what is left),
    /// while <paramref name="agent"/> is still the running engine: false if it is not (stopping, or another). A stop
    /// closes the engine's databases, and one closed under a query in flight failed the stop (a NullReferenceException in
    /// SQLite's command list, seen on the lab machine) or, with the query's transaction open, ended the whole process in
    /// SQLite's rollback hook (seen once at the end of a test run): a stop waits for the queries counted, within its limit.
    /// </summary>
    private bool TryBeginQuery(SyncAgent agent)
    {
        lock (_queryGate)
        {
            if (!ReferenceEquals(Volatile.Read(ref _agent), agent))
            {
                return false;
            }

            _queriesInFlight++;

            return true;
        }
    }

    private void EndQuery()
    {
        lock (_queryGate)
        {
            if (--_queriesInFlight == 0)
            {
                _queriesEnded?.TrySetResult();
            }
        }
    }

    /// <summary>For tests: awaited by each query of the engine's records once it is counted, before it is asked.</summary>
    internal Func<Task>? DuringQuery { get; set; }

    /// <summary>A query of the engine's records, counted until it has ended (see <see cref="TryBeginQuery"/>).</summary>
    /// <exception cref="ObjectDisposedException">The engine is stopping, or is not this one any more.</exception>
    private async Task<T> QueryAsync<T>(SyncAgent agent, Func<SyncAgent, Task<T>> query)
    {
        if (!TryBeginQuery(agent))
        {
            throw new ObjectDisposedException(nameof(SyncAgent), "The sync engine is stopping");
        }

        try
        {
            if (DuringQuery is { } during)
            {
                await during().ConfigureAwait(false);
            }

            return await query(agent).ConfigureAwait(false);
        }
        finally
        {
            EndQuery();
        }
    }

    /// <summary>
    /// Once a stop has taken longer than its limit: completes when the engine has stopped after all. Until then it may
    /// still act on the folder and its records, so no other engine may start on them, and they may not be deleted.
    /// </summary>
    public Task StillStopping { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// A file whose upload was refused while a program wrote it through the mount was closed: the engine is asked to
    /// try again now. Files closed one after another (a program saving many) ask once for them all: what failed before
    /// in the folder, whatever it was, is tried again once, not once for each file.
    /// </summary>
    private void OnWritingEnded() => _writingEnded.Ask();

    /// <summary>How long files closed after being written through a mount are waited for, to ask the engine once for them all.</summary>
    internal static readonly TimeSpan WritingEndedTogether = TimeSpan.FromMilliseconds(300);

    /// <summary>
    /// A file whose change from the Drive waited for a program writing it was closed (see
    /// <see cref="DADrive.Sync.Linux.FileSystem.Writers"/>): the engine is asked to try again once no such file has been
    /// closed for a while, instead of after its own wait for a failed operation (a minute at first, up to half an hour).
    /// Not at once: what the program saved is too new for the engine to upload until it is
    /// <see cref="AppConfig.MinDelayBeforeFileUpload"/> old, and a try before then fails for nothing. (Such a try had
    /// also brought about a fault of the engine's own with a file saved into a folder removed on the Drive, which engine
    /// patch 42 mends.)
    /// </summary>
    private void OnWritersClosed()
    {
        lock (_writersClosedGate)
        {
            _writersClosedLast = Stopwatch.GetTimestamp();
            _writersClosedPending ??= TryAgainWhenWritersQuietAsync();
        }
    }

    private async Task TryAgainWhenWritersQuietAsync()
    {
        while (true)
        {
            TimeSpan left;
            lock (_writersClosedGate)
            {
                left = _writersClosedQuiet - Stopwatch.GetElapsedTime(_writersClosedLast);
                if (left <= TimeSpan.Zero)
                {
                    _writersClosedPending = null;
                    break;
                }
            }

            await Task.Delay(left).ConfigureAwait(false);
        }

        _agent?.ForgetRetryDelays();
        _agent?.Synchronize();
    }

    /// <summary>How much longer than the engine's own minimum age for an upload the last close is waited for.</summary>
    private static readonly TimeSpan WritersClosedMargin = TimeSpan.FromSeconds(1);

    private readonly Lock _writersClosedGate = new();
    private long _writersClosedLast;
    private Task? _writersClosedPending;

    /// <summary>How long after the last close the engine is asked (the engine's minimum age for an upload, and a margin).</summary>
    private TimeSpan _writersClosedQuiet = TimeSpan.FromSeconds(4) + WritersClosedMargin;

    private readonly AskedTogether _writingEnded;

    /// <summary>
    /// Asks the engine to look for changes now, instead of at its next pass, and to try again now whatever failed
    /// before: asked for by the user, or after the user answered what something was held for. (The engine tries a
    /// failed operation again less and less often, up to half an hour apart; an answer must not wait that long.)
    /// </summary>
    public void SyncNow()
    {
        // The room left on the Drive is asked of Proton afresh too: the user may just have made some.
        _userService?.Refresh();
        _agent?.ForgetRetryDelays();
        _agent?.Synchronize();
    }

    private DriveComparison? _comparison;

    private sealed class ComparisonRun
    {
        public long Since { get; } = Stopwatch.GetTimestamp();
        public int? TakenInAtIdle { get; set; }
        public bool Again { get; set; }
        public Action? OnListed { get; set; }
    }

    private ComparisonRun? _comparisonRun;

    /// <summary>Whether the engine is comparing the folder with the Drive (see <see cref="CompareWithDrive"/>).</summary>
    public bool IsComparingWithDrive => Volatile.Read(ref _comparisonRun) is not null;

    /// <summary>
    /// Has the engine list the whole folder on the Drive again and compare it with what it knows, as it does by itself
    /// after a gap in the Drive's change feed: an item it does not know, another version, name or place, or an item
    /// gone from the Drive is synced as any change it is told of (and held, while change records are on, if no DA Drive
    /// recorded it). For a change that never reached it through the feed. One request for each folder in it, and the
    /// rest of syncing waits meanwhile: on the test account, 4.5 minutes for 499 folders (14 December 2026), so it is
    /// done only when the user asks, never at each start (which would also walk the whole tree at every start, as
    /// Proton asks other apps not to). Asked again while one is under way, it is left at that one if that one has not begun
    /// listing yet; if it has, another follows it (what changed meanwhile may be in a folder it had listed already).
    /// </summary>
    /// <returns>Whether the engine runs, and so compares.</returns>
    public bool CompareWithDrive(string why)
    {
        if (Volatile.Read(ref _agent) is not { } agent || _comparison is not { } comparison)
        {
            return false;
        }

        ComparisonRun run;
        lock (_idleLock)
        {
            if (!ReferenceEquals(agent, Volatile.Read(ref _agent))) return false;
            if (_comparisonRun is { } current)
            {
                if (current.TakenInAtIdle.HasValue) current.Again = true;
                return true;
            }

            run = new();
            Volatile.Write(ref _comparisonRun, run);
        }

        run.OnListed = BeginListing?.Invoke();
        _logger.LogInformation("Sync folder {FolderId}: comparing with the Drive ({Why}): the engine lists the folder on the Drive again", _folder.Id, why);
        ComparingWithDriveChanged?.Invoke(this, EventArgs.Empty);
        comparison.Ask();
        agent.Synchronize();

        return true;
    }

    /// <summary>
    /// Ends the comparison under way, if the engine had taken in its ask before the <paramref name="idle"/>th idle, of
    /// which it said it has nothing left to read.
    /// </summary>
    private void EndComparisonIfListed(int idle)
    {
        ComparisonRun run;
        lock (_idleLock)
        {
            if (_comparisonRun is not { TakenInAtIdle: { } taken } current || idle <= taken || _agent is null)
            {
                return;
            }

            run = current;
            Volatile.Write(ref _comparisonRun, null);
        }

        _logger.LogInformation("Sync folder {FolderId}: compared with the Drive in {Elapsed}", _folder.Id, Stopwatch.GetElapsedTime(run.Since));
        run.OnListed?.Invoke();
        ComparedWithDrive?.Invoke(this, EventArgs.Empty);
        if (run.Again)
        {
            CompareWithDrive("asked for while the last one was listing");
        }
        else
        {
            ComparingWithDriveChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Asks the engine for a pass now, nothing more: a pass reads the Drive's change feed, unless it was read within
    /// the last <see cref="EventsThrottle"/>. For after DA Drive itself changed something on the Drive.
    /// </summary>
    public void LookNow() => _agent?.Synchronize();

    /// <summary>In the folder's state: a mark that the engine has once had nothing left to sync (see <see cref="StartAsync"/>).</summary>
    private const string InSyncOnceName = "in-sync-once";

    private volatile bool _hasBeenInSync;

    /// <summary>Said on the card of an encrypted folder that holds files on both sides at its first start.</summary>
    internal const string EncryptedBothSidesAtStart =
        "This encrypted folder holds files here and on your Drive, and has never been synced on this computer: files went into the Drive folder (from another computer, most likely) before this one first synced it. DA Drive does not compare the two sides of an encrypted folder, so every file would be kept twice, and the folder is not synced. Stop syncing it here, move its files aside, and add it again into an empty folder: the Drive's files come down, and you can then move back in what is not there yet.";

    /// <summary>
    /// Whether the local folder holds anything sync would take, and the Drive folder anything but the header. The local
    /// side within a limit, and left to finish on its own past it: the folder may be on a share that has gone.
    /// </summary>
    private async Task<bool> BothSidesHoldFilesAsync(IRemoteFileSystemClientFactory remoteFiles, CancellationToken cancellationToken)
    {
        var path = _folder.LocalPath;
        var local = await Task.Run(() => LocalTreeCounter.Count(path, 1, asSyncRoot: true, cancellationToken), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        if (local == 0)
        {
            return false;
        }

        // Only looked at, not shown to the engine (see RecordsGate.OnlyLooking).
        using var looking = Records.RecordsGate.OnlyLooking();
        var client = remoteFiles.CreateClient(new FileSystemClientParameters(_backend.VolumeId, _folder.ComputerShare ?? _backend.ShareId));
        await foreach (var child in client.EnumerateAsync(NodeInfo<string>.Directory().WithId(_folder.RemoteFolderId), cancellationToken).ConfigureAwait(false))
        {
            if (child.Name == DADrive.Encryption.FolderHeader.FileName && !child.Attributes.HasFlag(FileAttributes.Directory))
            {
                continue;
            }

            return true;
        }

        return false;
    }

    /// <summary>Said on the card of a folder with files on demand whose store holds something at its very first start.</summary>
    internal const string OnDemandStoreNotEmpty =
        "DA Drive's own copy of this folder with files on demand already holds files, though it has never been synced: it was not made by DA Drive as it is. Nothing in it is synced. Stop syncing the folder and add it again.";

    /// <summary>Said on the card of an encrypted folder whose comparison by an earlier build is lost (see <see cref="StartAsync"/>).</summary>
    internal const string EncryptedComparisonLost =
        "This encrypted folder was added over a copy of its files by an earlier version of DA Drive, which compared the two sides before the first sync, and what it found can no longer be read. This version does not compare encrypted folders again, and without that every file would be kept twice, so the folder is not synced. Stop syncing it, and add it again into an empty folder: its files are then downloaded.";

    private volatile bool _leftWhenIdle;

    private FurtherNames? _furtherNames;

    /// <summary>
    /// Whether the folder's watcher is looking through the whole folder (at the start, or again after the kernel lost
    /// track): until it has, the engine's records are of its last run, and an item's state from them may not hold.
    /// </summary>
    public bool IsScanning => _furtherNames is { } names && names.Scanned != _reconciledScan;

    // Scanning queues the rescan event. The records are trustworthy once a detection pass started
    // after that handoff and finished reconciling its changes.
    // The watcher issues a new task for each full scan, including recovery after lost events.
    private volatile Task? _scanAtDetection;
    private volatile Task? _reconciledScan;

    /// <summary>Generation of the current status. An idle count can only publish within its own generation.</summary>
    private int _idleSeen;
    private readonly Lock _idleLock = new();

    private int InvalidateIdleAnswer()
    {
        lock (_idleLock)
        {
            _leftWhenIdle = true;
            return ++_idleSeen;
        }
    }

    /// <summary>Whether a pass was asked for once the watcher's first look was in (see <see cref="NoteIdleAsync"/>).</summary>
    private int _passAskedAfterScan;

    /// <summary>
    /// Whether the engine, idle, still has changes to sync (by its own count): it is idle between two tries at an item
    /// that failed for a while (the Drive refused it, say), and up to half an hour may pass before the next. The folder
    /// is not up to date meanwhile. True from the moment the engine is idle until it has said.
    /// </summary>
    public bool LeftWhenIdle => _leftWhenIdle;

    /// <summary>
    /// Whether a change here is kept back from the engine for now (a batch on its way through, or a file kept back to be
    /// judged): the engine's own counts know nothing of it, and it would go idle with the change not synced. Not "up to
    /// date" meanwhile; an archive's update did end, and was dated, without it (review of 01a6a8d, finding 4).
    /// </summary>
    public bool HoldsChangesBack => Volatile.Read(ref _lateAdoption)?.HoldsChangesBack() == true;

    /// <summary>Whether the Drive's change feed has been read since this engine started (<see cref="FeedReadWatch"/>).</summary>
    public bool DriveFeedRead => Volatile.Read(ref _driveFeedRead);

    private bool _driveFeedRead;

    /// <summary>Raised when <see cref="LeftWhenIdle"/> has been found out.</summary>
    public event EventHandler? LeftWhenIdleChanged;

    /// <summary>
    /// What the engine has left: the changes it has found and not carried over, counted up to <paramref name="most"/>,
    /// and whether either side still has something to read (a folder, or a change reported and not taken in yet).
    /// </summary>
    private Task<(int Found, bool ToRead)> LeftOfAsync(SyncAgent agent, int most, CancellationToken cancellationToken) => QueryAsync(agent, async a =>
    {
        var found = await a.CountChangesToSyncAsync(most, cancellationToken).ConfigureAwait(false);

        return (found, await a.HasChangesToReadAsync(cancellationToken).ConfigureAwait(false));
    });

    /// <summary>The watcher has looked through the whole folder: the engine's last count of what is left may be from before.</summary>
    private void OnScanned()
    {
        if (Volatile.Read(ref _agent) is { Status: SyncStatus.Idle } agent)
        {
            var idle = InvalidateIdleAnswer();
            _ = NoteIdleAsync(agent, idle);
        }

        try
        {
            LeftWhenIdleChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Telling of sync folder {FolderId}'s scan failed", _folder.Id);
        }
    }

    /// <summary>
    /// The engine is idle (for the <paramref name="idle"/>th time): whether it has anything left to sync is asked; if
    /// not, that is marked, once, for the starts to come. Marked only on the engine's own answer of nothing left.
    /// </summary>
    /// <param name="looked">
    /// How many times this idle has been looked at already. The engine can take in what it was still to read without
    /// working (a change to an item it leaves out, say), and is then idle throughout with no word of it: while it has
    /// anything to read, it is looked at again, soon at first and less often the longer it lasts, until it has not or
    /// is no longer idle (its next idle is looked at on its own).
    /// </param>
    private async Task NoteIdleAsync(SyncAgent agent, int idle, int looked = 0)
    {
        int? left;
        var toRead = false;
        try
        {
            int found;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            (found, toRead) = await LeftOfAsync(agent, 1, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            left = found;
        }
        catch (Exception ex)
        {
            if (ex is not (TimeoutException or OperationCanceledException or ObjectDisposedException or InvalidOperationException))
            {
                _logger.LogWarning(ex, "The sync engine of sync folder {FolderId} could not say whether it has changes left", _folder.Id);
            }

            // Keep the folder pending and retry a count that did not finish.
            left = null;
        }

        // Only the answer about the engine's latest idle: one about an earlier time may come after it.
        bool latest;
        lock (_idleLock)
        {
            latest = idle == _idleSeen && agent.Status == SyncStatus.Idle;
            if (latest)
            {
                _leftWhenIdle = left != 0 || toRead;
                // One notice per pass, even for thousands of matches. Publish alongside the idle state.
                if (Interlocked.Exchange(ref _excludedExample, null) is { } path)
                {
                    var example = path.Length <= 256 ? path : "…" + path[^255..];
                    _movedExclusion = new Ipc.MovedExclusionInfo(example, DateTime.UtcNow);
                }
            }
        }

        // A comparison is over once the engine, idle, has nothing left to read: every folder marked to be listed again
        // has been (one whose listing failed stays marked, and the engine tries it again itself). Not at the first idle
        // after the engine took the ask in: that may be the end of a pass under way then (a download), with the listing
        // still to come (review of 1.2.0-beta.1).
        if (latest && !toRead && left is not null && ReferenceEquals(Volatile.Read(ref _agent), agent))
        {
            EndComparisonIfListed(idle);
        }


        if (latest)
        {
            try
            {
                LeftWhenIdleChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Telling of sync folder {FolderId}'s changes left failed", _folder.Id);
            }
        }

        // Only the folder's current engine: one being stopped (a pause, a quit, a sign-out) is idle on its way out, in
        // the middle of a pass, with nothing counted yet. That is not having had nothing left, and marking it would
        // leave the comparison out at the next start, and every file on both sides doubled.
        if ((toRead || IsScanning || left is null) && latest && ReferenceEquals(Volatile.Read(ref _agent), agent))
        {
            // A request made while a pass is winding down can coalesce with that pass.
            // Keep asking until a fresh detection starts, then allow one follow-up for unread changes.
            if (_furtherNames?.Scanned is { IsCompleted: true } scan && (scan != _scanAtDetection || Interlocked.Exchange(ref _passAskedAfterScan, 1) == 0))
            {
                agent.Synchronize();
            }

            _ = LookAgainAsync();
        }

        if (_hasBeenInSync || !latest || IsScanning || left != 0 || toRead || !ReferenceEquals(Volatile.Read(ref _agent), agent))
        {
            return;
        }

        try
        {
            _hasBeenInSync = true;
            await File.WriteAllBytesAsync(Path.Combine(_stateDirectory, InSyncOnceName), []).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not marked: asked again the next time the engine is idle, or after the next start.
            _hasBeenInSync = false;
        }

        async Task LookAgainAsync()
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(looked, 5)))).ConfigureAwait(false);
            if (idle == Volatile.Read(ref _idleSeen) && agent.Status == SyncStatus.Idle && ReferenceEquals(Volatile.Read(ref _agent), agent))
            {
                await NoteIdleAsync(agent, idle, looked + 1).ConfigureAwait(false);
            }
        }
    }

    internal async Task<(string Id, string Revision)?> SyncedRevisionAsync(long fileId, long size, DateTime time, CancellationToken token)
    {
        if (_agent is not { } agent) return null;
        var result = await QueryAsync(agent, a => a.GetSyncedRevisionAsync((LocalVolumeId, fileId), size, time, token)).ConfigureAwait(false);
        return ReferenceEquals(_agent, agent) ? result : null;
    }

    /// <summary>
    /// The Drive item that a file or folder inside this sync folder is synced with, as the engine has it. Null when
    /// it has none for it (not synced yet, not in the folder, or the engine is not running), or when the path cannot
    /// be looked at. Off the caller's thread: the folder may be on a disk that is slow to answer.
    /// </summary>
    public Task<string?> RemoteIdOfPathAsync(string path, CancellationToken cancellationToken) => Task.Run(
        async () =>
        {
            if (_agent is not { } agent)
            {
                return null;
            }

            long id;
            try
            {
                // A file's ID is its ID on its own file system only, and the engine knows those of this folder's: one
                // on another (a btrfs subvolume or a disk mounted in the folder, which are not synced) can have the ID
                // of an item here, and would have been taken for it.
                using var root = LinuxFs.OpenPath(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, _folder.LocalPath);
                var device = LinuxFs.Describe(root).Device;
                using var item = LinuxFs.OpenPath(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, path);
                var stat = LinuxFs.Describe(item.Value, idOnlyOnDevice: device);
                if (stat.Kind == NodeKind.Other || stat.Device != device || stat.Id == 0)
                {
                    return null;
                }

                id = stat.Id;
            }
            catch (LinuxIoException)
            {
                return null;
            }

            try
            {
                return (await QueryAsync(agent, a => a.GetRemoteIdFromLocalIdOrDefaultAsync((LocalVolumeId, id), cancellationToken)).ConfigureAwait(false))?.ItemId;
            }
            catch (ObjectDisposedException)
            {
                // The engine is stopping: nothing to say, as when it is not running.
                return null;
            }
        },
        cancellationToken);

    /// <summary>
    /// The items of a folder in this sync folder as the engine has them, each synced or not (a DA Drive patch lets it be
    /// asked). Null when the engine is not running, does not know the folder (it is not synced yet), or the folder
    /// cannot be looked at. Off the caller's thread: the folder may be on a disk that is slow to answer.
    /// </summary>
    public Task<IReadOnlyList<ItemSyncState>?> ItemStatesAsync(string folderPath, int most, CancellationToken cancellationToken) => Task.Run(
        async () =>
        {
            if (_agent is not { } agent)
            {
                return null;
            }

            long id;
            try
            {
                // Known by its ID on the sync folder's own file system, as every item the engine has is.
                using var root = LinuxFs.OpenPath(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, _folder.LocalPath);
                var device = LinuxFs.Describe(root).Device;
                using var folder = LinuxFs.OpenPath(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, folderPath);
                var stat = LinuxFs.Describe(folder.Value, idOnlyOnDevice: device);
                if (stat.Kind != NodeKind.Directory || stat.Device != device || stat.Id == 0)
                {
                    return null;
                }

                id = stat.Id;
            }
            catch (LinuxIoException)
            {
                return null;
            }

            try
            {
                return await QueryAsync(agent, a => a.GetItemStatesOrDefaultAsync((LocalVolumeId, id), most, cancellationToken)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
                // The engine is stopping (a pause, a quit): nothing to say, as when it is not running.
                return null;
            }
        },
        cancellationToken);

    /// <summary>The least time between two readings of the Drive's change feed, as this engine is set up.</summary>
    public TimeSpan EventsThrottle => _options.EventsThrottleInterval ?? ProtonEventsThrottle;

    /// <summary>Proton's setting (EventsThrottleInterval in its Windows app's settings file).</summary>
    private static readonly TimeSpan ProtonEventsThrottle = TimeSpan.FromSeconds(20);

    public async ValueTask DisposeAsync()
    {
        await StopAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
    }

    /// <summary>
    /// The engine's timings come from the settings file of Proton's Windows app (built in), with the engine's
    /// records directory and anything a caller changes on top.
    /// </summary>
    internal static (AppConfig App, DriveApiConfig DriveApi) LoadEngineConfiguration(string stateDirectory, TimeSpan? minDelayBeforeFileUpload, TimeSpan? eventsPollingInterval = null, TimeSpan? eventsThrottleInterval = null)
    {
        var overrides = new Dictionary<string, string?>
        {
            ["AppDataPath"] = stateDirectory,
            ["AppVersion"] = "0.0.1",
        };

        if (minDelayBeforeFileUpload is { } delay)
        {
            overrides["MinDelayBeforeFileUpload"] = delay.ToString("c", System.Globalization.CultureInfo.InvariantCulture);
        }

        if (eventsPollingInterval is { } interval)
        {
            overrides["DriveApi:EventsPollingInterval"] = interval.ToString("c", System.Globalization.CultureInfo.InvariantCulture);
        }

        if (eventsThrottleInterval is { } throttle)
        {
            overrides["DriveApi:EventsThrottleInterval"] = throttle.ToString("c", System.Globalization.CultureInfo.InvariantCulture);
        }

        using var settings = Assembly.GetExecutingAssembly().GetManifestResourceStream("ProtonDrive.config.json")
            ?? throw new InvalidOperationException("The engine settings are missing from the build");

        var configuration = new ConfigurationBuilder()
            .AddJsonStream(settings)
            .AddInMemoryCollection(overrides)
            .Build();

        var app = configuration.Get<AppConfig>(options => options.BindNonPublicProperties = true)
            ?? throw new InvalidOperationException("The engine settings could not be read");
        var driveApi = configuration.GetSection("DriveApi").Get<DriveApiConfig>(options => options.BindNonPublicProperties = true)
            ?? throw new InvalidOperationException("The engine settings could not be read");

        return (app, driveApi);
    }

    private sealed class WatchingReporter(FolderSync owner) : IWatchingObserver
    {
        public void WatchingStopped(string problem) => owner.WatchingProblem?.Invoke(owner, problem);

        public void WatchingResumed() => owner.WatchingProblem?.Invoke(owner, null);

        public void UnnamableSeen(string folderPath) => owner._skipped?.NamesChanged(folderPath);

        public void NameChanged(string? oldPath, string? newPath, bool directory) =>
            owner._skipped?.NameChanged(oldPath, newPath, directory);

        public void RootGone() => owner.RootGone?.Invoke(owner, EventArgs.Empty);

        public void Written(string path) => owner.FileWritten?.Invoke(owner, path);
    }

    /// <summary>
    /// Connects the watcher's "I saw this folder being removed" to the gate, which thinks in Drive IDs: the engine
    /// is asked, there and then, which Drive folder the local folder is synced with.
    /// </summary>
    private sealed class RemovalWitness(FolderSync owner) : ILocalFolderRemovalWitness
    {
        public void OnFolderRemoved(string syncRootPath, long folderId, long parentId = 0, string? name = null)
        {
            var agent = owner._agent;
            if (agent is null)
            {
                return;
            }

            if (RemoteIdOf(owner, agent, folderId) is { } remoteFolderId)
            {
                owner._gate.RecordWitnessedRemoval(remoteFolderId);
            }
            else if (parentId != 0 && name is not null && RemoteIdOf(owner, agent, parentId) is { } inRemoteFolder)
            {
                // No Drive folder is known for it: one made moments ago, still on its way up. Its removal was seen
                // all the same. It is remembered by where it was and what it was called, and said when the engine
                // comes to remove the Drive folder that was being made for it (WasSeenRemovedBeforeKnown).
                owner.RememberSeenRemoved(inRemoteFolder, name);
            }
        }

        private static string? RemoteIdOf(FolderSync owner, SyncAgent agent, long localId)
        {
            try
            {
                // Counted until it ends, even when not waited for that long: the engine's records stay open under it.
                var lookup = owner.QueryAsync(agent, a => a.GetRemoteIdFromLocalIdOrDefaultAsync((LocalVolumeId, localId), CancellationToken.None));

                return lookup.Wait(TimeSpan.FromSeconds(5)) ? lookup.Result?.ItemId : null;
            }
            catch (AggregateException)
            {
                // Not found or not answered: the removal is then treated as not seen, and the user is asked.
                return null;
            }
        }
    }

    /// <summary>
    /// How long, and of how many folders, a removal seen before the Drive folder was known is remembered. It is for a
    /// folder made and removed in quick succession (a git checkout), whose Drive folder turns up a moment later and is
    /// removed at the engine's next pass, a minute or two on: five minutes cover that on a slow connection. Longer, and
    /// another folder of the name made in the place and gone unseen would have its removal let through on the strength
    /// of this one.
    /// </summary>
    private static readonly TimeSpan SeenRemovedKept = TimeSpan.FromMinutes(5);
    private const int SeenRemovedMost = 500;

    /// <summary>
    /// Local folders seen being removed for which no Drive folder was known then: the Drive folder they were in and
    /// their name, with when.
    /// </summary>
    private readonly Dictionary<(string InRemoteFolder, string Name), long> _seenRemoved = [];

    private void RememberSeenRemoved(string inRemoteFolder, string name)
    {
        lock (_seenRemoved)
        {
            foreach (var old in _seenRemoved.Where(s => Stopwatch.GetElapsedTime(s.Value) > SeenRemovedKept).Select(s => s.Key).ToList())
            {
                _seenRemoved.Remove(old);
            }

            if (_seenRemoved.Count >= SeenRemovedMost)
            {
                _seenRemoved.Remove(_seenRemoved.MinBy(s => s.Value).Key);
            }

            _seenRemoved[(inRemoteFolder, name)] = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>
    /// Whether a folder of this name in this Drive folder is one whose local folder was seen being removed, within
    /// the last half hour, before its Drive folder was known. Each such sighting answers for one removal.
    /// </summary>
    private bool WasSeenRemovedBeforeKnown(string? inRemoteFolder, string name)
    {
        if (inRemoteFolder is null)
        {
            return false;
        }

        lock (_seenRemoved)
        {
            return _seenRemoved.Remove((inRemoteFolder, name), out var seenAt) && Stopwatch.GetElapsedTime(seenAt) <= SeenRemovedKept;
        }
    }

    /// <summary>
    /// Compares what is on both sides until that is done. A comparison that cannot be finished (a folder could not be
    /// listed, what was found could not be saved) is gone on with after a while, from where it had got to, for as long
    /// as it takes: the engine is not started without it. It would take every file that is on both sides for two, and
    /// double it (seen on a real account, with a thousand files).
    /// </summary>
    private async Task<Adoption?> CompareUntilDoneAsync(ILocalFileSystemClientFactory localFiles, IRemoteFileSystemClientFactory remoteFiles, CancellationToken cancellationToken)
    {
        var lastSaid = Stopwatch.GetTimestamp();
        var last = default(AdoptionProgress);
        var wait = _options.CompareAgainAfter ?? TimeSpan.FromSeconds(10);
        try
        {
            while (true)
            {
                try
                {
                    // Only looked at: the engine lists the Drive itself after this (see RecordsGate.OnlyLooking).
                    using var looking = Records.RecordsGate.OnlyLooking();
                    var adoption = await Adoption.CompareAsync(
                        localFiles.CreateClassicClient(),
                        _folder.LocalPath,
                        _folder.LocalFolderId,
                        remoteFiles.CreateClient(new FileSystemClientParameters(_backend.VolumeId, _folder.ComputerShare ?? _backend.ShareId)),
                        _folder.RemoteFolderId,
                        _stateDirectory,
                        _contentWitness,
                        progress =>
                        {
                            last = progress;
                            if (Stopwatch.GetElapsedTime(lastSaid) >= TimeSpan.FromSeconds(1))
                            {
                                lastSaid = Stopwatch.GetTimestamp();
                                Comparing?.Invoke(this, progress);
                            }
                        },
                        cancellationToken, FolderRules.Compile(_folder.Exclusions)).ConfigureAwait(false);
                    _logger.LogInformation("Sync folder {FolderId}: {Count} files are on both sides already and the same", _folder.Id, adoption?.Count ?? 0);

                    return adoption;
                }
                catch (ComparisonIncompleteException ex)
                {
                    _logger.LogWarning(
                        "What is on both sides of sync folder {FolderId} could not all be compared ({ExceptionType}): the folder is not synced until it is",
                        _folder.Id,
                        ex.InnerException?.GetType().Name ?? "no answer");
                }

                Comparing?.Invoke(this, last with { Waiting = true });
                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                wait = TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, Math.Max(wait.Ticks, TimeSpan.FromMinutes(5).Ticks)));
            }
        }
        finally
        {
            Comparing?.Invoke(this, null);
        }
    }

    private sealed class AdoptingLocalFactory(ILocalFileSystemClientFactory inner, Adoption adoption) : ILocalFileSystemClientFactory
    {
        public IFileSystemClient<long> CreateClassicClient() => adoption.Over(inner.CreateClassicClient());

        public IFileSystemClient<long> CreateOnDemandHydrationClient() => inner.CreateOnDemandHydrationClient();

        public IPhotoFileSystemClient<long> CreatePhotoClient() => inner.CreatePhotoClient();
    }

    private sealed class AdoptingRemoteFactory(IRemoteFileSystemClientFactory inner, Adoption adoption) : IRemoteFileSystemClientFactory
    {
        public IFileSystemClient<string> CreateClient(FileSystemClientParameters parameters) => adoption.Over(inner.CreateClient(parameters));
    }

    /// <summary>
    /// Thumbnails, photo details and photo tags for uploads. Not made yet: SkiaSharp's native library for Linux
    /// is not part of the build.
    /// </summary>
    internal sealed class NoFileExtras : IThumbnailGenerator, IFileMetadataGenerator, IPhotoTagsGenerator
    {
        public Task<ReadOnlyMemory<byte>?> TryGenerateThumbnailAsync(string filePath, int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken)
            => Task.FromResult<ReadOnlyMemory<byte>?>(null);

        public Task<FileMetadata?> GetMetadataAsync(string filePath) => Task.FromResult<FileMetadata?>(null);

        public Task<IReadOnlySet<PhotoTag>> GetPhotoTagsAsync(string filePath, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlySet<PhotoTag>>(new HashSet<PhotoTag>());
    }
}
