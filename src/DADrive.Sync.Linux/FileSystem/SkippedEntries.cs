// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>
/// What a sync folder's listings left out that the user would expect synced: folders that cannot be read, folders
/// that are another file system (another disk mounted there, a btrfs subvolume), and names that are not valid UTF-8
/// (which the engine's names cannot hold). Counted too is what is left out on purpose and may be taken for backed up:
/// links and special files, and files with a temporary file's name. Kept per folder, as of its latest listing, so that
/// the app can say what is not backed up.
/// </summary>
internal sealed class SkippedEntries
{
    /// <summary>The most folders kept track of; a tree with more such folders is described by those.</summary>
    internal const int FoldersKept = 1000;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, (string[] Unreadable, int BadNames, string[] Elsewhere, int Links, int Temporaries, int Excluded)> _byFolder = new(StringComparer.Ordinal);
    private readonly string _root;
    private readonly HashSet<string> _counting = new(StringComparer.Ordinal);
    private readonly HashSet<string> _changedWhileCounting = new(StringComparer.Ordinal);

    /// <param name="root">The sync folder's path: what is described is relative to it.</param>
    public SkippedEntries(string root)
    {
        _root = root;
    }

    /// <summary>An archive's folder: looked at, never written to (a placeholder's time is not put back).</summary>
    public bool ReadOnly { get; init; }

    internal Func<string, bool, bool>? Exclude { get; init; }

    internal bool IsExcluded(string folderPath, string name, bool directory) =>
        Exclude?.Invoke(Path.GetRelativePath(_root, Path.Combine(folderPath, name)), directory) == true;

    public event EventHandler? Changed;

    /// <summary>How long names that came together are waited for before a folder is counted.</summary>
    public TimeSpan Settle { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>A folder was listed: what it left out, replacing what an earlier listing of it did.</summary>
    /// <param name="folderPath">The folder's full path.</param>
    /// <param name="unreadable">The names of the folders in it that cannot be read.</param>
    /// <param name="badNames">How many names in it are not valid UTF-8.</param>
    /// <param name="elsewhere">The names of the folders in it that are another file system: another disk, or a btrfs subvolume.</param>
    /// <param name="links">How many entries in it are links or special files (pipes, sockets, devices).</param>
    /// <param name="temporaries">How many files in it have a name the engine leaves out as a temporary file's.</param>
    /// <param name="excluded">Local entries left out by folder rules. Count an excluded tree once.</param>
    public void Listed(string folderPath, IReadOnlyCollection<string> unreadable, int badNames, IReadOnlyCollection<string>? elsewhere = null, int links = 0, int temporaries = 0, int excluded = 0)
    {
        elsewhere ??= [];
        var folder = Path.GetRelativePath(_root, folderPath);
        folder = folder == "." ? string.Empty : folder;
        if (folder.Length > 0 && Exclude?.Invoke(folder, true) == true) return;
        var changed = false;
        lock (_lock)
        {
            if (unreadable.Count == 0 && badNames == 0 && elsewhere.Count == 0 && links == 0 && temporaries == 0 && excluded == 0)
            {
                changed = _byFolder.Remove(folder);
            }
            else if (!_byFolder.TryGetValue(folder, out var was) || was.BadNames != badNames || was.Links != links || was.Temporaries != temporaries || was.Excluded != excluded || !was.Unreadable.SequenceEqual(unreadable.Order(StringComparer.Ordinal)) || !was.Elsewhere.SequenceEqual(elsewhere.Order(StringComparer.Ordinal)))
            {
                // What should be synced and is not comes before what is left out on purpose: with no room left, a folder
                // that holds only the latter is forgotten to make room. Counts of what the folder's rules exclude, kept
                // for every folder with one, could otherwise fill the room and leave a folder that cannot be read unsaid
                // (review of 16 December).
                if (was.Unreadable is null && _byFolder.Count >= FoldersKept && (unreadable.Count > 0 || badNames > 0 || elsewhere.Count > 0)
                    && _byFolder.FirstOrDefault(f => f.Value.Unreadable.Length == 0 && f.Value.BadNames == 0 && f.Value.Elsewhere.Length == 0).Key is { } onPurposeOnly)
                {
                    _byFolder.Remove(onPurposeOnly);
                }

                if (was.Unreadable is not null || _byFolder.Count < FoldersKept)
                {
                    _byFolder[folder] = ([.. unreadable.Order(StringComparer.Ordinal)], badNames, [.. elsewhere.Order(StringComparer.Ordinal)], links, temporaries, excluded);
                    changed = true;
                }
            }
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Something that does not take part in sync came, went or changed in a folder: a name that is not valid UTF-8, a
    /// folder that is another file system, one that cannot be read (the watcher saw it; the engine is not told, so no
    /// listing follows). The folder is looked at again for what it leaves out, shortly and not on the caller's
    /// thread: many may come at once, as when an old archive is unpacked, and they are counted together.
    /// </summary>
    /// <param name="folderPath">The folder's full path.</param>
    public void NamesChanged(string folderPath)
    {
        lock (_lock)
        {
            if (!_counting.Add(folderPath))
            {
                _changedWhileCounting.Add(folderPath);

                return;
            }
        }

        _ = Task.Run(() => CountAsync(folderPath));
    }

    internal void NameChanged(string? oldPath, string? newPath, bool directory)
    {
        if (Exclude is not { } exclude) return;
        RecountParent(oldPath);
        RecountParent(newPath);
        if (!directory || oldPath is null) return;

        // A whole tree may disappear with just one event. Drop stale counts and
        // recalculate at the new location, where different rules may apply.
        string[] moved;
        lock (_lock)
        {
            var prefix = oldPath + "/";
            moved = [.. _byFolder.Keys.Where(k => k == oldPath || k.StartsWith(prefix, StringComparison.Ordinal))];
            foreach (var key in moved) _byFolder.Remove(key);
        }
        if (moved.Length > 0) Changed?.Invoke(this, EventArgs.Empty);
        if (newPath is not null && !exclude(newPath, true))
        {
            foreach (var key in moved) NamesChanged(Path.Combine(_root, newPath + key[oldPath.Length..]));
        }

        void RecountParent(string? path)
        {
            if (path is null || !exclude(path, directory)) return;
            var parent = Path.GetDirectoryName(path) ?? string.Empty;
            if (parent.Length == 0 || !exclude(parent, true)) NamesChanged(Path.Combine(_root, parent));
        }
    }

    private async Task CountAsync(string folderPath)
    {
        while (true)
        {
            await Task.Delay(Settle).ConfigureAwait(false);
            lock (_lock)
            {
                _changedWhileCounting.Remove(folderPath);
            }

            var badNames = 0;
            var links = 0;
            var temporaries = 0;
            var excluded = 0;
            var unreadable = new List<string>();
            var elsewhere = new List<string>();
            try
            {
                using var directory = LinuxFs.OpenDirectoryBelow(_root, folderPath);
                var stat = LinuxFs.Describe(directory);
                var inSyncRoot = Path.TrimEndingDirectorySeparator(folderPath) == Path.TrimEndingDirectorySeparator(_root);
                foreach (var name in LinuxFs.ReadNames(directory, () => badNames++))
                {
                    if (!SyncExclusions.TryDescribeSyncable(directory.Value, name, stat.Device, inSyncRoot, out var entry, out var cannotList, out var onAnotherFileSystem, restoreTime: !ReadOnly))
                    {
                        if (cannotList)
                        {
                            unreadable.Add(name);
                        }
                        else if (onAnotherFileSystem)
                        {
                            elsewhere.Add(name);
                        }
                        else if (IsLinkOrSpecial(entry))
                        {
                            links++;
                        }
                    }
                    else if (IsUsersTemporary(name, entry.Kind == NodeKind.Directory))
                    {
                        temporaries++;
                    }
                    else if (IsExcluded(folderPath, name, entry.Kind == NodeKind.Directory))
                    {
                        excluded++;
                    }
                }
            }
            catch (Exception ex) when (ex is LinuxIoException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                // The folder has gone, or may no longer be read: nothing in it is counted. If it is still there, its
                // next listing says what it leaves out.
                (badNames, unreadable, elsewhere, links, temporaries, excluded) = (0, [], [], 0, 0, 0);
            }

            Listed(folderPath, unreadable, badNames, elsewhere, links, temporaries, excluded);

            lock (_lock)
            {
                if (!_changedWhileCounting.Contains(folderPath))
                {
                    _counting.Remove(folderPath);

                    return;
                }
            }
        }
    }

    /// <summary>
    /// Whether a name is one the engine leaves out as a temporary file's, and the user's own (a download in a browser,
    /// an office program's lock file). Not the engine's own temporary files, which come and go with every download:
    /// counting those would have the card say something of every file that is coming down.
    /// </summary>
    public static bool IsUsersTemporary(string name, bool isFolder) =>
        NeverSynced.IsLeftOutByTheEngine(name, isFolder) && !StaleTemporaries.IsNamedAsOne(name);

    /// <summary>Whether what was described is a link or a special file: there, and not a file or a folder.</summary>
    public static bool IsLinkOrSpecial(NodeStat entry) => entry.Kind == NodeKind.Other && entry.Device != 0;

    /// <summary>Whether a folder is left out because it cannot be read: something that should be synced and is not.</summary>
    public bool HasUnreadable
    {
        get
        {
            lock (_lock)
            {
                return _byFolder.Values.Any(f => f.Unreadable.Length > 0);
            }
        }
    }

    /// <summary>Safe to retain after an archive is locked. No paths or filenames.</summary>
    public string? ArchiveSummary()
    {
        lock (_lock)
        {
            var entries = _byFolder.Values;
            return ArchiveOmissions.Describe(entries.Sum(e => e.Links), entries.Sum(e => e.Temporaries),
                entries.Sum(e => e.Elsewhere.Length), entries.Sum(e => e.BadNames + e.Unreadable.Length));
        }
    }

    /// <summary>What is left out, in words for the user; null if nothing is.</summary>
    public string? Describe()
    {
        List<string> unreadable;
        List<string> elsewhere;
        List<string> badNameFolders;
        int badNames;
        int links;
        int temporaries;
        int excluded;
        string? firstOnPurpose;
        lock (_lock)
        {
            links = _byFolder.Values.Sum(f => f.Links);
            temporaries = _byFolder.Values.Sum(f => f.Temporaries);
            excluded = _byFolder.Values.Sum(f => f.Excluded);
            firstOnPurpose = _byFolder.Where(f => f.Value.Links + f.Value.Temporaries > 0).Select(f => f.Key).Order(StringComparer.Ordinal).FirstOrDefault();
            unreadable = [.. _byFolder.SelectMany(f => f.Value.Unreadable.Select(name => f.Key.Length == 0 ? name : Path.Combine(f.Key, name))).Order(StringComparer.Ordinal)];
            elsewhere = [.. _byFolder.SelectMany(f => f.Value.Elsewhere.Select(name => f.Key.Length == 0 ? name : Path.Combine(f.Key, name))).Order(StringComparer.Ordinal)];
            badNameFolders = [.. _byFolder.Where(f => f.Value.BadNames > 0).Select(f => f.Key).Order(StringComparer.Ordinal)];
            badNames = _byFolder.Values.Sum(f => f.BadNames);
        }

        var parts = new List<string>();
        if (unreadable.Count == 1)
        {
            parts.Add($"A folder here cannot be read, so it is not synced: {unreadable[0]}.");
        }
        else if (unreadable.Count > 1)
        {
            parts.Add($"{unreadable.Count} folders here cannot be read, so they are not synced, {unreadable[0]} among them.");
        }

        if (elsewhere.Count == 1)
        {
            parts.Add($"A folder here is another disk or a btrfs subvolume of its own, so it is not synced: {elsewhere[0]}.");
        }
        else if (elsewhere.Count > 1)
        {
            parts.Add($"{elsewhere.Count} folders here are other disks or btrfs subvolumes of their own, so they are not synced, {elsewhere[0]} among them.");
        }

        if (badNames > 0)
        {
            var where = badNameFolders[0].Length == 0 ? "at the top of this folder" : $"in {badNameFolders[0]}";
            parts.Add(badNames == 1
                ? $"A name here is not valid text (UTF-8), so it is not synced: it is {where}."
                : $"{badNames} names here are not valid text (UTF-8), so they are not synced; one is {where}.");
        }

        if (excluded > 0)
        {
            parts.Add(excluded == 1 ? "Your rules exclude 1 local item from sync."
                : $"Your rules exclude {excluded:N0} local items from sync. Each excluded folder counts once.");
        }

        if (links + temporaries > 0)
        {
            // Not a fault, and never "tried again": said so that nobody takes these for backed up.
            var what = new List<string>();
            if (links > 0)
            {
                what.Add(links == 1 ? "1 link or special file" : $"{links} links or special files");
            }

            if (temporaries > 0)
            {
                what.Add(temporaries == 1 ? "1 temporary file (a name like .part, .tmp or ~$…)" : $"{temporaries} temporary files (names like .part, .tmp or ~$…)");
            }

            var where = firstOnPurpose is { Length: > 0 } ? $", in {firstOnPurpose}{(links + temporaries > 1 ? " among other places" : string.Empty)}" : string.Empty;
            parts.Add($"Left out on purpose, so not on your Drive: {string.Join(" and ", what)}{where}.");
        }

        return parts.Count == 0 ? null : string.Join(" ", parts);
    }
}
