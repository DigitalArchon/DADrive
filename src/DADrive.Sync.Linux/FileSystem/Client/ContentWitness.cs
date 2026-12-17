// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.Linux.FileSystem.Client;

/// <summary>The SHA-256 and SHA-1 of a file's content.</summary>
public sealed record ContentHashes(byte[] Sha256, byte[] Sha1)
{
    /// <summary>
    /// A time through which these bytes account for local writes. Capture it at the source. A transfer or a
    /// comparison can finish much later, after the file has been edited with its size and write time restored.
    /// </summary>
    public DateTime ObservedUtc { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// Told what a local file holds after a confirmed upload, a completed download, or a match with Drive.
/// A later damage check compares the file with that record when its size and write time still match.
/// </summary>
/// <remarks>Called on the sync engine's threads: it must return at once and must not throw.</remarks>
public interface IContentWitness
{
    void Saw(long fileId, long size, DateTime lastWriteTimeUtc, ContentHashes hashes);

    /// <summary>The saved version of this file, if it is still known with this size and time.</summary>
    (long RecordedTicks, byte[] Sha256)? RecordedContent(long fileId, long size, DateTime lastWriteTimeUtc) => null;

    /// <summary>
    /// Whether a file is as it was when its content last passed through the file layer (same ID, size and time):
    /// as synced. Null where that cannot be said. Asked before a folder removed on the Drive goes to the Trash: a file
    /// saved in it since it was last synced is not, and would go with it unsynced.
    /// </summary>
    bool? IsAsSynced(long fileId, long size, DateTime lastWriteTimeUtc) => null;

    /// <summary>
    /// What the file held when it was last synced (its SHA-256), if it is known with this size and time, and when it was
    /// last read: a file written since then (its change time says so) is read again before it is taken for synced.
    /// </summary>
    (byte[] Sha256, DateTime SeenUtc)? SyncedRecord(long fileId, long size, DateTime lastWriteTimeUtc) => null;

    /// <summary>The file was read again and still holds what was recorded.</summary>
    void Checked(long fileId, byte[] sha256, DateTime observedUtc)
    {
    }
}
