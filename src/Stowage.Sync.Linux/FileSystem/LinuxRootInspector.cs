// SPDX-License-Identifier: GPL-3.0-or-later

using Stowage.Sync.Linux.Interop;
using Stowage.Sync.Safety;

namespace Stowage.Sync.Linux.FileSystem;

/// <summary>Checks that a sync folder's path still leads to the folder that was set up, by its file ID.</summary>
public sealed class LinuxRootInspector : ILocalRootInspector
{
    public bool IsInPlace(SyncRootIdentity root)
    {
        try
        {
            using var fd = LinuxFs.Open(Libc.AT_FDCWD, root.Path, Libc.O_PATH | Libc.O_DIRECTORY, "open");

            return LinuxFs.TryGetId(fd.Value, out var id, out _) && id == root.FolderId;
        }
        catch (LinuxIoException)
        {
            // Not there, not a folder, or cannot be looked at: in every case, not known to be in place.
            return false;
        }
    }
}
