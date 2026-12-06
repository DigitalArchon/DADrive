// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Core.Backend;

/// <summary>
/// The room a download may use on the disk it is written to: what is free there, less what is always left free. A
/// download never fills a disk. Where a file has no signed details, the size it is said to have is the server's word,
/// left out or made as large as it likes, and a download of a file only just listed could otherwise fill the disk the
/// home folder is on before its content was found wrong.
/// </summary>
/// <param name="look">The disk's free and whole size in bytes, as it is now; null where the disk cannot be asked.</param>
internal sealed class DiskRoom(Func<(long Free, long Whole)?> look)
{
    /// <summary>What a download leaves free on a disk; on a disk smaller than ten times this, a twentieth of the disk. As sync's downloads leave.</summary>
    public const long LeftFreeAtMost = DADrive.Sync.Linux.FileSystem.DiskReserve.LeftFreeAtMost;

    /// <summary>What a download that has no room says, as sync's say it.</summary>
    public const string NoRoomText = DADrive.Sync.Linux.FileSystem.DiskReserve.NoRoomText;

    /// <summary>The room on the disk that holds this path's folder.</summary>
    public static DiskRoom For(string path)
    {
        string? folder;
        try
        {
            folder = Path.GetDirectoryName(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
        {
            folder = null;
        }

        return new DiskRoom(() =>
        {
            if (folder is not { Length: > 0 })
            {
                return null;
            }

            try
            {
                var drive = new DriveInfo(folder);

                return (drive.AvailableFreeSpace, drive.TotalSize);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        });
    }

    /// <summary>
    /// What may still be written there now; null where the disk cannot be asked. Below zero when less is free than is
    /// left free. A disk that gives its whole size as nought has not said (a FUSE file system without the call, a
    /// desktop mount whose backend gives none): taken as full, it refused every download.
    /// </summary>
    public long? Spare() => look() is var (free, whole) && whole > 0 ? free - LeftFree(whole) : null;

    /// <summary>What a download leaves free on a disk of this size.</summary>
    public static long LeftFree(long whole) => DADrive.Sync.Linux.FileSystem.DiskReserve.LeftFree(whole);

    /// <summary>The failure for a download that has no room, said as DA Drive's own words.</summary>
    public static Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemClientException NoRoom() =>
        new(NoRoomText, Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemErrorCode.FreeSpaceExceeded);
}
