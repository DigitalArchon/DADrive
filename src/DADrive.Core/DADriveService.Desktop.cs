// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Configuration;
using DADrive.Ipc;
using DADrive.Sync.Linux.FileSystem;

namespace DADrive.Core;

/// <summary>
/// What a file manager marks each item with: synced, syncing, held for an answer, not synced on purpose, or failing.
/// A mark says only what the service knows. What it cannot say gets no mark, never "synced".
/// </summary>
public sealed partial class DADriveService
{
    /// <summary>How long a folder's items are looked for; what is not known by then is left out of the answer.</summary>
    private static readonly TimeSpan ItemStatesLimit = TimeSpan.FromSeconds(1.5);

    /// <summary>The most items of one folder answered for.</summary>
    private const int ItemStatesAtMost = 10_000;

    /// <summary>How often what changed is told, at the most.</summary>
    private static readonly TimeSpan ItemsChangedEvery = TimeSpan.FromMilliseconds(250);

    /// <summary>Beyond this many folders changed at once, their sync folders are told as a whole.</summary>
    private const int ItemsChangedFoldersAtMost = 2000;

    private readonly Lock _itemsChangedLock = new();
    private readonly HashSet<string> _itemsChangedFolders = new(StringComparer.Ordinal);
    private readonly HashSet<string> _itemsChangedBelow = new(StringComparer.Ordinal);
    private readonly Dictionary<int, (string Root, string Seen)> _itemsSeenAs = [];
    private bool _itemsChangedDue;
    private bool _itemsLookAtFolders;

    /// <summary>What a file manager's extension is to ask again, at most every <see cref="ItemsChangedEvery"/>.</summary>
    public event EventHandler<ItemsChangedInfo>? ItemsChanged;

    /// <summary>The sync folders, each with its state as a whole where that can be said.</summary>
    public async Task<IReadOnlyList<SyncRootInfo>> SyncRootsAsync(CancellationToken cancellationToken)
    {
        List<SyncFolder> folders;
        lock (_lock)
        {
            folders = [.. _folders.Folders];
        }

        var states = await Task.WhenAll(folders.Select(f => RootStateAsync(f, cancellationToken))).ConfigureAwait(false);

        return [.. folders.Select((f, i) => new SyncRootInfo(f.Id, f.LocalPath, f.RemoteFolderName, f.Encrypted, states[i]))];
    }

    /// <summary>
    /// What each item in a folder is. A folder in no sync folder answers for the sync folders directly in it; one
    /// inside a sync folder for what is in it, as the engine has it and as DA Drive has held or left it out. Answered
    /// within <see cref="ItemStatesLimit"/> with what is known by then.
    /// </summary>
    public async Task<ItemStatesInfo> ItemStatesAsync(string folderPath, CancellationToken cancellationToken)
    {
        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ServiceException("That is not a path DA Drive can use.");
        }

        Sync.FolderSync? engine;
        SyncFolder? folder;
        List<SyncFolder>? rootsIn;
        lock (_lock)
        {
            folder = _folders.Folders.FirstOrDefault(f => IsAtOrBelow(full, f.LocalPath));
            if (folder is null)
            {
                rootsIn = [.. _folders.Folders.Where(f => string.Equals(Path.GetDirectoryName(f.LocalPath), full, StringComparison.Ordinal))];
                engine = null;
            }
            else
            {
                rootsIn = null;

                // Only while the engine syncs it: paused, starting or still compared, nothing in it is certain; nor while
                // its watcher looks through the whole folder (at every start), with the engine's records of its last run.
                engine = FolderStatusOf(folder) is FolderStatus.UpToDate or FolderStatus.Syncing or FolderStatus.Incomplete
                    ? _engines.GetValueOrDefault(folder.Id)
                    : null;
                if (engine is { IsScanning: true })
                {
                    engine = null;
                }
            }
        }

        var items = new Dictionary<string, ItemStateInfo>(StringComparer.Ordinal);
        if (rootsIn is not null)
        {
            // The sync folders directly in it, each as a whole.
            var states = await Task.WhenAll(rootsIn.Select(f => RootStateAsync(f, cancellationToken))).ConfigureAwait(false);
            for (var i = 0; i < rootsIn.Count; i++)
            {
                if (states[i] is { } state)
                {
                    items[Path.GetFileName(rootsIn[i].LocalPath)] = new ItemStateInfo(state);
                }
            }

            return new ItemStatesInfo(folderPath, items);
        }

        if (engine is null || folder is null)
        {
            return new ItemStatesInfo(folderPath, items);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ItemStatesLimit);
        var syncRoot = folder.LocalPath;
        IReadOnlyList<FolderEntries.Entry> entries;
        IReadOnlyList<Proton.Drive.Sdk.Sync.Agent.ItemSyncState>? known;
        try
        {
            // Both within the limit, and left to finish on their own past it: the folder may be on a share that has gone.
            var listing = Task.Run(() => FolderEntries.List(syncRoot, full, ItemStatesAtMost), CancellationToken.None);
            var asking = engine.ItemStatesAsync(full, limit.Token);
            entries = await listing.WaitAsync(limit.Token).ConfigureAwait(false);
            known = await asking.WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Not in time: nothing said.
            return new ItemStatesInfo(folderPath, items);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ItemStatesInfo(folderPath, items);
        }

        var synced = known?.ToDictionary(k => k.Name, k => k.Synced, StringComparer.Ordinal) ?? [];
        var relative = Path.GetRelativePath(syncRoot, full);
        relative = relative == "." ? string.Empty : relative;
        lock (_lock)
        {
            var heldNames = HeldChangeNamesIn(folder.Id);
            foreach (var entry in entries)
            {
                var path = relative.Length == 0 ? entry.Name : relative + "/" + entry.Name;
                if (StateOf(folder.Id, syncRoot, path, entry, synced, heldNames) is { } state)
                {
                    items[entry.Name] = state;
                }
            }
        }

        return new ItemStatesInfo(folderPath, items);
    }

    /// <summary>
    /// Where an item in a sync folder is on the Drive: the Drive folder it is in and its own ID, for the Drive page to
    /// open at. Found as the document's address is (<see cref="DocumentAddressOfPathAsync"/>): the sync folder by what
    /// the item's folders are, the item by the engine's own pairing of it.
    /// </summary>
    public async Task<DriveItemOfPathInfo> DriveItemOfPathAsync(string path, CancellationToken cancellationToken)
    {
        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ServiceException("That is not a path DA Drive can use.");
        }

        List<SyncFolder> folders;
        lock (_lock)
        {
            folders = [.. _folders.Folders];
        }

        SyncFolder? folder;
        try
        {
            // Climbed from a folder: the item's own, or the one it is in.
            folder = await Task.Run(() => (Directory.Exists(full) ? full : Path.GetDirectoryName(full)) is { } start ? folders.FirstOrDefault(f => IsInsideByIdentity(start, f.LocalPath)) : null, CancellationToken.None)
                .WaitAsync(PathLookupLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new ServiceException("DA Drive could not find out in time which sync folder that is in. Try again in a moment.");
        }

        if (folder is null)
        {
            throw new ServiceException("That is not in one of DA Drive's sync folders.");
        }

        Sync.FolderSync? engine;
        lock (_lock)
        {
            engine = _engines.GetValueOrDefault(folder.Id);
        }

        if (engine is null)
        {
            throw new ServiceException("Its sync folder is not syncing just now (paused, or still starting). Try again once it is.");
        }

        try
        {
            var itemId = await engine.RemoteIdOfPathAsync(full, cancellationToken).WaitAsync(PathLookupLimit, cancellationToken).ConfigureAwait(false);
            if (itemId == folder.RemoteFolderId || string.Equals(full, folder.LocalPath, StringComparison.Ordinal))
            {
                // The sync folder itself: opened.
                return new DriveItemOfPathInfo(folder.RemoteFolderId, null);
            }

            var parent = Path.GetDirectoryName(full);
            var parentId = string.Equals(parent, folder.LocalPath, StringComparison.Ordinal) || parent is null
                ? folder.RemoteFolderId
                : await engine.RemoteIdOfPathAsync(parent, cancellationToken).WaitAsync(PathLookupLimit, cancellationToken).ConfigureAwait(false);

            return itemId is not null && parentId is not null
                ? new DriveItemOfPathInfo(parentId, itemId)
                : throw new ServiceException("That is not on your Drive yet: it has not been synced.");
        }
        catch (TimeoutException)
        {
            throw new ServiceException("DA Drive could not find out in time where that is on your Drive. Try again in a moment.");
        }
    }

    /// <summary>
    /// One item's mark, most telling first: left out on purpose; held for an answer; failing; waiting to go up;
    /// then as the engine has it. A folder is held or failing when something in it is. Null for an item the engine
    /// does not know (not seen yet). Called under the lock.
    /// </summary>
    private ItemStateInfo? StateOf(int folderId, string syncRoot, string path, FolderEntries.Entry entry, Dictionary<string, bool> synced, HashSet<string> heldNames)
    {
        if (entry.LeftOut is not FolderEntries.LeftOut.None)
        {
            return new ItemStateInfo(ItemState.NotSynced, entry.LeftOut switch
            {
                FolderEntries.LeftOut.Link => "Not synced: it is a link or a special file, which DA Drive leaves out.",
                FolderEntries.LeftOut.Elsewhere => "Not synced: it is another disk, network share or btrfs subvolume, which DA Drive leaves out.",
                FolderEntries.LeftOut.Unreadable => "Not synced: this folder cannot be read.",
                FolderEntries.LeftOut.Temporary => "Not synced: its name is a temporary file's, which Proton's sync engine leaves out.",
                _ => "Not synced: the desktop Trash is left out.",
            });
        }

        var full = Path.Combine(syncRoot, path);
        var below = full + "/";
        if (_damaged.Any(d => d.Key.FolderId == folderId && (entry.IsDirectory ? FullPathOf(syncRoot, d.Value.Path).StartsWith(below, StringComparison.Ordinal) : FullPathOf(syncRoot, d.Value.Path) == full)))
        {
            return new ItemStateInfo(ItemState.Held, entry.IsDirectory
                ? "Something in this folder may be damaged: DA Drive waits for your answer."
                : "This file may be damaged: DA Drive waits for your answer.");
        }

        // A change to it on the Drive that the change records hold for an answer: the engine keeps the item as it was,
        // and calls it synced. Known by its name only (the records know the Drive's folder, not this one's path): an
        // item of that name elsewhere in the sync folder is marked too, which is the side to err on.
        if (!entry.IsDirectory && heldNames.Contains(entry.Name))
        {
            return new ItemStateInfo(ItemState.Held, "A change to it on your Drive waits for your answer: see the held changes in DA Drive.");
        }

        if (_failing.WhyFailing(folderId, path, entry.IsDirectory) is { } why)
        {
            return new ItemStateInfo(ItemState.Problem, why);
        }

        var parent = Path.GetDirectoryName(path) ?? string.Empty;
        if (_heldBack.ContainsKey((folderId, parent, entry.Name)))
        {
            return new ItemStateInfo(ItemState.Syncing);
        }

        return synced.TryGetValue(entry.Name, out var isSynced) ? new ItemStateInfo(isSynced ? ItemState.Synced : ItemState.Syncing) : null;
    }

    private static string FullPathOf(string syncRoot, string path) => Path.IsPathRooted(path) ? path : Path.Combine(syncRoot, path);

    /// <summary>Whether a path is the folder or inside it, by its text.</summary>
    private static bool IsAtOrBelow(string path, string folder) =>
        string.Equals(path, folder, StringComparison.Ordinal) || path.StartsWith(folder + "/", StringComparison.Ordinal);

    /// <summary>
    /// A sync folder as a whole; null where nothing certain can be said. "Synced" only when the engine has nothing left
    /// to sync in it, by its own record: between two tries at a file, the engine is idle and the folder up to date.
    /// </summary>
    private async Task<ItemState?> RootStateAsync(SyncFolder folder, CancellationToken cancellationToken)
    {
        ItemState? state;
        Sync.FolderSync? engine;
        lock (_lock)
        {
            state = RootStateOf(folder);
            engine = _engines.GetValueOrDefault(folder.Id);
        }

        if (state is not ItemState.Synced)
        {
            return state;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var left = engine is null ? null : await engine.CountLeftAsync(1, ItemStatesLimit).ConfigureAwait(false);

        return left switch
        {
            0 => ItemState.Synced,
            null => null,
            _ => ItemState.Syncing,
        };
    }

    /// <summary>A sync folder as a whole, as its status has it; null where nothing certain can be said. Called under the lock.</summary>
    private ItemState? RootStateOf(SyncFolder folder) => FolderStatusOf(folder) switch
    {
        FolderStatus.UpToDate or FolderStatus.Syncing when HoldsAnythingIn(folder) => ItemState.Held,
        FolderStatus.UpToDate => ItemState.Synced,
        FolderStatus.Syncing => ItemState.Syncing,
        FolderStatus.Incomplete => ItemState.Problem,
        FolderStatus.Failed or FolderStatus.Missing => ItemState.Problem,
        _ => null,
    };

    /// <summary>
    /// Whether anything in a sync folder waits for the user's answer, by every hold the app shows (the overall status
    /// counts them all): a damaged file, a change the records hold, a removal held back, an item of the Drive's held
    /// because it failed a check. One that cannot be placed in a sync folder counts for each: never "synced" for a folder
    /// that may hold it. Called under the lock.
    /// </summary>
    private bool HoldsAnythingIn(SyncFolder folder)
    {
        if (_damaged.Keys.Any(k => k.FolderId == folder.Id) || HeldChangeNamesIn(folder.Id).Count > 0)
        {
            return true;
        }

        if (Gate.HeldMassRemovals.Any(h => h.FolderId == folder.Id) || Gate.HeldFolderRemovals.Any(h => h.FolderId == folder.Id || h.FolderId == 0))
        {
            return true;
        }

        // Placed by the Drive folder it is in, where that is a sync folder's own; elsewhere it may be in any of them.
        var heldItems = _backend?.HeldItems ?? _heldItems?.Items ?? [];
        return heldItems.Any(item => item.ParentId == folder.RemoteFolderId || !_folders.Folders.Any(f => f.RemoteFolderId == item.ParentId));
    }

    /// <summary>
    /// The names of the items whose change the records hold in a sync folder, once held long enough to be shown (as the
    /// app shows them: before that, most are recorded by the other computer moments later). Called under the lock.
    /// </summary>
    private HashSet<string> HeldChangeNamesIn(int folderId)
    {
        var shownBefore = DateTime.UtcNow - HeldChangeGrace;

        return _records is { } records
            ? [.. records.Held.Where(h => h.FolderId == folderId && h.SinceUtc <= shownBefore).Select(h => h.Name)]
            : [];
    }

    /// <summary>
    /// The engine said something of an item: its folder, and every folder above it up to the one the sync folder is
    /// in, may now be marked otherwise.
    /// </summary>
    private void NoteItemChanged(int folderId, string relativeParent)
    {
        string? root;
        lock (_lock)
        {
            root = _folders.Folders.FirstOrDefault(f => f.Id == folderId)?.LocalPath;
        }

        if (root is null)
        {
            return;
        }

        var folders = new List<string>();
        for (var folder = relativeParent.Length == 0 ? root : Path.Combine(root, relativeParent); folder is not null && IsAtOrBelow(folder, root); folder = Path.GetDirectoryName(folder))
        {
            folders.Add(folder);
        }

        if (Path.GetDirectoryName(root) is { } above)
        {
            folders.Add(above);
        }

        NoteItemsChanged(folders, lookAtFolders: false);
    }

    /// <summary>Notes what changed, and has it told once <see cref="ItemsChangedEvery"/> has passed.</summary>
    /// <param name="lookAtFolders">Whether to look then which sync folders changed as a whole (their state, what is held or failing in them).</param>
    private void NoteItemsChanged(IEnumerable<string> folders, bool lookAtFolders)
    {
        if (ItemsChanged is null)
        {
            // Nobody to tell (no service with a socket): nothing kept either.
            return;
        }

        lock (_itemsChangedLock)
        {
            _itemsChangedFolders.UnionWith(folders);
            _itemsLookAtFolders |= lookAtFolders;
            if (_itemsChangedDue)
            {
                return;
            }

            _itemsChangedDue = true;
        }

        _ = Task.Delay(ItemsChangedEvery, CancellationToken.None).ContinueWith(_ => TellItemsChanged(), TaskScheduler.Default);
    }

    private void TellItemsChanged()
    {
        bool lookAtFolders;
        lock (_itemsChangedLock)
        {
            lookAtFolders = _itemsLookAtFolders;
            _itemsLookAtFolders = false;
        }

        if (lookAtFolders)
        {
            // A sync folder whose state, or what is held or failing in it, has changed: anything in it may be marked
            // otherwise. Its watcher's look over it too: nothing in it is marked until that is done.
            List<(int Id, string Root, string Seen)> now;
            lock (_lock)
            {
                now = [.. _folders.Folders.Select(f => (f.Id, f.LocalPath, Seen: $"{FolderStatusOf(f)}|{_engines.GetValueOrDefault(f.Id)?.IsScanning}|{NotSyncedIn(f.Id)}|{_damaged.Keys.Count(k => k.FolderId == f.Id)}|{_heldBack.Keys.Count(k => k.FolderId == f.Id)}|{HoldsAnythingIn(f)}|{string.Join("/", HeldChangeNamesIn(f.Id).Order(StringComparer.Ordinal))}"))];
            }

            lock (_itemsChangedLock)
            {
                foreach (var (id, root, seen) in now)
                {
                    if (!_itemsSeenAs.TryGetValue(id, out var was) || was != (root, seen))
                    {
                        _itemsSeenAs[id] = (root, seen);
                        NoteRootChanged(root);
                        if (was.Root is { } before && before != root)
                        {
                            NoteRootChanged(before);
                        }
                    }
                }

                // A sync folder taken off the list: what was marked in it, and its own mark, are to go.
                foreach (var gone in _itemsSeenAs.Where(seen => !now.Any(f => f.Id == seen.Key)).ToList())
                {
                    _itemsSeenAs.Remove(gone.Key);
                    NoteRootChanged(gone.Value.Root);
                }
            }
        }

        // Taken first: the service's lock is never taken while this one is held (it is taken the other way round).
        List<string> roots;
        lock (_lock)
        {
            roots = [.. _folders.Folders.Select(f => f.LocalPath)];
        }

        ItemsChangedInfo? info = null;
        bool again;
        lock (_itemsChangedLock)
        {
            // Asked to look at the sync folders again while this was being worked out: that is not lost, but told next.
            again = _itemsLookAtFolders;
            _itemsChangedDue = again;
            if (_itemsChangedFolders.Count > ItemsChangedFoldersAtMost)
            {
                // Too many to name: their sync folders as a whole.
                foreach (var folder in _itemsChangedFolders)
                {
                    if (roots.FirstOrDefault(r => IsAtOrBelow(folder, r)) is { } root)
                    {
                        _itemsChangedBelow.Add(root);
                    }
                }

                _itemsChangedFolders.RemoveWhere(f => _itemsChangedBelow.Any(r => IsAtOrBelow(f, r)));
            }

            if (_itemsChangedFolders.Count > 0 || _itemsChangedBelow.Count > 0)
            {
                info = new ItemsChangedInfo([.. _itemsChangedFolders.Order(StringComparer.Ordinal)], [.. _itemsChangedBelow.Order(StringComparer.Ordinal)]);
                _itemsChangedFolders.Clear();
                _itemsChangedBelow.Clear();
            }
        }

        if (info is not null)
        {
            ItemsChanged?.Invoke(this, info);
        }

        if (again)
        {
            _ = Task.Delay(ItemsChangedEvery, CancellationToken.None).ContinueWith(_ => TellItemsChanged(), TaskScheduler.Default);
        }
    }

    /// <summary>A sync folder as a whole, and its own mark in the folder above it, to be asked for again. Called holding <see cref="_itemsChangedLock"/>.</summary>
    private void NoteRootChanged(string root)
    {
        _itemsChangedBelow.Add(root);
        if (Path.GetDirectoryName(root) is { } above)
        {
            _itemsChangedFolders.Add(above);
        }
    }
}
