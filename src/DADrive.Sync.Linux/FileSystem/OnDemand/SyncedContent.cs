// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem.OnDemand;

/// <summary>
/// Whether what a file of a store holds is the version the Drive has, read and compared, before DA Drive throws it away
/// (Free up space, Stop syncing without keeping what was downloaded). Its size and time say so only until a program
/// puts them back after an edit (<c>touch -r</c>, <c>cp -p</c>, <c>rsync -t</c>, an archive unpacked): such an edit
/// was emptied or deleted as if it were the synced version, and was the only copy (live-readiness review of 16
/// December, finding 1).
/// </summary>
internal static class SyncedContent
{
    /// <summary>
    /// The file's change time now, to be asked again under the locks a caller then takes (<see cref="Unchanged"/>):
    /// any write, and any change of its size or times, moves it, and no program can set it.
    /// </summary>
    public static (long Seconds, uint Nanoseconds) ChangeTime(SafeFd file) => LinuxFs.ChangeTime(file.Value);

    /// <summary>
    /// Whether the file holds the content recorded for it as synced, with this size and time: read whole and compared
    /// (SHA-256), and not changed while it was read. False with no record (nothing says what the Drive has), or none
    /// to ask: kept is what is not known to be on the Drive.
    /// </summary>
    public static bool IsAsRecorded(IContentWitness? witness, SafeFd file, NodeStat stat, CancellationToken cancellationToken)
    {
        if (witness?.RecordedContent(stat.Id, stat.Size, stat.LastWriteTimeUtc) is not { } record)
        {
            return false;
        }

        var before = ChangeTime(file);
        var hashes = LinuxFileRevision.ComputeHashes(file, stat.Id, cancellationToken);

        return hashes.Sha256.AsSpan().SequenceEqual(record.Sha256) && Unchanged(file, before);
    }

    /// <summary>Whether the file's change time is still <paramref name="before"/>.</summary>
    public static bool Unchanged(SafeFd file, (long Seconds, uint Nanoseconds) before) => ChangeTime(file) == before;
}
