// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Linux.FileSystem.OnDemand;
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

    /// <param name="OnDemand">
    /// In the store of a folder with files on demand, when asked for: what DA Drive keeps on a file or a folder of where
    /// its content is. Null when not asked for, for anything else than a file or a folder, and for one whose state cannot
    /// be read (which is not one that has none: that one has the state of a file that is simply here).
    /// </param>
    internal readonly record struct Entry(string Name, bool IsDirectory, LeftOut LeftOut, OnDemandState? OnDemand = null);

    /// <summary>
    /// The entries of <paramref name="folder"/>, a folder in the sync folder <paramref name="syncRoot"/>, up to
    /// <paramref name="most"/>, each with why it takes no part in sync, by the rules the watcher and the file client go by.
    /// None where the folder is on another file system than the sync folder (it is not synced at all).
    /// </summary>
    /// <param name="onDemand">
    /// The sync folder is the store of a folder with files on demand: each file's and folder's state is read with it,
    /// here, in the one pass over the folder that whoever asks has put a limit on.
    /// </param>
    /// <exception cref="LinuxIoException">Either folder cannot be opened.</exception>
    public static IReadOnlyList<Entry> List(string syncRoot, string folder, int most, bool onDemand = false)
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

            entries.Add(new Entry(name, isDirectory, leftOut, onDemand && stat.Kind is NodeKind.File or NodeKind.Directory ? StateOf(directory, name, isDirectory) : null));
        }

        return entries;
    }

    /// <summary>The state kept on an item of a store; null when it cannot be opened, or has one that cannot be read.</summary>
    private static OnDemandState? StateOf(SafeFd directory, string name, bool isDirectory)
    {
        try
        {
            // Never through a link, never waiting on a pipe put there since it was looked at.
            using var item = LinuxFs.Open(directory.Value, name, Libc.O_RDONLY | Libc.O_NOFOLLOW | Libc.O_NONBLOCK | Libc.O_NOCTTY | (isDirectory ? Libc.O_DIRECTORY : 0), "open");

            return OnDemandState.TryRead(item.Value, out var state) ? state : null;
        }
        catch (LinuxIoException)
        {
            return null;
        }
    }
}
