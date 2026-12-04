// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>Counts what a local folder contains, by the same rules as sync (no links, no other file systems, no Trash).</summary>
public static class LocalTreeCounter
{
    /// <summary>
    /// Counts the files and folders inside the folder at <paramref name="path"/>, at any depth, and stops as
    /// soon as the count reaches <paramref name="cap"/>. A folder that cannot be read counts as what could be read.
    /// </summary>
    public static int Count(string path, int cap, CancellationToken cancellationToken) => Count(path, cap, asSyncRoot: false, cancellationToken);

    /// <param name="asSyncRoot">
    /// The folder is, or is to be, a sync folder, and the question is what sync would take of it: what sync leaves out
    /// is not counted (the desktop Trash at its top; anywhere, a temporary file's name or a folder that cannot be read,
    /// such as a fresh disk's <c>lost+found</c>), and a top whose names cannot be read is an error, never empty.
    /// </param>
    /// <exception cref="LinuxIoException">With <paramref name="asSyncRoot"/>, the folder itself cannot be read.</exception>
    public static int Count(string path, int cap, bool asSyncRoot, CancellationToken cancellationToken)
    {
        var count = 0;
        var pending = new Stack<SafeFd>();

        try
        {
            var top = LinuxFs.OpenDirectory(Libc.AT_FDCWD, path);
            pending.Push(top);
            var device = LinuxFs.Describe(top).Device;

            while (pending.TryPop(out var directory) && count < cap)
            {
                using (directory)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var isTop = ReferenceEquals(directory, top);

                    List<string> names;
                    try
                    {
                        names = LinuxFs.ReadNames(directory);
                    }
                    catch (LinuxIoException) when (!(asSyncRoot && isTop))
                    {
                        continue;
                    }

                    foreach (var name in names)
                    {
                        NodeStat stat;
                        var counted = asSyncRoot
                            ? SyncExclusions.TryDescribeSyncable(directory.Value, name, device, inSyncRoot: isTop, out stat, out _) && !SkippedEntries.IsUsersTemporary(name, stat.Kind == NodeKind.Directory)
                            : LinuxFs.TryDescribeAt(directory.Value, name, out stat, idOnlyOnDevice: device) && SyncExclusions.IsSyncable(name, stat, device, inSyncRoot: false);
                        if (!counted)
                        {
                            continue;
                        }

                        if (++count >= cap)
                        {
                            break;
                        }

                        if (stat.Kind == NodeKind.Directory)
                        {
                            try
                            {
                                pending.Push(LinuxFs.OpenDirectory(directory.Value, name));
                            }
                            catch (LinuxIoException)
                            {
                            }
                        }
                    }
                }
            }

            return count;
        }
        finally
        {
            while (pending.TryPop(out var leftover))
            {
                leftover.Dispose();
            }
        }
    }
}
