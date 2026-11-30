// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using DADrive.Secrets;
using DADrive.Sync.Linux.FileSystem.Client;
using Microsoft.Extensions.Logging;

namespace DADrive.Core.Integrity;

/// <summary>What one local file held when DA Drive last saw its whole content.</summary>
public sealed record ContentRecord(long Size, DateTime LastWriteTimeUtc, byte[] Sha256, byte[] Sha1, DateTime RecordedUtc);

/// <summary>
/// The content record of one sync folder: for each file (by its file ID, never its name), its size, time and hashes
/// as last seen whole, on its way to the Drive or from it. Silent corruption is checked against it: a file whose
/// size and time are as recorded but whose content is not.
/// </summary>
/// <remarks>
/// <para>
/// Kept in the vault, so encrypted: it holds no names, but a content hash can still say "this is that known file".
/// Without a vault (no keyring), it is kept in memory only.
/// </para>
/// <para>
/// Recording never waits on the disk: it updates memory, and a background save follows a little later (at most one
/// at a time). A crash loses only the latest changes, and a file without a record simply gets one again the next
/// time its content is read.
/// </para>
/// </remarks>
public sealed class ContentRecords : IContentWitness, IAsyncDisposable
{
    private const byte FormatVersion = 1;
    private const int EntrySize = (8 * 4) + 32 + 20;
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

    private ContentRecords(Dictionary<long, ContentRecord> records, SecretVault? vault, string itemName, ILogger logger)
    {
        _records = records;
        _vault = vault;
        _itemName = itemName;
        _logger = logger;
    }

    /// <summary>How long after a change the record is saved. Shorter in tests.</summary>
    internal static TimeSpan SaveDelay { get; set; } = TimeSpan.FromSeconds(30);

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

    /// <summary>The folder's record as last saved; an empty one if there is none or it cannot be read.</summary>
    public static ContentRecords Open(SecretVault? vault, int folderId, ILogger logger)
    {
        var name = ItemName(folderId);
        var records = new Dictionary<long, ContentRecord>();

        try
        {
            if (vault?.Read(name) is { } bytes)
            {
                records = Parse(bytes);
            }
        }
        catch (Exception ex) when (ex is VaultItemUnreadableException or IOException or FormatException)
        {
            // Every file gets a record again the next time its content is read.
            logger.LogWarning("The content record of sync folder {FolderId} could not be read ({ExceptionType}); starting a new one", folderId, ex.GetType().Name);
        }

        return new ContentRecords(records, vault, name, logger);
    }

    /// <summary>Deletes a folder's saved record (the folder is no longer synced).</summary>
    public static void Delete(SecretVault? vault, int folderId) => vault?.Delete(ItemName(folderId));

    public void Saw(long fileId, long size, DateTime lastWriteTimeUtc, ContentHashes hashes)
    {
        lock (_lock)
        {
            _records[fileId] = new ContentRecord(size, lastWriteTimeUtc, hashes.Sha256, hashes.Sha1, DateTime.UtcNow);
            _dirty = true;
            ScheduleSave();
        }
    }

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

                bytes = Serialize(_records);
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

    private static Dictionary<long, ContentRecord> Parse(byte[] bytes)
    {
        if (bytes.Length < 5 || bytes[0] != FormatVersion)
        {
            throw new FormatException("Unknown content record format");
        }

        var count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(1));
        if (count < 0 || bytes.Length != 5 + ((long)count * EntrySize))
        {
            throw new FormatException("Content record cut short");
        }

        var records = new Dictionary<long, ContentRecord>(count);
        for (var offset = 5; offset < bytes.Length; offset += EntrySize)
        {
            var entry = bytes.AsSpan(offset, EntrySize);
            records[BinaryPrimitives.ReadInt64LittleEndian(entry)] = new ContentRecord(
                BinaryPrimitives.ReadInt64LittleEndian(entry[8..]),
                new DateTime(BinaryPrimitives.ReadInt64LittleEndian(entry[16..]), DateTimeKind.Utc),
                entry.Slice(32, 32).ToArray(),
                entry.Slice(64, 20).ToArray(),
                new DateTime(BinaryPrimitives.ReadInt64LittleEndian(entry[24..]), DateTimeKind.Utc));
        }

        return records;
    }

    private static byte[] Serialize(Dictionary<long, ContentRecord> records)
    {
        var bytes = new byte[5 + (records.Count * EntrySize)];
        bytes[0] = FormatVersion;
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(1), records.Count);

        var offset = 5;
        foreach (var (fileId, record) in records)
        {
            var entry = bytes.AsSpan(offset, EntrySize);
            BinaryPrimitives.WriteInt64LittleEndian(entry, fileId);
            BinaryPrimitives.WriteInt64LittleEndian(entry[8..], record.Size);
            BinaryPrimitives.WriteInt64LittleEndian(entry[16..], record.LastWriteTimeUtc.Ticks);
            BinaryPrimitives.WriteInt64LittleEndian(entry[24..], record.RecordedUtc.Ticks);
            record.Sha256.CopyTo(entry.Slice(32, 32));
            record.Sha1.CopyTo(entry.Slice(64, 20));
            offset += EntrySize;
        }

        return bytes;
    }

    /// <summary>Called under the lock.</summary>
    private void ScheduleSave()
    {
        if (_saveScheduled || _vault is null || _closing.IsCancellationRequested)
        {
            return;
        }

        _saveScheduled = true;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(SaveDelay, _closing.Token).ConfigureAwait(false);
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
