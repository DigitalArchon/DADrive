// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem.Client;

/// <summary>
/// Moves files and folders to the desktop's Trash, following the freedesktop.org Trash specification,
/// so that whatever sync removes locally can be restored from the file manager.
/// </summary>
/// <remarks>
/// <para>
/// Trashing is a rename, never a copy, so it is instant and cannot half-finish. A rename only works
/// inside one file system (and one btrfs subvolume), which decides where the item goes: the home
/// Trash if it is on the same one, otherwise the Trash at the top of the item's own file system
/// (<c>.Trash/$uid</c> if an administrator set one up, else <c>.Trash-$uid</c>).
/// </para>
/// <para>
/// If none of these can be used, trashing fails. It never falls back to deleting.
/// </para>
/// </remarks>
public sealed unsafe class DesktopTrash
{
    private const uint StickyBit = 0x200;
    private const int MaxNameAttempts = 1000;
    private const string InfoSuffix = ".trashinfo";

    private readonly string _homeTrashPath;

    public DesktopTrash()
        : this(DefaultHomeTrashPath())
    {
    }

    /// <param name="homeTrashPath">The home Trash folder; given explicitly by tests.</param>
    public DesktopTrash(string homeTrashPath)
    {
        _homeTrashPath = homeTrashPath;
    }

    /// <summary>
    /// Moves the entry <paramref name="name"/> of the open folder <paramref name="parent"/> to the Trash.
    /// </summary>
    /// <param name="originalPath">The entry's full path, recorded so the file manager can put it back.</param>
    /// <param name="device">The device number of the entry.</param>
    /// <param name="trashedAs">The name to give it in the Trash, when not its own (a file replaced by a download is under a temporary name by then).</param>
    /// <exception cref="LinuxIoException">No usable Trash, or the move failed. The entry is then still in place.</exception>
    internal void MoveToTrash(SafeFd parent, string name, string originalPath, ulong device, string? trashedAs = null)
    {
        using var trash = OpenTrashFor(parent, device, out var topDirectoryPath);
        using var files = LinuxFs.Open(trash.Value, "files", Libc.O_PATH | Libc.O_DIRECTORY | Libc.O_NOFOLLOW, "open");
        using var info = LinuxFs.Open(trash.Value, "info", Libc.O_PATH | Libc.O_DIRECTORY | Libc.O_NOFOLLOW, "open");

        // In a Trash at the top of a file system, the path is recorded relative to that top.
        var recordedPath = topDirectoryPath is null ? originalPath : Path.GetRelativePath(topDirectoryPath, originalPath);
        var record = Encoding.UTF8.GetBytes(
            $"[Trash Info]\nPath={EscapePath(recordedPath)}\nDeletionDate={DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)}\n");

        // The name in the Trash needs room for the ".trashinfo" of its record.
        var shownName = trashedAs ?? name;
        var baseName = Encoding.UTF8.GetByteCount(shownName) + InfoSuffix.Length <= NameValidator.MaxNameBytes ? shownName : "trashed";

        for (var attempt = 0; attempt < MaxNameAttempts; attempt++)
        {
            var trashedName = TrashedName(baseName, attempt);
            var infoName = trashedName + InfoSuffix;

            // Creating the record first, exclusively, is what reserves the name.
            SafeFd infoFile;
            try
            {
                infoFile = LinuxFs.Open(info.Value, infoName, Libc.O_WRONLY | Libc.O_CREAT | Libc.O_EXCL | Libc.O_NOFOLLOW, "trash", mode: 0x180 /* 0600 */);
            }
            catch (LinuxIoException ex) when (ex.Errno is Libc.EEXIST)
            {
                continue;
            }

            try
            {
                using (infoFile)
                {
                    WriteAll(infoFile, record);
                }

                if (Libc.RenameAt2(parent.Value, name, files.Value, trashedName, Libc.RENAME_NOREPLACE) == 0)
                {
                    return;
                }

                var errno = Marshal.GetLastPInvokeError();
                if (errno != Libc.EEXIST)
                {
                    throw new LinuxIoException(errno, "trash");
                }

                // A leftover in files/ without a record: try the next name.
                _ = Libc.UnlinkAt(info.Value, infoName, 0);
            }
            catch
            {
                _ = Libc.UnlinkAt(info.Value, infoName, 0);
                throw;
            }
        }

        throw new LinuxIoException(Libc.EEXIST, "trash");
    }

    private static string DefaultHomeTrashPath()
    {
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrEmpty(dataHome) || !Path.IsPathRooted(dataHome))
        {
            dataHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        }

        return Path.Combine(dataHome, "Trash");
    }

    private static string TrashedName(string name, int attempt)
    {
        if (attempt == 0)
        {
            return name;
        }

        // "report.pdf" becomes "report.2.pdf", as file managers do.
        var extension = Path.GetExtension(name);
        var candidate = $"{Path.GetFileNameWithoutExtension(name)}.{attempt + 1}{extension}";

        return Encoding.UTF8.GetByteCount(candidate) + InfoSuffix.Length <= NameValidator.MaxNameBytes ? candidate : $"trashed.{attempt + 1}";
    }

    /// <summary>Percent-encodes a path the way the specification asks: everything but unreserved characters and "/".</summary>
    private static string EscapePath(string path)
    {
        var builder = new StringBuilder(path.Length + 16);
        foreach (var b in Encoding.UTF8.GetBytes(path))
        {
            if (b is (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'a' and <= (byte)'z') or (>= (byte)'0' and <= (byte)'9')
                or (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~' or (byte)'/')
            {
                builder.Append((char)b);
            }
            else
            {
                builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
            }
        }

        return builder.ToString();
    }

    private static void WriteAll(SafeFd file, ReadOnlySpan<byte> content)
    {
        fixed (byte* pointer = content)
        {
            var written = 0;
            while (written < content.Length)
            {
                var result = (long)Libc.Write(file.Value, pointer + written, (nuint)(content.Length - written));
                if (result < 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    if (errno == Libc.EINTR)
                    {
                        continue;
                    }

                    throw new LinuxIoException(errno, "trash");
                }

                written += (int)result;
            }
        }
    }

    private static SafeFd EnsureTrashLayout(int dirFd, string path)
    {
        // The Trash folder is private to the user: 0700.
        if (Libc.MkdirAt(dirFd, path, 0x1C0) != 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno != Libc.EEXIST)
            {
                throw new LinuxIoException(errno, "trash");
            }
        }

        var trash = LinuxFs.Open(dirFd, path, Libc.O_PATH | Libc.O_DIRECTORY | Libc.O_NOFOLLOW, "open");
        try
        {
            foreach (var part in (ReadOnlySpan<string>)["files", "info"])
            {
                if (Libc.MkdirAt(trash.Value, part, 0x1C0) != 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    if (errno != Libc.EEXIST)
                    {
                        throw new LinuxIoException(errno, "trash");
                    }
                }
            }

            return trash;
        }
        catch
        {
            trash.Dispose();
            throw;
        }
    }

    /// <summary>Opens the Trash folder that is on the same file system as the item, creating it if needed.</summary>
    /// <param name="topDirectoryPath">Null for the home Trash; otherwise the path of the top folder the Trash belongs to.</param>
    private SafeFd OpenTrashFor(SafeFd parent, ulong device, out string? topDirectoryPath)
    {
        topDirectoryPath = null;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_homeTrashPath)!);
            var homeTrash = EnsureTrashLayout(Libc.AT_FDCWD, _homeTrashPath);
            if (LinuxFs.StatRaw(homeTrash).Device == device)
            {
                return homeTrash;
            }

            homeTrash.Dispose();
        }
        catch (Exception ex) when (ex is LinuxIoException or IOException or UnauthorizedAccessException)
        {
            // No usable home Trash: the one at the top of the item's file system may still do.
        }

        using var top = OpenTopDirectory(parent, device, out topDirectoryPath);
        var uid = Libc.GetUid().ToString(CultureInfo.InvariantCulture);

        // An administrator-provided ".Trash" counts only if it is a real folder with the sticky bit set.
        if (LinuxFs.TryDescribeAt(top.Value, ".Trash", out var shared) && shared.Kind == NodeKind.Directory && (shared.Mode & StickyBit) != 0)
        {
            try
            {
                using var sharedTrash = LinuxFs.Open(top.Value, ".Trash", Libc.O_PATH | Libc.O_DIRECTORY | Libc.O_NOFOLLOW, "open");

                return EnsureTrashLayout(sharedTrash.Value, uid);
            }
            catch (LinuxIoException)
            {
            }
        }

        return EnsureTrashLayout(top.Value, ".Trash-" + uid);
    }

    /// <summary>Walks up from a folder to the highest folder that is still on the same file system.</summary>
    private static SafeFd OpenTopDirectory(SafeFd start, ulong device, out string path)
    {
        const int maxDepth = 4096;
        var current = LinuxFs.Open(start.Value, ".", Libc.O_PATH | Libc.O_DIRECTORY, "open");

        try
        {
            for (var depth = 0; depth < maxDepth; depth++)
            {
                var parent = LinuxFs.Open(current.Value, "..", Libc.O_PATH | Libc.O_DIRECTORY, "open");
                var parentStat = LinuxFs.StatRaw(parent);
                var currentStat = LinuxFs.StatRaw(current);

                // Stop at the edge of the file system, or at "/" (which is its own parent).
                if (parentStat.Device != device || parentStat.Inode == currentStat.Inode)
                {
                    parent.Dispose();
                    break;
                }

                current.Dispose();
                current = parent;
            }

            // The kernel knows the path of an open folder; it is only used for the record in the Trash.
            path = new FileInfo($"/proc/self/fd/{current.Value}").LinkTarget ?? throw new LinuxIoException(Libc.ENOENT, "trash");

            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }
}
