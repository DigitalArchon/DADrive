// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Text;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>
/// Where a folder lies on its disk, whatever path it is reached by: the disk, as the kernel numbers it in
/// /proc/self/mountinfo, and the folder's path from the top of that disk.
/// </summary>
/// <remarks>
/// <para>
/// A bind mount (<c>mount --bind</c>) shows a folder at a second path. Going up from there ("..") leads to the folders
/// around the second path, never to those the folder really lies in, so its file ID and the walk up cannot tell that
/// it is inside another folder. Its mount can: the kernel records which folder of which disk each mount shows (its
/// "root"), and the place is that folder joined with the rest of the path below the mount.
/// </para>
/// <para>
/// The disk is the number mountinfo gives, which is the file system's own: on btrfs the same for every subvolume of one
/// file system (each of which has a device number of its own in <c>stat</c>), whose roots mountinfo gives from the top
/// of the file system (<c>/home</c>, <c>/@home</c>). Two folders on one disk are then inside one another exactly when
/// their paths from its top are.
/// </para>
/// </remarks>
public readonly record struct DiskPlace(string Disk, string PathOnDisk)
{
    /// <summary>Whether this folder is the other, or lies in it.</summary>
    public bool IsSameOrInside(DiskPlace outer) =>
        Disk == outer.Disk
        && (PathOnDisk == outer.PathOnDisk || PathOnDisk.StartsWith(outer.PathOnDisk == "/" ? "/" : outer.PathOnDisk + "/", StringComparison.Ordinal));

    /// <summary>
    /// Where the folder at a path lies on its disk; false if that cannot be told (no such folder, a kernel before 5.8,
    /// a name that is not valid text). Touches the disk: not without a limit where the folder may be on a share.
    /// </summary>
    public static bool TryFind(string path, out DiskPlace place)
    {
        place = default;
        try
        {
            using var fd = LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_PATH | Libc.O_DIRECTORY, "open");
            if (LinuxFs.GetMountId(fd) is not { } mountId)
            {
                return false;
            }

            // The path the folder is at now, every link on the way followed, as the kernel names it.
            var real = new FileInfo($"/proc/self/fd/{fd.Value.ToString(CultureInfo.InvariantCulture)}").LinkTarget;
            if (real is null || !real.StartsWith('/') || real.Contains('\uFFFD', StringComparison.Ordinal))
            {
                return false;
            }

            return TryPlace(File.ReadAllText("/proc/self/mountinfo"), mountId, real, out place);
        }
        catch (Exception ex) when (ex is LinuxIoException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The place of a folder at a path (with links followed) reached through a mount, by what mountinfo says of that mount.</summary>
    internal static bool TryPlace(string mountInfo, ulong mountId, string realPath, out DiskPlace place)
    {
        place = default;
        foreach (var line in mountInfo.Split('\n'))
        {
            // "36 35 98:0 /mnt1 /mnt2 rw,noatime master:1 - ext3 /dev/root rw": ID, parent's ID, disk, root, mount point, ...
            var fields = line.Split(' ');
            if (fields.Length < 5 || !ulong.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id != mountId)
            {
                continue;
            }

            var root = Unescape(fields[3]);
            var mountPoint = Unescape(fields[4]);
            string below;
            if (mountPoint == "/")
            {
                below = realPath;
            }
            else if (realPath == mountPoint)
            {
                below = "";
            }
            else if (realPath.StartsWith(mountPoint + "/", StringComparison.Ordinal))
            {
                below = realPath[mountPoint.Length..];
            }
            else
            {
                // Not below its own mount's place: reached from where this cannot follow (a mount let go of, another root).
                return false;
            }

            // A mount whose folder was removed since: the kernel adds "//deleted" to its root.
            if (!root.StartsWith('/') || root.EndsWith("//deleted", StringComparison.Ordinal))
            {
                return false;
            }

            var onDisk = root == "/" ? (below.Length == 0 ? "/" : below) : root.TrimEnd('/') + below;
            place = new DiskPlace(fields[2], onDisk);

            return true;
        }

        return false;
    }

    /// <summary>mountinfo writes a space, tab, line end and backslash in a path as an octal escape ("\040"); nothing else.</summary>
    private static string Unescape(string field)
    {
        if (!field.Contains('\\', StringComparison.Ordinal))
        {
            return field;
        }

        var text = new StringBuilder(field.Length);
        for (var i = 0; i < field.Length; i++)
        {
            if (field[i] == '\\' && i + 3 < field.Length && IsOctal(field[i + 1]) && IsOctal(field[i + 2]) && IsOctal(field[i + 3]))
            {
                text.Append((char)(((field[i + 1] - '0') << 6) | ((field[i + 2] - '0') << 3) | (field[i + 3] - '0')));
                i += 3;
            }
            else
            {
                text.Append(field[i]);
            }
        }

        return text.ToString();

        static bool IsOctal(char c) => c is >= '0' and <= '7';
    }
}
