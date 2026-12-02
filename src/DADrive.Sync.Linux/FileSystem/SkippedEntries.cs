// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>
/// What a sync folder's listings left out that the user would expect synced: folders that cannot be read, and names
/// that are not valid UTF-8 (which the engine's names cannot hold). Kept per folder, as of its latest listing, so that
/// the app can say what is not backed up.
/// </summary>
internal sealed class SkippedEntries
{
    /// <summary>The most folders kept track of; a tree with more such folders is described by those.</summary>
    private const int FoldersKept = 1000;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, (string[] Unreadable, int BadNames)> _byFolder = new(StringComparer.Ordinal);
    private readonly string _root;
    private readonly HashSet<string> _counting = new(StringComparer.Ordinal);
    private readonly HashSet<string> _changedWhileCounting = new(StringComparer.Ordinal);

    /// <param name="root">The sync folder's path: what is described is relative to it.</param>
    public SkippedEntries(string root)
    {
        _root = root;
    }

    public event EventHandler? Changed;

    /// <summary>How long names that came together are waited for before a folder is counted.</summary>
    public TimeSpan Settle { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>A folder was listed: what it left out, replacing what an earlier listing of it did.</summary>
    /// <param name="folderPath">The folder's full path.</param>
    /// <param name="unreadable">The names of the folders in it that cannot be read.</param>
    /// <param name="badNames">How many names in it are not valid UTF-8.</param>
    public void Listed(string folderPath, IReadOnlyCollection<string> unreadable, int badNames)
    {
        var folder = Path.GetRelativePath(_root, folderPath);
        folder = folder == "." ? string.Empty : folder;
        var changed = false;
        lock (_lock)
        {
            if (unreadable.Count == 0 && badNames == 0)
            {
                changed = _byFolder.Remove(folder);
            }
            else if (!_byFolder.TryGetValue(folder, out var was) || was.BadNames != badNames || !was.Unreadable.SequenceEqual(unreadable))
            {
                if (was.Unreadable is not null || _byFolder.Count < FoldersKept)
                {
                    _byFolder[folder] = ([.. unreadable.Order(StringComparer.Ordinal)], badNames);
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
    /// Something with a name that is not valid UTF-8 came, went or changed in a folder (the watcher saw it; the engine
    /// is not told, so no listing follows). The folder's such names are counted again, shortly and not on the caller's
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
            try
            {
                using var directory = LinuxFs.OpenDirectoryBelow(_root, folderPath);
                LinuxFs.ReadNames(directory, () => badNames++);
            }
            catch (Exception ex) when (ex is LinuxIoException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                // The folder has gone, or may no longer be read: nothing in it is counted. If it is still there, its
                // next listing says what it leaves out.
                badNames = 0;
            }

            string[] unreadable;
            lock (_lock)
            {
                var folder = Path.GetRelativePath(_root, folderPath);
                unreadable = _byFolder.GetValueOrDefault(folder == "." ? string.Empty : folder).Unreadable ?? [];
            }

            Listed(folderPath, unreadable, badNames);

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

    /// <summary>What is left out, in words for the user; null if nothing is.</summary>
    public string? Describe()
    {
        List<string> unreadable;
        List<string> badNameFolders;
        int badNames;
        lock (_lock)
        {
            unreadable = [.. _byFolder.SelectMany(f => f.Value.Unreadable.Select(name => f.Key.Length == 0 ? name : Path.Combine(f.Key, name))).Order(StringComparer.Ordinal)];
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

        if (badNames > 0)
        {
            var where = badNameFolders[0].Length == 0 ? "at the top of this folder" : $"in {badNameFolders[0]}";
            parts.Add(badNames == 1
                ? $"A name here is not valid text (UTF-8), so it is not synced: it is {where}."
                : $"{badNames} names here are not valid text (UTF-8), so they are not synced; one is {where}.");
        }

        return parts.Count == 0 ? null : string.Join(" ", parts);
    }
}
