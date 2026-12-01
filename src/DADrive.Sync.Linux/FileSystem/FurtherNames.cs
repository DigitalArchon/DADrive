// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>
/// The further names of files that have more than one name in a sync folder (hard links): each such file is synced under
/// one name, its own, and its further names are left out. Proton's engine knows a file by its ID, so a second name would
/// be taken for a move of the file there.
/// </summary>
/// <remarks>
/// The folder's watcher decides (the first name it comes across is the file's own) and keeps this up to date; the file
/// client leaves what is here out of the listings it gives the engine. One per sync folder, shared by the two.
/// </remarks>
internal sealed class FurtherNames
{
    private readonly Dictionary<(long DirectoryId, string Name), long> _names = [];

    /// <summary>The same, by file: looked up for every file that leaves, so it must not mean looking through them all.</summary>
    private readonly Dictionary<long, HashSet<(long DirectoryId, string Name)>> _byFile = [];
    private readonly Lock _lock = new();
    private TaskCompletionSource _scanned = NewScan();

    /// <summary>Completes once the watcher has looked through the whole folder, so that every further name is known.</summary>
    public Task Scanned
    {
        get
        {
            lock (_lock)
            {
                return _scanned.Task;
            }
        }
    }

    public bool Contains(long directoryId, string name, long id)
    {
        lock (_lock)
        {
            return _names.TryGetValue((directoryId, name), out var known) && known == id;
        }
    }

    /// <summary>Every further name of the file <paramref name="id"/>.</summary>
    public IReadOnlyList<(long DirectoryId, string Name)> Of(long id)
    {
        lock (_lock)
        {
            return _byFile.TryGetValue(id, out var names) ? [.. names] : [];
        }
    }

    public void Add(long directoryId, string name, long id)
    {
        lock (_lock)
        {
            RemoveLocked((directoryId, name));
            _names[(directoryId, name)] = id;
            if (!_byFile.TryGetValue(id, out var names))
            {
                names = [];
                _byFile[id] = names;
            }

            names.Add((directoryId, name));
        }
    }

    public void Remove(long directoryId, string name)
    {
        lock (_lock)
        {
            RemoveLocked((directoryId, name));
        }
    }

    public void RemoveIn(long directoryId)
    {
        lock (_lock)
        {
            foreach (var key in _names.Keys.Where(k => k.DirectoryId == directoryId).ToList())
            {
                RemoveLocked(key);
            }
        }
    }

    private void RemoveLocked((long DirectoryId, string Name) key)
    {
        if (_names.Remove(key, out var id) && _byFile.TryGetValue(id, out var names))
        {
            names.Remove(key);
            if (names.Count == 0)
            {
                _byFile.Remove(id);
            }
        }
    }

    /// <summary>The watcher is about to look through the whole folder again: what was known is forgotten until it has.</summary>
    public void ScanStarting()
    {
        lock (_lock)
        {
            _names.Clear();
            _byFile.Clear();
            if (_scanned.Task.IsCompleted)
            {
                _scanned = NewScan();
            }
        }
    }

    /// <summary>The watcher has looked through the whole folder (or stopped): nobody waits any longer.</summary>
    public void ScanFinished()
    {
        lock (_lock)
        {
            _scanned.TrySetResult();
        }
    }

    private static TaskCompletionSource NewScan() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
