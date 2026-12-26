// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using System.Text;
using DADrive.Encryption;

namespace DADrive.Core.Records;

/// <summary>A change on the Drive that no DA Drive recorded, held until the user looks at it.</summary>
/// <param name="Id">The item's Drive ID.</param>
/// <param name="FolderId">The sync folder it is in.</param>
/// <param name="Seen">The item as the Drive showed it.</param>
/// <param name="Kind">What changed: <see cref="HeldChangeKind"/>.</param>
/// <param name="Name">Its name as the Drive gave it (for a removal, the last one known), for showing.</param>
internal sealed record HeldChange(string Id, int FolderId, ObservedItem Seen, HeldChangeKind Kind, string Name, DateTime SinceUtc)
{
    /// <summary>
    /// Stands for exactly this state of the item (place, name, version, or gone): what the app shows carries it, and an
    /// answer counts only for the state it was given for.
    /// </summary>
    public string Token
    {
        get
        {
            Span<byte> data = stackalloc byte[49];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt128BigEndian(data, Seen.Item);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt128BigEndian(data[16..], Seen.Parent);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt128BigEndian(data[32..], Seen.Revision);
            data[48] = (byte)((Seen.IsFolder ? 1 : 0) | (Seen.Removed ? 2 : 0) | ((int)Kind << 2));
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            hash.AppendData(data);
            hash.AppendData(Encoding.UTF8.GetBytes(Seen.Name));

            return Convert.ToHexStringLower(hash.GetHashAndReset().AsSpan(0, 8));
        }
    }
}

/// <summary>What became of a record file read from another computer.</summary>
internal enum ReceivedFile
{
    /// <summary>Newer than what was read before: taken in.</summary>
    Taken,

    /// <summary>What was already read, or a file of changes on top of a file of all entries not read (the computer was writing): nothing to take.</summary>
    Nothing,

    /// <summary>Older than one already read from that computer: an earlier file put back. Never used.</summary>
    Older,

    /// <summary>
    /// A file of changes on top of a file of all entries that has not been read (it could not be fetched, or the
    /// computer was between writing the two): not used yet, and to be read again once that file is in.
    /// </summary>
    Waiting,
}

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

    /// <summary>The newest file of changes actually read from it (<see cref="RecentSequence"/> also moves with a file of all entries).</summary>
    public long RecentFileSequence { get; set; } = -1;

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

    /// <summary>For a folder out of the sync folders by a move, not a removal: that is never long ago (<see cref="LeftSince(UInt128, Dictionary{UInt128, DateTime?})"/>).</summary>
    private static readonly DateTime MovedOut = DateTime.MaxValue;

    // Local state only. Format 3 remembers which sync folder is waiting for each accepted change.
    private const byte StateFormat = 3;
    private const int MaxDepth = 256;

    // Each acceptance gets its own identity, even for the same item in the same folder.
    internal sealed class PendingRelease(string id, bool removed, int folderId)
    {
        private HashSet<int>? _listed;

        public string Id { get; } = id;
        public bool Removed { get; } = removed;
        public int FolderId { get; } = folderId;
        public bool NeedsListing { get; set; }

        public bool Listed(int folder, IReadOnlyCollection<int>? possibleOwners)
        {
            if (FolderId != 0) return FolderId == folder;

            // Format 2 had no owner. Unless an engine sees the item first, all its possible
            // folders must finish a comparison that began after this release started waiting.
            (_listed ??= []).Add(folder);
            return possibleOwners is { Count: > 0 } && possibleOwners.All(_listed.Contains);
        }
    }

    internal readonly record struct Listing(int FolderId, IReadOnlyList<PendingRelease> Releases)
    {
        public int Count => Releases.Count;
    }

    private readonly Lock _lock = new();

    /// <summary>The version of each record file read for these records (<see cref="WasRead"/>).</summary>
    private readonly Dictionary<string, string> _filesRead = new(StringComparer.Ordinal);
    private readonly Dictionary<UInt128, RecordEntry> _own = [];
    private readonly HashSet<UInt128> _ownSinceBase = [];
    private readonly Dictionary<Guid, OtherComputer> _others = [];
    private readonly Dictionary<UInt128, RecordEntry> _starting = [];
    private readonly Dictionary<UInt128, string> _ids = [];
    private readonly Dictionary<UInt128, ObservedItem> _accepted = [];
    private readonly HashSet<(UInt128 Item, UInt128 Revision)> _badContent = [];
    private readonly Dictionary<UInt128, HeldChange> _held = [];
    private readonly Dictionary<UInt128, PendingRelease> _releasing = [];
    private readonly HashSet<string> _startedRoots = new(StringComparer.Ordinal);

    /// <summary>The sync folders' own folders on the Drive: those started, and those an engine is held to these records in.</summary>
    private readonly HashSet<UInt128> _roots = [];
    private readonly Func<DateTime> _now;
    private long _sequence;
    private long _baseSequence = -1;
    private long _changeCount;
    private long _sentChangeCount;
    private Dictionary<UInt128, List<UInt128>>? _childrenIndex;

    public ChangeRecords(DADriveCode code, Guid computer, string computerName, Func<DateTime>? now = null)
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

    public DADriveCode Code { get; }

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

    /// <summary>Whether this computer has a file of all its entries on the Drive, as far as it knows.</summary>
    public bool HasWrittenAll
    {
        get
        {
            lock (_lock)
            {
                return _baseSequence >= 0;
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

    /// <summary>Whether a change of an item, other than its removal, is held for the user's answer.</summary>
    public bool HoldsChangeOf(UInt128 item)
    {
        lock (_lock)
        {
            return _held.TryGetValue(item, out var held) && !held.Seen.Removed;
        }
    }

    /// <summary>
    /// The held changes that wait for the user, or for another computer's record of them. Not those of items whose folder
    /// has left the sync folders since, by a DA Drive's own record (moved to the trash, or out): there is nothing here for
    /// such a change to be made to, and nothing on the Drive to answer about. Until 26 December they stayed on the list
    /// for good, the change feed speaking of the folder only. They are kept (<see cref="HeldOrLeft"/>) and count again
    /// with the folder back in a sync folder: whatever shows it to an engine then may say nothing of what is in it.
    /// </summary>
    public IReadOnlyList<HeldChange> Held
    {
        get
        {
            lock (_lock)
            {
                var known = new Dictionary<UInt128, DateTime?>();

                return [.. _held.Values.Where(h => LeftSince(h, known) is null).OrderBy(h => h.SinceUtc)];
            }
        }
    }

    /// <summary>
    /// Whether any change is held, whether it counts or not: for what is asked at every change held, of which there may
    /// be tens of thousands at once.
    /// </summary>
    public bool HoldsAnything
    {
        get
        {
            lock (_lock)
            {
                return _held.Count > 0;
            }
        }
    }

    /// <summary>Whether a change that counts (<see cref="Held"/>) is held in a sync folder; since a time, if one is given.</summary>
    public bool HoldsIn(int folderId, DateTime? after = null)
    {
        lock (_lock)
        {
            var known = new Dictionary<UInt128, DateTime?>();

            return _held.Values.Any(h => h.FolderId == folderId && (after is not { } since || h.SinceUtc > since) && LeftSince(h, known) is null);
        }
    }

    /// <summary>Every held change, those of items whose folder has left the sync folders too.</summary>
    public IReadOnlyList<HeldChange> HeldOrLeft
    {
        get
        {
            lock (_lock)
            {
                return [.. _held.Values.OrderBy(h => h.SinceUtc)];
            }
        }
    }

    /// <summary>
    /// Since when what a held change is of has been out of the sync folders, by what DA Drives recorded; null if it is
    /// not. Of an item they know, that is for its recorded place to say: the server's word that it is elsewhere is the
    /// very change that is held.
    /// </summary>
    private DateTime? LeftSince(HeldChange held, Dictionary<UInt128, DateTime?> known)
    {
        DateTime? recorded = null;
        foreach (var entry in Current(held.Seen.Item).Where(e => !e.Removed))
        {
            // Two computers that recorded it at the same time may differ on where it is: it is here if either has it here.
            if (LeftSince(entry.Parent, known) is not { } since)
            {
                return null;
            }

            recorded = since;
        }

        return held.Seen.Removed ? recorded : LeftSince(held.Seen.Parent, known);
    }

    /// <summary>
    /// Since when a folder has been out of the sync folders: DA Drives recorded it, or a folder above it, as removed (the
    /// time of that), or as being in a folder that is in none of them (<see cref="MovedOut"/>). Null if it is in one. A
    /// folder they know nothing of has not left, as far as anyone here can say; nor has one two computers recorded in
    /// different places at the same time: what is held in it goes on being shown.
    /// </summary>
    private DateTime? LeftSince(UInt128 folder, Dictionary<UInt128, DateTime?> known)
    {
        var walked = new List<UInt128>();
        var current = folder;
        DateTime? left = null;
        for (var depth = 0; depth < MaxDepth && !_roots.Contains(current); depth++)
        {
            if (known.TryGetValue(current, out left))
            {
                break;
            }

            var entries = Current(current);
            if (entries.Count == 0)
            {
                // Outside, where a record led here.
                left = depth > 0 ? MovedOut : null;
                break;
            }

            walked.Add(current);
            var there = entries.Where(e => !e.Removed).Select(e => e.Parent).Distinct().Take(2).ToList();
            if (there.Count == 0)
            {
                left = entries.Max(e => e.RecordedUtc);
                break;
            }

            if (there.Count > 1)
            {
                break;
            }

            current = there[0];
        }

        walked.ForEach(step => known[step] = left);

        return left;
    }

    /// <summary>
    /// Drops the held changes of items whose folder was removed so long ago that the record of its removal may be dropped
    /// too, which is all that says so. By the time of the removal, not of the change: one held for months would otherwise
    /// go as soon as its folder does, and be shown nowhere should that come back the next day. One whose folder was moved
    /// out is kept: that record stays. Called under the lock, before entries go.
    /// </summary>
    private void DropHeldLongLeft()
    {
        if (_held.Count > 0)
        {
            var known = new Dictionary<UInt128, DateTime?>();
            var before = _now() - RemovalKeptFor;
            foreach (var held in _held.Values.Where(h => LeftSince(h, known) <= before).ToList())
            {
                _held.Remove(held.Seen.Item);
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
            _roots.Add(IdKey.Of(syncRootId));
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The sync folder is no longer synced: if it is again, its starting point is read again.</summary>
    public void ForgetStarted(string syncRootId)
    {
        lock (_lock)
        {
            _startedRoots.Remove(syncRootId);
            _roots.Remove(IdKey.Of(syncRootId));

            // What was found in it at the start goes with it: nothing here asks about it any more.
            var byParent = _starting.Values.ToLookup(e => e.Parent);
            var pending = new Stack<UInt128>([IdKey.Of(syncRootId)]);
            while (pending.TryPop(out var folder))
            {
                foreach (var entry in byParent[folder])
                {
                    if (_starting.Remove(entry.Item) && entry.IsFolder)
                    {
                        pending.Push(entry.Item);
                    }
                }
            }

            _childrenIndex = null;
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

            // One a DA Drive has recorded already (read before the walk came to it) is that record's: how it was found
            // here says nothing more of it, as when the record is read after (fifth review, R18). Kept, it spoke for the
            // item again once that record's removal was dropped.
            if (_own.ContainsKey(item) || _others.Values.Any(o => o.Get(item) is not null))
            {
                return;
            }

            _starting[item] = new RecordEntry(item, IdKey.Of(parentId), name, isFolder, isFolder ? UInt128.Zero : IdKey.Of(revisionId), null, 0, false, _now());
            _childrenIndex = null;
        }
    }

    /// <summary>
    /// Early archive builds recorded plain names in this computer's account records. Remove those entries from
    /// the next published base. Keep their IDs and revisions locally as a starting point, so opening the archive
    /// later still checks against what we knew, even if its key is currently away.
    /// </summary>
    public void ProtectArchive(string rootId, NameCipher? names)
    {
        var changed = false;
        lock (_lock)
        {
            var root = IdKey.Of(rootId);
            var entries = _own.Values.Concat(_starting.Values)
                .Where(e => !e.Removed && e.Name != FolderHeader.FileName && !NameCipher.HasEncryptedForm(e.Name)
                    && IsInside(e.Parent, root)).ToList();
            foreach (var entry in entries)
            {
                if (_own.Remove(entry.Item))
                {
                    _ownSinceBase.Remove(entry.Item);
                    _baseSequence = -1;
                    _changeCount++;
                    changed = true;
                }

                // The old digest was of plaintext and cannot be used to verify ciphertext.
                var name = names is not null && NameCipher.CanEncrypt(entry.Name) ? names.Encrypt(entry.Name) : entry.Name;
                _starting[entry.Item] = entry with { Name = name, Sha256 = null, Version = 0 };
                changed |= name != entry.Name;
            }

            if (changed)
            {
                _childrenIndex = null;
            }
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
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

    /// <summary>
    /// An item put back from the Drive's trash by this computer, as it is on the Drive now. A file's content is the one
    /// recorded for that version, where some computer's records still have it.
    /// </summary>
    public void RecordRestored(string id, string parentId, string name, bool isFolder, string? revisionId)
    {
        var item = IdKey.Of(id);
        var revision = isFolder ? UInt128.Zero : IdKey.Of(revisionId);
        byte[]? sha256 = null;
        if (!isFolder)
        {
            lock (_lock)
            {
                sha256 = _others.Values.Select(other => other.Get(item)).Append(_own.GetValueOrDefault(item)).Append(_starting.GetValueOrDefault(item))
                    .FirstOrDefault(e => e is { Removed: false, IsFolder: false, Sha256: not null } && e.Revision == revision)?.Sha256;
            }
        }

        RecordOwn(id, new ObservedItem(item, IdKey.Of(parentId), name, isFolder, revision, false), sha256);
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
        bool passOn, heldInIt;
        lock (_lock)
        {
            _ids[seen.Item] = id;
            var version = Current(seen.Item).Where(e => e.Version > 0).Select(e => e.Version).DefaultIfEmpty(0).Max() + 1;
            _own[seen.Item] = seen.ToEntry(sha256, version, _now());
            _ownSinceBase.Add(seen.Item);
            _changeCount++;
            _childrenIndex = null;
            _accepted.Remove(seen.Item);

            // Once a DA Drive has recorded an item, how it was found at the start says nothing more about it: when the
            // record of its removal is later dropped, the item is one no DA Drive knows of, not one "as found".
            _starting.Remove(seen.Item);

            // Held meanwhile: the change feed told of this very change before it was recorded here (a change made on
            // the Drive page is recorded when the Drive's answer is back, and the feed can be read in between). The
            // gate held it and dropped the feed's entry, so the engine has not been shown it: it is passed on again,
            // as a change accepted or vouched for is. Without that it never reached the sync folder.
            passOn = _held.Remove(seen.Item, out var held);
            if (held is not null)
            {
                _releasing[seen.Item] = new(id, seen.Removed, held.FolderId);
            }

            // Its going, or coming back, says whether what is held in a folder still counts.
            heldInIt = seen.IsFolder && _held.Count > 0;
        }

        if (passOn || heldInIt)
        {
            HeldChanged?.Invoke(this, EventArgs.Empty);
        }

        if (passOn)
        {
            ReleaseWanted?.Invoke(this, EventArgs.Empty);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A change was put among those to be passed on to the sync engine, by other than an answer of the user's: whoever passes them on is asked to.</summary>
    public event EventHandler? ReleaseWanted;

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
    /// <summary>
    /// Whether the record file of that name was read for these records at that version. Kept here, not by the service:
    /// a reading for records since turned off marked files as read for those turned on after it, which then skipped
    /// them (a computer's file of all entries among them, and with it every change that computer made).
    /// </summary>
    public bool WasRead(string fileName, string version)
    {
        lock (_lock)
        {
            return _filesRead.TryGetValue(fileName, out var read) && read == version;
        }
    }

    /// <summary>The record file was read for these records at that version: not read again until it changes.</summary>
    public void MarkRead(string fileName, string version)
    {
        lock (_lock)
        {
            _filesRead[fileName] = version;
        }
    }

    /// <summary>The record file is to be read again at the next reading, changed or not.</summary>
    public void MarkUnread(string fileName)
    {
        lock (_lock)
        {
            _filesRead.Remove(fileName);
        }
    }

    /// <summary>Every record file is to be read again (the folder of them was made anew).</summary>
    public void ForgetRead()
    {
        lock (_lock)
        {
            _filesRead.Clear();
        }
    }

    public bool Knows(UInt128 item)
    {
        lock (_lock)
        {
            return Current(item).Count > 0;
        }
    }

    /// <summary>The version of the item's record: it goes up with everything recorded of it. 0 where no DA Drive recorded it.</summary>
    public long VersionOf(string id)
    {
        lock (_lock)
        {
            return Current(IdKey.Of(id)).Select(e => e.Version).DefaultIfEmpty(0).Max();
        }
    }

    /// <summary>Whether the item, as last recorded, is a folder; null if no DA Drive knows of it.</summary>
    public bool? IsFolder(UInt128 item)
    {
        lock (_lock)
        {
            return Current(item).FirstOrDefault()?.IsFolder;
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

    /// <summary>Can a reader receive verified ranges without checking or recording a whole-file checksum?</summary>
    internal bool CanStream(UInt128 item, UInt128 version)
    {
        lock (_lock)
        {
            return !_held.ContainsKey(item) && ExpectedContent(item, version) is { Allowed: true, Sha256: null, RecordAfter: false };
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

    /// <summary>
    /// A version the user accepted here was downloaded and checked: its content is recorded for the other computers.
    /// Only if it is the version accepted now: a download of one accepted before, ending after a later one was, had
    /// its content recorded for the later, which then failed as "content differs" everywhere.
    /// </summary>
    public void AcceptedContentArrived(string id, UInt128 revision, byte[] sha256)
    {
        var item = IdKey.Of(id);
        ObservedItem? accepted;
        lock (_lock)
        {
            accepted = _accepted.GetValueOrDefault(item);
        }

        if (accepted is { Removed: false } && accepted.Revision == revision)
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
    /// <param name="root">The sync folder's own folder on the Drive.</param>
    public void Hold(string id, int folderId, ObservedItem seen, string name, HeldChangeKind? kind = null, UInt128? root = null)
    {
        lock (_lock)
        {
            _ids[seen.Item] = id;
            if (root is { } own)
            {
                _roots.Add(own);
            }

            // Held for another sync folder: the folder it is in went from that one to this one, with it as it was.
            if (_held.TryGetValue(seen.Item, out var already) && already.Seen == seen && already.FolderId == folderId && kind is null)
            {
                return;
            }

            var current = Current(seen.Item);
            var shownName = seen.Removed ? current.FirstOrDefault(e => !e.Removed)?.Name ?? already?.Name ?? name : name;
            var what = kind ?? (current.Count == 0 ? HeldChangeKind.New
                : seen.Removed ? HeldChangeKind.Removed
                : current.Any(e => !e.Removed && e.Parent == seen.Parent && e.Name == seen.Name) ? HeldChangeKind.Changed
                : HeldChangeKind.Moved);

            // Another state of the item than the one held is another change: it waits its own time before it is shown,
            // and an answer given for the earlier one does not count for it.
            var since = already is not null && already.Seen == seen ? already.SinceUtc : _now();
            _held[seen.Item] = new HeldChange(id, folderId, seen, what, shownName, since);
            _releasing.Remove(seen.Item);
        }

        HeldChanged?.Invoke(this, EventArgs.Empty);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The user looked at a held change and accepts it as it was shown. It is recorded, so the other computers take it
    /// without asking; a new version of a file is recorded once it is downloaded here, with the content it turns out to have.
    /// </summary>
    /// <param name="token">The <see cref="HeldChange.Token"/> of the change as it was shown; null accepts whatever is held (tests).</param>
    /// <returns>The change, to be passed on to the sync engine; null if it is no longer held, or is no longer what was shown.</returns>
    public HeldChange? Accept(UInt128 item, string? token = null)
    {
        HeldChange? held;
        lock (_lock)
        {
            if (!_held.TryGetValue(item, out held) || (token is not null && !string.Equals(held.Token, token, StringComparison.Ordinal)))
            {
                return null;
            }

            _held.Remove(item);
            _releasing[item] = new(held.Id, held.Seen.Removed, held.FolderId);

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
                _starting.Remove(item);
            }
        }

        HeldChanged?.Invoke(this, EventArgs.Empty);
        Changed?.Invoke(this, EventArgs.Empty);

        return held;
    }

    /// <summary>
    /// Changes that were accepted, or recorded by another computer since they were held, and still have to reach the sync
    /// engine: kept (and saved) until the engine has been shown the item again, so that one that could not be passed on
    /// at once (the Drive did not answer, DA Drive stopped) is passed on later.
    /// </summary>
    public IReadOnlyList<(string Id, bool Removed)> PendingReleases => Releases(includeWaitingForListing: true);

    public IReadOnlyList<(string Id, bool Removed)> Releases(bool includeWaitingForListing)
    {
        lock (_lock)
        {
            return [.. _releasing.Values.Where(r => includeWaitingForListing || !r.NeedsListing).Select(r => (r.Id, r.Removed))];
        }
    }

    /// <summary>
    /// A retry can outlast any estimate of when the change feed should have delivered an item. Keep its folder
    /// waiting until the item is accounted for. Older records lack the folder ID, so any folder may be its own.
    /// </summary>
    /// <param name="includeUnowned">Count those of older state, which says no folder (not for an archive: such a change is
    /// a sync folder's, and counted for an archive it kept the archive's update from ending).</param>
    public bool HasPendingRelease(int folderId, bool includeUnowned = true)
    {
        lock (_lock)
        {
            return _releasing.Values.Any(r => r.FolderId == folderId || (includeUnowned && r.FolderId == 0));
        }
    }

    /// <summary>The sync folder a pending change is for: 0 for one of older state, which says none; null if none is pending.</summary>
    public int? FolderOfRelease(string id)
    {
        lock (_lock)
        {
            return _releasing.TryGetValue(IdKey.Of(id), out var release) ? release.FolderId : null;
        }
    }

    /// <param name="includeUnowned">Count those of older state, which says no folder (not for an archive, never compared).</param>
    public bool NeedsListing(int folderId, bool includeUnowned = true)
    {
        lock (_lock)
        {
            return _releasing.Values.Any(r => r.NeedsListing && (r.FolderId == folderId || (includeUnowned && r.FolderId == 0)));
        }
    }

    /// <summary>
    /// Stop repeating a delivery that no engine has taken up. Keep it visible until an engine sees it on a
    /// listing or in a later change. On restart pending items get another chance, as do the retry counters.
    /// </summary>
    public void WaitForListing(string id)
    {
        lock (_lock)
        {
            var item = IdKey.Of(id);
            if (!_releasing.TryGetValue(item, out var release)) return;
            release.NeedsListing = true;
        }

        HeldChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The accepted changes of a sync folder that no engine took up and that wait for the folder to be read again (see
    /// <see cref="WaitForListing"/>), with those of older state, which says no folder: taken as the folder's comparison
    /// with the Drive begins, to be let go of once it has listed the folder whole (<see cref="Listed"/>).
    /// </summary>
    public Listing WaitingForListing(int folderId)
    {
        lock (_lock)
        {
            return new(folderId, [.. _releasing.Values.Where(r => r.NeedsListing && (r.FolderId == folderId || r.FolderId == 0))]);
        }
    }

    /// <summary>
    /// Once the whole folder has been listed, an item still waiting was absent. Only clear the
    /// release the comparison began with. The same item may have been accepted again meanwhile.
    /// </summary>
    public void Listed(Listing waited, IReadOnlyCollection<int>? possibleOwners = null)
    {
        var any = false;
        lock (_lock)
        {
            foreach (var release in waited.Releases)
            {
                var item = IdKey.Of(release.Id);
                if (_releasing.TryGetValue(item, out var current) && ReferenceEquals(current, release)
                    && release.Listed(waited.FolderId, possibleOwners))
                {
                    any |= _releasing.Remove(item);
                }
            }
        }

        if (any)
        {
            HeldChanged?.Invoke(this, EventArgs.Empty);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Drive has confirmed this item is gone.</summary>
    public void ForgetRelease(string id)
    {
        lock (_lock)
        {
            if (!_releasing.Remove(IdKey.Of(id)))
            {
                return;
            }
        }

        HeldChanged?.Invoke(this, EventArgs.Empty);
        Changed?.Invoke(this, EventArgs.Empty);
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
                _releasing[change.Seen.Item] = new(change.Id, change.Seen.Removed, change.FolderId);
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
    public void Passed(ObservedItem seen, int folderId)
    {
        bool removed, released;
        lock (_lock)
        {
            // The engine has now been shown the item as recorded: nothing more to pass on for it.
            // The change feed can go to several engines, in particular for a removal.
            released = _releasing.TryGetValue(seen.Item, out var pending)
                && (pending.FolderId == 0 || pending.FolderId == folderId)
                && _releasing.Remove(seen.Item);
            removed = _held.TryGetValue(seen.Item, out var held) && held.Kind != HeldChangeKind.ContentDiffers && Release(seen.Item);
        }

        if (removed || released)
        {
            HeldChanged?.Invoke(this, EventArgs.Empty);
        }

        if (released)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// The Drive shows an item outside the sync folder now. One held there as new, and still known to no DA Drive, is no
    /// longer held for it: nothing of it is here.
    /// </summary>
    public void SeenOutside(UInt128 item, int folderId)
    {
        lock (_lock)
        {
            if (!_held.TryGetValue(item, out var held) || held.FolderId != folderId || held.Kind != HeldChangeKind.New || Current(item).Count > 0)
            {
                return;
            }

            _held.Remove(item);
        }

        HeldChanged?.Invoke(this, EventArgs.Empty);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Forgets the held changes of a sync folder that is no longer synced.</summary>
    public void ForgetFolder(int folderId)
    {
        bool any;
        lock (_lock)
        {
            var items = _held.Values.Where(h => h.FolderId == folderId).Select(h => h.Seen.Item).ToList();
            items.ForEach(i => _held.Remove(i));
            var pending = _releasing.Where(p => p.Value.FolderId == folderId).Select(p => p.Key).ToList();
            pending.ForEach(i => _releasing.Remove(i));
            any = items.Count > 0 || pending.Count > 0;
        }

        if (any)
        {
            HeldChanged?.Invoke(this, EventArgs.Empty);
            Changed?.Invoke(this, EventArgs.Empty);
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
                var inside = InsideSpentRemovals(now);
                var kept = _own.Values.Where(e => !IsSpentRemoval(e, now) && !inside.Contains(e.Item)).ToList();
                var baseFile = new RecordsFile(RecordsFileKind.Base, Computer, ComputerName, sequence + 1, sequence + 1, kept);
                var empty = new RecordsFile(RecordsFileKind.Recent, Computer, ComputerName, sequence + 2, sequence + 1, []);

                return [baseFile, empty];
            }

            var recent = _ownSinceBase.Select(i => _own[i]).ToList();

            return [new RecordsFile(RecordsFileKind.Recent, Computer, ComputerName, sequence + 1, _baseSequence, recent)];
        }
    }

    /// <summary>
    /// Whether a removal's record can be dropped: it is past its time, and no other computer's records, as last read,
    /// still show the item as there from before it (a computer that has not caught up, or one no longer used, whose
    /// files stay on the Drive). While one does, dropping the removal would bring that older record back to life.
    /// </summary>
    private bool IsSpentRemoval(RecordEntry entry, DateTime now) =>
        entry.Removed
        && now - entry.RecordedUtc >= RemovalKeptFor
        && !_others.Values.Any(o => o.Get(entry.Item) is { Removed: false } theirs && theirs.Version < entry.Version);

    /// <summary>
    /// The items this computer's own entries show as present inside a folder whose removal it drops now (see
    /// <see cref="IsSpentRemoval"/>): they went with the folder, and were kept for ever, in every computer's records
    /// and in the vault, since only the folder's removal is recorded (third review, R4). They are dropped with it, as
    /// items no DA Drive knows of any more. An item moved out before the removal is elsewhere, and stays. Called under
    /// the lock.
    /// </summary>
    private HashSet<UInt128> InsideSpentRemovals(DateTime now)
    {
        var inside = new HashSet<UInt128>();
        var spent = _own.Values.Where(e => e.IsFolder && IsSpentRemoval(e, now)).Select(e => e.Item).ToHashSet();
        if (spent.Count == 0)
        {
            return inside;
        }

        var known = new Dictionary<UInt128, bool>();
        foreach (var entry in _own.Values.Where(e => !e.Removed))
        {
            if (IsUnder(entry.Parent, spent, known))
            {
                inside.Add(entry.Item);
            }
        }

        return inside;
    }

    /// <summary>Whether a folder is, or is inside, one of <paramref name="folders"/>, by the parents recorded now.</summary>
    private bool IsUnder(UInt128 folder, HashSet<UInt128> folders, Dictionary<UInt128, bool> known)
    {
        var walked = new List<UInt128>();
        var current = folder;
        var found = false;

        // A recorded tree is no deeper than a path can be; a loop in what was recorded ends the walk.
        for (var depth = 0; depth < 4096; depth++)
        {
            if (folders.Contains(current))
            {
                found = true;
                break;
            }

            if (known.TryGetValue(current, out var already))
            {
                found = already;
                break;
            }

            walked.Add(current);
            if (Current(current).FirstOrDefault() is not { } entry || entry.Parent == current || walked.Contains(entry.Parent))
            {
                break;
            }

            current = entry.Parent;
        }

        foreach (var step in walked)
        {
            known[step] = found;
        }

        return found;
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
            DropHeldLongLeft();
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
                var inside = InsideSpentRemovals(now);
                foreach (var (item, entry) in _own.ToList())
                {
                    if (sent.Contains(entry))
                    {
                        _ownSinceBase.Remove(item);
                    }
                    else if (IsSpentRemoval(entry, now) || inside.Contains(item))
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
    /// an earlier file again) is not used, and is reported as such.
    /// </summary>
    public ReceivedFile Received(RecordsFile file)
    {
        if (file.Computer == Computer)
        {
            return ReceivedFile.Nothing;
        }

        lock (_lock)
        {
            DropHeldLongLeft();
            if (!_others.TryGetValue(file.Computer, out var other))
            {
                other = new OtherComputer(file.Computer);
                _others[file.Computer] = other;
            }

            if (file.Kind == RecordsFileKind.Base)
            {
                if (file.Sequence <= other.BaseSequence)
                {
                    return file.Sequence < other.BaseSequence ? ReceivedFile.Older : ReceivedFile.Nothing;
                }

                other.BaseSequence = file.Sequence;
                other.BaseEntries = file.Entries.ToDictionary(e => e.Item);
                other.RecentEntries = [];
                other.RecentSequence = Math.Max(other.RecentSequence, file.Sequence);
            }
            else
            {
                if (file.Sequence < other.RecentFileSequence)
                {
                    return ReceivedFile.Older;
                }

                // A file of changes counts only on top of the file of all entries it follows. One on top of another (the
                // computer was between writing the two, or its file of all entries was not read) is left for next time.
                if (file.Sequence <= other.RecentSequence)
                {
                    return ReceivedFile.Nothing;
                }

                if (file.BaseSequence != other.BaseSequence)
                {
                    return ReceivedFile.Waiting;
                }

                other.RecentSequence = file.Sequence;
                other.RecentFileSequence = file.Sequence;
                other.RecentEntries = file.Entries.ToDictionary(e => e.Item);
            }

            foreach (var entry in file.Entries)
            {
                // Recorded by a DA Drive: how the item was found here at the start says nothing more about it.
                _starting.Remove(entry.Item);

                // A removal newer than this computer's own record of the item: this computer's record becomes that
                // removal too (and goes out with its next file). Otherwise its older "it is there" would outlive the
                // removal's record, which is dropped after its time, and the item would count as there again.
                if (entry.Removed && _own.TryGetValue(entry.Item, out var own) && own.Version < entry.Version)
                {
                    _own[entry.Item] = entry;
                    _ownSinceBase.Add(entry.Item);
                    _changeCount++;
                }
            }

            other.Name = file.ComputerName;
            other.LastReadUtc = _now();
            _childrenIndex = null;
        }

        Changed?.Invoke(this, EventArgs.Empty);

        return ReceivedFile.Taken;
    }

    /// <summary>
    /// This computer's record files are gone from the Drive (their folder was removed, or they were): the next write
    /// puts all of this computer's entries there again.
    /// </summary>
    public void WriteAllAgain()
    {
        lock (_lock)
        {
            _baseSequence = -1;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Drops what is kept only to find items by: the Drive IDs of items nothing here speaks of any more.</summary>
    public void Compact()
    {
        lock (_lock)
        {
            var spokenOf = AllItems().Concat(_held.Keys).Concat(_accepted.Keys).Concat(_releasing.Keys).ToHashSet();
            foreach (var item in _ids.Keys.Where(i => !spokenOf.Contains(i)).ToList())
            {
                _ids.Remove(item);
            }
        }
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
                    writer.Write(other.RecentFileSequence);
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

                writer.Write7BitEncodedInt(_releasing.Count);
                foreach (var release in _releasing.Values)
                {
                    writer.Write(release.Id);
                    writer.Write(release.Removed);
                    writer.Write(release.FolderId);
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
            var format = reader.ReadByte();
            if (format is not (1 or 2 or StateFormat))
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
                        RecentFileSequence = format >= 2 ? reader.ReadInt64() : -1,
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
                    var root = reader.ReadString();
                    _startedRoots.Add(root);
                    _roots.Add(IdKey.Of(root));
                }

                for (var i = format >= 2 ? reader.Read7BitEncodedInt() : 0; i > 0; i--)
                {
                    var id = reader.ReadString();
                    _releasing[IdKey.Of(id)] = new(id, reader.ReadBoolean(), format >= 3 ? reader.ReadInt32() : 0);
                }

                // Kept by an earlier version: an item some DA Drive has recorded is no longer spoken for by how it was
                // found at the start (see RecordOwn).
                foreach (var item in _own.Keys.Concat(_others.Values.SelectMany(o => o.Items)).ToList())
                {
                    _starting.Remove(item);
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
