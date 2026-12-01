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
    public static int Count(string path, int cap, CancellationToken cancellationToken)
    {
        var count = 0;
        var pending = new Stack<SafeFd>();

        try
        {
            pending.Push(LinuxFs.OpenDirectory(Libc.AT_FDCWD, path));
            var device = LinuxFs.Describe(pending.Peek()).Device;

            while (pending.TryPop(out var directory) && count < cap)
            {
                using (directory)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    List<string> names;
                    try
                    {
                        names = LinuxFs.ReadNames(directory);
                    }
                    catch (LinuxIoException)
                    {
                        continue;
                    }

                    foreach (var name in names)
                    {
                        if (!LinuxFs.TryDescribeAt(directory.Value, name, out var stat, idOnlyOnDevice: device) || !SyncExclusions.IsSyncable(name, stat, device, inSyncRoot: false))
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
