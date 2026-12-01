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
        // Not a link or special file, not the start of another file system or btrfs subvolume, not the Trash.
        return entry.Kind != NodeKind.Other && entry.Device == containingDevice && !(inSyncRoot && IsDesktopTrash(name));
    }
}
