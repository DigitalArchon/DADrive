// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace DADrive.Sync.Journal;

public sealed record ChangeJournalOptions
{
    /// <summary>How far back the journal reaches. Older history is folded into one snapshot and the detail dropped.</summary>
    public TimeSpan Retention { get; init; } = TimeSpan.FromDays(90);
}

/// <summary>
/// An optional record of how the Drive changed over time: for every item, which folder it was in, what it was
/// called and which version was current, from moment to moment. It is what a later "put everything back as it
/// was on that day" needs, because Proton keeps old versions of files but not a history of the whole Drive.
/// </summary>
/// <remarks>
/// <para>
/// Privacy: the journal holds file and folder names and when they changed, which is sensitive in itself. It is
/// therefore off unless the user turns it on; everything in it is encrypted (AES-256-GCM, with a key of its own
/// kept in the vault); it keeps only <see cref="ChangeJournalOptions.Retention"/> of history; and
/// <see cref="Wipe"/> removes it entirely. What remains visible on disk is how much was recorded on which day.
/// </para>
/// <para>
/// It records what the sync engine learns anyway, and asks the Drive for nothing extra: the folder listings the
/// engine reads (on the first sync, and whenever it has to look again) and the Drive's change events. Times are
/// when the journal learned of a change, a few seconds after it happened. Where changes may have been missed, a
/// gap is recorded, so that a restore can say how sure it is.
/// </para>
/// <para>
/// Storage: one file per day (UTC), each an append-only list of separately encrypted records, plus one
/// checkpoint file with the state at the start of the retained period. A record is bound to its file and
/// position, so records cannot be moved or swapped unnoticed. A record cut short by a crash is dropped.
/// </para>
/// <para>
/// Recording never holds up sync: records are queued and written by a background task. If writing fails,
/// the journal logs it and a gap is recorded once writing works again.
/// </para>
/// </remarks>
public sealed class ChangeJournal : IAsyncDisposable
{
    public const string KeyName = "journal-key";

    private const string SegmentSuffix = ".seg";
    private const string CheckpointName = "checkpoint";
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int MaxRecordSize = 16 * 1024 * 1024;
    private const int ReadBufferSize = 64 * 1024;

    private static readonly byte[] Magic = "STJ1"u8.ToArray();
    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private readonly string _directory;
    private readonly byte[] _key;
    private readonly ChangeJournalOptions _options;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly Channel<JournalRecord> _queue = Channel.CreateUnbounded<JournalRecord>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Dictionary<string, long> _nextIndex = new(StringComparer.Ordinal);
    private readonly Lock _fileLock = new();
    private readonly Task _writer;
    private long _queued;
    private long _written;
    private bool _writeFailed;

    public ChangeJournal(string directory, byte[] key, ChangeJournalOptions options, ILogger logger, TimeProvider? time = null)
    {
        if (key.Length != 32)
        {
            throw new ArgumentException("The journal key must be 256 bits", nameof(key));
        }

        _directory = directory;
        _key = key;
        _options = options;
        _logger = logger;
        _time = time ?? TimeProvider.System;

        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _writer = Task.Run(WriteLoopAsync);
    }

    /// <summary>Where the journal lives by default: <c>$XDG_DATA_HOME/dadrive/journal</c>.</summary>
    public static string DefaultDirectory()
    {
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrEmpty(dataHome) || !Path.IsPathRooted(dataHome))
        {
            dataHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        }

        return Path.Combine(dataHome, "dadrive", "journal");
    }

    /// <summary>
    /// Removes the journal from disk: what turning it off and choosing to delete the history does. The caller
    /// also deletes the journal key from the vault, so that any copy of the files left elsewhere is unreadable.
    /// </summary>
    public static void Wipe(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(directory))
        {
            File.Delete(file);
        }

        Directory.Delete(directory);
    }

    /// <param name="made">The Drive said the item was made just then (see <see cref="JournalRecord.Made"/>).</param>
    public void RecordPresent(string id, string? parentId, string name, bool isFolder, string? revisionId, long? size, DateTime? lastWriteTimeUtc, bool made = false)
    {
        Enqueue(new JournalRecord(Now(), JournalRecordKind.Present, id, parentId, name, isFolder, revisionId, size, lastWriteTimeUtc, Made: made ? true : null));
    }

    /// <summary>A file's version holds what an earlier one held: DA Drive put that one back as a new version.</summary>
    public void RecordSameVersion(string id, string revisionId, string sameAs)
    {
        Enqueue(new JournalRecord(Now(), JournalRecordKind.SameVersion, id, RevisionId: revisionId, SameAs: sameAs));
    }

    public void RecordRemoved(string id)
    {
        Enqueue(new JournalRecord(Now(), JournalRecordKind.Removed, id));
    }

    public void RecordListing(string folderId, IReadOnlyList<string> childIds)
    {
        Enqueue(new JournalRecord(Now(), JournalRecordKind.Listing, folderId, Children: childIds));
    }

    public void RecordGap()
    {
        Enqueue(new JournalRecord(Now(), JournalRecordKind.Gap));
    }

    /// <summary>Waits until everything recorded so far is on disk, or the time is up.</summary>
    public async Task<bool> FlushAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var target = Interlocked.Read(ref _queued);
        var start = _time.GetTimestamp();

        while (Interlocked.Read(ref _written) < target)
        {
            if (_time.GetElapsedTime(start) > timeout)
            {
                return false;
            }

            await Task.Delay(20, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>When the journal's history begins: the time of its oldest record; null when it holds none.</summary>
    public DateTime? BeginsUtc()
    {
        lock (_fileLock)
        {
            // The first record of the first file that has one: its file is not read past it.
            DateTime? begins = null;
            foreach (var name in FilesInOrder())
            {
                ReadFile(name, first => { begins = first.At; return false; }, out _);
                if (begins is not null)
                {
                    break;
                }
            }

            return begins;
        }
    }

    /// <summary>Every record, oldest first, starting with the checkpoint. Records that cannot be read end their file.</summary>
    /// <param name="cancellationToken">Looked at between files: a read that is no longer wanted ends there.</param>
    public List<JournalRecord> ReadAll(CancellationToken cancellationToken = default)
    {
        var records = new List<JournalRecord>();
        ReadEach(record => { records.Add(record); return true; }, cancellationToken);
        return records;
    }

    /// <summary>
    /// Hands over every record, oldest first, starting with the checkpoint, one at a time as its file is read: what
    /// goes through the history holds what it makes of the records, not the records. They were all read into one list
    /// first, which a look at a long history then held beside the state it built from them (review of the changes
    /// since 1.0.0-beta.3, performance finding 3). The files are kept from changing until the last record is handed
    /// over, so what is seen is the journal as it was at one moment.
    /// </summary>
    /// <param name="take">Given each record; false ends the reading there.</param>
    /// <param name="cancellationToken">Looked at between files: a read that is no longer wanted ends there.</param>
    private void ReadEach(Func<JournalRecord, bool> take, CancellationToken cancellationToken = default)
    {
        lock (_fileLock)
        {
            foreach (var name in FilesInOrder())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ReadFile(name, take, out _))
                {
                    return;
                }
            }
        }
    }

    /// <summary>
    /// The Drive's items as the records say, by ID, with each folder's items kept beside them. A listing takes away
    /// what the folder held and no longer lists: found by going through every item known, once for each listing, a
    /// history of many listings was read in a time that grew with listings times items (2,000 listings over 20,000
    /// files: nearly two seconds for one look; review of the changes since 1.0.0-beta.3, performance finding 3).
    /// </summary>
    private sealed class ReplayState
    {
        private static readonly IReadOnlyList<string> None = [];

        private readonly Dictionary<string, HashSet<string>> _children = new(StringComparer.Ordinal);

        public Dictionary<string, JournalNode> Nodes { get; } = new(StringComparer.Ordinal);

        /// <summary>Takes a record in, as <see cref="ChangeJournal.Apply"/> does.</summary>
        /// <returns>For a listing: the items it took away (in the folder before, and not listed now); otherwise none.</returns>
        public IReadOnlyList<string> Apply(JournalRecord record)
        {
            switch (record.Kind)
            {
                case JournalRecordKind.Present when record.Id is not null && record.Name is not null:
                    if (Nodes.TryGetValue(record.Id, out var was))
                    {
                        Unlink(was);
                    }

                    var node = new JournalNode(record.Id, record.ParentId, record.Name, record.IsFolder, record.RevisionId, record.Size, record.LastWriteTimeUtc);
                    Nodes[record.Id] = node;
                    if (node.ParentId is { } parent)
                    {
                        if (!_children.TryGetValue(parent, out var under))
                        {
                            _children[parent] = under = new HashSet<string>(StringComparer.Ordinal);
                        }

                        under.Add(node.Id);
                    }

                    break;

                case JournalRecordKind.Removed when record.Id is not null:
                    if (Nodes.Remove(record.Id, out var gone))
                    {
                        Unlink(gone);
                    }

                    break;

                case JournalRecordKind.Listing when record.Id is not null && record.Children is not null:
                    if (!_children.TryGetValue(record.Id, out var held) || held.Count == 0)
                    {
                        break;
                    }

                    var listed = record.Children.ToHashSet(StringComparer.Ordinal);
                    List<string>? removed = null;
                    foreach (var child in held)
                    {
                        if (!listed.Contains(child))
                        {
                            (removed ??= []).Add(child);
                        }
                    }

                    if (removed is null)
                    {
                        break;
                    }

                    foreach (var id in removed)
                    {
                        Nodes.Remove(id);
                        held.Remove(id);
                    }

                    if (held.Count == 0)
                    {
                        _children.Remove(record.Id);
                    }

                    return removed;
            }

            return None;
        }

        private void Unlink(JournalNode node)
        {
            if (node.ParentId is { } parent && _children.TryGetValue(parent, out var under))
            {
                under.Remove(node.Id);
                if (under.Count == 0)
                {
                    _children.Remove(parent);
                }
            }
        }
    }

    /// <summary>What the journal says the Drive held at <paramref name="utc"/>: every item it knew of then, by ID.</summary>
    public Dictionary<string, JournalNode> StateAt(DateTime utc)
    {
        var state = new ReplayState();
        ReadEach(record =>
        {
            if (record.At > utc)
            {
                return false;
            }

            state.Apply(record);
            return true;
        });

        return state.Nodes;
    }

    /// <summary>
    /// What the folder <paramref name="rootId"/> held at <paramref name="utc"/>, by path relative to it: the item
    /// at each path. Items whose folder was gone by then are left out.
    /// </summary>
    public SortedDictionary<string, JournalNode> TreeAt(DateTime utc, string rootId) => JournalTree.Of(StateAt(utc).Values, rootId);

    /// <summary>
    /// What the journal knew of the moment <paramref name="utc"/>, and of what came after: what it takes to put things
    /// back as they were then, and to tell what it is sure of. Read in one pass over the whole journal.
    /// </summary>
    /// <param name="cancellationToken">
    /// Looked at as the journal is read and gone through: a look that was stopped, or let go of by its caller, ends
    /// there. It went on to its end, beside the next look.
    /// </param>
    public JournalView ViewAt(DateTime utc, CancellationToken cancellationToken = default)
    {
        var then = new ReplayState();
        var known = new HashSet<string>(StringComparer.Ordinal);
        var current = new ReplayState();
        var read = 0;
        var arrived = new Dictionary<string, (DateTime At, string? ParentId)>(StringComparer.Ordinal);
        var gaps = new List<DateTime>();
        var same = new Dictionary<string, string>(StringComparer.Ordinal);
        var versions = new Dictionary<string, List<(string RevisionId, DateTime At)>>(StringComparer.Ordinal);
        var versionsSeen = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        DateTime? begins = null;

        ReadEach(Take, cancellationToken);
        return new JournalView(utc, begins, then.Nodes, known, arrived, gaps, same, versions.ToDictionary(p => p.Key, p => (IReadOnlyList<(string, DateTime)>)p.Value, StringComparer.Ordinal));

        bool Take(JournalRecord record)
        {
            if ((++read & 0x3FF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            begins ??= record.At;
            if (record.At <= utc)
            {
                then.Apply(record);
                Know(known, record);
            }
            else if (record.Kind == JournalRecordKind.Gap)
            {
                gaps.Add(record.At);
            }

            if (record is { Kind: JournalRecordKind.SameVersion, RevisionId: { } version, SameAs: { } earlier })
            {
                same[version] = earlier;
            }

            // Each file's versions, in the order they were first seen.
            if (record is { Kind: JournalRecordKind.Present, Id: { } fileId, IsFolder: false, RevisionId: { Length: > 0 } revision })
            {
                if (!versions.TryGetValue(fileId, out var seen))
                {
                    versions[fileId] = seen = [];
                    versionsSeen[fileId] = new HashSet<string>(StringComparer.Ordinal);
                }

                // A set beside the list: a file seen at every look of a long history is not gone through for each.
                if (versionsSeen[fileId].Add(revision))
                {
                    seen.Add((revision, record.At));
                }
            }

            // When each item now present came to be present: the first sign of it since it was last gone.
            switch (record.Kind)
            {
                case JournalRecordKind.Present when record.Id is not null && !current.Nodes.ContainsKey(record.Id):
                    arrived[record.Id] = (record.At, record.ParentId);
                    break;

                case JournalRecordKind.Removed when record.Id is not null:
                    arrived.Remove(record.Id);
                    break;
            }

            // What a listing no longer lists is gone, and so not arrived: told by the state as it takes the listing in.
            foreach (var gone in current.Apply(record))
            {
                arrived.Remove(gone);
            }

            return true;
        }
    }

    /// <summary>The moments after <paramref name="sinceUtc"/> at which changes may have been missed.</summary>
    public List<DateTime> GapsSince(DateTime sinceUtc)
    {
        var gaps = new List<DateTime>();
        ReadEach(record =>
        {
            if (record.Kind == JournalRecordKind.Gap && record.At >= sinceUtc)
            {
                gaps.Add(record.At);
            }

            return true;
        });

        return gaps;
    }

    /// <summary>
    /// Drops the detail older than the retention period: the state at the start of the oldest day kept is written
    /// as the new checkpoint, then the older day files are deleted.
    /// </summary>
    public async Task PruneAsync(CancellationToken cancellationToken = default)
    {
        await FlushAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);

        var keepFrom = (Now() - _options.Retention).Date;

        lock (_fileLock)
        {
            var old = Directory.EnumerateFiles(_directory, "*" + SegmentSuffix)
                .Select(Path.GetFileNameWithoutExtension)
                .Where(n => n != CheckpointName && DayOf(n!) is { } day && day < keepFrom)
                .Order(StringComparer.Ordinal)
                .ToList();

            if (old.Count == 0)
            {
                return;
            }

            // Everything up to the start of the first day kept, folded into one state, with the folders whose whole
            // contents were known then (listed, and no changes missed since) kept as listings: without them, nothing
            // older than the cut-off could tell an item made since from one never seen.
            var state = new Dictionary<string, JournalNode>(StringComparer.Ordinal);
            var known = new HashSet<string>(StringComparer.Ordinal);
            var same = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var name in new[] { CheckpointName }.Concat(old!))
            {
                foreach (var record in ReadFile(name!, out _))
                {
                    Apply(state, record);
                    Know(known, record);
                    if (record is { Kind: JournalRecordKind.SameVersion, RevisionId: { } version, SameAs: { } earlier })
                    {
                        same[version] = earlier;
                    }
                }
            }

            var children = state.Values.Where(n => n.ParentId is not null).ToLookup(n => n.ParentId!, StringComparer.Ordinal);
            var checkpoint = state.Values
                .Select(n => new JournalRecord(keepFrom, JournalRecordKind.Present, n.Id, n.ParentId, n.Name, n.IsFolder, n.RevisionId, n.Size, n.LastWriteTimeUtc))
                .Concat(same.Select(p => new JournalRecord(keepFrom, JournalRecordKind.SameVersion, RevisionId: p.Key, SameAs: p.Value)))
                .Concat(known.Order(StringComparer.Ordinal).Select(id => new JournalRecord(keepFrom, JournalRecordKind.Listing, id, Children: [.. children[id].Select(c => c.Id)])))
                .ToList();

            WriteWholeFile(CheckpointName, checkpoint);

            foreach (var name in old)
            {
                File.Delete(PathOf(name!));
                _nextIndex.Remove(name!);
            }
        }

        _logger.LogInformation("Change journal history before {Cutoff:yyyy-MM-dd} folded into its checkpoint", keepFrom);
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();

        try
        {
            await _writer.WaitAsync(DisposeTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Quitting must not wait on the journal. What was not written is lost; a gap is not noticeable from
            // the outside, but the next session starts with listings anyway.
            _logger.LogWarning("The change journal did not finish writing in time");
        }
    }

    /// <summary>
    /// Which folders' whole contents are known, as a record goes: one listed, or seen being made (empty), is known from
    /// then; after a gap (changes may have been missed) none is until listed again.
    /// </summary>
    private static void Know(HashSet<string> known, JournalRecord record)
    {
        switch (record.Kind)
        {
            case JournalRecordKind.Listing when record.Id is not null:
                known.Add(record.Id);
                break;

            case JournalRecordKind.Present when record.Made == true && record.IsFolder && record.Id is not null:
                known.Add(record.Id);
                break;

            case JournalRecordKind.Removed when record.Id is not null:
                known.Remove(record.Id);
                break;

            case JournalRecordKind.Gap:
                known.Clear();
                break;
        }
    }

    internal static void Apply(Dictionary<string, JournalNode> state, JournalRecord record)
    {
        switch (record.Kind)
        {
            case JournalRecordKind.Present when record.Id is not null && record.Name is not null:
                state[record.Id] = new JournalNode(record.Id, record.ParentId, record.Name, record.IsFolder, record.RevisionId, record.Size, record.LastWriteTimeUtc);
                break;

            case JournalRecordKind.Removed when record.Id is not null:
                state.Remove(record.Id);
                break;

            case JournalRecordKind.Listing when record.Id is not null && record.Children is not null:
                var listed = record.Children.ToHashSet(StringComparer.Ordinal);
                foreach (var gone in state.Values.Where(n => n.ParentId == record.Id && !listed.Contains(n.Id)).Select(n => n.Id).ToList())
                {
                    state.Remove(gone);
                }

                break;
        }
    }

    private static DateTime? DayOf(string segmentName)
    {
        return DateTime.TryParseExact(segmentName, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var day)
            ? day
            : null;
    }

    private static string SegmentNameFor(DateTime utc) => utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static byte[] AssociatedData(string fileName, long index) => Encoding.UTF8.GetBytes($"dadrive-journal:{fileName}:{index}");

    private DateTime Now() => _time.GetUtcNow().UtcDateTime;

    private void Enqueue(JournalRecord record)
    {
        Interlocked.Increment(ref _queued);
        if (!_queue.Writer.TryWrite(record))
        {
            // Closed: the journal is being shut down.
            Interlocked.Increment(ref _written);
        }
    }

    private async Task WriteLoopAsync()
    {
        var batch = new List<JournalRecord>();

        while (await _queue.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            batch.Clear();
            while (batch.Count < 1000 && _queue.Reader.TryRead(out var record))
            {
                batch.Add(record);
            }

            try
            {
                lock (_fileLock)
                {
                    if (_writeFailed)
                    {
                        // Some records were lost: say so in the history itself.
                        AppendRecords(SegmentNameFor(batch[0].At), [new JournalRecord(batch[0].At, JournalRecordKind.Gap)]);
                        _writeFailed = false;
                    }

                    foreach (var group in batch.GroupBy(r => SegmentNameFor(r.At)))
                    {
                        AppendRecords(group.Key, group.ToList());
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _writeFailed = true;
                _logger.LogWarning("Could not write to the change journal: {ExceptionType}", ex.GetType().Name);
            }
            finally
            {
                Interlocked.Add(ref _written, batch.Count);
            }
        }
    }

    private IEnumerable<string> FilesInOrder()
    {
        if (File.Exists(PathOf(CheckpointName)))
        {
            yield return CheckpointName;
        }

        foreach (var name in Directory.EnumerateFiles(_directory, "*" + SegmentSuffix)
                     .Select(Path.GetFileNameWithoutExtension)
                     .Where(n => n != CheckpointName && DayOf(n!) is not null)
                     .Order(StringComparer.Ordinal))
        {
            yield return name!;
        }
    }

    private string PathOf(string name) => Path.Combine(_directory, name + SegmentSuffix);

    /// <summary>Appends records to a file, first cutting off anything a crash left half-written at its end.</summary>
    private void AppendRecords(string name, IReadOnlyList<JournalRecord> records)
    {
        var path = PathOf(name);

        if (!_nextIndex.TryGetValue(name, out var index))
        {
            if (File.Exists(path))
            {
                // Counted as they are read: the day's records are not kept to be counted.
                var held = 0L;
                ReadFile(name, _ => { held++; return true; }, out var goodLength);
                index = held;
                using var truncate = new FileStream(path, FileMode.Open, FileAccess.Write);
                if (truncate.Length != goodLength)
                {
                    _logger.LogWarning("Dropped the unreadable end of a change journal file");
                    truncate.SetLength(goodLength);
                }
            }
            else
            {
                index = 0;
            }
        }

        // Whatever goes wrong from here on, what is in the file is no longer known: forgotten, so that the next write
        // reads the file again and goes on from what is really there. With the number from before the failure kept,
        // the next records were sealed under numbers already used by what had got into the file, the reader stopped
        // at the first of them, and the next start cut the file off there.
        _nextIndex.Remove(name);
        using (var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Append,
            Access = FileAccess.Write,
            Share = FileShare.Read,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        }))
        {
            if (stream.Length == 0)
            {
                stream.Write(Magic);
            }

            foreach (var record in records)
            {
                stream.Write(Seal(name, index++, record));
            }

            stream.Flush(flushToDisk: false);
        }

        _nextIndex[name] = index;
    }

    private void WriteWholeFile(string name, IReadOnlyList<JournalRecord> records)
    {
        var path = PathOf(name);
        var temporary = path + ".new";

        using (var stream = new FileStream(temporary, new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        }))
        {
            stream.Write(Magic);
            for (var i = 0; i < records.Count; i++)
            {
                stream.Write(Seal(name, i, records[i]));
            }

            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
        _nextIndex[name] = records.Count;
    }

    private byte[] Seal(string fileName, long index, JournalRecord record)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(record, Json);
        var output = new byte[4 + NonceSize + plaintext.Length + TagSize];

        BinaryPrimitives.WriteInt32LittleEndian(output, NonceSize + plaintext.Length + TagSize);
        RandomNumberGenerator.Fill(output.AsSpan(4, NonceSize));

        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(
            output.AsSpan(4, NonceSize),
            plaintext,
            output.AsSpan(4 + NonceSize, plaintext.Length),
            output.AsSpan(4 + NonceSize + plaintext.Length, TagSize),
            AssociatedData(fileName, index));

        return output;
    }

    /// <summary>Reads a file's records up to the first one that cannot be read.</summary>
    /// <param name="goodLength">How many bytes of the file hold readable records.</param>
    private List<JournalRecord> ReadFile(string name, out long goodLength)
    {
        var records = new List<JournalRecord>();
        ReadFile(name, record => { records.Add(record); return true; }, out goodLength);
        return records;
    }

    /// <summary>
    /// Reads a file's records up to the first one that cannot be read, handing each over as it is read: the file is
    /// read through a buffer, a record at a time, and neither it nor its records are held whole.
    /// </summary>
    /// <param name="take">Given each record; false ends the reading there.</param>
    /// <param name="goodLength">How many bytes of the file, as far as it was read, hold readable records.</param>
    /// <returns>False when <paramref name="take"/> ended the reading.</returns>
    private bool ReadFile(string name, Func<JournalRecord, bool> take, out long goodLength)
    {
        goodLength = 0;

        FileStream stream;
        try
        {
            stream = new FileStream(PathOf(name), new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.Read,
                BufferSize = ReadBufferSize,
                Options = FileOptions.SequentialScan,
            });
        }
        catch (FileNotFoundException)
        {
            return true;
        }

        using (stream)
        {
            Span<byte> head = stackalloc byte[4];
            var got = stream.ReadAtLeast(head[..Magic.Length], Magic.Length, throwOnEndOfStream: false);
            if (got < Magic.Length || !head[..Magic.Length].SequenceEqual(Magic))
            {
                if (got > 0)
                {
                    _logger.LogWarning("A change journal file is not in a known format and is ignored");
                }

                return true;
            }

            using var aes = new AesGcm(_key, TagSize);
            var fileLength = stream.Length;
            long position = Magic.Length;
            long index = 0;
            goodLength = position;

            // One record's bytes, sealed and in plain: kept from record to record, and grown for a longer one.
            var sealedBytes = new byte[1024];
            var plain = new byte[1024];

            while (position + 4 <= fileLength)
            {
                if (stream.ReadAtLeast(head, 4, throwOnEndOfStream: false) < 4)
                {
                    break;
                }

                var length = BinaryPrimitives.ReadInt32LittleEndian(head);
                if (length < NonceSize + TagSize || length > MaxRecordSize || position + 4 + length > fileLength)
                {
                    break;
                }

                if (sealedBytes.Length < length)
                {
                    sealedBytes = new byte[Math.Max(length, sealedBytes.Length * 2)];
                    plain = new byte[sealedBytes.Length];
                }

                var sealedRecord = sealedBytes.AsSpan(0, length);
                if (stream.ReadAtLeast(sealedRecord, length, throwOnEndOfStream: false) < length)
                {
                    break;
                }

                var plaintext = plain.AsSpan(0, length - NonceSize - TagSize);

                try
                {
                    aes.Decrypt(
                        sealedRecord[..NonceSize],
                        sealedRecord.Slice(NonceSize, plaintext.Length),
                        sealedRecord[^TagSize..],
                        plaintext,
                        AssociatedData(name, index));
                }
                catch (AuthenticationTagMismatchException)
                {
                    _logger.LogWarning("A change journal record could not be decrypted; the rest of its file is ignored");
                    break;
                }

                var record = JsonSerializer.Deserialize<JournalRecord>(plaintext, Json);
                if (record is null)
                {
                    break;
                }

                index++;
                position += 4 + length;
                goodLength = position;

                if (!take(record))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
