// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>
/// What a download leaves free on the disk it is written to: no download fills a disk, whether sync's or the Drive
/// page's. Several downloads at once each checked only that the disk had room for themselves, against the same free
/// space, and together could take the disk to nothing, so that other programs' saves failed (sync-failure review of
/// 6 December, item 129).
/// </summary>
public static class DiskReserve
{
    /// <summary>What a download leaves free on a disk; on a disk smaller than ten times this, a twentieth of the disk.</summary>
    public const long LeftFreeAtMost = 512L * 1024 * 1024;

    /// <summary>
    /// What a download that has no room says. Always the same words (they are DA Drive's own, and shown as they are),
    /// so no sizes in it.
    /// </summary>
    public const string NoRoomText = "There is not enough room for it on the disk it goes to: a download always leaves 512 MB free there (on a small disk, a twentieth of it)";

    /// <summary>What a download leaves free on a disk of this size.</summary>
    public static long LeftFree(long whole) => Math.Min(LeftFreeAtMost, Math.Max(0, whole) / 20);

    /// <summary>
    /// What may still be written on the disk an open descriptor is on: its free space less what is left free. Null where
    /// the disk gives its whole size as nought (it has not said). Below zero when less is free than is left free.
    /// </summary>
    internal static long? Spare(SafeFd fd)
    {
        var (available, whole) = LinuxFs.GetSpace(fd);

        return whole > 0 ? available - LeftFree(whole) : null;
    }
}
