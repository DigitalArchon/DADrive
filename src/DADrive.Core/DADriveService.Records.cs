// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Security.Cryptography;
using DADrive.Core.Backend;
using DADrive.Core.Configuration;
using DADrive.Core.Encrypted;
using DADrive.Core.Records;
using DADrive.Ipc;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;

namespace DADrive.Core;

/// <summary>
/// Change records: each of the user's computers running DA Drive records the changes it makes on the Drive, locked
/// with a code only those computers know, and a change in a sync folder that none of them recorded is held for the user
/// to look at. See <see cref="ChangeRecords"/> and <see cref="RecordsGate"/>.
/// </summary>
public sealed partial class DADriveService
{
    /// <summary>The Drive folder, at the top of "My files", the record files are kept in.</summary>
    /// <summary>
    /// The folder at the top of the Drive that holds the record files. Called <see cref="OldRecordsFolderName"/> before
    /// 1.3.0-beta.1: it is found under either name, and the first computer of this version that takes its records up
    /// renames it in place (<see cref="RenameOldRecordsFolderAsync"/>). Computers of earlier versions go on with it, as
    /// they keep to its ID.
    /// </summary>
    internal const string RecordsFolderName = "DADrive-Records";

    /// <summary>What the folder of record files was called before 1.3.0-beta.1.</summary>
    internal const string OldRecordsFolderName = "DA Drive records";

    /// <summary>Whether a folder at the top of the Drive is called as the folder of record files is, or was.</summary>
    internal static bool IsRecordsFolderName(string? name) => name is RecordsFolderName or OldRecordsFolderName;

    /// <summary>Where the code was kept before it became the DA Drive code, with a card of its own (<see cref="TakeUpCode"/>).</summary>
    private const string RecordsCodeItemBefore = "records-code";
    private const string RecordsComputerItem = "records-computer";
    private const string RecordsStateItem = "records-state";
    private const string RecordsAccountItem = "records-account";

    /// <summary>
    /// The check of the code the records kept over a sign-out are locked with (<see cref="DADriveCode.Check"/>, which says
    /// nothing of the code): taken up again only with that code.
    /// </summary>
    private const string RecordsCodeCheckItem = "records-code-check";

    private static readonly TimeSpan RecordsTransferLimit = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RecordsSaveLimit = TimeSpan.FromSeconds(10);

    /// <summary>How long turning change records off waits for this computer's last record file to go up: the app is waiting.</summary>
    private static readonly TimeSpan RecordsLastWriteLimit = TimeSpan.FromSeconds(20);

    /// <summary>Which problem is shown when there are several: tampering first.</summary>
    private static readonly string[] RecordsProblemOrder = ["altered", "replayed", "kept", "folder", "newer", "unread", "written", "starting"];

    /// <summary>
    /// How long one record file may take to go up or come down: two minutes, and as long again as its size takes at
    /// 64 kB a second. With two minutes for any size, a large file on a slow line was started over for ever.
    /// </summary>
    private static TimeSpan RecordsTransferLimitFor(long bytes) => RecordsTransferLimit + TimeSpan.FromSeconds(Math.Max(0, bytes) / 65536.0);

    /// <summary>After this many readings in a row in which a record file could not be fetched, it is said.</summary>
    private const int RecordsUnreadSaidAfter = 3;


    /// <summary>
    /// How many times a change is passed on to the engines, and for how long at least, before DA Drive stops trying
    /// (the item's next change, or its folder's next listing, takes it up). Only goes in which the Drive answered
    /// count: counted by calls alone, an hour offline after an accept, or a dozen accepts in a row while the Drive
    /// could not be reached, gave up a change that was accepted, recorded for the others, and never applied here.
    /// </summary>
    private const int ReleaseAttemptsAtMost = 12;

    /// <inheritdoc cref="ReleaseAttemptsAtMost"/>
    internal TimeSpan ReleaseTriedFor { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The change records in use; null while they are off. Every layer looks it up at each use.</summary>
    private ChangeRecords? _records;

    /// <summary>
    /// Sync folders whose starting point is being read: they are not synced until it is (what the Drive showed meanwhile
    /// would be taken as found, unchecked), unless the user said to (<see cref="_recordsUnchecked"/>).
    /// </summary>
    private readonly HashSet<int> _recordsLearning = [];

    /// <summary>Sync folders of <see cref="_recordsLearning"/> the user said to sync all the same, unchecked until their starting point is read.</summary>
    private readonly HashSet<int> _recordsUnchecked = [];

    /// <summary>
    /// Change records are kept here for this account but cannot be used (their code is not here, or they cannot be
    /// read): the sync folders wait, as after a sign-out with records on (<see cref="SyncFolderList.RecordsWereOn"/>).
    /// </summary>
    private bool _recordsKeptUnusable;

    /// <summary>Said on a sync folder that waits until change records are joined again.</summary>
    internal const string RecordsMissingText = "Change records were on for this folder, and are not running on this computer now, so it is not synced: what the server changed meanwhile would go unchecked. Join the records again on the Account page, or choose to sync without them there.";

    /// <summary>Said on a sync folder that waits for its starting point to be read.</summary>
    internal const string RecordsLearningText = "Reading this folder on the Drive for the change records first; it is synced once that is done, so that nothing changed on the Drive meanwhile goes unchecked.";

    private readonly SemaphoreSlim _recordsTransfer = new(1, 1);
    private readonly Dictionary<string, string> _recordsProblems = new(StringComparer.Ordinal);

    /// <summary>Other computers' record files that did not check out, and those put back older, by name, until each reads right again.</summary>
    private readonly HashSet<string> _recordsAltered = new(StringComparer.Ordinal);
    private readonly HashSet<string> _recordsReplayed = new(StringComparer.Ordinal);

    /// <summary>Other computers' record files that could not be fetched, with how many readings in a row. Under the lock.</summary>
    private readonly Dictionary<string, int> _recordsUnread = new(StringComparer.Ordinal);

    /// <summary>Other computers' record files in a format newer than this version reads. Under the lock.</summary>
    private readonly HashSet<string> _recordsNewer = new(StringComparer.Ordinal);

    /// <summary>
    /// Said of a record file that says it is of a newer format. A server can set that number as well as a newer DA
    /// Drive can, so tampering is not ruled out: what the user knows of their own computers settles it.
    /// </summary>
    internal const string RecordsNewerText = "One of the record files on the Drive says it was written by a newer DA Drive, which this version cannot read. If one of your other computers runs a newer DA Drive, update DA Drive here too; if none does, the file was changed by something other than DA Drive. Changes that computer makes are held here meanwhile.";
    private readonly Dictionary<string, (int Answered, long Since, long LastAsked)> _releaseAttempts = new(StringComparer.Ordinal);
    private readonly Lock _recordsSaveOrder = new();
    private long _recordsSaveAsked;
    private long _recordsSaveDone;
    private int _recordsWriteFailures;
    private string? _recordsProgress;
    private bool _recordsWriteScheduled;
    private bool _recordsReadScheduled;
    private bool _recordsReadAfterHoldScheduled;
    private bool _recordsSaveScheduled;

    private static readonly Sync.RecordsTimings DefaultRecordsTimings = new();

    /// <summary>This service's change-record timings (<see cref="Sync.FolderSyncOptions.Records"/>).</summary>
    private Sync.RecordsTimings RecordsTiming => _folderOptions.Records ?? DefaultRecordsTimings;

    private TimeSpan RecordsWriteDelay => RecordsTiming.WriteDelay;

    private TimeSpan RecordsReadDelay => RecordsTiming.ReadDelay;

    private TimeSpan RecordsStartingRetryDelay => RecordsTiming.StartingRetryDelay;

    private TimeSpan HeldChangeGrace => RecordsTiming.HeldChangeGrace;

    private TimeSpan RecordsReReadInterval => RecordsTiming.ReReadInterval;

    private bool RecordsAvailable => _backend is { Kind: "proton" } && _vault is not null;

    /// <summary>
    /// Starts keeping change records, as the first of the user's computers to do so, locked with the DA Drive code this
    /// computer has. What is in the sync folders on the Drive now is taken as found; from here on, what no DA Drive
    /// recorded is held.
    /// </summary>
    public Task StartRecordsAsync(CancellationToken cancellationToken) => TurnOnRecordsAsync(joining: false, cancellationToken);

    /// <summary>Joins the change records another computer keeps under the same DA Drive code.</summary>
    public Task JoinRecordsAsync(CancellationToken cancellationToken) => TurnOnRecordsAsync(joining: true, cancellationToken);

    /// <summary>
    /// Stops keeping change records on this computer: what was recorded here is forgotten (the DA Drive code is not; it
    /// has its own card). This computer's record files stay on the Drive, so the other computers still know what it did
    /// until now.
    /// </summary>
    public async Task StopRecordsAsync(CancellationToken cancellationToken)
    {
        var records = _records;
        if (records is null)
        {
            return;
        }

        // What this computer did and has not yet written goes up first, as far as it can in a short time: the app is
        // waiting for the answer.
        using (var brief = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            brief.CancelAfter(RecordsLastWriteLimit);
            try
            {
                await WriteRecordsAsync(brief.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogInformation("Change records turned off before this computer's last record file was written");
            }
        }

        var held = records.HeldOrLeft;
        var waiting = records.PendingReleases;
        lock (_lock)
        {
            _records = null;
            ClearRecordsRunState();
        }

        records.Changed -= OnRecordsChanged;
        records.HeldChanged -= OnRecordsHeldChanged;
        records.ReleaseWanted -= OnRecordsReleaseWanted;
        ForgetRecords();
        OnChanged();

        // Nothing waits for them any more: folders whose starting point was still being read are synced.
        _ = Task.Run(StartFoldersWaitingForRecordsAsync);

        // What was held only by the records goes on to the engines as it is: kept here, the records being gone, and
        // passed on go by go until the Drive has answered for each. In one go, what the go did not reach (a long list,
        // the Drive not answering just then) was dropped, held no more and never synced.
        lock (_lock)
        {
            foreach (var item in held.Select(h => (h.Id, h.Seen.Removed)).Concat(waiting))
            {
                _passOnAfterRecords[item.Item1] = item.Item2;
            }
        }

        _ = PassOnAfterRecordsAsync();
    }

    /// <summary>How many accepted (or since recorded) changes are still to be passed on to the engines: for tests.</summary>
    internal int PendingReleaseCount => _records?.PendingReleases.Count ?? 0;

    /// <summary>What was held, or accepted, when the change records were turned off, and is still to reach the engines.</summary>
    private readonly Dictionary<string, bool> _passOnAfterRecords = new(StringComparer.Ordinal);

    /// <summary>How often, and since when, the Drive has answered about an item of <see cref="_passOnAfterRecords"/> without the item.</summary>
    private readonly Dictionary<string, (int Answered, long Since)> _passOnAfterRecordsTried = new(StringComparer.Ordinal);

    /// <summary>How many of what was held when the change records were turned off are still to reach the engines: for tests.</summary>
    internal int PassOnAfterRecordsCount
    {
        get
        {
            lock (_lock)
            {
                return _passOnAfterRecords.Count;
            }
        }
    }

    private bool _passingOnAfterRecords;

    /// <summary>
    /// Passes on what the change records held when they were turned off: a go at a time, the next at once where one
    /// ended part-way with answers, otherwise after the records' own wait, until the Drive has answered for every item.
    /// Not past the service's end: what is left is taken up when each item next changes or its folder is next listed.
    /// </summary>
    private async Task PassOnAfterRecordsAsync()
    {
        lock (_lock)
        {
            if (_passingOnAfterRecords)
            {
                return;
            }

            _passingOnAfterRecords = true;
        }

        try
        {
            while (!_stopping.IsCancellationRequested)
            {
                List<(string Id, bool Removed)> items;
                lock (_lock)
                {
                    items = [.. _passOnAfterRecords.Select(p => (p.Key, p.Value))];
                }

                if (items.Count == 0)
                {
                    return;
                }

                var result = await ReleaseAsync(items, _stopping.Token).ConfigureAwait(false);
                lock (_lock)
                {
                    // Put before the engines, or not on the Drive any more: done with.
                    foreach (var id in result.Passed.Concat(result.Gone))
                    {
                        _passOnAfterRecords.Remove(id);
                        _passOnAfterRecordsTried.Remove(id);
                    }

                    // Answered about without the item: given up as the records give one up, after a dozen such answers
                    // over an hour. One the Drive could not be asked about is not counted.
                    var now = Stopwatch.GetTimestamp();
                    foreach (var id in result.Tried.Except(result.Passed))
                    {
                        var (answered, since) = _passOnAfterRecordsTried.TryGetValue(id, out var tried) ? tried : (0, now);
                        _passOnAfterRecordsTried[id] = (++answered, since);
                        if (answered > ReleaseAttemptsAtMost && Stopwatch.GetElapsedTime(since) > ReleaseTriedFor)
                        {
                            _passOnAfterRecords.Remove(id);
                            _passOnAfterRecordsTried.Remove(id);
                        }
                    }
                }

                if (!(result.CutShort && result.Tried.Count > 0))
                {
                    await Task.Delay(RecordsTiming.ReReadInterval, _stopping.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            lock (_lock)
            {
                _passingOnAfterRecords = false;
            }
        }
    }

    /// <summary>
    /// The session ended on the server's side (not a sign-out): the change records and the code are saved and let go
    /// of, not forgotten. They are read again from the vault at the next sign-in, which checks whose they are; kept in
    /// use here, they would be taken for the next account's, whoever that is. Called with the change lock held.
    /// </summary>
    private void LetGoOfRecordsAndCode()
    {
        if (_records is { } records)
        {
            SaveRecords();
            records.Changed -= OnRecordsChanged;
            records.HeldChanged -= OnRecordsHeldChanged;
            records.ReleaseWanted -= OnRecordsReleaseWanted;
        }

        lock (_lock)
        {
            _records = null;
            ClearRecordsRunState();
            _code = null;
            _codeProblem = null;
        }
    }

    /// <summary>What is kept while change records run, forgotten when they stop. Called under the lock.</summary>
    private void ClearRecordsRunState()
    {
        _recordsLearning.Clear();
        _recordsUnchecked.Clear();
        _recordsProblems.Clear();
        _recordsAltered.Clear();
        _recordsReplayed.Clear();
        _recordsUnread.Clear();
        _recordsNewer.Clear();
        _releaseAttempts.Clear();
        _recordsProgress = null;
        _recordsWriteFailures = 0;
    }

    /// <summary>
    /// The user looked at a held change and accepts it: it syncs here, and is recorded for the other computers. The
    /// answer counts only for the change as it was shown: if the item has changed again since, it is refused.
    /// </summary>
    /// <param name="token">What the state gave for the change shown (<see cref="HeldChangeInfo.Token"/>).</param>
    public async Task AcceptHeldChangeAsync(string id, string token, CancellationToken cancellationToken)
    {
        var records = _records ?? throw new ServiceException("Change records are off");
        if (records.Accept(IdKey.Of(id), token) is null)
        {
            throw new ServiceException("That change is no longer held as it was shown. Look at the list again.");
        }

        await ReleasePendingAsync(records, cancellationToken, RecordsTiming.AcceptWait).ConfigureAwait(false);
        OnChanged();
    }

    /// <summary>Accepts the held changes the app has shown, each as it was shown; one that has changed since stays held.</summary>
    /// <returns>How many were accepted.</returns>
    public async Task<int> AcceptHeldChangesAsync(IReadOnlyList<(string Id, string Token)> shown, CancellationToken cancellationToken)
    {
        var records = _records ?? throw new ServiceException("Change records are off");
        var accepted = shown.Count(change => records.Accept(IdKey.Of(change.Id), change.Token) is not null);
        await ReleasePendingAsync(records, cancellationToken, RecordsTiming.AcceptWait).ConfigureAwait(false);
        OnChanged();

        return accepted;
    }

    /// <summary>Reads the other computers' record files now (also done whenever the change feed shows one written).</summary>
    public void ReadRecordsNow() => _ = ReadRecordsAsync(_stopping.Token);

    private async Task TurnOnRecordsAsync(bool joining, CancellationToken cancellationToken)
    {
        ThrowIfOtherAccount();
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var backend = _backend;
            if (backend is null || !_backendReady)
            {
                throw new ServiceException("Sign in first");
            }

            if (!RecordsAvailable)
            {
                throw new ServiceException(_vault is null
                    ? "Change records need the desktop keyring, which DA Drive could not use."
                    : "Change records are kept on a Proton Drive only.");
            }

            if (_records is not null)
            {
                throw new ServiceException("Change records are already on");
            }

            var code = _code ?? throw new ServiceException(CodeComesFirst);
            if (!joining)
            {
                ThrowIfTooWeakForNewData(code);
            }

            // Nothing from an earlier try that did not finish: a file it read would not be read again for these records.
            lock (_lock)
            {
                ClearRecordsRunState();
            }

            var computer = Guid.NewGuid();
            var records = new ChangeRecords(code, computer, Environment.MachineName);

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(DriveChecksLimit);
            try
            {
                var client = RawClient(backend);
                var folder = await FindRecordsFolderAsync(client, backend, create: !joining, budget.Token).ConfigureAwait(false);
                if (folder is null)
                {
                    throw new ServiceException("No computer has kept change records on this Drive yet. Turn them on there first, then join here.");
                }

                records.RecordsFolderId = folder;
                var (ours, others) = await ReadRecordFilesAsync(client, records, budget.Token, budget.Token).ConfigureAwait(false);
                if (joining && ours == 0)
                {
                    throw new ServiceException(others > 0
                        ? "This computer's DA Drive code does not open the change records on this Drive. Check it against the one on your other computer (Account, DA Drive code): the four letters shown there are the same for the same code."
                        : "No computer has kept change records on this Drive yet. Turn them on there first, then join here.");
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ServiceException("The Drive did not answer in time. Try again.");
            }
            catch (Exception ex) when (ex is not (ServiceException or OperationCanceledException))
            {
                _logger.LogWarning("Change records could not be set up: {ExceptionType}", ex.GetType().Name);
                throw new ServiceException("The change records on the Drive could not be read. Try again.");
            }

            _vault!.Write(RecordsComputerItem, computer.ToByteArray(bigEndian: true));
            _vault.WriteString(RecordsAccountItem, backend.AccountId);

            // What this computer does is recorded from now; what is on the Drive now is read as found, and the folders
            // are not synced until it is: what the Drive showed them meanwhile would be taken as found too, unchecked,
            // for as long as the reading takes (a large tree, a folder that cannot be read: for good).
            lock (_lock)
            {
                _records = records;
                _recordsProblems.Clear();
                _recordsKeptUnusable = false;
                foreach (var folder in _folders.Folders)
                {
                    _recordsLearning.Add(folder.Id);
                }
            }

            if (_folders.RecordsWereOn)
            {
                SaveFolders(_folders with { RecordsWereOn = false });
            }

            List<int> running;
            lock (_lock)
            {
                running = [.. _folders.Folders.Where(f => _engines.ContainsKey(f.Id)).Select(f => f.Id)];
            }

            foreach (var folderId in running)
            {
                await StopEngineAsync(folderId).ConfigureAwait(false);
            }

            records.Changed += OnRecordsChanged;
            records.HeldChanged += OnRecordsHeldChanged;
            records.ReleaseWanted += OnRecordsReleaseWanted;
            _ = ReadStartingPointAsync(records, backend, [.. _folders.Folders], turningOn: true);
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>
    /// Reads every item in the given sync folders on the Drive and takes it as found, then syncs each folder, held to the
    /// records, as soon as its own reading is done. Runs in the background. A folder that cannot be read keeps none of
    /// the others waiting: it alone is tried again, later each time, and waits meanwhile (unless the user said to sync
    /// it unchecked).
    /// </summary>
    private async Task ReadStartingPointAsync(ChangeRecords records, IDriveBackend backend, IReadOnlyList<SyncFolder> folders, bool turningOn, int attempt = 0)
    {
        var count = 0;
        var read = 0;
        var failed = new List<SyncFolder>();
        try
        {
            await backend.WaitUntilReadyAsync(_stopping.Token).ConfigureAwait(false);
            var drive = RawClient(backend);
            foreach (var folder in folders)
            {
                // An encrypted folder is read as its engine reads it: in plain, without its header, and with what
                // DA Drive did not make there left out (it comes up held, and is no part of the starting point).
                // An archive with its own code records ciphertext, so its starting point needs no key.
                // Other encrypted folders without their keys wait until the keys are available.
                if (folder.Encrypted && folder.Archive is not { OwnCode: true } && KeptKeyOf(folder) is null)
                {
                    _logger.LogWarning("Encrypted sync folder {FolderId} has no key here; it is left out of the change records' starting point for now", folder.Id);
                    failed.Add(folder);

                    continue;
                }

                try
                {
                    count += await ReadStartingPointOfAsync(records, drive, folder, count).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !_stopping.IsCancellationRequested)
                {
                    _logger.LogWarning("The starting point of sync folder {FolderId} could not be read for the change records: {ExceptionType}", folder.Id, ex.GetType().Name);
                    failed.Add(folder);

                    continue;
                }

                records.MarkStarted(folder.RemoteFolderId);
                read++;
                lock (_lock)
                {
                    _recordsLearning.Remove(folder.Id);
                    _recordsUnchecked.Remove(folder.Id);
                }

                _ = Task.Run(StartFoldersWaitingForRecordsAsync);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_stopping.IsCancellationRequested)
        {
            // The backend never became ready: every folder not read yet is tried again.
            _logger.LogWarning("The starting point of the change records could not be read: {ExceptionType}", ex.GetType().Name);
            lock (_lock)
            {
                failed = [.. folders.Where(f => _recordsLearning.Contains(f.Id))];
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (failed.Count > 0)
        {
            lock (_lock)
            {
                _recordsProgress = null;
                if (_records == records)
                {
                    _recordsProblems["starting"] = "Not all of the sync folders could be read on the Drive for the change records. DA Drive keeps trying; until then those folders are not synced, unless you choose to sync them unchecked.";
                }
            }

            OnChanged();

            // Tried again, later each time: until a folder has been read through, it is not synced (or, by the user's
            // word, not held to the records).
            var delay = TimeSpan.FromTicks(Math.Min(RecordsStartingRetryDelay.Ticks << Math.Min(attempt, 5), TimeSpan.FromMinutes(15).Ticks));
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delay, _stopping.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                List<SyncFolder> left;
                lock (_lock)
                {
                    left = _records == records && _backend == backend
                        ? [.. _folders.Folders.Where(f => _recordsLearning.Contains(f.Id) && !records.HasStarted(f.RemoteFolderId))]
                        : [];
                }

                if (left.Count > 0)
                {
                    await ReadStartingPointAsync(records, backend, left, turningOn, attempt + 1).ConfigureAwait(false);
                }
                else
                {
                    ClearStartingProblemIfNoneWaits(records);
                }
            });

            if (read == 0)
            {
                return;
            }
        }

        lock (_lock)
        {
            if (_records != records)
            {
                return;
            }

            if (failed.Count == 0)
            {
                _recordsProgress = null;
            }
        }

        if (failed.Count == 0)
        {
            ClearRecordsProblem("starting");
        }

        _logger.LogInformation("Change records: the starting point read ({Count} items)", count);
        OnRecordsChanged(records, EventArgs.Empty);
        if (turningOn)
        {
            await WriteRecordsAsync(_stopping.Token).ConfigureAwait(false);
        }

        OnChanged();
    }

    /// <summary>Reads one sync folder's starting point; how many items it held.</summary>
    private async Task<int> ReadStartingPointOfAsync(ChangeRecords records, IFileSystemClient<string> drive, SyncFolder folder, int countBefore)
    {
        var count = 0;
        var client = folder.Encrypted && folder.Archive is not { OwnCode: true }
            ? new EncryptedFileSystemClient(drive, new OneEncryptedFolder(KeptKeyOf(folder)!), null)
            : drive;
        var pending = new Stack<string>([folder.RemoteFolderId]);
        while (pending.TryPop(out var current))
        {
            _stopping.Token.ThrowIfCancellationRequested();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            limit.CancelAfter(RecordsTransferLimit);
            await foreach (var child in client.EnumerateAsync(NodeInfo<string>.Directory().WithId(current), limit.Token).ConfigureAwait(false))
            {
                if (child.Id is not { Length: > 0 } id || child.IsHeld || id == records.RecordsFolderId)
                {
                    continue;
                }

                var isFolder = child.Attributes.HasFlag(FileAttributes.Directory);
                // As in the folder it was listed in, which is where the engine has it, whatever parent the Drive names for it.
                records.AddStarting(id, current, child.Name, isFolder, child.RevisionId);
                if (isFolder)
                {
                    pending.Push(id);
                }

                if ((countBefore + ++count) % 500 == 0)
                {
                    lock (_lock)
                    {
                        _recordsProgress = $"Reading the sync folders on the Drive: {countBefore + count:N0} items so far";
                    }

                    OnChanged();
                }
            }
        }

        return count;
    }

    /// <summary>
    /// Why a sync folder is not synced for the change records' sake, or null: its starting point is being read, or
    /// records were on before and are not now. Called under the lock.
    /// </summary>
    private (string Text, bool Learning)? RecordsWaitOf(SyncFolder folder)
    {
        if (_records is null)
        {
            return _folders.RecordsWereOn || _recordsKeptUnusable ? (RecordsMissingText, false) : null;
        }

        return _recordsLearning.Contains(folder.Id) && !_recordsUnchecked.Contains(folder.Id) ? (RecordsLearningText, true) : null;
    }

    /// <summary>
    /// The user's word: the sync folders that wait for the change records are synced all the same. Those whose starting
    /// point is still being read are synced unchecked until it is (then held to the records, as the others). Where records
    /// were on before and are not now, they are off from here on, as if turned off: the folders sync without them.
    /// </summary>
    public async Task SyncWithoutRecordsCheckAsync(CancellationToken cancellationToken)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_records is null)
            {
                if (_folders.RecordsWereOn)
                {
                    SaveFolders(_folders with { RecordsWereOn = false });
                }

                if (_recordsKeptUnusable)
                {
                    ForgetRecords();
                    lock (_lock)
                    {
                        _recordsKeptUnusable = false;
                        _recordsProblems.Remove("kept");
                    }
                }

                _logger.LogWarning("The user chose to sync without the change records that were on before");
            }
            else
            {
                lock (_lock)
                {
                    _recordsUnchecked.UnionWith(_recordsLearning);
                }

                _logger.LogWarning("The user chose to sync the folders whose starting point is being read, unchecked until it is");
            }

            await StartWaitingFoldersAsync().ConfigureAwait(false);
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>Starts every sync folder that should be syncing and is not, now that it no longer waits for the records.</summary>
    private async Task StartFoldersWaitingForRecordsAsync()
    {
        try
        {
            await _changes.WaitAsync(_stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            await StartWaitingFoldersAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("A sync folder could not be started once it no longer waited for the change records: {ExceptionType}", ex.GetType().Name);
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>Starts the folders that do not wait for the records and are not running. Called holding <see cref="_changes"/>.</summary>
    private async Task StartWaitingFoldersAsync()
    {
        if (_backend is null || !_backendReady)
        {
            return;
        }

        List<SyncFolder> waiting;
        lock (_lock)
        {
            waiting = [.. _folders.Folders.Where(f => !f.Paused && !_engines.ContainsKey(f.Id) && RecordsWaitOf(f) is null)];
        }

        foreach (var folder in waiting)
        {
            await StartEngineAsync(folder, _stopping.Token).ConfigureAwait(false);
        }
    }

    /// <summary>At start, with an account signed in: change records kept from before are taken up again.</summary>
    private void TakeUpRecords(IDriveBackend backend)
    {
        backend.UseBrowserLayer(client => BrowsingLayer(backend, client));
        if (_vault is null || backend.Kind != "proton" || _records is not null)
        {
            return;
        }

        try
        {
            if (_vault.Read(RecordsComputerItem) is not { Length: 16 } computer)
            {
                return;
            }

            if (_vault.ReadString(RecordsAccountItem) != backend.AccountId)
            {
                // Another account's: of no use here.
                ForgetRecords();

                return;
            }

            if (_code is not { } code)
            {
                // Kept on, but the code they are locked with is not here (forgotten at sign-out, or gone): the folders
                // wait until it is pasted again (EnterCodeAsync takes them up then).
                lock (_lock)
                {
                    _recordsKeptUnusable = true;
                }

                SetRecordsProblem("kept", "Change records were on, and this computer no longer has the DA Drive code they are locked with (signing out forgets it), so nothing can be checked against them. Paste the code (Account, DA Drive code) to go on with them, or sync without them.");

                return;
            }

            if (_vault.ReadString(RecordsCodeCheckItem) is { } check && check != code.Check)
            {
                // Kept under another code than the one pasted: what they say is of record files this code does not
                // open. Forgotten; the folders wait until records are turned on or joined with this code.
                _logger.LogWarning("The change records kept here are of another DA Drive code than the one pasted; they are forgotten");
                ForgetRecords();
                lock (_lock)
                {
                    _recordsKeptUnusable = false;
                    _recordsProblems.Remove("kept");
                }

                if (!_folders.RecordsWereOn)
                {
                    SaveFolders(_folders with { RecordsWereOn = true });
                }

                return;
            }

            var records = new ChangeRecords(code, new Guid(computer, bigEndian: true), Environment.MachineName);
            if (_vault.Read(RecordsStateItem) is { } state)
            {
                records.Restore(state);
                foreach (var archive in _folders.Folders.Where(f => f.Archive is { OwnCode: true, LegacyRecords: true }))
                {
                    records.ProtectArchive(archive.RemoteFolderId, KeptKeyOf(archive)?.Names);
                }
            }

            // A sync folder whose starting point was never read through (DA Drive stopped first) is read now.
            var unstarted = _folders.Folders.Where(f => !records.HasStarted(f.RemoteFolderId)).ToList();
            lock (_lock)
            {
                _records = records;
                _recordsKeptUnusable = false;
                _recordsProblems.Remove("kept");
                foreach (var folder in unstarted)
                {
                    _recordsLearning.Add(folder.Id);
                }
            }

            _vault.Delete(RecordsCodeCheckItem);
            if (_folders.RecordsWereOn)
            {
                SaveFolders(_folders with { RecordsWereOn = false });
            }

            records.Changed += OnRecordsChanged;
            records.HeldChanged += OnRecordsHeldChanged;
            records.ReleaseWanted += OnRecordsReleaseWanted;
            if (unstarted.Count > 0)
            {
                _ = ReadStartingPointAsync(records, backend, unstarted, turningOn: false);
            }

            // What the other computers wrote while this one was off, and what this one recorded and did not send.
            _ = Task.Run(async () =>
            {
                try
                {
                    await backend.WaitUntilReadyAsync(_stopping.Token).ConfigureAwait(false);
                    await RenameOldRecordsFolderAsync(records, backend, _stopping.Token).ConfigureAwait(false);
                    await ReadRecordsAsync(_stopping.Token).ConfigureAwait(false);
                    await WriteRecordsAsync(_stopping.Token).ConfigureAwait(false);

                    // What was accepted or recorded before DA Drive last stopped, and had not reached the engines.
                    await ReleasePendingAsync(records, _stopping.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !_stopping.IsCancellationRequested)
                {
                    _logger.LogInformation("The change records were not read at start: {ExceptionType}", ex.GetType().Name);
                }
                catch (OperationCanceledException)
                {
                    // Stopping.
                }
            });
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or Secrets.VaultItemUnreadableException)
        {
            _logger.LogWarning("The change records kept here could not be read: {ExceptionType}", ex.GetType().Name);
            lock (_lock)
            {
                _recordsKeptUnusable = true;
            }

            SetRecordsProblem("kept", "The change records kept on this computer could not be read, so nothing can be checked against them. Join them again, or sync without them.");
        }
    }

    /// <summary>
    /// Signing out with the sync folders kept: the change records are saved and let go of, with the check of their code,
    /// and taken up again when the code is pasted after the next sign-in to this account (<see cref="TakeUpRecords"/>).
    /// Called holding <see cref="_changes"/>.
    /// </summary>
    private void KeepRecordsForNextSignIn(IDriveBackend backend)
    {
        if (_records is { } records)
        {
            SaveRecords();
            records.Changed -= OnRecordsChanged;
            records.HeldChanged -= OnRecordsHeldChanged;
            records.ReleaseWanted -= OnRecordsReleaseWanted;
        }

        try
        {
            if (_code is { } code && RecordsKeptFor(backend))
            {
                _vault?.WriteString(RecordsCodeCheckItem, code.Check);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Taken up again with whatever code is pasted, as before this was kept: the record files on the Drive say
            // whether it opens them.
            _logger.LogWarning("The check of the change records' code could not be kept ({ExceptionType})", ex.GetType().Name);
        }

        lock (_lock)
        {
            _records = null;
            ClearRecordsRunState();
        }
    }

    /// <summary>Whether change records are kept in the vault for this account (on, or set up and not usable now).</summary>
    private bool RecordsKeptFor(IDriveBackend backend)
    {
        try
        {
            return _vault is not null && _vault.Read(RecordsComputerItem) is { Length: 16 } && _vault.ReadString(RecordsAccountItem) == backend.AccountId;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Secrets.VaultItemUnreadableException)
        {
            // Kept, as far as can be told: the folders wait rather than go on unchecked.
            return true;
        }
    }

    /// <summary>
    /// The code is here now: change records kept without it (over a sign-out) are taken up again, as they were. Called
    /// holding <see cref="_changes"/>.
    /// </summary>
    private void TakeUpRecordsKeptWithoutCode(IDriveBackend backend)
    {
        if (_records is null && _recordsKeptUnusable && backend.Kind == "proton")
        {
            lock (_lock)
            {
                _recordsProblems.Remove("kept");
            }

            TakeUpRecords(backend);
        }
    }

    /// <summary>A sync folder added while change records are on: what is in it on the Drive is taken as found.</summary>
    private void StartRecordsForNewFolder(SyncFolder folder)
    {
        if (_records is not { } records || _backend is not { } backend || records.HasStarted(folder.RemoteFolderId))
        {
            return;
        }

        lock (_lock)
        {
            _recordsLearning.Add(folder.Id);
        }

        _ = ReadStartingPointAsync(records, backend, [folder], turningOn: false);
    }

    /// <summary>The engine's view of the Drive for a sync folder, with change records (when on) in between.</summary>
    /// <remarks>
    /// The third is not in between: it looks at the Drive's change feed whole, below an encrypted folder's own layer,
    /// for record files another computer wrote (see <see cref="RecordFilesWatch"/>).
    /// </remarks>
    private (Func<IRemoteFileSystemClientFactory, IRemoteFileSystemClientFactory> Files, Func<IRemoteEventLogClientFactory, IRemoteEventLogClientFactory> Events, Func<IRemoteEventLogClientFactory, IRemoteEventLogClientFactory> Watch) RecordsLayers(SyncFolder folder)
    {
        var gate = new RecordsGate(() => GateRecords(folder.Id), folder.Id, folder.RemoteFolderId, ScheduleRecordsRead, _backend?.RootFolderId, SaveRecords, _logger);
        var watch = new RecordFilesWatch(() => _records?.RecordsFolderId, ScheduleRecordsRead);
        var late = _backend is { } backend ? LateAnswers(RawClient(backend)) : null;

        return (
            files => gate.Wrap(new RecordingFileSystemClientFactory(files, () => _records, late)),
            events => gate.Wrap(events),
            watch.Wrap);
    }

    /// <summary>For changes stopped before the Drive's answer to them was back (see <see cref="Records.LateAnswers"/>).</summary>
    /// <param name="client">Shows the Drive as it is: only a file's version is asked of it, which needs no key of ours.</param>
    private LateAnswers LateAnswers(IFileSystemClient<string> client) => new(
        async (id, token) =>
        {
            try
            {
                return (await client.GetInfoAsync(NodeInfo<string>.File().WithId(id), token).ConfigureAwait(false)).RevisionId;
            }
            catch (FileSystemClientException<string> ex) when (ex.ErrorCode == FileSystemErrorCode.ObjectNotFound)
            {
                return null;
            }
        },
        RecordsTiming.AnswerWait,
        RecordsTiming.StoppedUploadAskedAfter,
        _logger,
        _stopping.Token);

    /// <summary>The records a sync folder's engine is held to now; a learning gate takes what it sees as found.</summary>
    private ChangeRecords? GateRecords(int folderId)
    {
        lock (_lock)
        {
            return _records is not null && !_recordsLearning.Contains(folderId) ? _records : null;
        }
    }

    /// <summary>
    /// Whether a sync folder has a change on the Drive that it has not taken yet for the change records' sake: one held
    /// until another computer's record of it is read (most are within moments; past the wait it is shown as held, for
    /// the user), or one since recorded that is on its way to the engine. The folder is not up to date then. It said it
    /// was: for a minute and a half after every start, with files another computer had made still to come (seen live,
    /// 9 December 2026). Called under the lock.
    /// </summary>
    private bool IsWaitingOnRecords(int folderId)
    {
        if (_records is not { } records)
        {
            return false;
        }

        var heldSince = DateTime.UtcNow - HeldChangeGrace;

        // A change of older state, which says no folder, is a sync folder's: counted for an archive too, it kept the
        // archive's update from ending, Syncing for good with nothing said (review of ec1169c).
        var archive = _folders.Folders.FirstOrDefault(f => f.Id == folderId)?.Archive is not null;
        return records.HasPendingRelease(folderId, includeUnowned: !archive) || records.HoldsIn(folderId, after: heldSince);
    }

    private void OnRecordsReleaseWanted(object? sender, EventArgs e)
    {
        if (sender is ChangeRecords records && records == _records)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await ReleasePendingAsync(records, _stopping.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Stopping: it is on the saved list, and passed on at the next start.
                }
            });
        }
    }

    private void OnRecordsHeldChanged(object? sender, EventArgs e)
    {
        // A change just held may be one another computer made and has recorded since its records were last read here
        // (or will have, once it writes them): they are read again in a little while, not only when the change feed
        // shows them written. A computer that started watching the feed after that write would otherwise wait for
        // the next regular reading, minutes away.
        if (sender is ChangeRecords { HoldsAnything: true } records && records == _records)
        {
            ScheduleRecordsReadAfterHold();

            // Shown once held for a while (most are recorded by the other computer moments later): the app's list and
            // the file managers' marks are brought up to date then, not at whatever changes next.
            _ = Task.Delay(HeldChangeGrace + TimeSpan.FromSeconds(1), _stopping.Token).ContinueWith(_ => OnChanged(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        }

        OnChanged();
    }

    private void ScheduleRecordsReadAfterHold()
    {
        lock (_lock)
        {
            if (_recordsReadAfterHoldScheduled)
            {
                return;
            }

            _recordsReadAfterHoldScheduled = true;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                // Long enough for the computer that made the change to have written its record of it.
                await Task.Delay(RecordsWriteDelay + RecordsWriteDelay + RecordsReadDelay, _stopping.Token).ConfigureAwait(false);
                lock (_lock)
                {
                    _recordsReadAfterHoldScheduled = false;
                }

                await ReadRecordsAsync(_stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stopping.
            }
        });
    }

    /// <summary>
    /// While anything is held, or a record file of another computer's has not come, the other computers' records are
    /// read again now and then. A file that had not come was tried again only when something else prompted a reading
    /// (another computer writing its records), so it could stay unread, and unsaid, for good, though DA Drive says it
    /// keeps trying.
    /// </summary>
    private async Task ReadRecordsWhileHeldAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(RecordsReReadInterval, _stopping.Token).ConfigureAwait(false);
                bool unread;
                lock (_lock)
                {
                    unread = _recordsUnread.Count > 0;
                }

                if (_records is { } records && (records.Held.Count > 0 || unread))
                {
                    await ReadRecordsAsync(_stopping.Token).ConfigureAwait(false);
                }

                // A change accepted or since recorded that the engines have not been shown yet (the Drive did not answer).
                if (_records is { } waiting)
                {
                    await ReleasePendingAsync(waiting, _stopping.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    private void OnRecordsChanged(object? sender, EventArgs e)
    {
        if (sender is not ChangeRecords records || records != _records)
        {
            return;
        }

        ScheduleRecordsSave();
        if (records.HasUnsentChanges)
        {
            ScheduleRecordsWrite();
        }
    }

    private void ScheduleRecordsSave()
    {
        lock (_lock)
        {
            if (_recordsSaveScheduled)
            {
                return;
            }

            _recordsSaveScheduled = true;
        }

        var delay = TimeSpan.FromSeconds(5) + Integrity.RecordSaves.Growth(_records?.EntryCount ?? 0);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, _stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Saved at the stop instead.
            }
            finally
            {
                lock (_lock)
                {
                    _recordsSaveScheduled = false;
                }
            }

            SaveRecords();
        });
    }

    /// <summary>
    /// Writes the records kept here to the vault, within a limit; one that does not finish in time is let go of. Saves
    /// happen one after another and each writes the records as they are when its turn comes, so one that was let go of
    /// and lands late never puts an older state over a newer one; nor is anything written once records are off.
    /// </summary>
    /// <returns>Whether the records were saved within the limit.</returns>
    private bool SaveRecords()
    {
        if (_records is not { } records || _vault is not { } vault)
        {
            return false;
        }

        var asked = Interlocked.Increment(ref _recordsSaveAsked);
        var saving = Task.Run(() =>
        {
            lock (_recordsSaveOrder)
            {
                if (!ReferenceEquals(_records, records))
                {
                    return false;
                }

                if (asked <= _recordsSaveDone)
                {
                    // A save that began after this one was asked for has already written what there was (each writes
                    // the records as they are when it begins, and notes the latest ask it covers).
                    return true;
                }

                try
                {
                    var latest = Interlocked.Read(ref _recordsSaveAsked);
                    records.Compact();
                    vault.Write(RecordsStateItem, records.Serialize());
                    _recordsSaveDone = latest;

                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
                {
                    _logger.LogWarning("The change records could not be saved: {ExceptionType}", ex.GetType().Name);

                    return false;
                }
            }
        });

        if (!saving.Wait(RecordsSaveLimit))
        {
            _logger.LogWarning("Saving the change records did not finish in time");

            return false;
        }

        return saving.Result;
    }

    private void ScheduleRecordsWrite(TimeSpan? after = null)
    {
        lock (_lock)
        {
            if (_recordsWriteScheduled)
            {
                return;
            }

            _recordsWriteScheduled = true;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(after ?? RecordsWriteDelay, _stopping.Token).ConfigureAwait(false);
                lock (_lock)
                {
                    _recordsWriteScheduled = false;
                }

                await WriteRecordsAsync(_stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stopping.
            }
        });
    }

    private void ScheduleRecordsRead()
    {
        lock (_lock)
        {
            if (_recordsReadScheduled)
            {
                return;
            }

            _recordsReadScheduled = true;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(RecordsReadDelay, _stopping.Token).ConfigureAwait(false);
                lock (_lock)
                {
                    _recordsReadScheduled = false;
                }

                await ReadRecordsAsync(_stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stopping.
            }
        });
    }

    /// <summary>Writes this computer's record files to the Drive, if it recorded anything since it last did.</summary>
    private async Task WriteRecordsAsync(CancellationToken cancellationToken)
    {
        if (_records is not { RecordsFolderId: { } folderId } records || _backend is not { } backend || !records.HasUnsentChanges)
        {
            return;
        }

        if (!await _recordsTransfer.WaitAsync(RecordsTransferLimit, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(RecordsTransferLimit);
            var changeCount = records.ChangeCount;
            var files = records.NextFiles();
            records.Reserve(files);
            if (!SaveRecords())
            {
                // The numbers these files take must be kept here before the files go up: after a crash they would be
                // given out again, and the other computers would refuse this computer's files as older ones put back.
                throw new IOException("The change records could not be saved before writing them to the Drive");
            }

            var client = RawClient(backend);
            var existing = new Dictionary<string, NodeInfo<string>>(StringComparer.Ordinal);
            await foreach (var child in client.EnumerateAsync(NodeInfo<string>.Directory().WithId(folderId), limit.Token).ConfigureAwait(false))
            {
                if (!child.IsHeld && !child.Attributes.HasFlag(FileAttributes.Directory))
                {
                    existing[child.Name] = child;
                }
            }

            foreach (var file in files)
            {
                var name = FileNameOf(file.Computer, file.Kind);
                var data = RecordsFormat.Write(records.Code, file);
                if (data.Length > RecordsFormat.MaxFileBytes)
                {
                    // No DA Drive would read it back: not written, and said (below) in place of a file every other
                    // computer refuses without a word.
                    throw new RecordsTooLargeException();
                }

                // Each file within a time that fits its size.
                using var one = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                one.CancelAfter(RecordsTransferLimitFor(data.Length));
                await UploadAsync(client, folderId, existing.GetValueOrDefault(name), name, data, one.Token).ConfigureAwait(false);
            }

            // Kept here before the next file is made from it: a crash now must not reuse a sequence number.
            records.Written(files, changeCount);
            SaveRecords();
            Interlocked.Exchange(ref _recordsWriteFailures, 0);
            ClearRecordsProblem("written");

            // The folder made again (RestoreRecordsFolderAsync) holds all of this computer's records now: said no more.
            if (files.Any(f => f.Kind == RecordsFileKind.Base) && records.RecordsFolderId == folderId)
            {
                ClearRecordsProblem("folder");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("The change records could not be written: {ExceptionType}", ex.GetType().Name);
            var failures = Interlocked.Increment(ref _recordsWriteFailures);
            if (ex is RecordsTooLargeException && ReferenceEquals(_records, records))
            {
                SetRecordsProblem("written", $"This computer's change records have grown larger than DA Drive reads ({RecordsFormat.MaxFileBytes / (1024 * 1024)} MB: several hundred thousand recorded items), so they are no longer written to the Drive, and your other computers hold the changes made here. Change records cannot be kept for this many items yet.");
                OnChanged();
            }
            else if (failures >= 3 && ReferenceEquals(_records, records))
            {
                SetRecordsProblem("written", "This computer's change records could not be written to the Drive, so your other computers hold the changes made here until they can be. DA Drive keeps trying.");
                OnChanged();
            }

            // The folder the files go in may be gone (removed on the web, or by the server): looked for now and then.
            if (failures % 6 == 1)
            {
                await RestoreRecordsFolderAsync(records, backend, cancellationToken).ConfigureAwait(false);
            }

            // Tried again, later each time while it keeps failing.
            ScheduleRecordsWrite(TimeSpan.FromTicks(Math.Min(RecordsWriteDelay.Ticks << Math.Min(failures, 7), TimeSpan.FromMinutes(15).Ticks)));
        }
        finally
        {
            _recordsTransfer.Release();
        }
    }

    /// <summary>
    /// Reads the other computers' record files that changed since last read, and passes on to the engines the held
    /// changes they record.
    /// </summary>
    private async Task ReadRecordsAsync(CancellationToken cancellationToken)
    {
        if (_records is not { RecordsFolderId: not null } records || _backend is not { } backend)
        {
            return;
        }

        if (!await _recordsTransfer.WaitAsync(RecordsTransferLimit, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(RecordsTransferLimit);
            await ReadRecordFilesAsync(RawClient(backend), records, limit.Token, cancellationToken).ConfigureAwait(false);
        }
        catch (FileSystemClientException<string> ex) when (ex.ErrorCode == FileSystemErrorCode.ObjectNotFound)
        {
            _logger.LogInformation("The folder of record files was not found on the Drive");
            await RestoreRecordsFolderAsync(records, backend, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("The change records could not be read: {ExceptionType}", ex.GetType().Name);
        }
        finally
        {
            _recordsTransfer.Release();
        }

        var vouched = records.TakeVouched();
        if (vouched.Count > 0)
        {
            _logger.LogInformation("Change records: {Count} held changes are recorded by another computer now, and are passed on", vouched.Count);
            foreach (var change in vouched)
            {
                _logger.LogDebug("Change records: vouched for by another computer: {Id} \"{Name}\" in sync folder {FolderId}", change.Id, change.Name, change.FolderId);
            }

            await ReleasePendingAsync(records, cancellationToken, RecordsTiming.AcceptWait).ConfigureAwait(false);
        }
        else if (records.Held.Count is > 0 and var stillHeld)
        {
            _logger.LogInformation("Change records: read; {Held} changes are still held, recorded by no DA Drive", stillHeld);
        }

        OnChanged();
    }

    /// <summary>
    /// Looks for the folder of record files at the top of the Drive again. If it is gone (or is another folder now), it
    /// is made again (or the one found is used), and this computer writes all its records to it.
    /// </summary>
    private async Task RestoreRecordsFolderAsync(ChangeRecords records, IDriveBackend backend, CancellationToken cancellationToken)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(DriveChecksLimit);
            var found = await FindRecordsFolderAsync(RawClient(backend), backend, create: true, limit.Token).ConfigureAwait(false);
            if (found is null || found == records.RecordsFolderId || !ReferenceEquals(_records, records))
            {
                return;
            }

            _logger.LogWarning("The folder of record files was not where it was on the Drive: this computer's records are written again");
            records.RecordsFolderId = found;
            records.WriteAllAgain();
            lock (_lock)
            {
                records.ForgetRead();
                _recordsProblems["folder"] = $"The \"{RecordsFolderName}\" folder on the Drive was removed, not by DA Drive. DA Drive has made it again and is writing this computer's records to it; your other computers do the same. This is said until they are written.";
            }

            OnChanged();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("The folder of record files could not be looked for: {ExceptionType}", ex.GetType().Name);
        }
    }

    /// <summary>Reads the record files in the records folder; returns how many were of this group, and how many of another.</summary>
    /// <param name="cancellationToken">The limit of the listing, and of the whole where the app is waiting for it.</param>
    /// <param name="stopping">What ends the reading of the files: each of them has a limit of its own, by its size.</param>
    private async Task<(int Ours, int Others)> ReadRecordFilesAsync(IFileSystemClient<string> client, ChangeRecords records, CancellationToken cancellationToken, CancellationToken stopping)
    {
        var files = new List<NodeInfo<string>>();
        var ownListed = false;
        await foreach (var child in client.EnumerateAsync(NodeInfo<string>.Directory().WithId(records.RecordsFolderId!), cancellationToken).ConfigureAwait(false))
        {
            if (child.IsHeld || child.Attributes.HasFlag(FileAttributes.Directory) || ParseFileName(child.Name) is not { } owner)
            {
                continue;
            }

            if (owner.Computer == records.Computer)
            {
                ownListed |= owner.Kind == RecordsFileKind.Base;
            }
            else
            {
                files.Add(child);
            }
        }

        if (!ownListed && records.HasWrittenAll)
        {
            // This computer's own files are gone from the Drive (removed there, or their folder made anew): written again.
            _logger.LogWarning("This computer's record files were not on the Drive: they are written again");
            records.WriteAllAgain();
        }

        var (ours, others) = (0, 0);

        Dictionary<string, int> unreadBefore;
        lock (_lock)
        {
            unreadBefore = new Dictionary<string, int>(_recordsUnread, StringComparer.Ordinal);
            foreach (var gone in _recordsUnread.Keys.Except(files.Select(f => f.Name)).ToList())
            {
                _recordsUnread.Remove(gone);
            }
        }

        // A computer's file of all entries before its file of changes since. Files that could not be fetched last
        // time come after the others: one that never comes must not keep the rest from being read.
        foreach (var file in files.OrderBy(f => unreadBefore.ContainsKey(f.Name)).ThenBy(f => f.Name, StringComparer.Ordinal))
        {
            var (computer, kind) = ParseFileName(file.Name)!.Value;
            var version = file.RevisionId ?? string.Empty;
            if (records.WasRead(file.Name, version))
            {
                ours++;
                continue;
            }

            byte[] data;
            try
            {
                using var one = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                one.CancelAfter(RecordsTransferLimitFor(file.Size));
                data = await DownloadAsync(client, file, one.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
            {
                // This file did not come (or is larger than any DA Drive writes): the others are read all the same,
                // and it is said once it has not come several times. It left the whole reading before, with nothing
                // said: every other computer's changes were then held for good.
                _logger.LogInformation("A record file could not be fetched from the Drive: {ExceptionType}", ex.GetType().Name);
                lock (_lock)
                {
                    _recordsUnread[file.Name] = _recordsUnread.GetValueOrDefault(file.Name) + 1;
                }

                continue;
            }

            lock (_lock)
            {
                _recordsUnread.Remove(file.Name);
            }

            if (!RecordsFormat.IsOfGroup(records.Code, data))
            {
                // Under the name of a computer whose files this code has read: one of them, with its first bytes changed
                // or cut short. It was passed over as some other code's, with nothing said, and fetched at every reading.
                if (records.OtherComputers.Any(o => o.Id == computer))
                {
                    _logger.LogWarning("A record file on the Drive under a known computer's name is not of its group");
                    ours++;
                    lock (_lock)
                    {
                        _recordsAltered.Add(file.Name);
                        records.MarkRead(file.Name, version);
                    }

                    continue;
                }

                others++;
                continue;
            }

            ours++;
            try
            {
                var parsed = RecordsFormat.Read(records.Code, data);
                if (parsed.Computer != computer || parsed.Kind != kind)
                {
                    throw new RecordsFileException("A record file under another computer's name");
                }

                var result = records.Received(parsed);
                lock (_lock)
                {
                    // One that waits for its file of all entries is not marked as read: read again next time, when
                    // that file may be in. (Marked, it was passed over until that computer wrote anew, and its latest
                    // changes stayed held with nothing said.)
                    if (result == ReceivedFile.Waiting)
                    {
                        records.MarkUnread(file.Name);
                    }
                    else
                    {
                        records.MarkRead(file.Name, version);
                    }

                    _recordsAltered.Remove(file.Name);
                    _recordsNewer.Remove(file.Name);
                    if (result == ReceivedFile.Older)
                    {
                        _recordsReplayed.Add(file.Name);
                    }
                    else
                    {
                        _recordsReplayed.Remove(file.Name);
                    }
                }

                if (result == ReceivedFile.Older)
                {
                    _logger.LogWarning("A record file on the Drive is older than the one read from that computer before: not used");
                }
            }
            catch (RecordsFormatNewerException)
            {
                // Written by a newer DA Drive on another computer: nobody altered it, and it is not said as if. It was:
                // at the next change of the format, every computer not yet updated would have held everything the
                // updated one did, under a warning of tampering.
                _logger.LogWarning("A record file on the Drive is in a newer format than this version reads");
                lock (_lock)
                {
                    // A file reported as altered stays so: only that file reading right takes the warning away, and a
                    // format number is not something a server cannot set.
                    _recordsNewer.Add(file.Name);
                    records.MarkRead(file.Name, version);
                }
            }
            catch (RecordsFileException ex)
            {
                // Locked with this group's code, yet it does not check out: altered on the Drive, or put under another
                // computer's name. Never used, and the user is told: this is what tampering looks like. It stays told
                // until this very file reads right again; another file reading right says nothing about this one.
                _logger.LogWarning("A record file on the Drive does not check out: {Reason}", ex.Message);
                lock (_lock)
                {
                    _recordsAltered.Add(file.Name);
                    records.MarkRead(file.Name, version);
                }
            }
        }

        lock (_lock)
        {
            if (ReferenceEquals(_records, records) || _records is null)
            {
                SetOrClear("altered", _recordsAltered.Count > 0, "One of your other computers' record files on the Drive has been changed by something other than DA Drive, so it is not used. Changes that computer made are held for you to look at.");
                SetOrClear("replayed", _recordsReplayed.Count > 0, "An older copy of one of your other computers' record files was put back on the Drive, by something other than DA Drive. It is not used: DA Drive keeps to the newer one it had read.");
                SetOrClear("newer", _recordsNewer.Count > 0, RecordsNewerText);
                SetOrClear("unread", _recordsUnread.Values.Any(times => times >= RecordsUnreadSaidAfter), "A record file of one of your other computers could not be fetched from the Drive (it does not come, or is larger than DA Drive reads). Changes that computer made since are held here until it can be read; the other computers' records are read as usual. DA Drive keeps trying.");
            }
        }

        return (ours, others);

        void SetOrClear(string kind, bool set, string text)
        {
            if (set)
            {
                _recordsProblems[kind] = text;
            }
            else
            {
                _recordsProblems.Remove(kind);
            }
        }
    }

    /// <summary>This computer's record file would be larger than any DA Drive reads back.</summary>
    private sealed class RecordsTooLargeException : Exception
    {
    }

    private void SetRecordsProblem(string kind, string text)
    {
        lock (_lock)
        {
            _recordsProblems[kind] = text;
        }
    }

    /// <summary>
    /// Takes away "not all of the sync folders could be read" once no folder on the list waits for its starting point:
    /// one that failed and was then taken off the list left it said for good (lab run of 8 December).
    /// </summary>
    private void ClearStartingProblemIfNoneWaits(ChangeRecords records)
    {
        lock (_lock)
        {
            if (_records != records || _folders.Folders.Any(f => _recordsLearning.Contains(f.Id) && !records.HasStarted(f.RemoteFolderId)))
            {
                return;
            }

            _recordsProblems.Remove("starting");
            _recordsProgress = null;
        }

        OnChanged();
    }

    private void ClearRecordsProblem(string kind)
    {
        lock (_lock)
        {
            _recordsProblems.Remove(kind);
        }
    }

    /// <summary>
    /// Passes on to the engines the changes that were accepted, or recorded by another computer since they were held.
    /// Each stays waiting until an engine has been shown the item again; one that cannot be passed on for long is given
    /// up (its next change, or the next listing of its folder, takes it up).
    /// </summary>
    /// <param name="waitAtMost">
    /// How long the caller waits for the first go; null for as long as it takes. The go is the service's, not the
    /// caller's: run on the caller's token, a request the app gave up on ended it part-way, uncounted and with no go
    /// after it, while the user was told the service had not answered.
    /// </param>
    private async Task ReleasePendingAsync(ChangeRecords records, CancellationToken cancellationToken, TimeSpan? waitAtMost = null)
    {
        // One go at a time. A go asked for while one is under way is made right after it, once, however often it was
        // asked for: each item recorded after a move of many asked for its own go over the whole list, all at once.
        lock (_releaseGate)
        {
            if (_releasing)
            {
                _releaseWantedAgain = true;

                return;
            }

            _releasing = true;
        }

        // The caller waits for the first go at most. What follows (a list too long for one go, a go asked for
        // meanwhile) goes on without it: a request of the user's is not kept waiting for go after go.
        var firstGo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            try
            {
                var moreToTry = await ReleaseOnceAsync(records, _stopping.Token).ConfigureAwait(false);
                firstGo.TrySetResult();
                for (var next = NextGo(moreToTry); next is not null; next = NextGo(moreToTry))
                {
                    moreToTry = await ReleaseOnceAsync(next, _stopping.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                // Stopping, or something no go could have foreseen: what is left is passed on at the next regular go.
                EndReleasing();
                if (ex is not OperationCanceledException)
                {
                    _logger.LogInformation("Held changes could not all be passed on: {ExceptionType}", ex.GetType().Name);
                }
            }
            finally
            {
                firstGo.TrySetResult();
            }
        });

        try
        {
            await (waitAtMost is { } most ? firstGo.Task.WaitAsync(most, cancellationToken) : firstGo.Task.WaitAsync(cancellationToken)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Goes on by itself; the state says what is still waiting.
        }

        // The next go: of the change records in use now (they may have been turned off and on meanwhile), where this
        // one ended part-way or one was asked for while it ran. Null when there is none: the gate is open again.
        ChangeRecords? NextGo(bool moreToTry)
        {
            lock (_releaseGate)
            {
                if ((moreToTry || _releaseWantedAgain) && _records is { } now)
                {
                    _releaseWantedAgain = false;

                    return now;
                }

                _releasing = false;
                _releaseWantedAgain = false;

                return null;
            }
        }

        void EndReleasing()
        {
            lock (_releaseGate)
            {
                _releasing = false;
            }
        }
    }

    private readonly Lock _releaseGate = new();
    private bool _releasing;
    private bool _releaseWantedAgain;

    /// <returns>
    /// Whether the next go is to follow at once: only where this one's time ran out part-way after the Drive had
    /// answered for something, a list too long for one go. Not because some item is still to be passed on: one the
    /// Drive cannot be asked about, beside one already passed on and not yet taken up, started go after go without a
    /// pause, each asking the Drive about every item.
    /// </returns>
    private async Task<bool> ReleaseOnceAsync(ChangeRecords records, CancellationToken cancellationToken)
    {
        // Those asked about longest ago first, and those never asked about before them: where a go ends before the end
        // of a long list, the next begins with what it left, and an item the Drive keeps silent about cannot take
        // every go's time from the rest.
        IReadOnlyList<(string Id, bool Removed)> pending;
        bool everyEngineRuns;
        HashSet<int> running;
        lock (_lock)
        {
            pending = [.. records.Releases(includeWaitingForListing: false).OrderBy(item => _releaseAttempts.TryGetValue(item.Id, out var tried) ? tried.LastAsked : 0)];

            // While the engine of an item's folder is not running (paused, not in place, starting), the item may be passed
            // on and taken by no engine, and is not to be given up for it: its folder takes it once it runs again. Older
            // records lack the owning folder: any sync folder may be its. Archives are not among them: a finished one is
            // paused for good, and counted, it kept every change from ever being given up, its folder Syncing for good
            // with nothing said (review of ec1169c).
            running = [.. _folders.Folders.Where(f => FolderStatusOf(f) is FolderStatus.UpToDate or FolderStatus.Syncing or FolderStatus.Incomplete).Select(f => f.Id)];
            everyEngineRuns = _folders.Folders.Where(f => f.Archive is null).All(f => running.Contains(f.Id));
        }

        bool OwnerRuns(string id) => records.FolderOfRelease(id) is { } owner && (owner == 0 ? everyEngineRuns : running.Contains(owner));

        var result = await ReleaseAsync(pending, cancellationToken).ConfigureAwait(false);
        lock (_lock)
        {
            foreach (var gone in _releaseAttempts.Keys.Except(pending.Select(p => p.Id)).ToList())
            {
                _releaseAttempts.Remove(gone);
            }

            var now = Stopwatch.GetTimestamp();
            foreach (var id in result.Asked)
            {
                var (answered, since, _) = _releaseAttempts.TryGetValue(id, out var tried) ? tried : (0, 0L, 0L);
                _releaseAttempts[id] = (answered, since, now);
            }

            // Not on the Drive any more: nothing to pass on.
            foreach (var id in result.Gone)
            {
                records.ForgetRelease(id);
                _releaseAttempts.Remove(id);
            }

            // Only what the Drive answered for counts as tried: an item the Drive could not be asked about was not; nor
            // anything while an engine that may be the item's is not running.
            foreach (var id in result.Tried.Where(OwnerRuns))
            {
                var (answered, since, lastAsked) = _releaseAttempts.TryGetValue(id, out var tried) ? tried : (0, 0L, now);
                if (answered++ == 0)
                {
                    since = now;
                }

                _releaseAttempts[id] = (answered, since, lastAsked);
                if (answered > ReleaseAttemptsAtMost && Stopwatch.GetElapsedTime(since) > ReleaseTriedFor)
                {
                    _logger.LogWarning("Change records: a change was passed on {Tries} times and never taken up by a sync engine: given up; it is taken up when its folder is next read", answered);
                    records.WaitForListing(id);
                    _releaseAttempts.Remove(id);
                }
            }

            // At once again only where this go's time ran out with answers, and every engine can take what it passes.
            if (result.CutShort && result.Tried.Count > 0 && !everyEngineRuns)
            {
                // Said, for when what is left waits for the next regular go: which folder was not running, and how
                // (seen once in a lab run, 14 December 2026, with nothing in the log to say why).
                _logger.LogInformation(
                    "Change records: the rest is passed on at the next regular go, as not every sync folder was running when this go began ({States})",
                    string.Join(", ", _folders.Folders.Select(f => $"{f.Id}: {FolderStatusOf(f)}")));
            }

            return result.CutShort && result.Tried.Count > 0 && everyEngineRuns;
        }
    }

    private async Task<ReleaseResult> ReleaseAsync(IReadOnlyList<(string Id, bool Removed)> items, CancellationToken cancellationToken)
    {
        if (items.Count == 0 || _backend is not { } backend)
        {
            return ReleaseResult.Nothing;
        }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(RecordsTiming.ReleaseLimit);
            var result = await backend.ReleaseAsync(items, limit.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogInformation(
                "Change records: {Count} changes to pass on to the sync engines: {Passed} put in the change feed, {Gone} no longer on the Drive, {NotAsked} could not be asked",
                items.Count, result.Passed.Count, result.Gone.Count, result.Asked.Count - result.Tried.Count - result.Gone.Count);
            foreach (var id in result.Passed)
            {
                _logger.LogDebug("Change records: put in the change feed for the sync engines: {Id}", id);
            }

            SyncNow();

            // The engine reads the change feed at most once in its throttle time (Proton's 20 seconds), and may have read
            // it a moment ago: the look just asked for is then refused, and what was put in the feed waited for the next
            // regular look, a minute and a half away. So at every start with change records on: what another computer
            // had done meanwhile is held for the instant it takes to read that computer's records, a moment after the
            // first look. Asked for once more when the throttle time has passed, as after a change DA Drive makes itself.
            if (result.Passed.Count > 0)
            {
                LookSoon();
            }

            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Held changes could not be passed on: {ExceptionType}", ex.GetType().Name);

            return ReleaseResult.Nothing;
        }
    }

    /// <summary>
    /// The records folder at the top of "My files": found (under its name, or the one it had before 1.3.0-beta.1, which it
    /// is then given), or made (when not joining).
    /// </summary>
    private async Task<string?> FindRecordsFolderAsync(IFileSystemClient<string> client, IDriveBackend backend, bool create, CancellationToken cancellationToken)
    {
        NodeInfo<string>? old = null;
        await foreach (var child in client.EnumerateAsync(NodeInfo<string>.Directory().WithId(backend.RootFolderId), cancellationToken).ConfigureAwait(false))
        {
            if (child.IsHeld || !child.Attributes.HasFlag(FileAttributes.Directory) || child.Id is not { Length: > 0 } id)
            {
                continue;
            }

            if (child.Name == RecordsFolderName)
            {
                return id;
            }

            if (child.Name == OldRecordsFolderName)
            {
                old ??= child;
            }
        }

        if (old is { Id: { } oldId })
        {
            await RenameRecordsFolderAsync(client, old, cancellationToken).ConfigureAwait(false);

            return oldId;
        }

        if (!create)
        {
            return null;
        }

        var made = await client.CreateDirectoryAsync(NodeInfo<string>.Directory().WithParentId(backend.RootFolderId).WithName(RecordsFolderName), cancellationToken).ConfigureAwait(false);

        return made.Id;
    }

    /// <summary>
    /// The folder of record files, where it has the name it had before 1.3.0-beta.1, given its name now: in place, by its
    /// ID, so that a computer of an earlier version, which keeps to that ID, goes on with it. One that cannot be renamed
    /// (something of that name is there already, Proton does not answer) is used as it is, and tried again at the next start.
    /// </summary>
    private async Task RenameOldRecordsFolderAsync(ChangeRecords records, IDriveBackend backend, CancellationToken cancellationToken)
    {
        if (records.RecordsFolderId is not { } id)
        {
            return;
        }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(DriveChecksLimit);
            var client = RawClient(backend);
            var folder = await client.GetInfoAsync(NodeInfo<string>.Empty().WithId(id), limit.Token).ConfigureAwait(false);
            if (folder.ParentId == backend.RootFolderId && folder.Name == OldRecordsFolderName)
            {
                await RenameRecordsFolderAsync(client, folder, limit.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Whether the folder of record files has its name from before 1.3.0-beta.1 could not be told: {ExceptionType}", ex.GetType().Name);
        }
    }

    /// <summary>Gives the folder of record files its name now; a rename that fails leaves it under the one it has.</summary>
    private async Task RenameRecordsFolderAsync(IFileSystemClient<string> client, NodeInfo<string> folder, CancellationToken cancellationToken)
    {
        try
        {
            await client.MoveAsync(folder, NodeInfo<string>.Empty().WithParentId(folder.ParentId).WithName(RecordsFolderName), cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("The folder of record files was given its name from 1.3.0-beta.1 on");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("The folder of record files could not be given its new name, and is used under its old one: {ExceptionType}", ex.GetType().Name);
        }
    }

    /// <summary>A Drive client with no records layer: the record files themselves are not recorded.</summary>
    private static IFileSystemClient<string> RawClient(IDriveBackend backend) =>
        backend is Backend.ProtonAccount.ProtonDriveBackend proton ? proton.RoutedClient() :
        backend.FileSystemClients.CreateClient(new FileSystemClientParameters(backend.VolumeId, backend.ShareId));

    private static string FileNameOf(Guid computer, RecordsFileKind kind) =>
        $"{computer:N}.{(kind == RecordsFileKind.Base ? "base" : "recent")}";

    private static (Guid Computer, RecordsFileKind Kind)? ParseFileName(string name)
    {
        var dot = name.IndexOf('.', StringComparison.Ordinal);
        if (dot != 32 || !Guid.TryParseExact(name[..32], "N", out var computer))
        {
            return null;
        }

        return name[33..] switch
        {
            "base" => (computer, RecordsFileKind.Base),
            "recent" => (computer, RecordsFileKind.Recent),
            _ => null,
        };
    }

    private static async Task<byte[]> DownloadAsync(IFileSystemClient<string> client, NodeInfo<string> file, CancellationToken cancellationToken)
    {
        await using var source = await client.OpenFileForReadingAsync(file, cancellationToken).ConfigureAwait(false);
        using var buffer = new LimitedMemoryStream(RecordsFormat.MaxFileBytes, () => new RecordsFileException("A record file larger than any DA Drive writes"));
        await source.CopyContentToAsync(buffer, cancellationToken).ConfigureAwait(false);

        return buffer.ToArray();
    }

    private static async Task UploadAsync(IFileSystemClient<string> client, string folderId, NodeInfo<string>? existing, string name, byte[] data, CancellationToken cancellationToken)
    {
        LastRequest.FollowNone();
        var now = DateTime.UtcNow;
#pragma warning disable CA5350 // Proton's checksum: against corruption on the way, not tampering (the file is locked with the group's key).
        var checksum = new FileContentChecksum { Sha1 = SHA1.HashData(data) };
#pragma warning restore CA5350
        var plain = new NoExtras(now);
        await using var revision = existing is null
            ? await client.CreateFileAsync(NodeInfo<string>.File().WithParentId(folderId).WithName(name).WithSize(data.Length).WithLastWriteTimeUtc(now), null, plain, plain, null, cancellationToken).ConfigureAwait(false)
            : await client.CreateRevisionAsync(existing, data.Length, now, null, plain, plain, null, cancellationToken).ConfigureAwait(false);
        using (var content = new MemoryStream(data, writable: false))
        {
            await revision.WriteContentAsync(content, checksum, cancellationToken).ConfigureAwait(false);
        }

        await revision.FinishAsync(checksum, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Forgets the change records kept here. The DA Drive code is kept: <see cref="ForgetCodeAsync"/> forgets that.</summary>
    private void ForgetRecords()
    {
        // After any save under way (it writes nothing once records are off), but not waited for without a limit.
        var entered = _recordsSaveOrder.TryEnter(RecordsSaveLimit);
        try
        {
            // Off from here on, before what was kept is deleted: a save that was scheduled earlier writes nothing once
            // records are off. With them still on at this point, such a save could write the state back after it was
            // deleted, and the names of every recorded item then stayed in the vault after signing out.
            lock (_lock)
            {
                _records = null;
            }

            _vault?.DeleteAll("records-");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The change records kept here could not be deleted ({ExceptionType})", ex.GetType().Name);
        }
        finally
        {
            if (entered)
            {
                _recordsSaveOrder.Exit();
            }
        }
    }

    /// <summary>What the app shows of change records. Called under the lock.</summary>
    private RecordsInfo DescribeRecords()
    {
        var records = _records;
        var folders = _folders.Folders.ToDictionary(f => f.Id, f => f.LocalPath);
        var problem = RecordsProblemOrder.Select(kind => _recordsProblems.GetValueOrDefault(kind)).FirstOrDefault(text => text is not null);
        var waiting = _folders.Folders.Where(f => !f.Paused).Select(f => RecordsWaitOf(f)).Where(w => w is not null).ToList();
        if (records is null)
        {
            return new RecordsInfo(
                RecordsAvailable,
                false,
                false,
                null,
                [],
                problem,
                null,
                [],
                0,
                waiting.Count > 0 ? "Change records were on before, and are not running on this computer now, so the sync folders are not synced: what the server changed meanwhile would go unchecked. Join the records again (paste your DA Drive code above first, if it asks for it), or sync without them." : null,
                waiting.Count > 0);
        }

        var shownBefore = DateTime.UtcNow - HeldChangeGrace;
        var held = records.Held.Where(h => h.SinceUtc <= shownBefore && folders.ContainsKey(h.FolderId)).ToList();

        return new RecordsInfo(
            true,
            true,
            _recordsLearning.Count > 0,
            records.ComputerName,
            [.. records.OtherComputers.Select(o => new RecordsComputerInfo(o.Name, o.LastReadUtc))],
            problem,
            _recordsProgress,
            [.. held.Take(ServiceState.ListedAtMost).Select(h => new HeldChangeInfo(h.Id, h.FolderId, folders[h.FolderId], h.Name, Describe(h.Kind), h.SinceUtc, h.Token))],
            held.Count,
            waiting.Count switch
            {
                0 => null,
                1 => "One sync folder is not synced until it has been read on the Drive for the change records, so that nothing changed there meanwhile goes unchecked. You can sync it now, unchecked until then.",
                _ => $"{waiting.Count} sync folders are not synced until they have been read on the Drive for the change records, so that nothing changed there meanwhile goes unchecked. You can sync them now, unchecked until then.",
            });

        static string Describe(HeldChangeKind kind) => kind switch
        {
            HeldChangeKind.New => "new",
            HeldChangeKind.Changed => "changed",
            HeldChangeKind.Moved => "moved",
            HeldChangeKind.Removed => "removed",
            _ => "content",
        };
    }

    /// <summary>A small upload's own times, and nothing extra.</summary>
    private sealed class NoExtras(DateTime time) : IThumbnailProvider, IFileMetadataProvider
    {
        public DateTime CreationTimeUtc => time;

        public DateTime LastWriteTimeUtc => time;

        public Task<ReadOnlyMemory<byte>?> TryGetThumbnailAsync(int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);

        public Task<FileMetadata?> GetMetadataAsync() => Task.FromResult<FileMetadata?>(null);

        public Task<IReadOnlySet<PhotoTag>> GetPhotoTagsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlySet<PhotoTag>>(new HashSet<PhotoTag>());
    }
}
