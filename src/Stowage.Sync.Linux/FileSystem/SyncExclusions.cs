// SPDX-License-Identifier: GPL-3.0-or-later

namespace Stowage.Sync.Linux.FileSystem;

/// <summary>
/// Names that never take part in sync, wherever they appear. The watcher and the file client both ask
/// here, so they always agree on what exists.
/// </summary>
internal static class SyncExclusions
{
    public static bool IsExcludedName(string name)
    {
        // The desktop Trash of a file system lives at its top folder. If that folder is a sync folder,
        // syncing the Trash would send every file removed by sync straight back up.
        return name == ".Trash" || name.StartsWith(".Trash-", StringComparison.Ordinal);
    }

    /// <summary>Whether an entry of a folder takes part in sync.</summary>
    public static bool IsSyncable(string name, NodeStat entry, ulong containingDevice)
    {
        // Not a link or special file, not the start of another file system or btrfs subvolume, not an excluded name.
        return entry.Kind != NodeKind.Other && entry.Device == containingDevice && !IsExcludedName(name);
    }
}
