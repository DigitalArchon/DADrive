// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;
using DADrive.Core.Configuration;
using DADrive.Core.OnDemand;
using DADrive.Ipc;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.OnDemand;
using DADrive.Sync.Linux.Interop;
using DADrive.Sync.Safety;

namespace DADrive.Core;

/// <summary>
/// Folders with files on demand (see docs/desktop-sharing-drive-plan.md, part 4): a folder of the Drive shown at a place
/// the user chose, where everything on the Drive is listed and a file's content is downloaded when a program opens it.
/// Proton's engine syncs the folder's store (DA Drive's own folder, under <see cref="DADrivePaths.OnDemandDirectory"/>)
/// in its on-demand mode, and dadrive-mount shows the store at the place (<see cref="MountKeeper"/>). Everything else
/// about the folder (pausing, its card, what is held for the user's answer) is as for any sync folder.
/// </summary>
public sealed partial class DADriveService
{
    private readonly Dictionary<int, OnDemandStore> _stores = [];
    private readonly Dictionary<int, MountKeeper> _mounts = [];
    private ProgramBrake? _brake;

    /// <summary>Where dadrive-mount is: next to the service's program, unless a test says otherwise.</summary>
    internal string? MountHelperPath { get; init; }

    /// <summary>
    /// Reads the list of folders with files on demand and joins it to the main list, if it is the same account's.
    /// </summary>
    /// <param name="mainListKnown">The main list was read: false when it was damaged and set aside, so that whose it was is not known.</param>
    private async Task ReadOnDemandFoldersAsync(bool mainListKnown, CancellationToken cancellationToken)
    {
        var (list, aside, unreadable) = await ReadOwnFileAsync<OnDemandFolderList>(_paths.OnDemandFoldersFile, ValidList, cancellationToken).ConfigureAwait(false);
        if (unreadable)
        {
            // As for the main list: nothing is synced, and nothing written over it, until a restart reads it.
            _foldersUnreadable = true;
            _foldersReadWhole = false; // The empty list below must never be used to prune encrypted folder keys.
            _folders = SyncFolderList.Empty with { NextId = FirstUnusedFolderId(1) };
            _foldersNotice = "The list of folders with files on demand could not be read from the disk, so nothing is synced. It is left as it is: restart DA Drive to try again.";

            return;
        }

        if (aside is not null)
        {
            _foldersNotice = (_foldersNotice is null ? string.Empty : _foldersNotice + " ")
                + $"The list of folders with files on demand was damaged, so they are not shown. It is kept as {Path.GetFileName(aside)}. What was downloaded into them is still in DA Drive's own folder ({_paths.OnDemandDirectory}).";

            return;
        }

        if (list is not { Folders.Count: > 0 })
        {
            return;
        }

        // Whose the folders are: this list's own word, which must not differ from the main list's. A list from before
        // it said so is the main list's account's, when that is known. With neither, or with two that differ, the
        // folders are nobody's that DA Drive can name: they are not joined to the list (and so never synced with
        // whoever signs in next), and their list is set aside as it is, with their stores.
        var owner = list.AccountId ?? (mainListKnown ? _folders.AccountId : null);
        if (owner is null || (_folders.AccountId is { } main && main != owner))
        {
            var unmatched = _paths.OnDemandFoldersFile + ".unmatched-" + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);
            try
            {
                File.Move(_paths.OnDemandFoldersFile, unmatched);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // It stays where it is, and must not be written over: nothing is saved until a restart reads it again.
                _foldersUnreadable = true;
                _foldersReadWhole = false;
                _logger.LogWarning("The list of folders with files on demand could not be set aside ({ExceptionType})", ex.GetType().Name);
            }

            _folders = _folders with { NextId = Math.Max(_folders.NextId, FirstUnusedFolderId(list.Folders.Max(f => f.Id) + 1)) };
            _foldersNotice = (_foldersNotice is null ? string.Empty : _foldersNotice + " ")
                + $"The folders with files on demand could not be matched to the account the sync folders are set up for, so they are not shown or synced. Their list is kept as {Path.GetFileName(unmatched)}, and what was downloaded into them is still in DA Drive's own folder ({_paths.OnDemandDirectory}).";
            _logger.LogWarning("The folders with files on demand are not the account's the sync folders are set up for; set aside");

            return;
        }

        _folders = _folders with
        {
            Folders = [.. _folders.Folders, .. list.Folders],
            NextId = Math.Max(_folders.NextId, list.Folders.Max(f => f.Id) + 1),
            AccountId = owner,
            AccountName = _folders.AccountName ?? list.AccountName,
        };

        foreach (var folder in list.Folders.Where(f => f.Removing is not null))
        {
            _folderProblems[folder.Id] = (RemovalPendingText, Missing: false);
        }

        // A store is private to one folder ID. Removing the folder deletes that ID's directory.
        bool ValidList(OnDemandFolderList candidate)
        {
            var ids = _folders.Folders.Select(f => f.Id).ToHashSet();
            return candidate.Folders is not null && candidate.Folders.All(f =>
                f is { Id: > 0 and < int.MaxValue, Encrypted: false, MountPath: { Length: > 0 } mount }
                && ids.Add(f.Id) && Path.IsPathRooted(mount) && !mount.Contains('\0')
                && f.LocalPath == _paths.OnDemandStoreOf(f.Id)
                && f.Removing is null or SyncFolder.RemovingKeeping or SyncFolder.RemovingDiscarding);
        }
    }

    /// <summary>
    /// The store of a folder with files on demand, made once for it and kept while the folder is. An engine that
    /// starts over it gives its own record of the folder's content (<paramref name="content"/>), which the store tells
    /// of what is fetched from then on.
    /// </summary>
    private OnDemandStore StoreFor(SyncFolder folder, Integrity.ContentRecords? content = null)
    {
        lock (_lock)
        {
            if (!_stores.TryGetValue(folder.Id, out var store))
            {
                var rules = RulesOf(folder);
                OnDemandStore? made = null;
                store = made = new OnDemandStore(folder.LocalPath, _loggerFactory.CreateLogger<OnDemandStore>(), content ?? _content.GetValueOrDefault(folder.Id))
                {
                    IsExcluded = rules is null ? null : rules.IsExcluded,
                    CheckMove = (move, token) => CheckMove(folder, made!, rules, move, token),
                    LimitDownloads = () => _settings.CacheGiB > 0,
                    WritingNamedAfter = WritingNamedAfter,
                };
                made.UploadHeld += OnUploadHeldForWriters;
                _stores[folder.Id] = store;
            }
            else if (content is not null)
            {
                store.ContentWitness = content;
            }

            return store;
        }
    }

    /// <summary>How long an upload waits for a program writing the file before the folder names it (<see cref="OnDemandStore.WritingNamedAfter"/>; tests: their own).</summary>
    internal TimeSpan WritingNamedAfter { get; set; } = OnDemandStore.UsualWritingNamedAfter;

    /// <summary>An upload waits for a program writing the file: the folder's card names it once it has waited a while.</summary>
    private void OnUploadHeldForWriters() =>
        _ = Task.Delay(WritingNamedAfter + TimeSpan.FromSeconds(1), _stopping.Token).ContinueWith(
            _ => OnChanged(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);

    /// <summary>How many files of a folder wait for the program writing them, long enough to be named. Under <see cref="_lock"/>.</summary>
    private int WaitingForWritersCount(int folderId) => _stores.TryGetValue(folderId, out var store) ? store.WaitingForWriters().Count : 0;

    /// <summary>
    /// "Upload now": the files of a folder with files on demand whose upload waits for the program writing them go up as
    /// they are, and again whenever they change, until the program closes them (see <see cref="OnDemandStore.UploadWhileOpen"/>).
    /// </summary>
    public void UploadWhileOpen(int folderId)
    {
        OnDemandStore? store;
        lock (_lock)
        {
            _stores.TryGetValue(folderId, out store);
        }

        if (store is null || store.UploadWhileOpen() == 0)
        {
            throw new ServiceException("No file of this folder waits for a program to close it now.");
        }

        _logger.LogInformation("Files a program has open for writing are uploaded as they are, on the user's word");
        OnChanged();
    }

    /// <summary>What the folder says of files whose upload waits for the program that writes them; null if none has waited long. Under <see cref="_lock"/>.</summary>
    private string? WaitingForWritersIn(int folderId) =>
        _stores.TryGetValue(folderId, out var store) && store.WaitingForWriters() is { Count: > 0 } waiting
            ? waiting.Count == 1
                ? $"A file here is not synced yet: {waiting[0]} is open for writing in a program, and goes up once the program closes it, or now with Upload now."
                : $"{(waiting.Count >= 100 ? "100 or more" : waiting.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))} files here are not synced yet, {waiting[0]} among them: programs have them open for writing, and each goes up once closed, or now with Upload now."
            : null;

    private OnDemandInfo? OnDemandInfoOf(SyncFolder folder)
    {
        if (!folder.OnDemand)
        {
            return null;
        }

        if (!_mounts.TryGetValue(folder.Id, out var keeper))
        {
            // Mounted once its account is signed in. While it is not to be (signed out, another account signed in,
            // being removed) it is not "being mounted": it said so for as long as that lasted.
            return new OnDemandInfo(_backend is null || _otherAccount is not null || folder.Removing is not null ? MountState.Stopped : MountState.Starting);
        }

        return new OnDemandInfo(
            keeper.Status switch
            {
                MountStatus.Mounted => MountState.Mounted,
                MountStatus.Ejected => MountState.Ejected,
                MountStatus.Failed => MountState.Failed,
                MountStatus.Stopped => MountState.Stopped,
                _ => MountState.Starting,
            },
            keeper.Problem);
    }

    private IReadOnlyList<HeldProgramInfo>? HeldProgramsInfo()
    {
        if (_brake is not { } brake)
        {
            return null;
        }

        var held = brake.Snapshot(ServiceState.ListedAtMost);

        return held.Count == 0 ? null : [.. held.Select(h => new HeldProgramInfo(h.Program, h.Folders[0], h.Opened, h.SinceUtc, h.Key, h.Executable, h.CanRemember, h.Folders))];
    }

    /// <summary>
    /// How the mount of each folder with files on demand is doing (<see cref="Methods.MountsInfo"/>): for finding out how
    /// they hold up under load, not for everyday use.
    /// </summary>
    public IReadOnlyList<MountReport> MountsReport()
    {
        KeyValuePair<int, MountKeeper>[] keepers;
        lock (_lock)
        {
            keepers = [.. _mounts];
        }

        return [.. keepers.OrderBy(k => k.Key).Select(k => k.Value.Report(k.Key))];
    }

    /// <summary>
    /// The folders with files on demand are shown from when their account's session is taken into use (signed in, or
    /// kept from before at the start) until it ends, whether or not they sync just then: started without a connection,
    /// paused, or waiting for a clock to be set, a folder still lists everything in it and opens what was downloaded.
    /// What is on the Drive only is refused meanwhile, with the reason (the store has no engine to fetch it). Called
    /// holding <see cref="_changes"/>, with the session in <see cref="_backend"/>.
    /// </summary>
    /// <remarks>
    /// They were mounted by the start of their engine only. That needs Proton's answer, so a computer started without
    /// a connection showed an empty folder, the files kept on it for exactly that out of reach; so did a folder paused
    /// before the start (one paused later stayed mounted).
    /// </remarks>
    private void QueueMountsOfSession()
    {
        foreach (var folder in _folders.Folders.Where(f => f is { OnDemand: true, Removing: null }))
        {
            QueueMount(folder);
        }
    }

    // Capture the session before queueing work. Sign-out, account changes and folder removal
    // all hold _changes. A request that outlives its session cannot register a new keeper.
    private void QueueMount(SyncFolder folder)
    {
        var session = _backend;
        _ = Task.Run(async () =>
        {
            try
            {
                // As an engine looks before it starts: a store that is no longer the folder that was set up is not
                // shown either. Looked at here, on no lock (it is the disk's time).
                if (!new LinuxRootInspector().IsInPlace(folder.Root))
                {
                    return;
                }

                if (await MountForSessionAsync(folder.Id, session, _stopping.Token).ConfigureAwait(false) is { } keeper)
                {
                    await keeper.EnsureAsync(_stopping.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private async Task<MountKeeper?> MountForSessionAsync(int folderId, Backend.IDriveBackend? session, CancellationToken cancellationToken)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_lock)
            {
                // Whose session it is, not whether Proton has answered it yet: see QueueMountsOfSession.
                if (session is null || _backend != session || _otherAccount is not null
                    || _folders.AccountId != session.AccountId || _stopping.IsCancellationRequested
                    || _folders.Folders.FirstOrDefault(f => f.Id == folderId) is not { OnDemand: true, Removing: null } folder)
                {
                    return null;
                }

                if (_mounts.TryGetValue(folder.Id, out var existing))
                {
                    return existing;
                }

                var shown = folder.MountPath!;
                var brake = _brake ??= new ProgramBrake(() => _settings.AllowedPrograms, () => _settings.BlockedPrograms, OnChanged);
                var keeper = new MountKeeper(
                    StoreFor(folder),
                    shown,
                    _loggerFactory.CreateLogger<MountKeeper>(),
                    (open, ct) => brake.RefuseAsync(open, shown, ct),
                    (open, refusal) => OnFileOpened(shown, open, refusal),
                    OnChanged,
                    MountHelperPath)
                {
                    OpenVideo = (open, inode, ct) => OpenMountedVideoAsync(session, folder, open, inode, ct),
                    StreamLimit = StreamLimit,
                    TooSlow = () => MountedVideo.TooSlow(StreamLimit, _settings.DownloadKiB),
                };
                keeper.Failed += (open, why) => OnFetchFailed(shown, open, why);
                _mounts[folder.Id] = keeper;

                return keeper;
            }
        }
        finally
        {
            _changes.Release();
        }
    }

    /// <summary>The last files that could not be opened, newest first, for the app to say on the desktop.</summary>
    private readonly List<OpenFailureInfo> _openFailures = [];

    /// <summary>
    /// The last renames, moves and links refused in folders with files on demand, newest first, for the app to say on
    /// the desktop: the program that made one was told only "permission denied". Guarded by <see cref="_lock"/>.
    /// </summary>
    private readonly List<RefusedMoveInfo> _refusedMoves = [];

    private void RefusedMove(SyncFolder folder, MoveCheck move, string why)
    {
        _logger.LogInformation("A {What} in a folder with files on demand was refused", move.Link ? "hard link" : "rename");
        if (folder.MountPath is not { } shown)
        {
            return;
        }

        lock (_lock)
        {
            var at = DateTime.UtcNow;
            var path = Path.Combine(shown, move.From);
            // A retry is automatic for moves from Drive. Avoid a new desktop notice every sync pass.
            if (move.FromDrive && _refusedMoves.Any(r => r.Path == path && r.Why == why && at - r.AtUtc < TimeSpan.FromMinutes(10)))
            {
                return;
            }

            // Each later than the last, so that the app can tell one it has said from one it has not.
            if (_refusedMoves.Count > 0 && at <= _refusedMoves[0].AtUtc)
            {
                at = _refusedMoves[0].AtUtc.AddTicks(1);
            }

            _refusedMoves.Insert(0, new RefusedMoveInfo(path, why, move.Link, at));
            if (_refusedMoves.Count > 5)
            {
                _refusedMoves.RemoveAt(_refusedMoves.Count - 1);
            }
        }

        OnChanged();
    }

    private void OnFetchFailed(string shown, MountOpen open, string why) => _ = RecordFetchFailureAsync(shown, open, why);

    /// <summary>
    /// Notes a file a program could not open, and why, for the window and the desktop. A file held (it is refused, as
    /// in a folder synced in full) is said to be held, and why: it was only "could not be downloaded". Looked up within
    /// <see cref="PathLookupLimit"/>; past it, or failing, the words the fetch gave stay.
    /// </summary>
    private async Task RecordFetchFailureAsync(string shown, MountOpen open, string why)
    {
        var account = _backend;
        if (account is null)
        {
            return;
        }

        if (why == OnDemandMount.WhyFailed(Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemErrorCode.Offline))
        {
            why = NotSyncingWhy(shown);
        }

        try
        {
            if (await HeldWhyAsync(shown, open.Path).ConfigureAwait(false) is { } held)
            {
                why = held;
            }
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or IOException or ServiceException)
        {
            _logger.LogInformation("Whether a file that did not open is held could not be told ({ExceptionType})", ex.GetType().Name);
        }

        lock (_lock)
        {
            // A lookup started before sign-out must not put a private path back into the next session.
            if (_backend != account)
            {
                return;
            }

            _openFailures.Insert(0, new OpenFailureInfo(Path.Combine(shown, open.Path), why, DateTime.UtcNow));
            if (_openFailures.Count > 5)
            {
                _openFailures.RemoveAt(_openFailures.Count - 1);
            }
        }

        OnChanged();
    }

    /// <summary>
    /// Why a file on the Drive only could not be fetched when its folder's store had no engine to fetch it, said after
    /// "It is on your Drive only, and": the cause, as the service knows it. (It said "its folder is paused, or not
    /// syncing just now" for each, also when Proton could not be reached, which left the user to guess.)
    /// </summary>
    internal string NotSyncingWhy(string shown)
    {
        lock (_lock)
        {
            var folder = _folders.Folders.FirstOrDefault(f => f.OnDemand && string.Equals(f.MountPath, shown, StringComparison.Ordinal));
            if (folder is { Paused: true })
            {
                return "its folder is paused. It opens once you resume syncing the folder.";
            }

            if (_backend is { } backend && (!_backendReady || backend.ConnectionProblem is not null))
            {
                return "DA Drive cannot reach Proton just now. It opens once the connection is back.";
            }

            if (SyncWaits)
            {
                return "syncing is on hold until you answer what DA Drive asks about in its window.";
            }

            if (folder is not null && _folderProblems.TryGetValue(folder.Id, out var problem))
            {
                return $"its folder is not syncing. {problem.Message}";
            }

            return "its folder is still starting to sync. Try again in a moment.";
        }
    }

    /// <summary>Why a file of a folder with files on demand did not open, if it is because it is held; null if it is not held.</summary>
    private async Task<string?> HeldWhyAsync(string shown, string relative)
    {
        SyncFolder? folder;
        Sync.FolderSync? engine;
        IReadOnlyList<Backend.HeldDriveItem> held;
        lock (_lock)
        {
            held = _heldItems?.Items ?? [];
            folder = _folders.Folders.FirstOrDefault(f => f.OnDemand && string.Equals(f.MountPath, shown, StringComparison.Ordinal));
            engine = folder is null ? null : _engines.GetValueOrDefault(folder.Id);
        }

        if (held.Count == 0 || folder is null || engine is null)
        {
            return null;
        }

        using var limit = new CancellationTokenSource(PathLookupLimit);
        var id = await engine.RemoteIdOfPathAsync(Path.Combine(folder.LocalPath, relative), limit.Token).WaitAsync(limit.Token).ConfigureAwait(false);

        return held.FirstOrDefault(h => h.Id == id) is { } item ? HeldOpenWhy(item.Reason) : null;
    }

    /// <summary>Why a held file did not open, said after "It is on your Drive only, and".</summary>
    internal static string HeldOpenWhy(string reason) => HeldCode(reason) switch
    {
        "rolled-back" when Backend.ProtonAccount.HeldDriveItems.IsEarlierVersion(reason) =>
            "it is held: an earlier version of it was put back as the current one, so nothing of it was given to the program. If you did that yourself, say so on the Account page (\"I put it back\"); if not, leave it held.",
        "rolled-back" when reason.Contains("signed details are gone", StringComparison.Ordinal) =>
            "it is held because its signed details are missing or unreadable. DA Drive cannot tell which version this is. Leave it held.",
        "rolled-back" => "it is held because its name on the Drive is older than one DA Drive has already seen. Leave it held.",
        "unverified" => "it is held because its signature could not be verified. Nothing was given to the program. See the Account page for details.",
        _ => "it is held: it could not be decrypted, so nothing of it was given to the program.",
    };

    private IReadOnlyList<OpenFailureInfo>? OpenFailuresInfo() => _openFailures.Count == 0 ? null : [.. _openFailures];

    private IReadOnlyList<RefusedMoveInfo>? RefusedMovesInfo() => _refusedMoves.Count == 0 ? null : [.. _refusedMoves];

    private void OnFileOpened(string shown, MountOpen open, string? refusal)
    {
        if (refusal is not null)
        {
            _logger.LogInformation("A program's open of a file on the Drive only was refused ({Why})", refusal);

            return;
        }

        FailedThumbnails.Forget(Path.Combine(shown, open.Path));
    }

    /// <summary>The user's "Mount again", for a folder with files on demand ejected, or whose mount failed.</summary>
    public async Task MountAgainAsync(int folderId, CancellationToken cancellationToken)
    {
        var folder = _folders.Folders.SingleOrDefault(f => f.Id == folderId && f.OnDemand) ?? throw new ServiceException("No such folder with files on demand");
        if (folder.Removing is not null)
        {
            throw new ServiceException(RemovalPendingText);
        }

        var keeper = await MountForSessionAsync(folderId, _backend, cancellationToken).ConfigureAwait(false)
            ?? throw new ServiceException("Sign in to the account this folder belongs to before mounting it again.");
        await keeper.MountAgainAsync(cancellationToken).ConfigureAwait(false);
        OnChanged();
    }

    /// <summary>
    /// Unmounts every folder with files on demand and lets go of its mount, within a limit for each: the account is
    /// signed out, or changes. A folder that is synced again later is mounted again then.
    /// </summary>
    private async Task UnmountAllAsync()
    {
        MountKeeper[] keepers;
        lock (_lock)
        {
            keepers = [.. _mounts.Values];
            _mounts.Clear();
            _brake = null;
        }

        await Task.WhenAll(keepers.Select(async keeper =>
        {
            try
            {
                await keeper.DisposeAsync().AsTask().WaitAsync(OnDemandMount.StopLimit + OnDemandMount.StopLimit).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("A folder with files on demand was not unmounted in time");
            }
        })).ConfigureAwait(false);
    }

    /// <summary>Unmounts every folder with files on demand: DA Drive is quitting. Within a limit for each.</summary>
    private async Task StopMountsAsync()
    {
        MountKeeper[] keepers;
        lock (_lock)
        {
            keepers = [.. _mounts.Values];
        }

        await Task.WhenAll(keepers.Select(async keeper =>
        {
            try
            {
                await keeper.StopAsync().WaitAsync(OnDemandMount.StopLimit + OnDemandMount.StopLimit).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("A folder with files on demand was not unmounted in time");
            }
        })).ConfigureAwait(false);
    }

    /// <summary>
    /// The user's answer for a program the brake holds (by its key, or its name): for this run of it, or remembered by
    /// its program file where it can be (see <see cref="ProgramBrake"/>). A remembered answer is written to the settings
    /// first, and the program is answered only once it is: an answer that cannot be kept (the list is full, or the
    /// settings file cannot be written) is refused, and the program goes on waiting for one.
    /// </summary>
    public async Task AnswerProgramAsync(string program, bool allow, bool remember, CancellationToken cancellationToken)
    {
        var brake = _brake;
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (brake is null || _brake != brake || brake.Find(program) is not { } held)
            {
                throw new ServiceException("That program is not held.");
            }

            remember &= held.CanRemember;
            if (remember)
            {
                var file = held.Executable!;
                var (into, outOf) = allow ? (_settings.AllowedPrograms, _settings.BlockedPrograms) : (_settings.BlockedPrograms, _settings.AllowedPrograms);
                if (!into.Contains(file, StringComparer.Ordinal) && into.Count >= AppSettings.MostPrograms)
                {
                    throw new ServiceException(
                        $"DA Drive already remembers {AppSettings.MostPrograms} programs it {(allow ? "allows" : "blocks")}, as many as it keeps. " +
                        $"Forget some in Settings, or {(allow ? "allow" : "block")} \"{held.Program}\" this time only. It is still waiting for your answer.");
                }

                into = [.. into.Where(p => p != file), file];
                outOf = [.. outOf.Where(p => p != file)];
                var settings = (allow ? _settings with { AllowedPrograms = into, BlockedPrograms = outOf } : _settings with { BlockedPrograms = into, AllowedPrograms = outOf }).Validated();
                if (!(allow ? settings.AllowedPrograms : settings.BlockedPrograms).Contains(file, StringComparer.Ordinal))
                {
                    throw new ServiceException($"DA Drive cannot remember \"{held.Program}\" by its program file. Answer for this time only: it is still waiting.");
                }

                WriteSettings(settings, $"\"{held.Program}\" is still waiting for your answer.");
            }

            // Gone meanwhile (it ended, or its folder was unmounted): what was remembered stays, for its next run.
            brake.Answer(held.Key, allow, remember);
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>Forgets a program's remembered answer, allowed or blocked: it is asked about again.</summary>
    public async Task ForgetProgramAsync(string program, CancellationToken cancellationToken)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_settings.AllowedPrograms.Contains(program, StringComparer.Ordinal) && !_settings.BlockedPrograms.Contains(program, StringComparer.Ordinal))
            {
                throw new ServiceException("DA Drive does not remember an answer for that program.");
            }

            WriteSettings(
                _settings with { AllowedPrograms = [.. _settings.AllowedPrograms.Where(p => p != program)], BlockedPrograms = [.. _settings.BlockedPrograms.Where(p => p != program)] },
                "It is still remembered.");
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>Writes the settings and keeps them; if they cannot be written, says so (and what that leaves) and keeps the old ones. Under <see cref="_changes"/>.</summary>
    private void WriteSettings(AppSettings settings, string unchanged)
    {
        try
        {
            JsonFile.Write(_paths.SettingsFile, settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The settings could not be written: {ExceptionType}", ex.GetType().Name);

            throw new ServiceException($"DA Drive could not save your settings ({ex.Message}). {unchanged}");
        }

        _settings = settings;
    }

    // ---- Where items are shown ---------------------------------------------------------------------------------------

    /// <summary>The store path of a place on a mount, and its folder; null for a path on no mount.</summary>
    private (string Path, SyncFolder Folder)? StorePathOf(string shownPath)
    {
        SyncFolder? folder;
        lock (_lock)
        {
            folder = _folders.Folders.FirstOrDefault(f => f.MountPath is { } mount && (shownPath == mount || shownPath.StartsWith(mount + "/", StringComparison.Ordinal)));
        }

        if (folder is null)
        {
            return null;
        }

        var relative = shownPath == folder.MountPath ? string.Empty : shownPath[(folder.MountPath!.Length + 1)..];

        if (relative.Length == 0)
        {
            return (folder.LocalPath, folder);
        }

        return relative.Contains('\0') || relative.Split('/').Any(part => part is "" or "." or "..")
            ? null : (Path.Combine(folder.LocalPath, relative), folder);
    }

    /// <summary>Where a path of a store is shown; any other path as it is.</summary>
    private string ShownPathOf(string path)
    {
        lock (_lock)
        {
            foreach (var folder in _folders.Folders)
            {
                if (folder.MountPath is { } mount && (path == folder.LocalPath || path.StartsWith(folder.LocalPath + "/", StringComparison.Ordinal)))
                {
                    return path == folder.LocalPath ? mount : Path.Combine(mount, path[(folder.LocalPath.Length + 1)..]);
                }
            }
        }

        return path;
    }

    /// <summary>
    /// An item of a folder of a store, with where its content is (on the Drive only, here, kept) when that is asked for.
    /// From the state the listing read with the item: nothing is opened here. An item whose state could not be read
    /// says nothing of it, which is not what one with no state says (a file that is simply here).
    /// </summary>
    /// <remarks>
    /// Where a file's content is, as it is now: a file marked to be kept is "kept" once it is here, and on the Drive only
    /// until then. It said "kept" from the moment it was marked, so a file whose download had not come yet, or had failed,
    /// was marked as kept, and refused when opened without a connection (review of 16 December, A2).
    /// </remarks>
    private static ItemStateInfo WithAvailability(ItemStateInfo item, FolderEntries.Entry entry, bool availability) =>
        availability && entry.OnDemand is { } state
            ? item with
            {
                Availability = entry.IsDirectory ? (state.Keep ? "kept" : null) : state.IsPlaceholder ? "away" : state.Keep ? "kept" : "here",
                Keep = state.Keep,
            }
            : item;

    // ---- Adding ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Adds a Drive folder as a folder with files on demand, shown at <paramref name="shownPath"/> (an empty folder, or none
    /// yet). Its store is made new and empty: nothing is compared or adopted, and nothing goes up at first.
    /// </summary>
    public async Task<FolderInfo> AddOnDemandFolderAsync(string shownPath, string remoteFolderId, string remoteFolderName, CancellationToken cancellationToken, string? exclusions = null)
    {
        if (remoteFolderId == Methods.Computers) throw new ServiceException("Choose a folder inside a computer.");
        exclusions = FolderRules.Normalize(exclusions);
        ThrowIfOtherAccount();
        if (_laterListUnavailable)
        {
            throw new ServiceException(LaterFoldersUnavailable);
        }

        if (MountTable.FindFuse3() is null)
        {
            throw new ServiceException("Folders with files on demand need fusermount3: install your distribution's fuse3 package first.");
        }

        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_foldersUnreadable)
            {
                throw new ServiceException("The list of sync folders could not be read, and adding one would write over it. Restart DA Drive to try reading it again.");
            }

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(DriveChecksLimit);
            var shown = Path.TrimEndingDirectorySeparator(Path.GetFullPath(shownPath));
            var problem = await Task.Run(() => CheckNewShownPlace(shown, remoteFolderId), CancellationToken.None).WaitAsync(LocalCheckLimit, cancellationToken).ConfigureAwait(false)
                ?? await CheckDriveFolderOverlapAsync(remoteFolderId, budget.Token).ConfigureAwait(false)
                ?? await EncryptedProblemOfPlainAddAsync(remoteFolderId, budget.Token).ConfigureAwait(false);
            if (problem is not null)
            {
                throw new ServiceException(problem);
            }

            try
            {
                await Browser().AncestryAsync(remoteFolderId, budget.Token).WaitAsync(BrowserCallLimit, budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ServiceException("The Drive did not answer in time. Try again.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new ServiceException("The Drive folder could not be found");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var id = FirstUnusedFolderId(_folders.NextId);
            var store = _paths.OnDemandStoreOf(id);
            if (MakeStore(store, out var root) is { } storeProblem)
            {
                throw new ServiceException(storeProblem);
            }

            var folder = new SyncFolder(id, store, root.FolderId, remoteFolderId, remoteFolderName, LocalFileSystemId: root.FileSystemId, MountPath: shown, Exclusions: exclusions, ComputerShare: ComputerShare(remoteFolderId), ComputerRoot: ComputerRoot(remoteFolderId));
            SaveFolders(_folders with { NextId = id + 1, Folders = [.. _folders.Folders, folder], AccountId = _backend!.AccountId, AccountName = _backend.AccountName });
            _foldersNotice = null;
            StartRecordsForNewFolder(folder);

            return await StartNewFolderAsync(folder, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _changes.Release();
        }
    }

    /// <summary>Why a place cannot show a folder with files on demand, if it cannot.</summary>
    private string? CheckNewShownPlace(string shown, string remoteFolderId)
    {
        if (_backend is null)
        {
            return "Sign in first";
        }

        if (!_backendReady)
        {
            return "Not connected to the Drive yet";
        }

        if (!Path.IsPathRooted(shown))
        {
            return "Choose a place for the folder";
        }

        if (File.Exists(shown) || (Directory.Exists(shown) && new DirectoryInfo(shown).LinkTarget is not null))
        {
            return "That is not a folder. Choose an empty folder, or a name for a new one.";
        }

        if (Directory.Exists(shown) && Directory.EnumerateFileSystemEntries(shown).Any())
        {
            return "That folder is not empty. A folder with files on demand is shown in an empty folder, or in a new one.";
        }

        if (MountTable.TypeAt(shown) is not null)
        {
            return "Something is mounted there already.";
        }

        var home = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        string[] systemFolders = ["/", "/bin", "/boot", "/dev", "/etc", "/lib", "/lib64", "/opt", "/proc", "/root", "/run", "/sbin", "/srv", "/sys", "/tmp", "/usr", "/var", home];
        if (systemFolders.Contains(shown, StringComparer.Ordinal))
        {
            return "Choose a folder of your own, inside your home folder for example.";
        }

        foreach (var own in (string[])[_paths.DataDirectory, _paths.ConfigDirectory, _paths.LogDirectory, _paths.RuntimeDirectory])
        {
            if (IsSameOrInside(shown, own) || IsSameOrInside(own, shown))
            {
                return "That place is, holds or is inside one of DA Drive's own folders.";
            }
        }

        if (shown.Split('/').Any(part => part is ".Trash" || part.StartsWith(".Trash-", StringComparison.Ordinal)))
        {
            return "A folder cannot be shown in the Trash.";
        }

        foreach (var other in _folders.Folders)
        {
            foreach (var place in (string?[])[other.LocalPath, other.MountPath])
            {
                if (place is not null && (IsSameOrInside(shown, place) || IsSameOrInside(place, shown)))
                {
                    return $"That place overlaps a folder already synced ({other.ShownPath}).";
                }
            }

            if (other.RemoteFolderId == remoteFolderId)
            {
                return $"That Drive folder is already synced with {other.ShownPath}.";
            }
        }

        // As for a folder synced in full: not where a copy of a folder as it was is being made. The folder the copy
        // will be named as is not there until it ends, and so could be chosen as a new place to show a folder at.
        return CopyBeingMadeAt(shown);

        static bool IsSameOrInside(string path, string folder) =>
            path == folder || path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + "/", StringComparison.Ordinal);
    }

    /// <summary>Makes a folder's store, new and empty, open to the user only, on a file system DA Drive syncs.</summary>
    private string? MakeStore(string store, out SyncRootIdentity root)
    {
        root = new SyncRootIdentity(store, 0);
        try
        {
            if (Directory.Exists(store) && Directory.EnumerateFileSystemEntries(store).Any())
            {
                return "DA Drive's own folder for it is not empty. Try again.";
            }

            Directory.CreateDirectory(store, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(Path.GetDirectoryName(store)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "DA Drive's own folder for it could not be made.";
        }

        var volume = new LinuxVolumeInfoProvider(_loggerFactory.CreateLogger<LinuxVolumeInfoProvider>());
        if (!volume.IsNtfsFileSystem(store))
        {
            return $"DA Drive's own folder ({_paths.DataDirectory}) is on a file system it does not sync (ext4 and btrfs are), so it cannot keep a folder with files on demand.";
        }

        return LinuxRootInspector.TryIdentify(store, out root) ? null : "DA Drive's own folder for it could not be read.";
    }

    // ---- Removing ----------------------------------------------------------------------------------------------------

    /// <summary>Said on the card of a folder with files on demand whose removal began and has not ended.</summary>
    internal const string RemovalPendingText = "Removing this folder did not finish, so it is not synced. Nothing on your Drive has changed. Choose \"Stop syncing\" again to finish removing it.";

    /// <summary>How long a request waits for a store to be taken apart; past it the work goes on, and the folder leaves the list when it is done.</summary>
    internal TimeSpan StoreRemovalLimit { get; set; } = TimeSpan.FromMinutes(2);

    internal Action<CancellationToken>? BeforeRemovalSurvey { get; set; }

    // Only surveys whose callers timed out need tracking. A disk call may outlive cancellation.
    private readonly Dictionary<int, Task> _surveys = [];

    private Func<string, bool, bool>? ExclusionsOf(SyncFolder folder) =>
        RulesOf(folder) is { } rules ? rules.IsExcluded : null;

    /// <summary>
    /// What of a folder with files on demand is out of sync when it is taken apart: by its rules, or by a name the
    /// engine leaves out (a file renamed "x.tmp" keeps the state it had as "x", which says it is as synced).
    /// </summary>
    private Func<string, bool, bool> LeftOutOf(SyncFolder folder)
    {
        var rules = ExclusionsOf(folder);

        return (path, isFolder) => NeverSynced.IsUsersLeftOutAt(path, isFolder) || rules?.Invoke(path, isFolder) == true;
    }

    /// <summary>
    /// A rename, move or link in a folder with files on demand, asked about by its mount before it is made (see
    /// <see cref="OnDemandStore.CheckMove"/>). What takes an item out of sync goes only if all of its content is here;
    /// a second name (hard link) for a synced file is never one outside sync. A refusal is said to the user, with why:
    /// the program that asked is only told "permission denied".
    /// </summary>
    /// <remarks>
    /// Review of 16 December: every item was refused, its content here or not, where in a folder synced in full the same
    /// rename takes the item out of sync (its Drive copy goes to the Drive's trash) and keeps it on this computer. That
    /// is what an excluded name is for, and what editors do with backups (`file~`). A file on the Drive only is what
    /// cannot leave: out of sync it could no longer be fetched, and its content would be in the Drive's trash only.
    /// </remarks>
    private void CheckMove(SyncFolder folder, OnDemandStore store, FolderRules? rules, MoveCheck move, CancellationToken token)
    {
        try
        {
            if (move.Leaving)
            {
                if (move.Link)
                {
                    throw new UnauthorizedAccessException(move.To is null
                        ? "It was to have a second name (a hard link) that is not valid text (UTF-8), which sync leaves out. Copy the file instead."
                        : NeverSynced.IsLeftOutByTheEngineAt(move.To, move.Directory)
                        ? $"It was to have a second name (a hard link), \"{move.To}\", that is a temporary file's name, which sync leaves out. Copy the file instead."
                        : $"It was to have a second name (a hard link), \"{move.To}\", that your rules leave out of sync. Copy the file instead.");
                }

                CheckAllHere(folder, store, rules, move.From, token);
            }
            else if (move.Directory && move.To is { } to && rules is { HasPathRules: true })
            {
                CheckMovedTree(folder, store, rules, move.From, to, token);
            }
        }
        catch (NotHereException ex)
        {
            RefusedMove(folder, move, NotHereWhy(move, ex));
            throw;
        }
        catch (UnauthorizedAccessException ex)
        {
            RefusedMove(folder, move, ex.Message);
            throw;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            RefusedMove(folder, move, (move.Leaving ? LeavingWhere(move) : "It was to be moved where your rules may leave part of it out of sync")
                + $", and DA Drive could not check{(ex is OperationCanceledException ? " in time" : string.Empty)} that all of it is on this computer. "
                + "Try again, or download it first (Keep on this computer).");
            throw;
        }
    }

    /// <summary>What is on the Drive only, below the store: <see cref="Item"/>, where it would go out of sync at <see cref="At"/>.</summary>
    private sealed class NotHereException(string item, string? at) : UnauthorizedAccessException("Its content is on the Drive only")
    {
        public string Item { get; } = item;

        public string? At { get; } = at;
    }

    private static string LeavingWhere(MoveCheck move) => move.To is null
        ? "Its new name is not valid text (UTF-8), which sync leaves out"
        : NeverSynced.IsLeftOutByTheEngineAt(move.To, move.Directory)
        ? $"\"{move.To}\" is a temporary file's name, which sync leaves out"
        : $"Your rules leave \"{move.To}\" out of sync";

    private static string NotHereWhy(MoveCheck move, NotHereException found)
    {
        if (move.FromDrive)
        {
            return $"The folder moved on Drive. Your rules exclude \"{found.At}\" at its new location. "
                + $"Choose Keep on this computer for \"{found.Item}\" at its old location. DA Drive will retry the move.";
        }

        var where = move.Leaving ? LeavingWhere(move) : $"At its new place, your rules leave \"{found.At}\" out of sync";
        var what = found.Item == move.From ? "it is on your Drive only"
            : $"\"{Path.GetRelativePath(move.From, found.Item)}\" in it is on your Drive only";
        var fix = move.Leaving && move.To is null ? "choose a name that is valid text"
            : move.Leaving && NeverSynced.IsLeftOutByTheEngineAt(move.To!, move.Directory) ? "choose a name that is not a temporary file's"
            : "change your rules";
        return $"{where}, and {what}: out of sync, it could no longer be downloaded. Download it first (open it, or choose Keep on this computer), or {fix}.";
    }

    /// <summary>
    /// Checks that all the content of what is at <paramref name="path"/> (below the store) is here, and keeps it here
    /// while it leaves sync (<see cref="OnDemandStore.KeepForLeaving"/>). What is out of sync already (excluded where it
    /// is, or under a name that is not valid text) is passed over: leaving changes nothing for it.
    /// </summary>
    /// <exception cref="NotHereException">A file of it is on the Drive only.</exception>
    private static void CheckAllHere(SyncFolder folder, OnDemandStore store, FolderRules? rules, string path, CancellationToken token, string? at = null)
    {
        var parentPath = Path.GetDirectoryName(path) ?? string.Empty;
        using var parent = OpenInStore(folder.LocalPath, Path.Combine(folder.LocalPath, parentPath), folder);
        var device = LinuxFs.StatRaw(parent).Device;
        Check(parent, Path.GetFileName(path), path, 0);

        void Check(SafeFd directory, string name, string relative, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (!LinuxFs.TryDescribeAt(directory.Value, name, out var item, idOnlyOnDevice: device) || item.Kind == NodeKind.Other) return;
            if (item.Device != device || item.MountRoot) throw new StoreNotOwnException();
            if (depth > 0 && (rules?.IsExcluded(relative, item.Kind == NodeKind.Directory) == true || NeverSynced.IsUsersLeftOutAt(relative, item.Kind == NodeKind.Directory))) return;
            if (item.Kind == NodeKind.File)
            {
                using var file = LinuxFs.Open(directory.Value, name, Libc.O_RDONLY | Libc.O_NOFOLLOW | Libc.O_NONBLOCK | Libc.O_NOCTTY, "open");
                var actual = LinuxFs.Describe(file);
                if (actual.Id != item.Id || actual.Device != device) throw new StoreNotOwnException();
                if (!store.KeepForLeaving(file, actual.Id)) throw new NotHereException(relative, at);
                return;
            }

            if (depth >= 128) throw new IOException("Folder too deep to check before moving");
            using var child = LinuxFs.OpenDirectory(directory.Value, name);
            var opened = LinuxFs.Describe(child);
            if (opened.Id != item.Id || opened.Device != device || opened.MountRoot) throw new StoreNotOwnException();
            LinuxFs.VisitNames(child, inner => Check(child, inner, Path.Combine(relative, inner), depth + 1), null, token);
        }
    }

    // A rename between two included folders can still put a child under an anchored rule: that child leaves sync, and
    // must be all here. Called only for folder moves with path-dependent rules, on a worker with a deadline.
    private static void CheckMovedTree(SyncFolder folder, OnDemandStore store, FolderRules rules, string from, string to, CancellationToken token)
    {
        using var root = OpenInStore(folder.LocalPath, Path.Combine(folder.LocalPath, from), folder);
        var device = LinuxFs.StatRaw(root).Device;
        Visit(root, from, to, 0);

        void Visit(SafeFd parent, string oldPath, string newPath, int depth)
        {
            if (depth >= 128) throw new IOException("Folder too deep to check before moving");
            LinuxFs.VisitNames(parent, name =>
            {
                if (!LinuxFs.TryDescribeAt(parent.Value, name, out var item, idOnlyOnDevice: device)) return;
                if (item.Device != device || item.MountRoot) throw new StoreNotOwnException();
                var directory = item.Kind == NodeKind.Directory;
                var oldChild = Path.Combine(oldPath, name);
                // Both parents are included. No need to evaluate their rules again.
                if (rules.Of(oldChild, directory) is not null) return;
                var newChild = Path.Combine(newPath, name);
                if (rules.Of(newChild, directory) is not null)
                {
                    // It leaves sync there, with all below it.
                    CheckAllHere(folder, store, rules, oldChild, token, at: newChild);
                    return;
                }
                if (!directory) return;
                using var child = LinuxFs.OpenDirectory(parent.Value, name);
                var actual = LinuxFs.Describe(child);
                if (actual.Id != item.Id || actual.Device != device || actual.MountRoot) throw new StoreNotOwnException();
                Visit(child, oldChild, newChild, depth + 1);
            // A name that is not valid text is never synced, nor is anything below it: the rules say nothing of it, and
            // it is passed over. It made the whole move fail (review of 16 December).
            }, null, token);
        }
    }

    private async Task<StoreRemoval.Found> SurveyStoreAsync(SyncFolder folder)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        var token = limit.Token;
        var reading = Task.Run(() =>
        {
            BeforeRemovalSurvey?.Invoke(token);
            token.ThrowIfCancellationRequested();

            return StoreRemoval.Survey(folder.LocalPath, token, LeftOutOf(folder));
        }, token);
        try
        {
            return await reading.WaitAsync(StoreRemovalLimit).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            limit.Cancel();
            lock (_lock)
            {
                _surveys[folder.Id] = reading;
            }

            _ = reading.ContinueWith(done =>
            {
                _ = done.Exception;
                lock (_lock)
                {
                    if (_surveys.GetValueOrDefault(folder.Id) == done)
                    {
                        _surveys.Remove(folder.Id);
                    }
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    /// <summary>For tests: called with a file's name once it is kept where the folder was shown.</summary>
    internal Action<string>? AfterKeepingOnRemoval { get; set; }

    /// <summary>For tests: called with an item's name once it is deleted with a store.</summary>
    internal Action<string>? AfterDeletingOnRemoval { get; set; }

    /// <summary>Stores still being taken apart after the request that began it stopped waiting, by folder. Under the lock.</summary>
    private readonly Dictionary<int, Task> _removals = [];

    /// <summary>
    /// After a folder with files on demand stopped syncing and is to go: unmounted, what was downloaded kept at the place
    /// it was shown as ordinary files (when asked), and its store and records deleted. Nothing on the Drive changes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Everything that can refuse does so before anything is moved or deleted (still mounted, the store not the one
    /// that was set up, something mounted inside it, the place occupied), and the folder then stays as it was. Only
    /// then is the removal written down on the folder (<see cref="SyncFolder.Removing"/>) and the store taken apart.
    /// From that point the folder is never synced again: a store taken apart halfway looks like files the user deleted,
    /// and the engine would delete them on the Drive. A removal that is cut off is finished by doing it again, which
    /// DA Drive does at its next start, and the user can do at any time. (It was not written down: a failure or a
    /// stop between the first file moved and the list saved left the folder on the list with part of its store gone,
    /// to be synced at the next start. Review of 12 December.)
    /// </para>
    /// <para>
    /// With <paramref name="keepFetched"/> false, what was downloaded is deleted with the store, but not what was
    /// changed or made here and is not known to have reached the Drive: that is kept where the folder was shown, as
    /// it is the only copy.
    /// </para>
    /// </remarks>
    private async Task LetGoOfOnDemandAsync(SyncFolder folder, bool keepFetched, bool detached = false)
    {
        lock (_lock)
        {
            if (_surveys.GetValueOrDefault(folder.Id) is { IsCompleted: false })
            {
                throw new ServiceException("DA Drive is still waiting for the earlier check of this folder to stop. Try removing it again in a moment.");
            }

            if (_removals.TryGetValue(folder.Id, out var earlier) && !earlier.IsCompleted)
            {
                throw new ServiceException("The folder is still being removed, which takes a while for a large one. It leaves the list when that is done.");
            }

            _removals.Remove(folder.Id);
        }

        MountKeeper? keeper;
        lock (_lock)
        {
            _mounts.Remove(folder.Id, out keeper);
            _stores.Remove(folder.Id);
        }

        if (keeper is not null)
        {
            await keeper.DisposeAsync().ConfigureAwait(false);
        }

        var shown = folder.MountPath!;
        if (MountTable.TypeAt(shown) is not null)
        {
            throw new ServiceException("The folder is still mounted, and is kept until it can be unmounted. Close what uses it and try again.");
        }

        var store = folder.LocalPath;
        var top = Path.GetDirectoryName(_paths.OnDemandStoreOf(folder.Id))!;
        var begun = folder.Removing is not null;
        var there = new DirectoryInfo(store);
        if (!there.Exists && there.LinkTarget is null && !File.Exists(store))
        {
            // Nothing is where the store was. A removal that had begun got as far as deleting it: what is left of its
            // folder goes too. One that had not: there is nothing to keep or delete, and the folder is only forgotten
            // (its folder goes if it is empty; anything put there since is left alone).
            if (begun)
            {
                await TakeApartAsync(folder.Id, keepFetched, () =>
                {
                    StoreRemoval.Delete(top, AfterDeletingOnRemoval, _stopping.Token);

                    return 0;
                }).ConfigureAwait(false);
            }
            else
            {
                try
                {
                    Directory.Delete(top);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }

                _logger.LogWarning("The store of a removed folder with files on demand was not there; the folder was only taken off the list");
            }

            return;
        }

        if (there.LinkTarget is not null || !new LinuxRootInspector().IsInPlace(folder.Root))
        {
            throw new ServiceException($"The store is no longer the folder that was set up. Nothing has been moved or deleted. If what is there now ({store}) is not needed, move it away and remove the folder again.");
        }

        StoreRemoval.Found found;
        try
        {
            found = await SurveyStoreAsync(folder).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is StoreNotOwnException)
        {
            throw new ServiceException($"Something is mounted inside DA Drive's own folder for this folder ({store}). Nothing has been moved or deleted. Unmount it and remove the folder again.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            throw new ServiceException("DA Drive's own folder for this folder could not be read. Nothing has been moved or deleted. Try again.");
        }

        // An older mount could move an online-only file out of sync. Do not lose the
        // only local reference to it. An interrupted removal cannot be mounted again.
        if (!begun && found.ExcludedPlaceholder is { } stranded)
        {
            throw new ServiceException($"An online-only file is excluded from sync ({stranded}). Nothing was moved or deleted. Choose Mount again, move the file back to its original location and check the copy on your Drive before removing this folder.");
        }

        if (found.Unnamed > 0)
        {
            throw new ServiceException($"The folder holds {found.Unnamed:N0} {(found.Unnamed == 1 ? "item whose name is" : "items whose names are")} not text, which DA Drive can neither keep nor delete by name. Nothing has been moved or deleted. Rename {(found.Unnamed == 1 ? "it" : "them")} where the folder is shown (Mount again), then remove the folder again.");
        }

        // What was downloaded is kept when asked; what never reached the Drive is kept either way. Not asked, each
        // download is read before it is deleted, and one that is not what the Drive has is kept (its size and time were
        // put back after an edit, which the survey cannot tell: see SyncedContent): the place it would go is made ready
        // whenever anything was downloaded.
        var keeps = keepFetched || found.Unsynced > 0 || found.Here > 0 || found.EmptyFolders > 0;
        if (keeps)
        {
            try
            {
                await Task.Run(() => PrepareKeptPlace(shown, mayHoldKept: begun)).WaitAsync(StoreRemovalLimit).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is MountException or IOException or UnauthorizedAccessException or TimeoutException)
            {
                throw new ServiceException(keepFetched
                    ? "The downloaded files could not be kept where the folder was shown. The store has been kept. Check that the destination is an empty, writable folder and try again."
                    : found.Unsynced > 0
                    ? $"{found.Unsynced:N0} {(found.Unsynced == 1 ? "file in the folder was" : "files in the folder were")} changed or made here and never reached your Drive. {(found.Unsynced == 1 ? "It is" : "They are")} kept where the folder was shown, which must be an empty, writable folder for that. Nothing has been moved or deleted: make room there and try again."
                    : "Before what was downloaded is deleted, each file is read, and any that is not what your Drive has is kept where the folder was shown, which must be an empty, writable folder for that. Nothing has been moved or deleted: make room there and try again.");
            }
        }

        // What the Drive has of each file: the folder's records as its engine has them open, else read now (a folder
        // paused since DA Drive started never opened them). None: nothing as synced is deleted, all of it is kept.
        DADrive.Sync.Linux.FileSystem.Client.IContentWitness? witness;
        lock (_lock)
        {
            witness = (_stores.TryGetValue(folder.Id, out var opened) ? opened.ContentWitness : null) ?? _content.GetValueOrDefault(folder.Id);
        }

        witness ??= Integrity.ContentRecords.Open(_vault, folder.Id, _logger, _folderOptions.ContentRecordsSaveDelay);

        var mode = keepFetched ? SyncFolder.RemovingKeeping : SyncFolder.RemovingDiscarding;
        // A forgotten folder whose engine outlasted sign-out is already off the list.
        // Leave the new account's configuration and status entirely alone.
        if (!detached && folder.Removing != mode)
        {
            // Written down before the first file is touched. A list that cannot be saved leaves everything as it was.
            if (_foldersUnreadable)
            {
                throw new ServiceException("The list of sync folders could not be read, so the removal cannot be written down. Restart DA Drive to try reading it again.");
            }

            SaveFolders(_folders with { Folders = [.. _folders.Folders.Select(f => f.Id == folder.Id ? f with { Removing = mode } : f)] });
        }

        if (!detached)
        {
            lock (_lock)
            {
                _folderProblems[folder.Id] = (RemovalPendingText, Missing: false);
            }
        }

        var kept = await TakeApartAsync(folder.Id, keepFetched, () =>
        {
            var count = keeps ? StoreRemoval.Keep(store, shown, all: keepFetched, AfterKeepingOnRemoval, _stopping.Token, excluded: LeftOutOf(folder), witness: witness) : 0;
            StoreRemoval.Delete(top, AfterDeletingOnRemoval, _stopping.Token);

            return count;
        }).ConfigureAwait(false);

        if (!keeps)
        {
            // Nothing was kept there: the place is an ordinary empty folder of the user's again (unmounted, it was
            // left one that cannot be written to, as it is while DA Drive is not running).
            try
            {
                if (Directory.Exists(shown) && new DirectoryInfo(shown).LinkTarget is null && !Directory.EnumerateFileSystemEntries(shown).Any())
                {
                    File.SetUnixFileMode(shown, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        if (!keepFetched && kept > 0)
        {
            lock (_lock)
            {
                _foldersNotice = $"{kept:N0} {(kept == 1 ? "file" : "files")} of the folder you removed had changes that never reached your Drive. {(kept == 1 ? "It was" : "They were")} kept in {shown}.";
            }
        }

        _logger.LogInformation("A folder with files on demand was removed; {Kept} files kept", kept);
    }

    /// <summary>
    /// Takes a store apart, off the caller's thread, and waits for it within <see cref="StoreRemovalLimit"/>. Past it
    /// the work goes on (a large folder moved to another disk takes its time), and the folder leaves the list when it
    /// has ended: the request, and every other change waiting behind it, is not kept waiting.
    /// </summary>
    private async Task<int> TakeApartAsync(int folderId, bool keepFetched, Func<int> work)
    {
        var running = Task.Run(work);
        try
        {
            return await running.WaitAsync(StoreRemovalLimit).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            lock (_lock)
            {
                _removals[folderId] = running;
            }

            _ = FinishRemovalWhenDoneAsync(folderId, keepFetched, running);

            throw new ServiceException("Removing the folder is taking a while, and goes on. It leaves the list when that is done.");
        }
        catch (KeptPlaceTakenException ex)
        {
            throw new ServiceException($"\"{ex.Name}\" could not be kept where the folder was shown: something else of that name is there. What was moved so far stays there, and the rest is still in DA Drive's own folder. Move or rename it, then remove the folder again to finish.");
        }
        catch (StoreNotOwnException)
        {
            throw new ServiceException("Something is mounted inside DA Drive's own folder for this folder, and nothing in it was touched. Unmount it, then remove the folder again to finish.");
        }
        catch (OperationCanceledException)
        {
            throw new ServiceException("DA Drive is quitting. Removing the folder is finished when it next starts.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The store of a folder with files on demand could not be taken apart: {ExceptionType}", ex.GetType().Name);

            throw new ServiceException("The folder could not be removed whole (the disk refused). What was moved so far stays where the folder was shown, and the rest is still in DA Drive's own folder. Remove the folder again to finish.");
        }
    }

    /// <summary>A store's work that outlasted its request: when it ends, the removal is done again, which finds the rest done and takes the folder off the list.</summary>
    private async Task FinishRemovalWhenDoneAsync(int folderId, bool keepFetched, Task running)
    {
        try
        {
            await running.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            _logger.LogWarning("Taking a store apart ended with {ExceptionType}; the folder stays on the list until its removal is finished", ex.GetType().Name);
        }

        if (_stopping.IsCancellationRequested)
        {
            return;
        }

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
            if (_folders.Folders.Any(f => f.Id == folderId && f.Removing is not null))
            {
                await RemoveFolderHeldAsync(folderId, keepFetched).ConfigureAwait(false);
            }
        }
        catch (ServiceException ex)
        {
            // Said on the folder's card; the user's "Stop syncing" tries it again.
            // Not the error's text, which can name a file (an item in the way): the normal log names none.
            _logger.LogWarning("A removal that went on could not be finished: {ExceptionType}", ex.GetType().Name);
            _logger.LogDebug("A removal that went on could not be finished: {Said}", ex.Message);
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>
    /// Removals that began and did not end (DA Drive was ended, or the disk failed) are finished at the start, before
    /// anything is synced. One that still cannot be is said on its folder's card.
    /// </summary>
    private async Task FinishRemovalsBegunAsync()
    {
        var pending = _folders.Folders.Where(f => f.Removing is not null).ToList();
        if (pending.Count == 0)
        {
            return;
        }

        lock (_lock)
        {
            foreach (var folder in pending)
            {
                _folderProblems[folder.Id] = (RemovalPendingText, Missing: false);
            }
        }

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
            foreach (var folder in pending)
            {
                try
                {
                    await RemoveFolderHeldAsync(folder.Id, folder.Removing == SyncFolder.RemovingKeeping).ConfigureAwait(false);
                    _logger.LogInformation("The removal of sync folder {FolderId}, begun earlier, was finished", folder.Id);
                }
                catch (ServiceException ex)
                {
                    _logger.LogWarning("The removal of sync folder {FolderId}, begun earlier, could not be finished: {ExceptionType}", folder.Id, ex.GetType().Name);
                    _logger.LogDebug("The removal of sync folder {FolderId}, begun earlier, could not be finished: {Said}", folder.Id, ex.Message);
                }
            }
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>
    /// Makes the place a removed folder was shown ready to hold what is kept: a folder of the user's, open to them
    /// only. Empty (or not there yet) when the removal begins; when it is taken up again, it holds what was kept before.
    /// </summary>
    private static void PrepareKeptPlace(string shown, bool mayHoldKept)
    {
        if (!mayHoldKept)
        {
            MountPoint.Prepare(shown);

            return;
        }

        var info = new DirectoryInfo(shown);
        if (info.LinkTarget is not null || File.Exists(shown))
        {
            throw new MountException("The place for the folder is not a folder.");
        }

        Directory.CreateDirectory(shown, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        File.SetUnixFileMode(shown, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    // ---- Keep on this computer, free up space ------------------------------------------------------------------------

    /// <summary>
    /// "Keep on this computer" or "Free up space" (or neither) for items of folders with files on demand, by where they
    /// are shown. The mark is put on each item (on a folder: on it and everything in it, and what is made in it later
    /// inherits "keep"); the engine fetches what is to be kept, and empties what is to be freed once no program has it
    /// open and it is as synced.
    /// </summary>
    public async Task SetAvailabilityAsync(IReadOnlyList<string> paths, string availability, CancellationToken cancellationToken)
    {
        if (availability is not ("keep" or "free" or "auto"))
        {
            throw new ServiceException("Unknown availability");
        }

        if (paths is not { Count: > 0 and <= 10_000 } || paths.Any(p => string.IsNullOrEmpty(p) || !Path.IsPathRooted(p)))
        {
            throw new ServiceException("Give the full paths of the items.");
        }

        var targets = paths.Select(path => StorePathOf(Path.TrimEndingDirectorySeparator(path))
            ?? throw new ServiceException("That is not a valid path in a folder with files on demand.")).ToList();

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        var token = limit.Token;
        try
        {
            if (availability == "free")
            {
                using var confirming = CancellationTokenSource.CreateLinkedTokenSource(token);
                confirming.CancelAfter(ConfirmLimit);
                try
                {
                    await ConfirmBeforeFreeingAsync(targets, confirming.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    // Not all compared (the Drive not answering, say): marked all the same; what is not confirmed stays here.
                    _logger.LogInformation("Files to free could not all be compared with the Drive: {ExceptionType}", ex.GetType().Name);
                }
            }

            var beforeChild = BeforeMarkingChild;
            var marked = await Task.Run(() => targets.Sum(target => MarkTarget(StoreFor(target.Folder), target.Path, availability, beforeChild, token)), token)
                .WaitAsync(token).ConfigureAwait(false);
            _logger.LogInformation("{Count} items of folders with files on demand marked {Availability}", marked, availability);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ServiceException("Marking the folder took too long. Some items may not have been marked.");
        }
    }

    /// <summary>For tests: called with a child's name after its folder was listed and before the child is opened.</summary>
    internal Action<string>? BeforeMarkingChild { get; set; }

    private static int MarkTarget(OnDemandStore store, string path, string availability, Action<string>? beforeChild, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var root = store.StorePath;
        try
        {
            using var parent = OpenInStore(root, path == root ? root : Path.GetDirectoryName(path)!);
            var relative = path == root ? string.Empty : Path.GetRelativePath(root, path);
            return Mark(store, parent, path == root ? "." : Path.GetFileName(path), relative, availability, asked: true, beforeChild, cancellationToken);
        }
        catch (Exception ex) when (ex is LinuxIoException or Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemClientException)
        {
            throw new ServiceException("The item could not be marked. Check that it is still there and try again.");
        }
    }

    /// <summary>
    /// Opens a folder of a store, going down from the store one folder at a time: never through a link, and never onto
    /// what is mounted inside the store, which is not the store's (a folder asked for by name inside such a mount was
    /// opened, and the items in it marked. Review of 12 December, finding 1).
    /// </summary>
    private static SafeFd OpenInStore(string root, string folder, SyncFolder? expectedRoot = null)
    {
        const int step = Libc.O_PATH | Libc.O_DIRECTORY | Libc.O_NOFOLLOW;
        var current = LinuxFs.Open(Libc.AT_FDCWD, root, step, "open");
        try
        {
            if (expectedRoot is not null && (!LinuxFs.TryGetId(current.Value, out var id, out _) || id != expectedRoot.LocalFolderId
                || (expectedRoot.LocalFileSystemId != 0 && LinuxFs.GetFileSystemId(current) != expectedRoot.LocalFileSystemId)))
            {
                throw new LinuxIoException(Libc.EXDEV, "open");
            }

            var device = LinuxFs.StatRaw(current).Device;
            foreach (var name in Path.GetRelativePath(root, folder).Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (name == ".")
                {
                    continue;
                }

                if (name == "..")
                {
                    throw new LinuxIoException(Libc.EINVAL, "open");
                }

                var next = LinuxFs.Open(current.Value, name, step, "open");
                current.Dispose();
                current = next;
                if (LinuxFs.StatRaw(current).Device != device || LinuxFs.IsMountRoot(current) == true)
                {
                    throw new LinuxIoException(Libc.EXDEV, "open");
                }
            }

            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Marks an item and its children relative to open directories, never following a link. How many were marked.
    /// The item asked for must be one that can be marked. Below it, what cannot be is passed over and the rest is
    /// still marked: the sync engine's own files come and go in a store while it syncs, so a child that is gone
    /// between its folder's listing and its opening is no failure of the whole folder (it was one for a day, and
    /// "Keep" on a large folder that was syncing could end partway with an error).
    /// </summary>
    private static int Mark(OnDemandStore store, SafeFd parent, string name, string relative, string availability, bool asked, Action<string>? beforeChild, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SafeFd fd;
        try
        {
            fd = LinuxFs.Open(parent.Value, name, Libc.O_RDONLY | Libc.O_NOFOLLOW | Libc.O_NONBLOCK | Libc.O_NOCTTY, "open");
        }
        catch (LinuxIoException ex) when (!asked && ex.Errno is Libc.ENOENT or Libc.ELOOP or Libc.ENOTDIR)
        {
            // Gone since it was listed, or a link now in its place (never followed).
            return 0;
        }

        using var opened = fd;
        var stat = LinuxFs.Describe(fd);
        if (stat.Kind == NodeKind.Other || stat.MountRoot)
        {
            return asked ? throw new ServiceException("The item is not a file or folder whose availability can be read.") : 0;
        }

        var isFolder = stat.Kind == NodeKind.Directory;
        if (relative.Length > 0 && store.LeavesOut(relative, isFolder))
            return asked ? throw new ServiceException("This item is excluded from sync (by your rules, or as a temporary file's name). Its availability cannot be changed.") : 0;
        cancellationToken.ThrowIfCancellationRequested();

        // Read and written under the item's state lock: the sync engine and a fetch change other parts of the same
        // state, and a mark written over what they wrote meanwhile said an emptied file's content was here.
        lock (store.StateLock(LinuxFs.StatRaw(fd).Inode))
        {
            if (!OnDemandState.TryRead(fd.Value, out var state))
            {
                return asked ? throw new ServiceException("The item is not a file or folder whose availability can be read.") : 0;
            }

            var marked = availability switch
            {
                "keep" => state with { Keep = true, Free = false },
                "free" => state with { Keep = false, Free = !isFolder },
                _ => state with { Keep = false, Free = false },
            };

            // Written even when unchanged: the engine reads marks from the watcher's reports, and the write is one.
            marked.Write(fd, 0);
            if (state.Keep && !marked.Keep) store.CacheChanged();
        }

        var count = 1;
        if (isFolder)
        {
            foreach (var child in LinuxFs.ReadNames(fd))
            {
                cancellationToken.ThrowIfCancellationRequested();
                // What is mounted in the store is not the store's, and is passed over (no file ID is asked of it: a
                // mount may give none, which ended the whole marking with an error).
                if (LinuxFs.TryDescribeAt(fd.Value, child, out var entry, idOnlyOnDevice: stat.Device) && entry.Kind != NodeKind.Other && !entry.MountRoot && entry.Device == stat.Device)
                {
                    beforeChild?.Invoke(child);
                    count += Mark(store, fd, child, Path.Combine(relative, child), availability, asked: false, beforeChild, cancellationToken);
                }
            }
        }

        return count;
    }
}
