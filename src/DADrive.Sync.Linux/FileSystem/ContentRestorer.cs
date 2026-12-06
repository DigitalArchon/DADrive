// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.Interop;
using Microsoft.Win32.SafeHandles;

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>Puts good content back into a damaged local file, keeping a copy of the damaged one in the Trash.</summary>
internal static class ContentRestorer
{
    private const int ChunkSize = 1 << 20;
    private const int PieceSize = 4096;

    /// <summary>
    /// Copies the damaged file to the Trash (recorded under its own path, so it can be put back), then writes
    /// <paramref name="goodContent"/> into the same file, not a new one, and gives it <paramref name="lastWriteTimeUtc"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The same file, so that the sync engine, which knows files by their file ID, sees the file it knew, with the size
    /// and time it knew: nothing to sync. A new file in its place would look to the engine like a deletion and a new
    /// file. Call it only while the folder's engine is stopped.
    /// </para>
    /// <para>
    /// The file is opened once and checked on what was opened, so a file saved in its place in the meantime is never
    /// written over. A file the disk cannot read in places still goes to the Trash, with those places left blank.
    /// </para>
    /// </remarks>
    /// <param name="syncRoot">
    /// The sync folder the file is in. Its folder is reached from there without following any link, so that neither the
    /// content nor the temporary copy can be written outside the sync folder, wherever the file itself has been moved.
    /// </param>
    /// <param name="expectedId">The damaged file's ID: nothing is done if the path now names another file.</param>
    /// <returns>How many bytes of the damaged file could not be read, and are blank in its copy in the Trash.</returns>
    public static long Restore(string syncRoot, string path, long expectedId, string goodContent, DateTime lastWriteTimeUtc, DesktopTrash trash)
    {
        var directory = Path.GetDirectoryName(path)!;
        var name = Path.GetFileName(path);

        using var parent = LinuxFs.OpenDirectoryBelow(syncRoot, directory);
        using var targetFd = LinuxFs.Open(parent.Value, name, Libc.O_RDWR | Libc.O_NOFOLLOW | Libc.O_NONBLOCK, "open");
        var stat = LinuxFs.Describe(targetFd);
        if (stat.Kind != NodeKind.File || stat.Id != expectedId)
        {
            throw new IOException("The file is no longer the one found damaged");
        }

        using var target = new SafeFileHandle(targetFd.DangerousGetHandle(), ownsHandle: false);

        // The damaged copy goes to the Trash first: if anything below fails, it is still there to look at. Its own name is
        // only for the moment it takes, and is cut to fit beside a long name (the Trash shows the file's own); a name in
        // a script of two or three bytes a character made it too long, and the repair failed (sync-failure review of
        // 6 December, item 78).
        var suffix = $".damaged-{Guid.NewGuid():N}";
        var copyName = $".~{Client.NameValidator.CutToBytes(name, Client.NameValidator.MaxNameBytes - 2 - suffix.Length)}{suffix}";
        long unreadable;
        try
        {
            using (var copyFd = LinuxFs.Open(parent.Value, copyName, Libc.O_WRONLY | Libc.O_CREAT | Libc.O_EXCL | Libc.O_NOFOLLOW, "open", 0b110_000_000))
            using (var copy = new SafeFileHandle(copyFd.DangerousGetHandle(), ownsHandle: false))
            {
                unreadable = CopyReadable((buffer, offset) => RandomAccess.Read(target, buffer.Span, offset), copy, stat.Size);
            }

            trash.MoveToTrash(parent, copyName, path, stat.Device);
        }
        catch
        {
            Libc.UnlinkAt(parent.Value, copyName, 0);
            throw;
        }

        // Into the same file: written whole from the start, cut to length, flushed to disk, given its time.
        using (var source = File.OpenRead(goodContent))
        {
            var buffer = new byte[ChunkSize];
            long offset = 0;
            int read;
            while ((read = source.Read(buffer)) > 0)
            {
                RandomAccess.Write(target, buffer.AsSpan(0, read), offset);
                offset += read;
            }

            RandomAccess.SetLength(target, offset);
        }

        RandomAccess.FlushToDisk(target);
        File.SetLastWriteTimeUtc(target, lastWriteTimeUtc);

        return unreadable;
    }

    /// <summary>
    /// Gives the file a new modification time, if it is still the file meant: reached from the sync folder without
    /// following any link, and checked on what was opened.
    /// </summary>
    /// <returns>False if the path no longer names that file inside the sync folder; nothing is touched then.</returns>
    public static unsafe bool Touch(string syncRoot, string path, long expectedId, DateTime lastWriteTimeUtc)
    {
        try
        {
            using var parent = LinuxFs.OpenDirectoryBelow(syncRoot, Path.GetDirectoryName(path)!);
            using var file = LinuxFs.Open(parent.Value, Path.GetFileName(path), Libc.O_RDONLY | Libc.O_NOFOLLOW | Libc.O_NONBLOCK, "open");
            var stat = LinuxFs.Describe(file);
            if (stat.Kind != NodeKind.File || stat.Id != expectedId)
            {
                return false;
            }

            var times = stackalloc Libc.Timespec[2];
            times[0] = new Libc.Timespec { Seconds = 0, Nanoseconds = Libc.UTIME_OMIT };
            times[1] = LinuxFs.ToTimespec(lastWriteTimeUtc);

            return Libc.FUtimeNs(file.Value, times) == 0;
        }
        catch (LinuxIoException)
        {
            return false;
        }
    }

    /// <summary>
    /// Copies <paramref name="length"/> bytes read with <paramref name="read"/> into <paramref name="copy"/>. Where the
    /// disk cannot read, the place is read again in small pieces, so that only what cannot be read is lost; that is left
    /// blank (zeros).
    /// </summary>
    /// <returns>How many bytes could not be read.</returns>
    internal static long CopyReadable(Func<Memory<byte>, long, int> read, SafeFileHandle copy, long length)
    {
        var buffer = new byte[ChunkSize];
        long offset = 0;
        long unreadable = 0;
        while (offset < length)
        {
            var want = (int)Math.Min(ChunkSize, length - offset);
            int got;
            try
            {
                got = read(buffer.AsMemory(0, want), offset);
            }
            catch (IOException)
            {
                unreadable += CopyInPieces(offset, want);
                offset += want;
                continue;
            }

            if (got == 0)
            {
                // Shorter than it was when it was looked at: the copy is as long as what was there.
                length = offset;
                break;
            }

            RandomAccess.Write(copy, buffer.AsSpan(0, got), offset);
            offset += got;
        }

        RandomAccess.SetLength(copy, length);

        return unreadable;

        long CopyInPieces(long start, int count)
        {
            long lost = 0;
            for (var at = 0; at < count; at += PieceSize)
            {
                var piece = Math.Min(PieceSize, count - at);
                try
                {
                    var got = read(buffer.AsMemory(0, piece), start + at);
                    RandomAccess.Write(copy, buffer.AsSpan(0, got), start + at);
                    lost += piece - got;
                }
                catch (IOException)
                {
                    lost += piece;
                }
            }

            return lost;
        }
    }
}
