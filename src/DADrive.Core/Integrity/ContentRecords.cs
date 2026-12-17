// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using DADrive.Secrets;
using DADrive.Sync.Linux.FileSystem.Client;
using Microsoft.Extensions.Logging;

namespace DADrive.Core.Integrity;

/// <summary>
/// What one local file held when DA Drive last saw its whole content, and when that was last checked. <paramref name="Verified"/>:
/// a transfer or the Drive confirmed it. <paramref name="Earlier"/>: a version before 1.3 recorded it, and did not say how
/// (a transfer, mostly; a damage check sometimes). Neither: this version's damage check made it from the file alone.
/// </summary>
public sealed record ContentRecord(long Size, DateTime LastWriteTimeUtc, byte[] Sha256, byte[] Sha1, DateTime RecordedUtc, DateTime CheckedUtc, bool Verified, bool Earlier = false);

/// <summary>
/// The content record of one sync folder: for each file (by its file ID, never its name), its size, time and hashes
/// as last seen whole, on its way to the Drive or from it. Silent corruption is checked against it: a file whose
/// size and time are as recorded but whose content is not.
/// </summary>
/// <remarks>
/// <para>
/// Kept in the vault, so encrypted: it holds no names, but a content hash can still say "this is that known file".
/// Without a vault (the Test Drive, which has none), it is kept in memory only.
/// </para>
/// <para>
/// Recording never waits on the disk: it updates memory, and a background save follows a little later (at most one
/// at a time). A crash loses only the latest changes, and a file without a record simply gets one again the next
/// time its content is read.
/// </para>
/// </remarks>
public sealed class ContentRecords : IContentWitness, IAsyncDisposable
{
    private const byte FormatVersion = 4;
    private const int OldHeaderSize = 1 + 8 + 8 + 4;
    private const int HeaderSize = OldHeaderSize + 8 + 4;
    private const int OldEntrySize = (8 * 5) + 32 + 20;
    private const int EntrySize = OldEntrySize + 1;
    private static readonly TimeSpan SaveLimit = TimeSpan.FromSeconds(10);

    private readonly Dictionary<long, ContentRecord> _records;
    private readonly SecretVault? _vault;
    private readonly string _itemName;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _saving = new(1, 1);
    private readonly CancellationTokenSource _closing = new();
    private bool _dirty;
    private bool _saveScheduled;
    private DateTime? _passStartedUtc;
    private DateTime? _lastPassFinishedUtc;
    private DateTime? _lastWholeUtc;
    private int _lastWholeFiles;

    public (DateTime? FinishedUtc, int Files) LastWhole
    {
        get { lock (_lock) { return (_lastWholeUtc, _lastWholeFiles); } }
    }

    private ContentRecords(Dictionary<long, ContentRecord> records, SecretVault? vault, string itemName, ILogger logger)
    {
        _records = records;
        _vault = vault;
        _itemName = itemName;
        _logger = logger;
    }

    /// <summary>How long after a change the record is saved; half a minute unless said otherwise where it is opened (tests shorten it).</summary>
    internal TimeSpan SaveDelay { get; init; } = TimeSpan.FromSeconds(30);

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _records.Count;
            }
        }
    }

    public static string ItemName(int folderId) => $"content-{folderId}";

    /// <summary>When the check pass under way began, or null if none is.</summary>
    public DateTime? PassStartedUtc
    {
        get
        {
            lock (_lock)
            {
                return _passStartedUtc;
            }
        }
    }

    /// <summary>When the last complete check pass ended, or null if none has.</summary>
    public DateTime? LastPassFinishedUtc
    {
        get
        {
            lock (_lock)
            {
                return _lastPassFinishedUtc;
            }
        }
    }

    /// <summary>The folder's record as last saved; an empty one if there is none or it cannot be read.</summary>
    /// <param name="saveDelay">How long after a change the record is saved; half a minute if not given.</param>
    public static ContentRecords Open(SecretVault? vault, int folderId, ILogger logger, TimeSpan? saveDelay = null)
    {
        var name = ItemName(folderId);
        var records = new Dictionary<long, ContentRecord>();
        DateTime? passStarted = null;
        DateTime? lastPassFinished = null;
        DateTime? lastWhole = null;
        int filesChecked = 0;

        try
        {
            if (vault?.Read(name) is { } bytes)
            {
                (records, passStarted, lastPassFinished, lastWhole, filesChecked) = Parse(bytes);
            }
        }
        catch (Exception ex) when (ex is VaultItemUnreadableException or IOException or FormatException)
        {
            // Every file gets a record again the next time its content is read.
            logger.LogWarning("The content record of sync folder {FolderId} could not be read ({ExceptionType}); starting a new one", folderId, ex.GetType().Name);
        }

        return new ContentRecords(records, vault, name, logger) { _passStartedUtc = passStarted, _lastPassFinishedUtc = lastPassFinished, _lastWholeUtc = lastWhole, _lastWholeFiles = filesChecked, SaveDelay = saveDelay ?? TimeSpan.FromSeconds(30) };
    }

    /// <summary>Deletes a folder's saved record (the folder is no longer synced).</summary>
    public static void Delete(SecretVault? vault, int folderId) => vault?.Delete(ItemName(folderId));

    /// <summary>A completed transfer or comparison established what Drive has.</summary>
    public void Saw(long fileId, long size, DateTime lastWriteTimeUtc, ContentHashes hashes) =>
        Record(fileId, size, lastWriteTimeUtc, hashes, verified: true);

    /// <summary>A local check establishes a baseline for detecting damage. It cannot authorize discarding the file.</summary>
    internal void Baseline(long fileId, long size, DateTime lastWriteTimeUtc, ContentHashes hashes) =>
        Record(fileId, size, lastWriteTimeUtc, hashes, verified: false);

    private void Record(long fileId, long size, DateTime lastWriteTimeUtc, ContentHashes hashes, bool verified)
    {
        lock (_lock)
        {
            _records[fileId] = new ContentRecord(size, lastWriteTimeUtc, hashes.Sha256, hashes.Sha1, hashes.ObservedUtc, hashes.ObservedUtc, verified);
            Changed();
        }
    }

    /// <summary>Drive confirmed an earlier hash. This says nothing new about the local file since it was read.</summary>
    internal bool Confirm(long fileId, ContentRecord expected)
    {
        lock (_lock)
        {
            if (!_records.TryGetValue(fileId, out var current) || !ReferenceEquals(current, expected)) return false;
            _records[fileId] = current with { Verified = true, Earlier = false };
            Changed();
            return true;
        }
    }

    /// <summary>Only advance the check for the same record that the read was compared with.</summary>
    public void Checked(long fileId, byte[] sha256, DateTime observedUtc)
    {
        lock (_lock)
        {
            if (_records.TryGetValue(fileId, out var record) && ReferenceEquals(record.Sha256, sha256) && observedUtc > record.CheckedUtc)
            {
                _records[fileId] = record with { CheckedUtc = observedUtc };
                Changed();
            }
        }
    }

    /// <summary>Starts a check pass, unless one is under way (it is then resumed).</summary>
    public DateTime BeginPass()
    {
        lock (_lock)
        {
            _passStartedUtc ??= DateTime.UtcNow;
            Changed();

            return _passStartedUtc.Value;
        }
    }

    /// <summary>
    /// Has a pass start as soon as the check may run, unless one is under way (it goes on, and reads every file it has not
    /// read since it began): what the last one found is not known.
    /// </summary>
    public void MakePassDue()
    {
        lock (_lock)
        {
            if (_passStartedUtc is null && _lastPassFinishedUtc is not null)
            {
                _lastPassFinishedUtc = null;
                Changed();
            }
        }
    }

    /// <summary>
    /// Ends a check pass. With <paramref name="prune"/> (a pass that looked at every file), records of files no longer
    /// there are dropped.
    /// </summary>
    public void EndPass(IReadOnlySet<long> seen, bool prune = true, int? checkedFiles = null)
    {
        lock (_lock)
        {
            foreach (var gone in prune ? _records.Keys.Where(id => !seen.Contains(id)).ToList() : [])
            {
                _records.Remove(gone);
            }

            _passStartedUtc = null;
            _lastPassFinishedUtc = DateTime.UtcNow;
            if (prune)
            {
                _lastWholeUtc = _lastPassFinishedUtc;
                _lastWholeFiles = checkedFiles ?? seen.Count;
            }
            Changed();
        }
    }

    /// <summary>As synced by its record alone (see <see cref="SyncedRecord"/>).</summary>
    public bool? IsAsSynced(long fileId, long size, DateTime lastWriteTimeUtc) => SyncedRecord(fileId, size, lastWriteTimeUtc) is not null;

    /// <summary>
    /// What a file held when it was last synced, recorded with this size and time by a transfer, the Drive, or a version
    /// before 1.3 (which recorded what it synced, and did not say how), with when it was last read: asked before a folder
    /// removed on the Drive takes it to the Trash, which a file saved since must not go to unsynced. Not a record this
    /// version's damage check made from the file alone: that says what the file held, not that the Drive has it (review
    /// of 18dedea, finding 1, where such a record took an unsynced edit to the Trash). Every record from before 1.3 asked
    /// for a transfer's proof, though, kept every folder removed on the Drive here for good after the upgrade. A file
    /// written since it was last read is read again before it goes (its change time says so, whatever its write time).
    /// </summary>
    public (byte[] Sha256, DateTime SeenUtc)? SyncedRecord(long fileId, long size, DateTime lastWriteTimeUtc) =>
        TryGet(fileId, out var record) && (record.Verified || record.Earlier) && record.Size == size && record.LastWriteTimeUtc == lastWriteTimeUtc
            ? (record.Sha256, record.CheckedUtc > record.RecordedUtc ? record.CheckedUtc : record.RecordedUtc)
            : null;

    public (long RecordedTicks, byte[] Sha256)? RecordedContent(long fileId, long size, DateTime lastWriteTimeUtc) =>
        TryGet(fileId, out var record) && record.Verified && record.Size == size && record.LastWriteTimeUtc == lastWriteTimeUtc
            ? (record.RecordedUtc.Ticks, record.Sha256) : null;

    public bool TryGet(long fileId, out ContentRecord record)
    {
        lock (_lock)
        {
            return _records.TryGetValue(fileId, out record!);
        }
    }

    /// <summary>Writes the record now, if anything changed since it was last written.</summary>
    public async Task SaveAsync(CancellationToken cancellationToken)
    {
        await _saving.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            byte[] bytes;
            lock (_lock)
            {
                if (!_dirty || _vault is null)
                {
                    return;
                }

                bytes = Serialize(_records, _passStartedUtc, _lastPassFinishedUtc, _lastWholeUtc, _lastWholeFiles);
                _dirty = false;
            }

            try
            {
                await Task.Run(() => _vault.Write(_itemName, bytes), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lock (_lock)
                {
                    _dirty = true;
                }

                _logger.LogWarning("The content record could not be saved ({ExceptionType}); trying again later", ex.GetType().Name);
            }
        }
        finally
        {
            _saving.Release();
        }
    }

    /// <summary>Saves what is unsaved, waiting at most a few seconds, and stops saving.</summary>
    public async ValueTask DisposeAsync()
    {
        await _closing.CancelAsync().ConfigureAwait(false);
        try
        {
            await SaveAsync(CancellationToken.None).WaitAsync(SaveLimit).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("The content record was not saved in time; it will be rebuilt as files are read again");
        }
    }

    // Layout: version, pass started (ticks, 0 for none), last pass finished (ticks, 0 for none), count; then per
    // file: ID, size, time, recorded, checked (each 8 bytes), SHA-256 (32), SHA-1 (20), how it was recorded (1: 0 from the
    // file alone, 1 confirmed, 2 by an earlier version). All little-endian.
    // Versions 2 and 3 cannot distinguish a local baseline or an unfinished upload from a verified transfer.
    // Keep their hashes for damage detection, but require fresh evidence before letting go of a local copy.
    private static (Dictionary<long, ContentRecord>, DateTime?, DateTime?, DateTime?, int) Parse(byte[] bytes)
    {
        if (bytes.Length < OldHeaderSize || bytes[0] is not (2 or 3 or FormatVersion))
        {
            throw new FormatException("Unknown content record format");
        }

        var passStarted = Time(BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(1)));
        var lastPassFinished = Time(BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(9)));
        var count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(17));
        var headerSize = bytes[0] == 2 ? OldHeaderSize : HeaderSize;
        var entrySize = bytes[0] == FormatVersion ? EntrySize : OldEntrySize;
        if (count < 0 || bytes.Length != headerSize + ((long)count * entrySize))
        {
            throw new FormatException("Content record cut short");
        }

        var records = new Dictionary<long, ContentRecord>(count);
        for (var offset = headerSize; offset < bytes.Length; offset += entrySize)
        {
            var entry = bytes.AsSpan(offset, entrySize);
            records[BinaryPrimitives.ReadInt64LittleEndian(entry)] = new ContentRecord(
                BinaryPrimitives.ReadInt64LittleEndian(entry[8..]),
                new DateTime(BinaryPrimitives.ReadInt64LittleEndian(entry[16..]), DateTimeKind.Utc),
                entry.Slice(40, 32).ToArray(),
                entry.Slice(72, 20).ToArray(),
                new DateTime(BinaryPrimitives.ReadInt64LittleEndian(entry[24..]), DateTimeKind.Utc),
                new DateTime(BinaryPrimitives.ReadInt64LittleEndian(entry[32..]), DateTimeKind.Utc),
                entrySize == EntrySize && entry[OldEntrySize] == 1,
                entrySize != EntrySize || entry[OldEntrySize] == 2);
        }

        // Old records keep every checksum and their schedule. Only the new format tells a complete pass from an
        // interrupted one; an old record's last pass is shown as the earlier version showed it (when the folder was last
        // checked, of the files it holds), until the first pass of this version takes its place. Shown as nothing, every
        // card said that no check had ever finished, for up to a month after updating.
        var lastWhole = headerSize == HeaderSize ? Time(BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(21))) : lastPassFinished;
        var lastCount = headerSize == HeaderSize ? BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(29)) : lastPassFinished is null ? 0 : count;
        return (records, passStarted, lastPassFinished, lastWhole, lastCount);

        static DateTime? Time(long ticks) => ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
    }

    private static byte[] Serialize(Dictionary<long, ContentRecord> records, DateTime? passStarted, DateTime? lastPassFinished, DateTime? lastWhole, int checkedFiles)
    {
        var bytes = new byte[HeaderSize + (records.Count * EntrySize)];
        bytes[0] = FormatVersion;
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(1), passStarted?.Ticks ?? 0);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(9), lastPassFinished?.Ticks ?? 0);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(17), records.Count);

        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(21), lastWhole?.Ticks ?? 0);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(29), checkedFiles);
        var offset = HeaderSize;
        foreach (var (fileId, record) in records)
        {
            var entry = bytes.AsSpan(offset, EntrySize);
            BinaryPrimitives.WriteInt64LittleEndian(entry, fileId);
            BinaryPrimitives.WriteInt64LittleEndian(entry[8..], record.Size);
            BinaryPrimitives.WriteInt64LittleEndian(entry[16..], record.LastWriteTimeUtc.Ticks);
            BinaryPrimitives.WriteInt64LittleEndian(entry[24..], record.RecordedUtc.Ticks);
            BinaryPrimitives.WriteInt64LittleEndian(entry[32..], record.CheckedUtc.Ticks);
            record.Sha256.CopyTo(entry.Slice(40, 32));
            record.Sha1.CopyTo(entry.Slice(72, 20));
            entry[OldEntrySize] = record.Verified ? (byte)1 : record.Earlier ? (byte)2 : (byte)0;
            offset += EntrySize;
        }

        return bytes;
    }

    /// <summary>Called under the lock.</summary>
    private void Changed()
    {
        _dirty = true;
        ScheduleSave();
    }

    /// <summary>Called under the lock.</summary>
    private void ScheduleSave()
    {
        if (_saveScheduled || _vault is null || _closing.IsCancellationRequested)
        {
            return;
        }

        _saveScheduled = true;
        var delay = SaveDelay + RecordSaves.Growth(_records.Count);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, _closing.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Closing: DisposeAsync saves.
            }
            finally
            {
                lock (_lock)
                {
                    _saveScheduled = false;
                }
            }

            try
            {
                await SaveAsync(_closing.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Closing: DisposeAsync saves.
            }
        });
    }
}
