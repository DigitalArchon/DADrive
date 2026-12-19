// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.Interop;
using Microsoft.Win32.SafeHandles;

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>Puts good content back into a damaged local file, keeping a copy of the damaged one in the Trash.</summary>
internal static class ContentRestorer
{
    /// <summary>The file was left as it is, for the reason given (in words for the user).</summary>
    internal sealed class RefusedException(string message) : IOException(message);

    private const int ChunkSize = 1 << 20;

    /// <summary>
    /// How long a lease is asked for again while something has the file open: a file indexer or a file manager opens a
    /// file that has just changed, for a moment (GNOME's localsearch did, live on Fedora, 19 December). One that keeps it
    /// open longer is a program the user has it open in.
    /// </summary>
    private static readonly TimeSpan LeaseRetryFor = TimeSpan.FromSeconds(3);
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
    /// <param name="whileWriting">For tests: called once the Drive's copy has begun to go in.</param>
    /// <returns>How many bytes of the damaged file could not be read, and are blank in its copy in the Trash.</returns>
    public static long Restore(string syncRoot, string path, long expectedId, string goodContent, DateTime lastWriteTimeUtc, DesktopTrash trash, Action? whileWriting = null, Func<int, bool?>? takeLease = null)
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

        // A file with other names (hard links, a backup folder's say) is one file: writing into it changes it under
        // every name, outside the sync folder too (second check of the public beta review, 7 December).
        if (stat.LinkCount > 1)
        {
            throw new RefusedException("This file has other names on this disk (hard links), so putting the Drive's copy into it would change it under those too. It was left as it is: download the Drive's copy from the Drive page instead, and put it in place yourself.");
        }

        // Any write from here on moves it, whatever the file's size and time say.
        var changed = LinuxFs.ChangeTime(targetFd.Value);

        using var target = new SafeFileHandle(targetFd.DangerousGetHandle(), ownsHandle: false);

        // While the Drive's copy goes in, no other program opens the file without waiting: a write lease, which the
        // kernel grants only while no other program has the file open, and breaks when one tries to, making it wait (up
        // to the system's lease-break-time, 45 seconds by default). A program that wrote into the file while the Drive's
        // copy went in lost what it wrote, under the Drive's copy, and the check of the content found nothing amiss, so
        // the hold was lifted without a word (review of 2e7d00a, finding 1). Asked for before anything is done: a file a
        // program has open (past the moment a file indexer takes), or one no lease can be had on, is refused with nothing
        // changed (review of c844157, finding 1). Let go of again for the copy to the Trash, which takes long on the
        // failing disk a restore is for: any look at the file meanwhile (DA Drive's own damage check, a file manager's)
        // would break it, and a save meanwhile is seen by the file's change time below.
        var take = takeLease ?? TakeWriteLease;
        var asked = TakeWithin(take, targetFd.Value);
        if (asked == false)
        {
            throw new RefusedException("A program has the file open, so the Drive's copy was not put into it: what the program writes would have been lost. Nothing was changed. Close the file there, then choose again.");
        }

        if (asked is null)
        {
            // Another user's file, or a disk that gives no leases: nothing would keep a program from saving into it while
            // the Drive's copy goes in, and what it saved would be lost (review of c844157, finding 1).
            throw new RefusedException("DA Drive cannot keep other programs out of this file while the Drive's copy goes in (it is another user's, or on a disk that does not allow it), so nothing was changed. Download the Drive's copy from the Drive page, and put it in place yourself.");
        }

        _ = Libc.Fcntl(targetFd.Value, Libc.F_SETLEASE, Libc.F_UNLCK);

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

                // On the disk, name and all, before the file it was copied from is written over.
                RandomAccess.FlushToDisk(copy);
            }

            using (var folder = LinuxFs.Open(parent.Value, ".", Libc.O_RDONLY | Libc.O_DIRECTORY, "open"))
            {
                if (Libc.FSync(folder.Value) != 0)
                {
                    throw new LinuxIoException(System.Runtime.InteropServices.Marshal.GetLastPInvokeError(), "fsync");
                }
            }

            // Under the file's own name in the Trash: under the copy's, which begins with a dot, file managers that hide
            // such names hid it there too (live test of 8 December).
            trash.MoveToTrash(parent, copyName, path, stat.Device, trashedAs: name);
        }
        catch
        {
            Libc.UnlinkAt(parent.Value, copyName, 0);
            throw;
        }

        if (TakeWithin(take, targetFd.Value) != true)
        {
            throw new RefusedException("A program opened the file while its damaged version was copied to the Trash, so nothing was put into it. Its damaged version is in the Trash. Choose again once the program is done with the file.");
        }

        try
        {
            // Saved into meanwhile (another program does not stop with the sync engine): what was saved stays, and so
            // does the hold (second check of the public beta review, 7 December). The damaged copy is in the Trash.
            if (LinuxFs.ChangeTime(targetFd.Value) != changed)
            {
                throw new RefusedException("The file was saved into while it was being put right, so it was left as it is, with what was saved. Its damaged version is in the Trash. Look at it again, then choose.");
            }

            // Into the same file: written whole from the start, cut to length, flushed to disk, given its time. A program
            // that opens the file to write into it (or to cut it) meanwhile stops the writing before the next piece: it
            // waits for the lease, or (past the system's wait) went on and may write. The file stays held, to be looked
            // at. One that opens it only to read waits until the Drive's copy is in: a file indexer opens a file that
            // changes, and stopped every restore of a large file on a GNOME desktop (live on Fedora, 19 December, review
            // of 01a6a8d, finding 10). Past the system's wait it is let in and reads what is there so far, which harms
            // nothing; a program that then opens the file to write still stops the writing.
            const string BrokenWhileWriting = "A program opened the file while the Drive's copy was being put into it, so DA Drive stopped: the file may be partly the Drive's copy, and hold what that program wrote. Its damaged version is in the Trash; look at the file, then choose again.";
            using (var source = File.OpenRead(goodContent))
            {
                var buffer = new byte[ChunkSize];
                long offset = 0;
                int read;
                while ((read = source.Read(buffer)) > 0)
                {
                    ThrowIfWriterCame(targetFd, BrokenWhileWriting);
                    RandomAccess.Write(target, buffer.AsSpan(0, read), offset);
                    offset += read;
                    if (whileWriting is { } hook)
                    {
                        whileWriting = null;
                        hook();
                    }
                }

                ThrowIfWriterCame(targetFd, BrokenWhileWriting);
                RandomAccess.SetLength(target, offset);
            }

            RandomAccess.FlushToDisk(target);
            File.SetLastWriteTimeUtc(target, lastWriteTimeUtc);

            // Written into by something else in the moment between the look above and the end of the write: not the
            // Drive's copy, and not that program's either. Said, and the file stays held.
            if (!SameContent(target, goodContent))
            {
                throw new RefusedException("Something else wrote to the file while the Drive's copy was being put into it, so it is neither. Its damaged version is in the Trash; look at the file, then choose again.");
            }

            ThrowIfWriterCame(targetFd, BrokenWhileWriting);

            return unreadable;
        }
        finally
        {
            _ = Libc.Fcntl(targetFd.Value, Libc.F_SETLEASE, Libc.F_UNLCK);
        }
    }

    /// <summary>
    /// Refuses, with <paramref name="message"/>, once a program has tried to open the file to write into it or cut it.
    /// While a lease is being broken the kernel says what it is to become: a read lease for a program that only reads,
    /// none for one that writes (and a writer coming after a reader turns the one into the other).
    /// </summary>
    private static void ThrowIfWriterCame(SafeFd file, string message)
    {
        if (Libc.Fcntl(file.Value, Libc.F_GETLEASE, 0) is not (Libc.F_WRLCK or Libc.F_RDLCK))
        {
            throw new RefusedException(message);
        }
    }

    /// <summary>
    /// Asks for the lease, and again for a moment (<see cref="LeaseRetryFor"/>) while something has the file open: the
    /// last answer. A save made meanwhile is seen by the file's change time.
    /// </summary>
    private static bool? TakeWithin(Func<int, bool?> take, int file)
    {
        var asked = take(file);
        var since = System.Diagnostics.Stopwatch.GetTimestamp();
        while (asked == false && System.Diagnostics.Stopwatch.GetElapsedTime(since) < LeaseRetryFor)
        {
            Thread.Sleep(50);
            asked = take(file);
        }

        return asked;
    }


    /// <summary>
    /// A write lease on the file: true if granted, false if another program has the file open, null if the system gives
    /// none for it. The kernel signals a break with the signal named here, which the system ignores (see <see cref="Writers"/>).
    /// </summary>
    private static bool? TakeWriteLease(int file)
    {
        if (Libc.Fcntl(file, Libc.F_SETSIG, Libc.SIGURG) != 0)
        {
            return null;
        }

        if (Libc.Fcntl(file, Libc.F_SETLEASE, Libc.F_WRLCK) == 0)
        {
            return true;
        }

        return System.Runtime.InteropServices.Marshal.GetLastPInvokeError() == Libc.EAGAIN ? false : null;
    }

    private static bool SameContent(SafeFileHandle file, string other)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = new byte[ChunkSize];
        long offset = 0;
        int read;
        while ((read = RandomAccess.Read(file, buffer, offset)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            offset += read;
        }

        using var stream = File.OpenRead(other);

        return hash.GetHashAndReset().AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(stream));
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
    /// blank (zeros). Only reading is forgiven: a write to the copy that fails (a full disk) fails the copy (second check
    /// of the public beta review, 7 December: such a failure was counted as unreadable, and the copy kept with blanks
    /// where there had been good data).
    /// </summary>
    /// <returns>How many bytes could not be read.</returns>
    /// <exception cref="IOException">The copy could not be written.</exception>
    internal static long CopyReadable(Func<Memory<byte>, long, int> read, SafeFileHandle copy, long length)
    {
        var unreadable = CopyReadable(read, (data, offset) => RandomAccess.Write(copy, data.Span, offset), ref length);

        // As long as what was there (shorter, if it shrank since it was looked at), blanks included.
        RandomAccess.SetLength(copy, length);

        return unreadable;
    }

    /// <param name="write">Writes to the copy; a stand-in in tests, to fail as a full disk does.</param>
    /// <param name="length">How much to copy; cut to what there was, if the file ended sooner.</param>
    internal static long CopyReadable(Func<Memory<byte>, long, int> read, Action<ReadOnlyMemory<byte>, long> write, ref long length)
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

            write(buffer.AsMemory(0, got), offset);
            offset += got;
        }

        return unreadable;

        long CopyInPieces(long start, int count)
        {
            long lost = 0;
            for (var at = 0; at < count; at += PieceSize)
            {
                var piece = Math.Min(PieceSize, count - at);
                int got;
                try
                {
                    got = read(buffer.AsMemory(0, piece), start + at);
                }
                catch (IOException)
                {
                    lost += piece;
                    continue;
                }

                write(buffer.AsMemory(0, got), start + at);
                lost += piece - got;
            }

            return lost;
        }
    }
}
