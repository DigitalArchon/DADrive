// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using System.Text;

namespace DADrive.Core.Records;

/// <summary>A change on the Drive that no DA Drive recorded, held until the user looks at it.</summary>
/// <param name="Id">The item's Drive ID.</param>
/// <param name="FolderId">The sync folder it is in.</param>
/// <param name="Seen">The item as the Drive showed it.</param>
/// <param name="Kind">What changed: <see cref="HeldChangeKind"/>.</param>
/// <param name="Name">Its name as the Drive gave it (for a removal, the last one known), for showing.</param>
internal sealed record HeldChange(string Id, int FolderId, ObservedItem Seen, HeldChangeKind Kind, string Name, DateTime SinceUtc);

internal enum HeldChangeKind
{
    /// <summary>An item no DA Drive made.</summary>
    New,

    /// <summary>A file's content changed (a new version, or an older one made current).</summary>
    Changed,

    /// <summary>Renamed, or moved to another folder.</summary>
    Moved,

    /// <summary>Removed from the Drive, or moved out of the sync folder.</summary>
    Removed,

    /// <summary>A version a DA Drive recorded, whose content on the Drive is not what that DA Drive recorded.</summary>
    ContentDiffers,
}

/// <summary>Whether a download may go ahead, and against what.</summary>
/// <param name="Allowed">False: no DA Drive recorded this version, or its content was found not to match before.</param>
/// <param name="Sha256">The content a DA Drive recorded for it, or null if none was (an item trusted as found).</param>
/// <param name="RecordAfter">The user accepted this version here: once downloaded, its content is recorded for the other computers.</param>
internal sealed record ContentExpectation(bool Allowed, byte[]? Sha256, bool RecordAfter);

/// <summary>Another computer of the group, as last read from its record files.</summary>
internal sealed class OtherComputer(Guid id)
{
    public Guid Id { get; } = id;

    public string Name { get; set; } = string.Empty;

    public long BaseSequence { get; set; } = -1;

    public long RecentSequence { get; set; } = -1;

    public DateTime LastReadUtc { get; set; }

    public Dictionary<UInt128, RecordEntry> BaseEntries { get; set; } = [];

    public Dictionary<UInt128, RecordEntry> RecentEntries { get; set; } = [];

    public RecordEntry? Get(UInt128 item) =>
        RecentEntries.TryGetValue(item, out var recent) ? recent : BaseEntries.GetValueOrDefault(item);

    public IEnumerable<UInt128> Items => BaseEntries.Keys.Concat(RecentEntries.Keys);
}

/// <summary>
/// The change records of one account on this computer: what this computer's DA Drive did on the Drive, what the
/// user's other computers recorded (read from their record files), and the items that were on the Drive when this
/// computer started keeping records (the starting point, trusted as found). From these it decides whether an item, as
/// the Drive shows it, is as some DA Drive of the user's left it.
/// </summary>
/// <remarks>
/// <para>
/// An item's records from all computers are compared by their <see cref="RecordEntry.Version"/>: only those with the
/// highest count. So an older state of an item (an earlier version, an earlier name, an item removed and put back) is
/// not taken for the current one, whatever the clocks of the computers say.
/// </para>
/// <para>All members are safe to call from the sync engines' threads; none waits on the disk or the network.</para>
/// </remarks>
internal sealed class ChangeRecords
{
    /// <summary>How long a removal stays in this computer's records, for computers that were away to catch up with.</summary>
    internal static TimeSpan RemovalKeptFor { get; set; } = TimeSpan.FromDays(90);

    private const byte StateFormat = 1;
    private const int MaxDepth = 256;

    private readonly Lock _lock = new();
    private readonly Dictionary<UInt128, RecordEntry> _own = [];
    private readonly HashSet<UInt128> _ownSinceBase = [];
    private readonly Dictionary<Guid, OtherComputer> _others = [];
    private readonly Dictionary<UInt128, RecordEntry> _starting = [];
    private readonly Dictionary<UInt128, string> _ids = [];
    private readonly Dictionary<UInt128, ObservedItem> _accepted = [];
    private readonly HashSet<(UInt128 Item, UInt128 Revision)> _badContent = [];
    private readonly Dictionary<UInt128, HeldChange> _held = [];
    private readonly HashSet<string> _startedRoots = new(StringComparer.Ordinal);
    private readonly Func<DateTime> _now;
    private long _sequence;
    private long _baseSequence = -1;
    private long _changeCount;
    private long _sentChangeCount;
    private Dictionary<UInt128, List<UInt128>>? _childrenIndex;

    public ChangeRecords(RecordsCode code, Guid computer, string computerName, Func<DateTime>? now = null)
    {
        Code = code;
        Computer = computer;
        ComputerName = computerName;
        _now = now ?? (() => DateTime.UtcNow);
    }

    /// <summary>Something was recorded or read: the records want saving, and this computer's, uploading.</summary>
    public event EventHandler? Changed;

    /// <summary>The held changes changed.</summary>
    public event EventHandler? HeldChanged;

    public RecordsCode Code { get; }

    public Guid Computer { get; }

    public string ComputerName { get; }

    /// <summary>The Drive folder the record files are kept in, once known.</summary>
    public string? RecordsFolderId { get; set; }

    /// <summary>Whether this computer has recorded something not yet in a record file it wrote.</summary>
    public bool HasUnsentChanges
    {
        get
        {
            lock (_lock)
            {
                return _changeCount != _sentChangeCount || _baseSequence < 0;
            }
        }
    }

    /// <summary>Counts this computer's changes, so that a write can say which of them it carried.</summary>
    public long ChangeCount
    {
        get
        {
            lock (_lock)
            {
                return _changeCount;
            }
        }
    }

    public IReadOnlyList<HeldChange> Held
    {
        get
        {
            lock (_lock)
            {
                return [.. _held.Values.OrderBy(h => h.SinceUtc)];
            }
        }
    }

    public IReadOnlyList<(Guid Id, string Name, DateTime LastReadUtc)> OtherComputers
    {
        get
        {
            lock (_lock)
            {
                return [.. _others.Values.Select(o => (o.Id, o.Name, o.LastReadUtc)).OrderBy(o => o.Name, StringComparer.Ordinal)];
            }
        }
    }

    public int StartingCount
    {
        get
        {
            lock (_lock)
            {
                return _starting.Count;
            }
        }
    }

    // --- The starting point.

    /// <summary>Whether the starting point of the sync folder with this Drive folder was read through.</summary>
    public bool HasStarted(string syncRootId)
    {
        lock (_lock)
        {
            return _startedRoots.Contains(syncRootId);
        }
    }

    /// <summary>The starting point of the sync folder with this Drive folder was read through: it is not read again.</summary>
    public void MarkStarted(string syncRootId)
    {
        lock (_lock)
        {
            _startedRoots.Add(syncRootId);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The sync folder is no longer synced: if it is again, its starting point is read again.</summary>
    public void ForgetStarted(string syncRootId)
    {
        lock (_lock)
        {
            _startedRoots.Remove(syncRootId);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>An item seen gone while its sync folder's starting point is read: it is no longer expected.</summary>
    public void ForgetStartingItem(string id)
    {
        lock (_lock)
        {
            if (_starting.Remove(IdKey.Of(id)))
            {
                _childrenIndex = null;
            }
        }
    }

    /// <summary>An item on the Drive as it was found when this computer started keeping records for its sync folder: trusted as it is.</summary>
    public void AddStarting(string id, string parentId, string name, bool isFolder, string? revisionId)
    {
        var item = IdKey.Of(id);
        lock (_lock)
        {
            _ids[item] = id;
            _starting[item] = new RecordEntry(item, IdKey.Of(parentId), name, isFolder, isFolder ? UInt128.Zero : IdKey.Of(revisionId), null, 0, false, _now());
            _childrenIndex = null;
        }
    }

    // --- What this computer's DA Drive did on the Drive.

    /// <summary>An item made, or a file given a new version, by this computer: its content is the one uploaded.</summary>
    public void RecordPresent(string id, string parentId, string name, bool isFolder, string? revisionId, byte[]? sha256)
    {
        var item = IdKey.Of(id);
        RecordOwn(id, new ObservedItem(item, IdKey.Of(parentId), name, isFolder, isFolder ? UInt128.Zero : IdKey.Of(revisionId), false), sha256);
    }

    /// <summary>
    /// A file given a new version by this computer, where only some of its details are known: the rest is as last
    /// recorded. Not recorded if nothing is known of the item's place (it was never recorded).
    /// </summary>
    public void RecordRevision(string id, string? parentId, string? name, string revisionId, byte[]? sha256)
    {
        var item = IdKey.Of(id);
        ObservedItem? seen;
        lock (_lock)
        {
            var last = Current(item).FirstOrDefault(e => !e.Removed);
            seen = parentId is not null && name is not null
                ? new ObservedItem(item, IdKey.Of(parentId), name, false, IdKey.Of(revisionId), false)
                : last is null ? null : new ObservedItem(item, parentId is null ? last.Parent : IdKey.Of(parentId), name ?? last.Name, false, IdKey.Of(revisionId), false);
        }

        if (seen is not null)
        {
            RecordOwn(id, seen, sha256);
        }
    }

    /// <summary>An item renamed or moved by this computer. Its version and content are as last recorded.</summary>
    public void RecordMoved(string id, string newParentId, string newName, bool? isFolder = null, string? revisionId = null)
    {
        var item = IdKey.Of(id);
        ObservedItem seen;
        byte[]? sha256 = null;
        lock (_lock)
        {
            var last = Current(item).FirstOrDefault(e => !e.Removed);
            var folder = isFolder ?? last?.IsFolder ?? false;
            var revision = folder ? UInt128.Zero : revisionId is not null ? IdKey.Of(revisionId) : last?.Revision ?? UInt128.Zero;
            sha256 = last is not null && last.Revision == revision ? last.Sha256 : null;
            seen = new ObservedItem(item, IdKey.Of(newParentId), newName, folder, revision, false);
        }

        RecordOwn(id, seen, sha256);
    }

    /// <summary>An item removed (to the Drive's trash) by this computer.</summary>
    public void RecordRemoved(string id)
    {
        var item = IdKey.Of(id);
        bool isFolder;
        lock (_lock)
        {
            isFolder = Current(item).FirstOrDefault()?.IsFolder ?? false;
        }

        RecordOwn(id, ObservedItem.Gone(item, isFolder), null);
    }

    private void RecordOwn(string id, ObservedItem seen, byte[]? sha256)
    {
        lock (_lock)
        {
            _ids[seen.Item] = id;
            var version = Current(seen.Item).Where(e => e.Version > 0).Select(e => e.Version).DefaultIfEmpty(0).Max() + 1;
            _own[seen.Item] = seen.ToEntry(sha256, version, _now());
            _ownSinceBase.Add(seen.Item);
            _changeCount++;
            _childrenIndex = null;
            _accepted.Remove(seen.Item);
            Release(seen.Item);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    // --- Deciding.

    /// <summary>Remembers the Drive ID behind a key, for an item this computer has seen.</summary>
    public void Remember(string id)
    {
        lock (_lock)
        {
            _ids.TryAdd(IdKey.Of(id), id);
        }
    }

    public string? IdOf(UInt128 item)
    {
        lock (_lock)
        {
            return _ids.GetValueOrDefault(item);
        }
    }

    /// <summary>Whether some DA Drive of the user's left the item as the Drive shows it now (or the user accepted it so).</summary>
    public bool Vouches(ObservedItem seen)
    {
        lock (_lock)
        {
            if (_accepted.TryGetValue(seen.Item, out var accepted) && accepted == seen)
            {
                return true;
            }

            var current = Current(seen.Item);

            // An item no DA Drive knows of, gone: there is nothing of it here to keep.
            return current.Count == 0 ? seen.Removed : current.Any(e => e.Matches(seen));
        }
    }

    /// <summary>Whether a DA Drive knows of this item at all (recorded it, or found it at the start).</summary>
    public bool Knows(UInt128 item)
    {
        lock (_lock)
        {
            return Current(item).Count > 0;
        }
    }

    /// <summary>Whether the folder is the sync folder's own Drive folder or, as recorded, inside it.</summary>
    public bool IsInside(UInt128 folder, UInt128 syncRoot)
    {
        lock (_lock)
        {
            for (var (current, depth) = (folder, 0); depth < MaxDepth; depth++)
            {
                if (current == syncRoot)
                {
                    return true;
                }

                var entry = Current(current).FirstOrDefault(e => !e.Removed && e.IsFolder);
                if (entry is null)
                {
                    return false;
                }

                current = entry.Parent;
            }

            return false;
        }
    }

    /// <summary>Whether the item, as last recorded, is inside the sync folder.</summary>
    public bool IsRecordedInside(UInt128 item, UInt128 syncRoot)
    {
        RecordEntry? entry;
        lock (_lock)
        {
            entry = Current(item).FirstOrDefault(e => !e.Removed);
        }

        return entry is not null && IsInside(entry.Parent, syncRoot);
    }

    /// <summary>The items recorded as being in this folder now, with their Drive IDs where this computer knows them.</summary>
    public IReadOnlyList<(string Id, bool IsFolder, string Name)> RecordedChildren(UInt128 folder)
    {
        lock (_lock)
        {
            if (_childrenIndex is null)
            {
                // Built when first asked after a change: a sync engine lists many folders between changes.
                _childrenIndex = [];
                foreach (var item in AllItems())
                {
                    if (Current(item).FirstOrDefault() is { Removed: false } entry)
                    {
                        if (!_childrenIndex.TryGetValue(entry.Parent, out var list))
                        {
                            list = [];
                            _childrenIndex[entry.Parent] = list;
                        }

                        list.Add(item);
                    }
                }
            }

            var children = new List<(string, bool, string)>();
            foreach (var item in _childrenIndex.GetValueOrDefault(folder) ?? [])
            {
                if (_ids.TryGetValue(item, out var id) && Current(item).FirstOrDefault() is { Removed: false } entry)
                {
                    children.Add((id, entry.IsFolder, entry.Name));
                }
            }

            return children;
        }
    }

    /// <summary>What a download of this version of a file (null: the version recorded as current) must hold.</summary>
    public ContentExpectation ExpectedContent(UInt128 item, UInt128? version)
    {
        lock (_lock)
        {
            var revision = version ?? Current(item).FirstOrDefault(e => !e.Removed && !e.IsFolder)?.Revision ?? UInt128.Zero;
            if (_badContent.Contains((item, revision)))
            {
                return new ContentExpectation(false, null, false);
            }

            if (_accepted.TryGetValue(item, out var accepted) && !accepted.Removed && accepted.Revision == revision)
            {
                return new ContentExpectation(true, null, true);
            }

            var matching = Current(item).Where(e => !e.Removed && !e.IsFolder && e.Revision == revision).ToList();
            if (matching.Count == 0)
            {
                return new ContentExpectation(false, null, false);
            }

            return new ContentExpectation(true, matching.FirstOrDefault(e => e.Sha256 is not null)?.Sha256, false);
        }
    }

    /// <summary>A version the user accepted here was downloaded and checked: its content is recorded for the other computers.</summary>
    public void AcceptedContentArrived(string id, byte[] sha256)
    {
        var item = IdKey.Of(id);
        ObservedItem? accepted;
        lock (_lock)
        {
            accepted = _accepted.GetValueOrDefault(item);
        }

        if (accepted is { Removed: false })
        {
            RecordOwn(id, accepted, sha256);
        }
    }

    /// <summary>A download's content is not what a DA Drive recorded for that version: it is never taken, and is held.</summary>
    public void ContentDiffers(string id, int folderId, ObservedItem seen, string name)
    {
        lock (_lock)
        {
            _badContent.Add((seen.Item, seen.Revision));
        }

        Hold(id, folderId, seen, name, HeldChangeKind.ContentDiffers);
    }

    // --- Held changes.

    /// <summary>Holds a change no DA Drive recorded (one already held keeps its first time).</summary>
    public void Hold(string id, int folderId, ObservedItem seen, string name, HeldChangeKind? kind = null)
    {
        lock (_lock)
        {
            _ids[seen.Item] = id;
            if (_held.TryGetValue(seen.Item, out var already) && already.Seen == seen && kind is null)
            {
                return;
            }

            var current = Current(seen.Item);
            var shownName = seen.Removed ? current.FirstOrDefault(e => !e.Removed)?.Name ?? already?.Name ?? name : name;
            var what = kind ?? (current.Count == 0 ? HeldChangeKind.New
                : seen.Removed ? HeldChangeKind.Removed
                : current.Any(e => !e.Removed && e.Parent == seen.Parent && e.Name == seen.Name) ? HeldChangeKind.Changed
                : HeldChangeKind.Moved);
            _held[seen.Item] = new HeldChange(id, folderId, seen, what, shownName, already?.SinceUtc ?? _now());
        }

        HeldChanged?.Invoke(this, EventArgs.Empty);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The user looked at a held change and accepts it as it was shown. It is recorded, so the other computers take it
    /// without asking; a new version of a file is recorded once it is downloaded here, with the content it turns out to have.
    /// </summary>
    /// <returns>The change, to be passed on to the sync engine; null if it is no longer held.</returns>
    public HeldChange? Accept(UInt128 item)
    {
        HeldChange? held;
        lock (_lock)
        {
            if (!_held.Remove(item, out held))
            {
                return null;
            }

            _badContent.Remove((item, held.Seen.Revision));
            var seen = held.Seen;
            var current = Current(item);
            var newContent = !seen.Removed && !seen.IsFolder && !current.Any(e => !e.Removed && e.Revision == seen.Revision);
            if (newContent || held.Kind == HeldChangeKind.ContentDiffers)
            {
                _accepted[item] = seen;
            }
            else
            {
                var sha256 = current.FirstOrDefault(e => !e.Removed && e.Revision == seen.Revision)?.Sha256;
                var version = current.Where(e => e.Version > 0).Select(e => e.Version).DefaultIfEmpty(0).Max() + 1;
                _own[item] = seen.ToEntry(sha256, version, _now());
                _ownSinceBase.Add(item);
                _changeCount++;
                _childrenIndex = null;
            }
        }

        HeldChanged?.Invoke(this, EventArgs.Empty);
        Changed?.Invoke(this, EventArgs.Empty);

        return held;
    }

    /// <summary>The held changes that some DA Drive has since recorded: taken off the list, to be passed on to the sync engine.</summary>
    public IReadOnlyList<HeldChange> TakeVouched()
    {
        List<HeldChange> vouched;
        lock (_lock)
        {
            vouched = [.. _held.Values.Where(h => h.Kind != HeldChangeKind.ContentDiffers && Current(h.Seen.Item).Any(e => e.Matches(h.Seen)))];
            foreach (var change in vouched)
            {
                _held.Remove(change.Seen.Item);
            }
        }

        if (vouched.Count > 0)
        {
            HeldChanged?.Invoke(this, EventArgs.Empty);
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return vouched;
    }

    /// <summary>Takes off the list held changes of an item the Drive now shows as a DA Drive left it.</summary>
    public void Passed(ObservedItem seen)
    {
        bool removed;
        lock (_lock)
        {
            removed = _held.TryGetValue(seen.Item, out var held) && held.Kind != HeldChangeKind.ContentDiffers && Release(seen.Item);
        }

        if (removed)
        {
            HeldChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Forgets the held changes of a sync folder that is no longer synced.</summary>
    public void ForgetFolder(int folderId)
    {
        bool any;
        lock (_lock)
        {
            var items = _held.Values.Where(h => h.FolderId == folderId).Select(h => h.Seen.Item).ToList();
            items.ForEach(i => _held.Remove(i));
            any = items.Count > 0;
        }

        if (any)
        {
            HeldChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private bool Release(UInt128 item) => _held.Remove(item);

    // --- Record files.

    /// <summary>
    /// The record files this computer should write now: all its entries (when there is no such file yet, or what changed
    /// since grew large next to it), or what changed since the last one. Each takes the next number in this computer's
    /// sequence; <see cref="Written"/> confirms them once they are on the Drive.
    /// </summary>
    public IReadOnlyList<RecordsFile> NextFiles()
    {
        lock (_lock)
        {
            var now = _now();
            var sequence = _sequence;
            if (_baseSequence < 0 || _ownSinceBase.Count > Math.Max(2000, (_own.Count - _ownSinceBase.Count) / 4))
            {
                var kept = _own.Values.Where(e => !e.Removed || now - e.RecordedUtc < RemovalKeptFor).ToList();
                var baseFile = new RecordsFile(RecordsFileKind.Base, Computer, ComputerName, sequence + 1, sequence + 1, kept);
                var empty = new RecordsFile(RecordsFileKind.Recent, Computer, ComputerName, sequence + 2, sequence + 1, []);

                return [baseFile, empty];
            }

            var recent = _ownSinceBase.Select(i => _own[i]).ToList();

            return [new RecordsFile(RecordsFileKind.Recent, Computer, ComputerName, sequence + 1, _baseSequence, recent)];
        }
    }

    /// <summary>
    /// The sequence numbers of files about to be written are taken, before they are: kept with the records, a number is
    /// never given to two different files, even if DA Drive stops between writing a file and recording that it did. (The
    /// other computers take only files numbered higher than any they have read; a gap is no harm.)
    /// </summary>
    public void Reserve(IReadOnlyList<RecordsFile> files)
    {
        lock (_lock)
        {
            _sequence = Math.Max(_sequence, files.Max(f => f.Sequence));
        }
    }

    /// <summary>How many entries the records hold here in all: saving them takes longer the more there are.</summary>
    public int EntryCount
    {
        get
        {
            lock (_lock)
            {
                return _own.Count + _starting.Count + _others.Values.Sum(o => o.BaseEntries.Count + o.RecentEntries.Count);
            }
        }
    }

    /// <summary>The files given by <see cref="NextFiles"/> are on the Drive.</summary>
    /// <param name="changeCount">The <see cref="ChangeCount"/> when they were made: what was recorded since still waits to be sent.</param>
    public void Written(IReadOnlyList<RecordsFile> files, long changeCount)
    {
        lock (_lock)
        {
            foreach (var file in files)
            {
                _sequence = Math.Max(_sequence, file.Sequence);
                if (file.Kind != RecordsFileKind.Base)
                {
                    // A file of changes holds every change since the last file of all entries, and the next one will
                    // again: nothing is taken off what is still to be sent with it.
                    continue;
                }

                _baseSequence = file.Sequence;
                var sent = file.Entries.ToHashSet();
                var now = _now();
                foreach (var (item, entry) in _own.ToList())
                {
                    if (sent.Contains(entry))
                    {
                        _ownSinceBase.Remove(item);
                    }
                    else if (entry.Removed && now - entry.RecordedUtc >= RemovalKeptFor)
                    {
                        _own.Remove(item);
                        _ownSinceBase.Remove(item);
                        _childrenIndex = null;
                    }
                }
            }

            _sentChangeCount = Math.Max(_sentChangeCount, changeCount);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Takes in another computer's record file. One older than one already read from that computer (a server offering
    /// an earlier file again) is not used.
    /// </summary>
    /// <returns>Whether it was taken in.</returns>
    public bool Received(RecordsFile file)
    {
        if (file.Computer == Computer)
        {
            return false;
        }

        lock (_lock)
        {
            if (!_others.TryGetValue(file.Computer, out var other))
            {
                other = new OtherComputer(file.Computer);
                _others[file.Computer] = other;
            }

            if (file.Kind == RecordsFileKind.Base)
            {
                if (file.Sequence <= other.BaseSequence)
                {
                    return false;
                }

                other.BaseSequence = file.Sequence;
                other.BaseEntries = file.Entries.ToDictionary(e => e.Item);
                other.RecentEntries = [];
                other.RecentSequence = Math.Max(other.RecentSequence, file.Sequence);
            }
            else
            {
                // A file of changes counts only on top of the file of all entries it follows.
                if (file.Sequence <= other.RecentSequence || file.BaseSequence != other.BaseSequence)
                {
                    return false;
                }

                other.RecentSequence = file.Sequence;
                other.RecentEntries = file.Entries.ToDictionary(e => e.Item);
            }

            other.Name = file.ComputerName;
            other.LastReadUtc = _now();
            _childrenIndex = null;
        }

        Changed?.Invoke(this, EventArgs.Empty);

        return true;
    }

    /// <summary>The newest of another computer's record files read so far, by kind, so as never to take an older one.</summary>
    public (long Base, long Recent) SequencesOf(Guid computer)
    {
        lock (_lock)
        {
            return _others.TryGetValue(computer, out var other) ? (other.BaseSequence, other.RecentSequence) : (-1, -1);
        }
    }

    // --- The current state of an item.

    /// <summary>An item's entries with the highest change count across all computers; the starting point if none.</summary>
    private List<RecordEntry> Current(UInt128 item)
    {
        var candidates = new List<RecordEntry>(_others.Count + 1);
        if (_own.TryGetValue(item, out var own))
        {
            candidates.Add(own);
        }

        foreach (var other in _others.Values)
        {
            if (other.Get(item) is { } entry)
            {
                candidates.Add(entry);
            }
        }

        if (candidates.Count == 0)
        {
            return _starting.TryGetValue(item, out var starting) ? [starting] : [];
        }

        var highest = candidates.Max(e => e.Version);

        return [.. candidates.Where(e => e.Version == highest)];
    }

    private IEnumerable<UInt128> AllItems() =>
        _own.Keys.Concat(_starting.Keys).Concat(_others.Values.SelectMany(o => o.Items)).Distinct();

    // --- Kept on this computer (in the vault).

    public byte[] Serialize()
    {
        lock (_lock)
        {
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(StateFormat);
                writer.Write(_sequence);
                writer.Write(_baseSequence);
                writer.Write(_changeCount);
                writer.Write(_sentChangeCount);
                writer.Write(RecordsFolderId ?? string.Empty);
                WriteEntries(writer, _own.Values);
                writer.Write7BitEncodedInt(_ownSinceBase.Count);
                foreach (var item in _ownSinceBase)
                {
                    WriteKey(writer, item);
                }

                WriteEntries(writer, _starting.Values);
                writer.Write7BitEncodedInt(_others.Count);
                foreach (var other in _others.Values)
                {
                    writer.Write(other.Id.ToByteArray(bigEndian: true));
                    writer.Write(other.Name);
                    writer.Write(other.BaseSequence);
                    writer.Write(other.RecentSequence);
                    writer.Write(other.LastReadUtc.ToBinary());
                    WriteEntries(writer, other.BaseEntries.Values);
                    WriteEntries(writer, other.RecentEntries.Values);
                }

                writer.Write7BitEncodedInt(_ids.Count);
                foreach (var (item, id) in _ids)
                {
                    WriteKey(writer, item);
                    writer.Write(id);
                }

                writer.Write7BitEncodedInt(_accepted.Count);
                foreach (var seen in _accepted.Values)
                {
                    WriteObserved(writer, seen);
                }

                writer.Write7BitEncodedInt(_badContent.Count);
                foreach (var (item, revision) in _badContent)
                {
                    WriteKey(writer, item);
                    WriteKey(writer, revision);
                }

                writer.Write7BitEncodedInt(_held.Count);
                foreach (var held in _held.Values)
                {
                    writer.Write(held.Id);
                    writer.Write(held.FolderId);
                    WriteObserved(writer, held.Seen);
                    writer.Write((byte)held.Kind);
                    writer.Write(held.Name);
                    writer.Write(held.SinceUtc.ToBinary());
                }

                writer.Write7BitEncodedInt(_startedRoots.Count);
                foreach (var root in _startedRoots)
                {
                    writer.Write(root);
                }
            }

            return stream.ToArray();
        }
    }

    /// <exception cref="InvalidDataException">The data is not records this version can read.</exception>
    public void Restore(byte[] data)
    {
        try
        {
            using var reader = new BinaryReader(new MemoryStream(data), Encoding.UTF8);
            if (reader.ReadByte() != StateFormat)
            {
                throw new InvalidDataException("Records of a format this version does not know");
            }

            lock (_lock)
            {
                _childrenIndex = null;
                _sequence = reader.ReadInt64();
                _baseSequence = reader.ReadInt64();
                _changeCount = reader.ReadInt64();
                _sentChangeCount = reader.ReadInt64();
                var folder = reader.ReadString();
                RecordsFolderId = folder.Length > 0 ? folder : null;
                foreach (var entry in ReadEntries(reader))
                {
                    _own[entry.Item] = entry;
                }

                for (var i = reader.Read7BitEncodedInt(); i > 0; i--)
                {
                    _ownSinceBase.Add(ReadKey(reader));
                }

                foreach (var entry in ReadEntries(reader))
                {
                    _starting[entry.Item] = entry;
                }

                for (var i = reader.Read7BitEncodedInt(); i > 0; i--)
                {
                    var other = new OtherComputer(new Guid(reader.ReadBytes(16), bigEndian: true))
                    {
                        Name = reader.ReadString(),
                        BaseSequence = reader.ReadInt64(),
                        RecentSequence = reader.ReadInt64(),
                        LastReadUtc = DateTime.FromBinary(reader.ReadInt64()),
                    };
                    other.BaseEntries = ReadEntries(reader).ToDictionary(e => e.Item);
                    other.RecentEntries = ReadEntries(reader).ToDictionary(e => e.Item);
                    _others[other.Id] = other;
                }

                for (var i = reader.Read7BitEncodedInt(); i > 0; i--)
                {
                    var item = ReadKey(reader);
                    _ids[item] = reader.ReadString();
                }

                for (var i = reader.Read7BitEncodedInt(); i > 0; i--)
                {
                    var seen = ReadObserved(reader);
                    _accepted[seen.Item] = seen;
                }

                for (var i = reader.Read7BitEncodedInt(); i > 0; i--)
                {
                    _badContent.Add((ReadKey(reader), ReadKey(reader)));
                }

                for (var i = reader.Read7BitEncodedInt(); i > 0; i--)
                {
                    var id = reader.ReadString();
                    var folderId = reader.ReadInt32();
                    var seen = ReadObserved(reader);
                    var kind = (HeldChangeKind)reader.ReadByte();
                    var name = reader.ReadString();
                    var since = DateTime.FromBinary(reader.ReadInt64());
                    _held[seen.Item] = new HeldChange(id, folderId, seen, kind, name, since);
                }

                for (var i = reader.Read7BitEncodedInt(); i > 0; i--)
                {
                    _startedRoots.Add(reader.ReadString());
                }
            }
        }
        catch (Exception ex) when (ex is EndOfStreamException or ArgumentException or IOException or OverflowException)
        {
            throw new InvalidDataException("The records could not be read", ex);
        }
    }

    private static void WriteEntries(BinaryWriter writer, IEnumerable<RecordEntry> entries)
    {
        var list = entries as ICollection<RecordEntry> ?? [.. entries];
        writer.Write7BitEncodedInt(list.Count);
        foreach (var e in list)
        {
            WriteKey(writer, e.Item);
            WriteKey(writer, e.Parent);
            WriteKey(writer, e.Revision);
            writer.Write((byte)((e.IsFolder ? 1 : 0) | (e.Removed ? 2 : 0) | (e.Sha256 is not null ? 4 : 0)));
            writer.Write7BitEncodedInt64(e.Version);
            writer.Write(e.RecordedUtc.ToBinary());
            writer.Write(e.Name);
            if (e.Sha256 is { } sha256)
            {
                writer.Write(sha256);
            }
        }
    }

    private static List<RecordEntry> ReadEntries(BinaryReader reader)
    {
        var count = reader.Read7BitEncodedInt();
        var entries = new List<RecordEntry>(Math.Min(count, 1 << 20));
        for (var i = 0; i < count; i++)
        {
            var item = ReadKey(reader);
            var parent = ReadKey(reader);
            var revision = ReadKey(reader);
            var flags = reader.ReadByte();
            var version = reader.Read7BitEncodedInt64();
            var recorded = DateTime.FromBinary(reader.ReadInt64());
            var name = reader.ReadString();
            var sha256 = (flags & 4) != 0 ? reader.ReadBytes(32) : null;
            entries.Add(new RecordEntry(item, parent, name, (flags & 1) != 0, revision, sha256, version, (flags & 2) != 0, recorded));
        }

        return entries;
    }

    private static void WriteObserved(BinaryWriter writer, ObservedItem seen)
    {
        WriteKey(writer, seen.Item);
        WriteKey(writer, seen.Parent);
        WriteKey(writer, seen.Revision);
        writer.Write((byte)((seen.IsFolder ? 1 : 0) | (seen.Removed ? 2 : 0)));
        writer.Write(seen.Name);
    }

    private static ObservedItem ReadObserved(BinaryReader reader)
    {
        var item = ReadKey(reader);
        var parent = ReadKey(reader);
        var revision = ReadKey(reader);
        var flags = reader.ReadByte();
        var name = reader.ReadString();

        return new ObservedItem(item, parent, name, (flags & 1) != 0, revision, (flags & 2) != 0);
    }

    private static void WriteKey(BinaryWriter writer, UInt128 key)
    {
        Span<byte> buffer = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(buffer, key);
        writer.Write(buffer);
    }

    private static UInt128 ReadKey(BinaryReader reader)
    {
        Span<byte> buffer = stackalloc byte[16];
        if (reader.Read(buffer) != 16)
        {
            throw new EndOfStreamException();
        }

        return BinaryPrimitives.ReadUInt128BigEndian(buffer);
    }
}
