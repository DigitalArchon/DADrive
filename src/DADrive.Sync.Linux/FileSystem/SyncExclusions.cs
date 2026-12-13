// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>
/// What never takes part in sync. The watcher and the file client both ask here, so they always agree on what exists.
/// </summary>
/// <remarks>
/// Proton's engine leaves out more on its own, on both sides: temporary files (see the manual). The desktop Trash is
/// left out by both, at the top of a sync folder only (a DA Drive patch to the engine).
/// </remarks>
internal static class SyncExclusions
{
    /// <summary>
    /// The desktop Trash of a file system lives at its top folder, which a sync folder can be. Syncing it would send
    /// every file removed by sync straight back up. Anywhere below, these are ordinary names.
    /// </summary>
    public static bool IsDesktopTrash(string name)
    {
        return name == ".Trash" || name.StartsWith(".Trash-", StringComparison.Ordinal);
    }

    /// <summary>Whether an entry of a folder takes part in sync.</summary>
    /// <param name="inSyncRoot">Whether the folder is the sync folder itself.</param>
    public static bool IsSyncable(string name, NodeStat entry, ulong containingDevice, bool inSyncRoot)
    {
        // Not a link or special file, not the start of another file system, btrfs subvolume or mount (a bind mount of
        // a folder on the same disk has the same device number), not the Trash.
        return entry.Kind != NodeKind.Other && entry.Device == containingDevice && !entry.MountRoot && !(inSyncRoot && IsDesktopTrash(name));
    }

    /// <summary>
    /// Describes the entry <paramref name="name"/> of an open folder, if it takes part in sync. A folder that cannot be
    /// listed (no permission: lost+found at the top of a disk, another user's folder) does not, as a link does not:
    /// Proton's engine removes nothing from the Drive while any folder waits to be listed, so one such folder would stop
    /// every deletion in the sync folder from going up. The start of another file system is left out before its file
    /// ID is read, which FUSE, NFS and CIFS may not give.
    /// </summary>
    /// <param name="unreadable">Set when the entry is a folder left out because it cannot be listed.</param>
    /// <returns>False if there is no such entry, or it does not take part in sync.</returns>
    public static bool TryDescribeSyncable(int dirFd, string name, ulong containingDevice, bool inSyncRoot, out NodeStat stat, out bool unreadable, bool onDemand = false, bool restoreTime = false) =>
        TryDescribeSyncable(dirFd, name, containingDevice, inSyncRoot, out stat, out unreadable, out _, onDemand, restoreTime);

    /// <param name="elsewhere">
    /// Set when the entry is a folder left out because it is the start of another file system: another disk or a
    /// network share mounted there, or a btrfs subvolume of its own. What is in it is the user's all the same, and
    /// they are told that it is not synced.
    /// </param>
    /// <param name="onDemand">
    /// Whether the folder is the store of a folder with files on demand: the entry is then described as the engine sees
    /// it there (<see cref="OnDemand.OnDemandView"/>).
    /// </param>
    public static bool TryDescribeSyncable(int dirFd, string name, ulong containingDevice, bool inSyncRoot, out NodeStat stat, out bool unreadable, out bool elsewhere, bool onDemand = false, bool restoreTime = false)
    {
        unreadable = false;
        elsewhere = false;
        if (!LinuxFs.TryDescribeAt(dirFd, name, out stat, idOnlyOnDevice: containingDevice))
        {
            return false;
        }

        if (!IsSyncable(name, stat, containingDevice, inSyncRoot))
        {
            elsewhere = stat.Kind == NodeKind.Directory && (stat.Device != containingDevice || stat.MountRoot);

            return false;
        }

        if (stat.Kind == NodeKind.Directory && !LinuxFs.CanList(dirFd, name))
        {
            unreadable = true;

            return false;
        }

        // Only ordinary sync may repair a placeholder's time. Preview and archive scans leave it alone.
        if (restoreTime && stat.Kind == NodeKind.File && stat.Size == DocumentPlaceholders.NoteBytes.Length)
        {
            _ = DocumentPlaceholders.PutBackTime(dirFd, name, ref stat);
        }

        if (onDemand)
        {
            stat = OnDemand.OnDemandView.Of(dirFd, name, stat);
        }

        return true;
    }
}
