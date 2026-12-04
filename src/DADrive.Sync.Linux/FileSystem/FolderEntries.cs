// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>What a folder of a sync folder holds, as sync sees it: for a file manager's marks.</summary>
internal static class FolderEntries
{
    /// <summary>Why an entry takes no part in sync; <see cref="None"/> if it does.</summary>
    internal enum LeftOut
    {
        None,

        /// <summary>A link, or a special file (a pipe, a socket, a device).</summary>
        Link,

        /// <summary>Another file system: a disk or share mounted there, or a btrfs subvolume.</summary>
        Elsewhere,

        /// <summary>A folder that cannot be listed.</summary>
        Unreadable,

        /// <summary>A name the engine leaves out as a temporary file's.</summary>
        Temporary,

        /// <summary>The desktop Trash, at the top of a sync folder.</summary>
        Trash,
    }

    internal readonly record struct Entry(string Name, bool IsDirectory, LeftOut LeftOut);

    /// <summary>
    /// The entries of <paramref name="folder"/>, a folder in the sync folder <paramref name="syncRoot"/>, up to
    /// <paramref name="most"/>, each with why it takes no part in sync, by the rules the watcher and the file client go by.
    /// None where the folder is on another file system than the sync folder (it is not synced at all).
    /// </summary>
    /// <exception cref="LinuxIoException">Either folder cannot be opened.</exception>
    public static IReadOnlyList<Entry> List(string syncRoot, string folder, int most)
    {
        using var root = LinuxFs.OpenPath(Libc.AT_FDCWD, syncRoot);
        var rootStat = LinuxFs.Describe(root);

        // Down from the sync folder, never through a link: a folder reached through one (left out of sync itself) was
        // answered for by what the link leads to, while DA Drive's own lists were looked up under the link's path, so
        // a damaged or failing file there read "synced".
        using var below = LinuxFs.OpenDirectoryBelow(syncRoot, folder);
        using var directory = LinuxFs.OpenDirectory(below.Value, ".");
        var here = LinuxFs.Describe(directory);
        if (here.Device != rootStat.Device)
        {
            return [];
        }

        var inSyncRoot = here.Id == rootStat.Id;
        var entries = new List<Entry>();
        foreach (var name in LinuxFs.ReadNames(directory))
        {
            if (entries.Count >= most)
            {
                break;
            }

            if (!LinuxFs.TryDescribeAt(directory.Value, name, out var stat, idOnlyOnDevice: rootStat.Device))
            {
                // Gone since it was listed.
                continue;
            }

            var isDirectory = stat.Kind == NodeKind.Directory;
            LeftOut leftOut;
            if (!SyncExclusions.TryDescribeSyncable(directory.Value, name, rootStat.Device, inSyncRoot, out _, out var unreadable, out var elsewhere))
            {
                leftOut = unreadable ? LeftOut.Unreadable
                    : elsewhere ? LeftOut.Elsewhere
                    : inSyncRoot && SyncExclusions.IsDesktopTrash(name) && stat.Kind != NodeKind.Other ? LeftOut.Trash
                    : LeftOut.Link;
            }
            else
            {
                leftOut = SkippedEntries.IsUsersTemporary(name, isDirectory) ? LeftOut.Temporary : LeftOut.None;
            }

            entries.Add(new Entry(name, isDirectory, leftOut));
        }

        return entries;
    }
}
