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
    public static int Count(string path, int cap, bool asSyncRoot, CancellationToken cancellationToken) =>
        Count(path, cap, asSyncRoot, cancellationToken, null);

    public static (int Items, string? Omitted) PreviewArchive(string path, int cap, CancellationToken cancellationToken)
    {
        var omitted = new ArchiveOmissions();
        var count = Count(path, cap, true, cancellationToken, omitted);

        return (count, omitted.Summary());
    }

    private static int Count(string path, int cap, bool asSyncRoot, CancellationToken cancellationToken, ArchiveOmissions? omitted)
    {
        var count = 0;
        var pending = new Stack<SafeFd>();

        try
        {
            var top = LinuxFs.OpenDirectory(Libc.AT_FDCWD, path);
            pending.Push(top);
            var device = LinuxFs.Describe(top).Device;

            while (count < cap && pending.TryPop(out var directory))
            {
                using (directory)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var isTop = ReferenceEquals(directory, top);

                    List<string> names;
                    try
                    {
                        names = LinuxFs.ReadNames(directory, omitted is null ? null : omitted.Unreadable);
                    }
                    catch (LinuxIoException) when (!(asSyncRoot && isTop))
                    {
                        omitted?.Unreadable();
                        continue;
                    }

                    foreach (var name in names)
                    {
                        var unreadable = false;
                        var elsewhere = false;
                        NodeStat stat;
                        var counted = asSyncRoot
                            ? SyncExclusions.TryDescribeSyncable(directory.Value, name, device, inSyncRoot: isTop, out stat, out unreadable, out elsewhere, restoreTime: omitted is null) && !SkippedEntries.IsUsersTemporary(name, stat.Kind == NodeKind.Directory)
                            : LinuxFs.TryDescribeAt(directory.Value, name, out stat, idOnlyOnDevice: device) && SyncExclusions.IsSyncable(name, stat, device, inSyncRoot: false);
                        if (!counted)
                        {
                            omitted?.Add(stat, unreadable, elsewhere);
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
                                omitted?.Unreadable();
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

internal sealed class ArchiveOmissions
{
    private int _links;
    private int _temporary;
    private int _mounts;
    private int _unreadable;

    public void Unreadable() => _unreadable++;

    public void Add(NodeStat stat, bool unreadable, bool elsewhere)
    {
        if (unreadable)
        {
            _unreadable++;
        }
        else if (elsewhere)
        {
            _mounts++;
        }
        else if (SkippedEntries.IsLinkOrSpecial(stat))
        {
            _links++;
        }
        else if (stat.Kind == NodeKind.File)
        {
            _temporary++;
        }
    }

    public string? Summary() => Describe(_links, _temporary, _mounts, _unreadable);

    public static string? Describe(int links, int temporary, int mounts, int unreadable)
    {
        var parts = new List<string>();
        if (links > 0)
        {
            parts.Add(links == 1 ? "1 link or special file" : $"{links} links or special files");
        }

        if (temporary > 0)
        {
            parts.Add(temporary == 1 ? "1 temporary file" : $"{temporary} temporary files");
        }

        if (mounts > 0)
        {
            parts.Add(mounts == 1 ? "1 mount or subvolume" : $"{mounts} mounts or subvolumes");
        }

        if (unreadable > 0)
        {
            parts.Add(unreadable == 1 ? "1 unreadable folder or name" : $"{unreadable} unreadable folders or names");
        }

        return parts.Count == 0 ? null : $"Excluded from the archive — {string.Join(", ", parts)}.";
    }
}
