// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Linux.Interop;
using DADrive.Sync.Safety;

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>Checks that a sync folder's path still leads to the folder that was set up, by its file ID and file system.</summary>
public sealed class LinuxRootInspector : ILocalRootInspector
{
    /// <summary>What a folder is now, to record when it is set up for syncing (or to compare with what was).</summary>
    public static bool TryIdentify(string path, out SyncRootIdentity identity)
    {
        identity = new SyncRootIdentity(path, 0);
        try
        {
            using var fd = LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_PATH | Libc.O_DIRECTORY, "open");
            if (!LinuxFs.TryGetId(fd.Value, out var id, out _))
            {
                return false;
            }

            identity = new SyncRootIdentity(path, id, LinuxFs.GetFileSystemId(fd));

            return true;
        }
        catch (LinuxIoException)
        {
            return false;
        }
    }

    public bool IsInPlace(SyncRootIdentity root)
    {
        try
        {
            using var fd = LinuxFs.Open(Libc.AT_FDCWD, root.Path, Libc.O_PATH | Libc.O_DIRECTORY, "open");

            return LinuxFs.TryGetId(fd.Value, out var id, out _)
                && id == root.FolderId
                && (root.FileSystemId == 0 || LinuxFs.GetFileSystemId(fd) == root.FileSystemId);
        }
        catch (LinuxIoException)
        {
            // Not there, not a folder, or cannot be looked at: in every case, not known to be in place.
            return false;
        }
    }
}
