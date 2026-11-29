// SPDX-License-Identifier: GPL-3.0-or-later

namespace Stowage.Sync.Linux.FileSystem;

/// <summary>
/// The file systems a sync folder may live on: the ones whose file IDs have been checked to be
/// stable and never reused (see <see cref="FileId"/>), and that report changes through fanotify.
/// </summary>
internal static class SupportedFileSystem
{
    private const long Ext4 = 0xEF53;
    private const long Btrfs = 0x9123683E;

    private const long Nfs = 0x6969;
    private const long Smb1 = 0x517B;
    private const long Smb2 = 0xFE534D42;
    private const long Cifs = 0xFF534D42;
    private const long Fuse = 0x65735546;
    private const long Ceph = 0x00C36400;
    private const long Afs = 0x5346414F;
    private const long V9fs = 0x01021997;

    public static bool IsSupported(long fileSystemType) => fileSystemType is Ext4 or Btrfs;

    /// <summary>Whether the type is one that is served over a network (or by a user-space program that may be).</summary>
    public static bool IsRemote(long fileSystemType) =>
        fileSystemType is Nfs or Smb1 or Smb2 or Cifs or Fuse or Ceph or Afs or V9fs;

    public static string Describe(long fileSystemType) => fileSystemType switch
    {
        Ext4 => "ext4",
        Btrfs => "btrfs",
        Nfs => "nfs",
        Smb1 or Smb2 or Cifs => "smb",
        Fuse => "fuse",
        _ => $"0x{fileSystemType:x}",
    };
}
