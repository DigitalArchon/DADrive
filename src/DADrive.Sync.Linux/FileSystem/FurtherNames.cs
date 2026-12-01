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
            return [.. _names.Where(n => n.Value == id).Select(n => n.Key)];
        }
    }

    public void Add(long directoryId, string name, long id)
    {
        lock (_lock)
        {
            _names[(directoryId, name)] = id;
        }
    }

    public void Remove(long directoryId, string name)
    {
        lock (_lock)
        {
            _names.Remove((directoryId, name));
        }
    }

    public void RemoveIn(long directoryId)
    {
        lock (_lock)
        {
            foreach (var key in _names.Keys.Where(k => k.DirectoryId == directoryId).ToList())
            {
                _names.Remove(key);
            }
        }
    }

    /// <summary>The watcher is about to look through the whole folder again: what was known is forgotten until it has.</summary>
    public void ScanStarting()
    {
        lock (_lock)
        {
            _names.Clear();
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
