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

    private ProgramBrake Brake => LazyInitializer.EnsureInitialized(ref _brake, () => new ProgramBrake(() => _settings.AllowedPrograms, () => _settings.BlockedPrograms, OnChanged))!;

    private async Task ReadOnDemandFoldersAsync(CancellationToken cancellationToken)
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
            _foldersNotice = $"The list of folders with files on demand was damaged, so they are not shown. It is kept as {Path.GetFileName(aside)}. What was downloaded into them is still in DA Drive's own folder ({_paths.OnDemandDirectory}).";

            return;
        }

        if (list is { Folders.Count: > 0 })
        {
            _folders = _folders with
            {
                Folders = [.. _folders.Folders, .. list.Folders],
                NextId = Math.Max(_folders.NextId, list.Folders.Max(f => f.Id) + 1),
            };
        }

        // A store is private to one folder ID. Removing the folder deletes that ID's directory.
        bool ValidList(OnDemandFolderList candidate)
        {
            var ids = _folders.Folders.Select(f => f.Id).ToHashSet();
            return candidate.Folders is not null && candidate.Folders.All(f =>
                f is { Id: > 0 and < int.MaxValue, Encrypted: false, MountPath: { Length: > 0 } mount }
                && ids.Add(f.Id) && Path.IsPathRooted(mount) && !mount.Contains('\0')
                && f.LocalPath == _paths.OnDemandStoreOf(f.Id));
        }
    }

    /// <summary>The store of a folder with files on demand, made once for it and kept while the folder is.</summary>
    private OnDemandStore StoreFor(SyncFolder folder)
    {
        lock (_lock)
        {
            if (!_stores.TryGetValue(folder.Id, out var store))
            {
                _content.TryGetValue(folder.Id, out var content);
                store = new OnDemandStore(folder.LocalPath, _loggerFactory.CreateLogger<OnDemandStore>(), content);
                _stores[folder.Id] = store;
            }

            return store;
        }
    }

    private OnDemandInfo? OnDemandInfoOf(SyncFolder folder)
    {
        if (!folder.OnDemand)
        {
            return null;
        }

        if (!_mounts.TryGetValue(folder.Id, out var keeper))
        {
            return new OnDemandInfo(MountState.Starting);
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

        var held = brake.Held;

        return held.Count == 0 ? null : [.. held.Take(ServiceState.ListedAtMost).Select(h => new HeldProgramInfo(h.Program, h.Folder, h.Opened, h.SinceUtc))];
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

    /// <summary>Mounts a folder with files on demand, once its engine runs; kept up from then on (see <see cref="MountKeeper"/>).</summary>
    private async Task EnsureMountedAsync(SyncFolder folder)
    {
        MountKeeper keeper;
        lock (_lock)
        {
            if (!_mounts.TryGetValue(folder.Id, out keeper!))
            {
                var store = StoreFor(folder);
                var shown = folder.MountPath!;
                keeper = new MountKeeper(
                    store,
                    shown,
                    _loggerFactory.CreateLogger<MountKeeper>(),
                    (open, ct) => Brake.RefuseAsync(open, shown, ct),
                    (open, refusal) => OnFileOpened(shown, open, refusal),
                    OnChanged,
                    MountHelperPath);
                keeper.Failed += (open, why) => OnFetchFailed(shown, open, why);
                _mounts[folder.Id] = keeper;
            }
        }

        try
        {
            await keeper.EnsureAsync(_stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>The last files that could not be opened, newest first, for the app to say on the desktop.</summary>
    private readonly List<OpenFailureInfo> _openFailures = [];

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
        MountKeeper? keeper;
        lock (_lock)
        {
            _mounts.TryGetValue(folderId, out keeper);
        }

        if (keeper is null)
        {
            await EnsureMountedAsync(folder).ConfigureAwait(false);
        }
        else
        {
            await keeper.MountAgainAsync(cancellationToken).ConfigureAwait(false);
        }

        OnChanged();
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

    /// <summary>The user's answer for a program the brake holds.</summary>
    public async Task AnswerProgramAsync(string program, bool allow, CancellationToken cancellationToken)
    {
        if (!Brake.Answer(program, allow))
        {
            throw new ServiceException("That program is not held.");
        }

        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var settings = allow
                ? _settings with { AllowedPrograms = [.. _settings.AllowedPrograms, program], BlockedPrograms = [.. _settings.BlockedPrograms.Where(p => p != program)] }
                : _settings with { BlockedPrograms = [.. _settings.BlockedPrograms, program], AllowedPrograms = [.. _settings.AllowedPrograms.Where(p => p != program)] };
            settings = settings.Validated();
            JsonFile.Write(_paths.SettingsFile, settings);
            _settings = settings;
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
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
    private static ItemStateInfo WithAvailability(ItemStateInfo item, FolderEntries.Entry entry, bool availability) =>
        availability && entry.OnDemand is { } state
            ? item with { Availability = state.Keep ? "kept" : entry.IsDirectory ? null : state.IsPlaceholder ? "away" : "here" }
            : item;

    // ---- Adding ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Adds a Drive folder as a folder with files on demand, shown at <paramref name="shownPath"/> (an empty folder, or none
    /// yet). Its store is made new and empty: nothing is compared or adopted, and nothing goes up at first.
    /// </summary>
    public async Task<FolderInfo> AddOnDemandFolderAsync(string shownPath, string remoteFolderId, string remoteFolderName, CancellationToken cancellationToken)
    {
        ThrowIfOtherAccount();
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

            var folder = new SyncFolder(id, store, root.FolderId, remoteFolderId, remoteFolderName, LocalFileSystemId: root.FileSystemId, MountPath: shown);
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

    /// <summary>
    /// After a folder with files on demand stopped syncing and is to go: unmounted, what was downloaded kept at the place
    /// it was shown as ordinary files (when asked), and its store and records deleted. Nothing on the Drive changes.
    /// </summary>
    private async Task LetGoOfOnDemandAsync(SyncFolder folder, bool keepFetched)
    {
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

        if (new DirectoryInfo(folder.LocalPath).LinkTarget is not null || !new LinuxRootInspector().IsInPlace(folder.Root))
        {
            throw new ServiceException("The store is missing or is no longer the folder that was set up. Nothing has been moved or deleted.");
        }

        var kept = 0;
        if (keepFetched)
        {
            try
            {
                kept = await Task.Run(() => KeepFetched(folder.LocalPath, shown)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is MountException or IOException or UnauthorizedAccessException)
            {
                throw new ServiceException("The downloaded files could not all be kept where the folder was shown. The store has been kept. Check that the destination is an empty, writable folder and try again.");
            }
        }

        try
        {
            Directory.Delete(Path.GetDirectoryName(_paths.OnDemandStoreOf(folder.Id))!, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The store of a removed folder with files on demand could not be deleted: {ExceptionType}", ex.GetType().Name);
        }

        _logger.LogInformation("A folder with files on demand was removed; {Kept} downloaded files kept", kept);
    }

    /// <summary>
    /// Moves what was downloaded (files whose content is here, and the folders that hold them) from the store to the place
    /// the folder was shown, as ordinary files. Refuse an occupied destination before moving any file. A file in the
    /// store may have local changes that have not reached the Drive.
    /// </summary>
    private static int KeepFetched(string store, string shown)
    {
        MountPoint.Prepare(shown);
        return Keep(store, shown);

        static int Keep(string from, string to)
        {
            var count = 0;
            foreach (var entry in new DirectoryInfo(from).EnumerateFileSystemInfos())
            {
                if (entry.LinkTarget is not null)
                {
                    continue;
                }

                var target = Path.Combine(to, entry.Name);
                if (entry is DirectoryInfo directory)
                {
                    var before = count;
                    if (Directory.Exists(target) || new DirectoryInfo(target).LinkTarget is not null)
                    {
                        throw new IOException("The destination is occupied.");
                    }

                    Directory.CreateDirectory(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    count += Keep(directory.FullName, target);
                    if (count == before)
                    {
                        Directory.Delete(target);
                    }

                    continue;
                }

                if (!Here(entry.FullName))
                {
                    continue;
                }

                // Taken off the file, now an ordinary one: DA Drive's state of it means nothing where it goes.
                Unmark(entry.FullName);
                File.Move(entry.FullName, target, overwrite: false);
                count++;
            }

            return count;
        }

        static bool Here(string path)
        {
            using var fd = LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_RDONLY | Libc.O_NOFOLLOW | Libc.O_NONBLOCK | Libc.O_NOCTTY, "open");

            if (!OnDemandState.TryRead(fd.Value, out var state))
            {
                throw new IOException("The state of a downloaded file could not be read.");
            }

            return !state.IsPlaceholder;
        }

        static void Unmark(string path)
        {
            using var fd = LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_RDONLY | Libc.O_NOFOLLOW | Libc.O_NONBLOCK | Libc.O_NOCTTY, "open");
            _ = Libc.FRemoveXAttr(fd.Value, OnDemandState.Name);
        }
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
            using var parent = LinuxFs.OpenDirectoryBelow(root, path == root ? root : Path.GetDirectoryName(path)!);
            return Mark(store, parent, path == root ? "." : Path.GetFileName(path), availability, asked: true, beforeChild, cancellationToken);
        }
        catch (Exception ex) when (ex is LinuxIoException or Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemClientException)
        {
            throw new ServiceException("The item could not be marked. Check that it is still there and try again.");
        }
    }

    /// <summary>
    /// Marks an item and its children relative to open directories, never following a link. How many were marked.
    /// The item asked for must be one that can be marked. Below it, what cannot be is passed over and the rest is
    /// still marked: the sync engine's own files come and go in a store while it syncs, so a child that is gone
    /// between its folder's listing and its opening is no failure of the whole folder (it was one for a day, and
    /// "Keep" on a large folder that was syncing could end partway with an error).
    /// </summary>
    private static int Mark(OnDemandStore store, SafeFd parent, string name, string availability, bool asked, Action<string>? beforeChild, CancellationToken cancellationToken)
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
        }

        var count = 1;
        if (isFolder)
        {
            foreach (var child in LinuxFs.ReadNames(fd))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (LinuxFs.TryDescribeAt(fd.Value, child, out var entry) && entry.Kind != NodeKind.Other && !entry.MountRoot)
                {
                    beforeChild?.Invoke(child);
                    count += Mark(store, fd, child, availability, asked: false, beforeChild, cancellationToken);
                }
            }
        }

        return count;
    }
}
