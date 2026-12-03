// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>
/// The further names of files that have more than one name in a sync folder (hard links): each such file is synced under
/// one name, its own, and its further names are left out. Proton's engine knows a file by its ID, so a second name would
/// be taken for a move of the file there.
/// </summary>
/// <remarks>
/// <para>
/// The folder's watcher decides (the first name it comes across is the file's own) and keeps this up to date; the file
/// client leaves what is here out of the listings it gives the engine. One per sync folder, shared by the two.
/// </para>
/// <para>
/// Which name is a file's own is also kept on disk (<see cref="SaveOwnIfChanged"/>): a full read after a restart comes
/// to the names in another order, and would otherwise pick another, which the engine takes for a move of the file.
/// </para>
/// </remarks>
internal sealed class FurtherNames
{
    private readonly string? _ownNamesFile;

    /// <summary>The own name of each file with further names, by the folder it is in and its name there.</summary>
    private readonly Dictionary<long, (long DirectoryId, string Name)> _own = [];
    private bool _ownChanged;

    /// <param name="ownNamesFile">Where the own names are kept between runs; none in tests that do not need it.</param>
    public FurtherNames(string? ownNamesFile = null)
    {
        _ownNamesFile = ownNamesFile;
        try
        {
            if (ownNamesFile is not null && File.Exists(ownNamesFile))
            {
                foreach (var entry in System.Text.Json.JsonSerializer.Deserialize<List<OwnName>>(File.ReadAllText(ownNamesFile)) ?? [])
                {
                    _own[entry.Id] = (entry.DirectoryId, entry.Name);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // Not known: the first name come across is taken, as before there was a record.
            _own.Clear();
        }
    }

    private readonly Dictionary<(long DirectoryId, string Name), long> _names = [];

    /// <summary>The same, by file: looked up for every file that leaves, so it must not mean looking through them all.</summary>
    private readonly Dictionary<long, HashSet<(long DirectoryId, string Name)>> _byFile = [];
    private readonly Lock _lock = new();
    private TaskCompletionSource _scanned = NewScan();

    private bool _scanExpected;

    /// <summary>
    /// Completes once the watcher has looked through the whole folder, so that every further name is known. Complete
    /// from the start where no watcher has been announced (<see cref="ExpectScan"/>): there is then nothing to wait
    /// for, and a listing made before the folder is watched (the comparison before its first sync) is not held up.
    /// Seen in review: it waited its full time for every file with more than one name, hours for a folder of them.
    /// </summary>
    public Task Scanned
    {
        get
        {
            lock (_lock)
            {
                return _scanExpected ? _scanned.Task : Task.CompletedTask;
            }
        }
    }

    /// <summary>A watcher is going to look through the folder: from now on, which names are further names is waited for.</summary>
    public void ExpectScan()
    {
        lock (_lock)
        {
            _scanExpected = true;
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

    /// <summary>The name file <paramref name="id"/> is synced under, if it has further names and it is recorded.</summary>
    public (long DirectoryId, string Name)? OwnOf(long id)
    {
        lock (_lock)
        {
            return _own.TryGetValue(id, out var own) ? own : null;
        }
    }

    /// <summary>Records the name file <paramref name="id"/> is synced under (it has further names, or had).</summary>
    public void SetOwn(long id, long directoryId, string name)
    {
        lock (_lock)
        {
            if (!_own.TryGetValue(id, out var known) || known != (directoryId, name))
            {
                _own[id] = (directoryId, name);
                _ownChanged = true;
            }
        }
    }

    /// <summary>After a full read: the own names recorded are those of the files that have further names now.</summary>
    public void KeepOwnOnly(IReadOnlyDictionary<long, (long DirectoryId, string Name)> own)
    {
        lock (_lock)
        {
            if (_own.Count != own.Count || own.Any(o => !_own.TryGetValue(o.Key, out var known) || known != o.Value))
            {
                _own.Clear();
                foreach (var (id, name) in own)
                {
                    _own[id] = name;
                }

                _ownChanged = true;
            }
        }
    }

    /// <summary>The files that have further names now.</summary>
    public IReadOnlyList<long> FilesWithFurtherNames()
    {
        lock (_lock)
        {
            return [.. _byFile.Keys];
        }
    }

    /// <summary>Writes the own names to disk if they changed; a failure is tried again at the next change.</summary>
    public void SaveOwnIfChanged()
    {
        List<OwnName> entries;
        lock (_lock)
        {
            if (!_ownChanged || _ownNamesFile is null)
            {
                return;
            }

            entries = [.. _own.Select(o => new OwnName(o.Key, o.Value.DirectoryId, o.Value.Name))];
            _ownChanged = false;
        }

        try
        {
            var temporary = _ownNamesFile + ".new";
            using (var stream = new FileStream(temporary, new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
            {
                System.Text.Json.JsonSerializer.Serialize(stream, entries);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, _ownNamesFile, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (_lock)
            {
                _ownChanged = true;
            }
        }
    }

    /// <summary>The watcher is about to look through the whole folder again: what was known is forgotten until it has.</summary>
    public void ScanStarting()
    {
        lock (_lock)
        {
            _scanExpected = true;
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

    private sealed record OwnName(long Id, long DirectoryId, string Name);
}
