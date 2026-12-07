// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem.Client;

/// <summary>
/// Moves files and folders to the desktop's Trash, following the freedesktop.org Trash specification,
/// so that whatever sync removes locally can be restored from the file manager.
/// </summary>
/// <remarks>
/// <para>
/// Trashing is a rename, so it is instant and cannot half-finish. A rename only works inside one file
/// system (and one btrfs subvolume), which decides where the item goes: the home Trash if it is on the
/// same one, otherwise the Trash at the top of the item's own file system (<c>.Trash/$uid</c> if an
/// administrator set one up, else <c>.Trash-$uid</c>).
/// </para>
/// <para>
/// One exception: an item in a btrfs subvolume that is not mounted on its own (made inside another, as
/// users do for snapshots). The top of the subvolume is not a mount, so file managers never show a Trash
/// there, and nothing put in it could be found or emptied. Such an item is copied into the home Trash
/// (a reflink where the file system allows it, so as quick as a rename), and removed only once the copy
/// is complete, and only what was copied: if the item changed while it was copied (a file written to, or
/// made, in a folder on its way to the Trash), nothing is removed and the copy is taken back.
/// </para>
/// <para>
/// If none of these can be used, trashing fails. It never falls back to deleting.
/// </para>
/// </remarks>
public sealed unsafe class DesktopTrash
{
    private const uint StickyBit = 0x200;
    private const int MaxNameAttempts = 1000;

    /// <summary>How many names in the Trash are numbered (".2" to ".10") before the rest take a random part.</summary>
    private const int NumberedNames = 10;
    private const string InfoSuffix = ".trashinfo";

    private readonly string _homeTrashPath;
    private readonly Func<SafeFd, bool?> _isMountRoot;

    public DesktopTrash()
        : this(DefaultHomeTrashPath())
    {
    }

    /// <param name="homeTrashPath">The home Trash folder; given explicitly by tests.</param>
    public DesktopTrash(string homeTrashPath)
        : this(homeTrashPath, LinuxFs.IsMountRoot)
    {
    }

    /// <param name="isMountRoot">Whether a folder is the root of a mount; a stand-in in tests.</param>
    internal DesktopTrash(string homeTrashPath, Func<SafeFd, bool?> isMountRoot)
    {
        _homeTrashPath = homeTrashPath;
        _isMountRoot = isMountRoot;
    }

    /// <summary>Called between copying an item into the Trash and removing the original; for tests.</summary>
    internal Action? AfterCopy { get; set; }

    /// <summary>Called once the Trash is ready, before the item is moved or copied into it; for tests.</summary>
    internal Action? BeforeMove { get; set; }

    /// <summary>
    /// Writes an open file or folder through to the disk (fsync): zero, or -1 with the error set. A stand-in in tests,
    /// to see what is written through and to make it fail.
    /// </summary>
    internal Func<int, int> WriteThroughFd { get; set; } = Libc.FSync;

    /// <summary>
    /// Moves the entry <paramref name="name"/> of the open folder <paramref name="parent"/> to the Trash.
    /// </summary>
    /// <param name="originalPath">The entry's full path, recorded so the file manager can put it back.</param>
    /// <param name="device">The device number of the entry.</param>
    /// <param name="trashedAs">The name to give it in the Trash, when not its own (a file replaced by a download is under a temporary name by then).</param>
    /// <param name="expectedId">
    /// The file ID of what was looked at before: what is moved is looked at once it is in the Trash, and something else
    /// that took the name in between (a program saving by writing a new file and renaming it over the old one) is put
    /// back where it was, and the move fails with ESTALE (third review, S45). Null where the name is the caller's own.
    /// </param>
    /// <exception cref="LinuxIoException">No usable Trash, or the move failed. The entry is then still in place.</exception>
    internal void MoveToTrash(SafeFd parent, string name, string originalPath, ulong device, string? trashedAs = null, long? expectedId = null)
    {
        using var trash = OpenTrashFor(parent, device, out var topDirectoryPath, out var byCopy, out var madeAbove);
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

            // Set once the original has begun to be removed after a copy: from then on the copy in the Trash may be
            // the only one of something, and its record stays whatever happens.
            var copyIsNeeded = false;
            try
            {
                using (infoFile)
                {
                    WriteAll(infoFile, record);

                    // A copy's original is removed once it is copied: its record must be on the disk by then, or after a
                    // power cut the copy may be in the Trash with nothing to say where it came from (review of 7 December).
                    if (byCopy)
                    {
                        WriteThrough(infoFile);
                    }
                }

                BeforeMove?.Invoke();
                if (byCopy)
                {
                    if (CopyThenRemove(parent, name, trash, files, info, madeAbove, trashedName, ref copyIsNeeded, expectedId))
                    {
                        return;
                    }

                    // A leftover in files/ without a record, as for a move: left as it is, and the next name tried.
                    _ = Libc.UnlinkAt(info.Value, infoName, 0);
                    continue;
                }

                if (Libc.RenameAt2(parent.Value, name, files.Value, trashedName, Libc.RENAME_NOREPLACE) == 0)
                {
                    if (expectedId is { } id && !(LinuxFs.TryDescribeAt(files.Value, trashedName, out var moved) && moved.Id == id))
                    {
                        // Not what was looked at: back where it was (the name was free a moment ago), and the record goes.
                        if (Libc.RenameAt2(files.Value, trashedName, parent.Value, name, Libc.RENAME_NOREPLACE) == 0)
                        {
                            _ = Libc.UnlinkAt(info.Value, infoName, 0);
                        }

                        throw new LinuxIoException(Libc.ESTALE, "trash");
                    }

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
                if (!copyIsNeeded)
                {
                    _ = Libc.UnlinkAt(info.Value, infoName, 0);
                }

                throw;
            }
        }

        throw new LinuxIoException(Libc.EEXIST, "trash");
    }

    /// <summary>What was copied into the Trash: an entry as it was when it was read, and for a folder, each entry in it.</summary>
    /// <param name="Changed">The entry's status change time when it was read: any write since moves it, whatever the size and modification time say.</param>
    private sealed record Copied(string Name, NodeStat Stat, IReadOnlyList<Copied> Children, (long Seconds, uint Nanoseconds) Changed);

    /// <summary>
    /// Copies an entry into the Trash's files folder, whole, then removes the original: exactly what was copied, and
    /// only if it is all still as it was copied. Anything written or made in it meanwhile was not copied, so removing
    /// it would destroy it: then nothing is removed, the copy is taken back, and the entry stays (the engine tries
    /// again later). A copy that fails is removed again too.
    /// </summary>
    /// <param name="copyIsNeeded">Set once removing has begun: from then on the copy must stay in the Trash.</param>
    /// <returns>False if something is in files/ under that name already (left without its record): nothing was done.</returns>
    /// <remarks>
    /// The copy, every file and folder of it, and the Trash's own folders (which hold its name and its record) are written
    /// through to the disk before anything of the original is removed. Otherwise a power cut just after could lose the
    /// copy, or its record, with the original already gone: the home Trash is often on another disk, and a reflink or a
    /// new name is not on the disk until the file system next commits (review of 7 December). One that cannot be written
    /// through is taken back, and the original stays.
    /// </remarks>
    /// <param name="madeAbove">Folders made on the way to the Trash for this move: the folder each is in is written through too.</param>
    private bool CopyThenRemove(SafeFd parent, string name, SafeFd trash, SafeFd files, SafeFd info, IReadOnlyList<string> madeAbove, string trashedName, ref bool copyIsNeeded, long? expectedId = null)
    {
        Copied copied;

        // Set once the copy's own top entry is made: only then is what is under that name in files/ the copy's to remove.
        // Before, it is something trashed earlier, and removing it on a failure destroyed it (review of 2026-12-05).
        var made = false;
        try
        {
            copied = Copy(parent, name, files, trashedName, () => made = true);
            if (expectedId is { } id && copied.Stat.Id != id)
            {
                // Something else took the name since it was looked at: nothing of it is removed.
                throw new LinuxIoException(Libc.ESTALE, "trash");
            }

            WriteThroughFolder(files);
            WriteThroughFolder(info);
            WriteThroughFolder(trash);

            // The Trash folder's own name, and those of any folders made on the way to it, are entries of the folders
            // above (second check of the public beta review, 7 December): a Trash made just now is not on the disk until
            // they are written through.
            foreach (var above in madeAbove.Prepend(_homeTrashPath).Select(Path.GetDirectoryName).Distinct(StringComparer.Ordinal))
            {
                using var folder = LinuxFs.OpenDirectory(Libc.AT_FDCWD, above!);
                WriteThrough(folder);
            }

            AfterCopy?.Invoke();
            CheckUnchanged(parent, copied);
        }
        catch (LinuxIoException ex) when (!made && ex.Errno == Libc.EEXIST)
        {
            return false;
        }
        catch
        {
            if (made)
            {
                TryRemove(files, trashedName);
            }

            throw;
        }

        // Each entry is checked once more as it goes. One that changes in that last moment stays, with the folders
        // above it, and the removal fails there: the copy in the Trash is whole and keeps its record.
        copyIsNeeded = true;
        RemoveCopied(parent, copied);

        return true;
    }

    /// <param name="made">Called once the entry at <paramref name="newName"/> has been made, by this copy.</param>
    /// <remarks>Each file and folder made is written through to the disk, a reflinked file as much as a copied one.</remarks>
    private Copied Copy(SafeFd fromFolder, string name, SafeFd toFolder, string newName, Action? made = null)
    {
        using var source = LinuxFs.Open(fromFolder.Value, name, Libc.O_RDONLY | Libc.O_NOFOLLOW | Libc.O_NONBLOCK, "open");
        var stat = LinuxFs.Describe(source);

        // Taken before anything is read: a write while it is copied, or after, moves it (second check of the public
        // beta review, 7 December: a write that kept the size and put the modification time back went unseen).
        var changed = LinuxFs.ChangeTime(source.Value);
        if (stat.MountRoot)
        {
            // Another file system mounted here (a bind mount of a folder elsewhere on the disk, say): copied and then
            // removed, its files would be removed where they really are. Nothing is removed.
            throw new LinuxIoException(Libc.EXDEV, "trash");
        }

        switch (stat.Kind)
        {
            case NodeKind.Directory:
            {
                if (Libc.MkdirAt(toFolder.Value, newName, 0x1C0) != 0)
                {
                    throw new LinuxIoException(Marshal.GetLastPInvokeError(), "trash");
                }

                made?.Invoke();
                using var target = LinuxFs.OpenDirectory(toFolder.Value, newName);
                var children = new List<Copied>();
                foreach (var entry in LinuxFs.ReadNames(source, () => throw new LinuxIoException(Libc.EILSEQ, "trash")))
                {
                    children.Add(Copy(source, entry, target, entry));
                }

                CopyAttributes(source, target);
                _ = Libc.FChmod(target.Value, stat.Mode & 0x1FF);
                SetTime(target, stat.LastWriteTimeUtc);

                // The folder's entries: without this, its files may be on the disk and their names not.
                WriteThrough(target);

                return new Copied(name, stat, children, changed);
            }

            case NodeKind.File:
            {
                using var target = LinuxFs.Open(toFolder.Value, newName, Libc.O_WRONLY | Libc.O_CREAT | Libc.O_EXCL | Libc.O_NOFOLLOW, "trash", 0x180);
                made?.Invoke();

                // A reflink shares the content, so nothing is read or written; otherwise it is copied.
                if (Libc.Ioctl(target.Value, Libc.FICLONE, source.Value) != 0)
                {
                    using var from = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(source.DangerousGetHandle(), ownsHandle: false), FileAccess.Read);
                    using var to = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(target.DangerousGetHandle(), ownsHandle: false), FileAccess.Write);
                    from.CopyTo(to);
                    to.Flush();
                }

                CopyAttributes(source, target);
                _ = Libc.FChmod(target.Value, stat.Mode & 0x1FF);
                SetTime(target, stat.LastWriteTimeUtc);

                // Copied or reflinked: either way the new file is not on the disk until written through.
                WriteThrough(target);

                return new Copied(name, stat, [], changed);
            }

            default:
                // Links and special files are never synced, and a folder holding one is never removed by sync.
                throw new LinuxIoException(Libc.EOPNOTSUPP, "trash");
        }
    }

    /// <summary>Whether the entry is still the one that was copied, with the size and times it had then, and for a file, unchanged since.</summary>
    private static bool IsAsCopied(SafeFd folder, Copied copied) =>
        LinuxFs.TryDescribeAt(folder.Value, copied.Name, out var now)
        && now.Kind == copied.Stat.Kind
        && now.Id == copied.Stat.Id
        && (now.Kind == NodeKind.Directory
            || (now.Size == copied.Stat.Size && now.LastWriteTimeUtc == copied.Stat.LastWriteTimeUtc
                && LinuxFs.TryChangeTimeAt(folder.Value, copied.Name, out var changed) && changed == copied.Changed));

    /// <summary>
    /// Copies the user's extended attributes ("user.*": tags, comments, an origin a browser recorded) and checks that the
    /// copy has them (second check of the public beta review, 7 December: they were lost with the original). A Trash on a
    /// disk that cannot keep them fails the move, and the original stays. Others ("security.*", "trusted.*") belong to
    /// the system where the item is, not to the user's data.
    /// </summary>
    /// <exception cref="LinuxIoException">One could not be read, or the copy could not take it.</exception>
    private static void CopyAttributes(SafeFd source, SafeFd target)
    {
        foreach (var attribute in ListAttributes(source).Where(n => n.StartsWith("user.", StringComparison.Ordinal)))
        {
            var value = ReadAttribute(source, attribute) ?? throw new LinuxIoException(Libc.ENODATA, "trash");
            fixed (byte* pointer = value)
            {
                if (Libc.FSetXAttr(target.Value, attribute, pointer, (nuint)value.Length, 0) != 0)
                {
                    throw new LinuxIoException(Marshal.GetLastPInvokeError(), "trash");
                }
            }

            if (ReadAttribute(target, attribute) is not { } kept || !kept.AsSpan().SequenceEqual(value))
            {
                throw new LinuxIoException(Libc.EIO, "trash");
            }
        }
    }

    private static List<string> ListAttributes(SafeFd file)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var size = Libc.FListXAttr(file.Value, null, 0);
            if (size < 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                return errno == Libc.EOPNOTSUPP ? [] : throw new LinuxIoException(errno, "trash");
            }

            if (size == 0)
            {
                return [];
            }

            var buffer = new byte[size];
            fixed (byte* pointer = buffer)
            {
                var read = Libc.FListXAttr(file.Value, pointer, (nuint)buffer.Length);
                if (read < 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    if (errno == Libc.ERANGE)
                    {
                        continue;
                    }

                    throw new LinuxIoException(errno, "trash");
                }

                return [.. Encoding.UTF8.GetString(buffer, 0, (int)read).Split('\0', StringSplitOptions.RemoveEmptyEntries)];
            }
        }

        throw new LinuxIoException(Libc.ERANGE, "trash");
    }

    /// <summary>The value of an extended attribute; null if it is not there.</summary>
    private static byte[]? ReadAttribute(SafeFd file, string name)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var size = Libc.FGetXAttr(file.Value, name, null, 0);
            if (size < 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                return errno == Libc.ENODATA ? null : throw new LinuxIoException(errno, "trash");
            }

            var buffer = new byte[size];
            fixed (byte* pointer = buffer)
            {
                var read = size == 0 ? 0 : Libc.FGetXAttr(file.Value, name, pointer, (nuint)buffer.Length);
                if (read < 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    if (errno == Libc.ERANGE)
                    {
                        continue;
                    }

                    return errno == Libc.ENODATA ? null : throw new LinuxIoException(errno, "trash");
                }

                return buffer[..(int)read];
            }
        }

        throw new LinuxIoException(Libc.ERANGE, "trash");
    }

    /// <summary>Fails unless the original is, all through, what was copied: nothing changed, nothing added, nothing gone.</summary>
    /// <exception cref="LinuxIoException">It is not (<see cref="Libc.EBUSY"/>): it was in use while it was copied.</exception>
    private static void CheckUnchanged(SafeFd folder, Copied copied)
    {
        if (!IsAsCopied(folder, copied))
        {
            throw new LinuxIoException(Libc.EBUSY, "trash");
        }

        if (copied.Stat.Kind != NodeKind.Directory)
        {
            return;
        }

        using var inner = LinuxFs.OpenDirectory(folder.Value, copied.Name);
        var names = LinuxFs.ReadNames(inner, () => throw new LinuxIoException(Libc.EBUSY, "trash"));
        if (names.Count != copied.Children.Count || !names.ToHashSet(StringComparer.Ordinal).SetEquals(copied.Children.Select(c => c.Name)))
        {
            throw new LinuxIoException(Libc.EBUSY, "trash");
        }

        foreach (var child in copied.Children)
        {
            CheckUnchanged(inner, child);
        }
    }

    /// <summary>
    /// Removes the original of what was copied, entry by entry, each only if it is still as it was copied. A folder is
    /// removed only when empty, so anything made in it meanwhile stays, and the folder with it.
    /// </summary>
    private static void RemoveCopied(SafeFd folder, Copied copied)
    {
        if (!IsAsCopied(folder, copied))
        {
            throw new LinuxIoException(Libc.EBUSY, "trash");
        }

        var isFolder = copied.Stat.Kind == NodeKind.Directory;
        if (isFolder)
        {
            using var inner = LinuxFs.OpenDirectory(folder.Value, copied.Name);
            foreach (var child in copied.Children)
            {
                RemoveCopied(inner, child);
            }
        }

        if (Libc.UnlinkAt(folder.Value, copied.Name, isFolder ? Libc.AT_REMOVEDIR : 0) != 0)
        {
            throw new LinuxIoException(Marshal.GetLastPInvokeError(), "trash");
        }
    }

    /// <exception cref="LinuxIoException">It could not be written through.</exception>
    private void WriteThrough(SafeFd file)
    {
        if (WriteThroughFd(file.Value) != 0)
        {
            throw new LinuxIoException(Marshal.GetLastPInvokeError(), "fsync");
        }
    }

    /// <summary>Writes a folder's entries through to the disk; the handle may be a path-only one, which fsync does not take.</summary>
    /// <exception cref="LinuxIoException">It could not be opened or written through.</exception>
    private void WriteThroughFolder(SafeFd folder)
    {
        using var readable = LinuxFs.Open(folder.Value, ".", Libc.O_RDONLY | Libc.O_DIRECTORY, "open");
        WriteThrough(readable);
    }

    private static void SetTime(SafeFd file, DateTime lastWriteTimeUtc)
    {
        var times = stackalloc Libc.Timespec[2];
        times[0] = new Libc.Timespec { Seconds = 0, Nanoseconds = Libc.UTIME_OMIT };
        times[1] = LinuxFs.ToTimespec(lastWriteTimeUtc);
        _ = Libc.FUtimeNs(file.Value, times);
    }

    private static void Remove(SafeFd folder, string name)
    {
        if (LinuxFs.TryDescribeAt(folder.Value, name, out var stat) && stat.Kind == NodeKind.Directory)
        {
            using var inner = LinuxFs.OpenDirectory(folder.Value, name);
            foreach (var entry in LinuxFs.ReadNames(inner))
            {
                Remove(inner, entry);
            }
        }

        if (Libc.UnlinkAt(folder.Value, name, stat.Kind == NodeKind.Directory ? Libc.AT_REMOVEDIR : 0) != 0)
        {
            throw new LinuxIoException(Marshal.GetLastPInvokeError(), "trash");
        }
    }

    private static void TryRemove(SafeFd folder, string name)
    {
        try
        {
            Remove(folder, name);
        }
        catch (LinuxIoException)
        {
            // A partial copy left in the Trash: nothing of the user's is lost by it.
        }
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

        // "report.pdf" becomes "report.2.pdf", as file managers do; past the tenth, "report.3f9a2c71.pdf". A file replaced
        // often (each old version goes to the Trash) would otherwise run out of names, and every download of it fail.
        var part = attempt < NumberedNames ? (attempt + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        var extension = Path.GetExtension(name);
        var candidate = $"{Path.GetFileNameWithoutExtension(name)}.{part}{extension}";

        return Encoding.UTF8.GetByteCount(candidate) + InfoSuffix.Length <= NameValidator.MaxNameBytes ? candidate : $"trashed.{part}";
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

    /// <param name="mustBeOwn">
    /// A Trash at the top of a disk: one found there already is used only if it is the user's own. On a disk others use
    /// too, someone else could have made it first (anyone may make a folder in a shared ".Trash", under any user's
    /// number), and would then get what sync removes (found by the sync-failure review of 6 December).
    /// </param>
    internal static SafeFd EnsureTrashLayout(int dirFd, string path, bool mustBeOwn = false)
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
            if (mustBeOwn && LinuxFs.StatRaw(trash).Owner != Libc.GetUid())
            {
                throw new LinuxIoException(Libc.EACCES, "trash");
            }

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

    /// <summary>Opens the Trash folder for the item, creating it if needed.</summary>
    /// <param name="topDirectoryPath">Null for the home Trash; otherwise the path of the top folder the Trash belongs to.</param>
    /// <param name="byCopy">The item is to be copied there, then removed: it cannot be renamed into a Trash file managers show.</param>
    /// <summary>
    /// Whether what sync removes or replaces in a folder can go to a Trash: the Trash it would use is found (made, if
    /// need be, as a file manager would) and a record written to it and removed. Null if it can; otherwise why not, in
    /// words for the user.
    /// </summary>
    public string? Check(string folderPath)
    {
        try
        {
            using var folder = LinuxFs.OpenDirectory(Libc.AT_FDCWD, folderPath);
            var device = LinuxFs.StatRaw(folder).Device;
            using var trash = OpenTrashFor(folder, device, out _, out _, out _);
            using var info = LinuxFs.Open(trash.Value, "info", Libc.O_PATH | Libc.O_DIRECTORY | Libc.O_NOFOLLOW, "open");
            var probe = $".dadrive-check-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}";
            using (LinuxFs.Open(info.Value, probe, Libc.O_WRONLY | Libc.O_CREAT | Libc.O_EXCL | Libc.O_NOFOLLOW, "trash", mode: 0x180))
            {
            }

            _ = Libc.UnlinkAt(info.Value, probe, 0);

            return null;
        }
        catch (Exception ex) when (ex is LinuxIoException or IOException or UnauthorizedAccessException)
        {
            return "No Trash can be used for this folder (one cannot be made or written at the top of its disk, or in your home folder), so sync removes and replaces nothing here: changes from your Drive to files here wait.";
        }
    }

    /// <param name="madeAbove">Folders made just now on the way to the home Trash, from the nearest the top down.</param>
    private SafeFd OpenTrashFor(SafeFd parent, ulong device, out string? topDirectoryPath, out bool byCopy, out List<string> madeAbove)
    {
        topDirectoryPath = null;
        byCopy = false;
        madeAbove = [];

        SafeFd? homeTrash = null;
        try
        {
            for (var above = Path.GetDirectoryName(_homeTrashPath); above is not null && !Directory.Exists(above); above = Path.GetDirectoryName(above))
            {
                madeAbove.Insert(0, above);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_homeTrashPath)!);
            homeTrash = EnsureTrashLayout(Libc.AT_FDCWD, _homeTrashPath);
            if (LinuxFs.StatRaw(homeTrash).Device == device)
            {
                return homeTrash;
            }
        }
        catch (Exception ex) when (ex is LinuxIoException or IOException or UnauthorizedAccessException)
        {
            // No usable home Trash: the one at the top of the item's file system may still do.
            homeTrash?.Dispose();
            homeTrash = null;
        }

        SafeFd top;
        string topPath;
        try
        {
            top = OpenTopDirectory(parent, device, out topPath);
        }
        catch
        {
            homeTrash?.Dispose();
            throw;
        }

        using var _ = top;

        // The top of a btrfs subvolume made inside another is not a mount: no file manager looks for a Trash there.
        if (homeTrash is not null && _isMountRoot(top) == false)
        {
            byCopy = true;

            return homeTrash;
        }

        homeTrash?.Dispose();
        topDirectoryPath = topPath;
        var uid = Libc.GetUid().ToString(CultureInfo.InvariantCulture);

        // An administrator-provided ".Trash" counts only if it is a real folder with the sticky bit set.
        if (LinuxFs.TryDescribeAt(top.Value, ".Trash", out var shared) && shared.Kind == NodeKind.Directory && (shared.Mode & StickyBit) != 0)
        {
            try
            {
                using var sharedTrash = LinuxFs.Open(top.Value, ".Trash", Libc.O_PATH | Libc.O_DIRECTORY | Libc.O_NOFOLLOW, "open");

                return EnsureTrashLayout(sharedTrash.Value, uid, mustBeOwn: true);
            }
            catch (LinuxIoException)
            {
            }
        }

        return EnsureTrashLayout(top.Value, ".Trash-" + uid, mustBeOwn: true);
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
