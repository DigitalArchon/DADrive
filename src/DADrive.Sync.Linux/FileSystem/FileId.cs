// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>
/// Turns a kernel file handle into the 64-bit file ID the sync engine tracks files by.
/// </summary>
/// <remarks>
/// <para>
/// The engine needs an ID that stays with a file across renames and moves and is never handed to
/// a different file. An inode number alone is not enough on ext4, which reuses the number of a
/// deleted file for the next one created. The kernel file handle solves that, and it is the same
/// value fanotify reports on every change, deletes included.
/// </para>
/// <para>
/// ext4: the handle is inode number (32 bits) plus generation (32 bits, random for each use of the
/// inode number). The ID keeps the inode number and the low 31 bits of the generation, so it is
/// always positive and never zero (zero means "no ID" to the engine).
/// </para>
/// <para>
/// btrfs: the handle is object ID (64 bits), subvolume ID and generation. Object IDs are never
/// reused inside a subvolume, and a sync folder never crosses into another subvolume, so the ID
/// is the object ID.
/// </para>
/// </remarks>
internal static class FileId
{
    /// <summary>Handle type of ext2/3/4: 32-bit inode number and generation.</summary>
    internal const int HandleTypeInode32Generation = 1;

    /// <summary>Handle type of btrfs: object ID, root (subvolume) ID, generation.</summary>
    internal const int HandleTypeBtrfsWithoutParent = 0x4d;

    public static bool TryFromHandle(int handleType, ReadOnlySpan<byte> handle, out long id)
    {
        switch (handleType)
        {
            case HandleTypeInode32Generation when handle.Length >= 8:
                var inode = BinaryPrimitives.ReadUInt32LittleEndian(handle);
                var generation = BinaryPrimitives.ReadUInt32LittleEndian(handle[4..]);
                id = ((long)(generation & 0x7FFF_FFFF) << 32) | inode;
                return inode != 0;

            case HandleTypeBtrfsWithoutParent when handle.Length >= 8:
                var objectId = BinaryPrimitives.ReadUInt64LittleEndian(handle);
                id = unchecked((long)objectId);
                return id > 0;

            default:
                id = 0;
                return false;
        }
    }
}
