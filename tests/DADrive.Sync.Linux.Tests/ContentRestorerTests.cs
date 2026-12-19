// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using DADrive.Sync.Linux.FileSystem;

namespace DADrive.Sync.Linux.Tests;

/// <summary>Keeping what can be read of a damaged file, before the Drive's copy is put back into it.</summary>
public sealed class ContentRestorerTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    /// <summary>
    /// A disk that cannot read a file in places (the typical failure) fails each read that touches them. What can be
    /// read is kept, down to the small piece; only the unreadable places are left blank.
    /// </summary>
    [Fact]
    public void What_the_disk_can_read_is_kept_and_only_the_unreadable_places_are_blank()
    {
        var content = RandomNumberGenerator.GetBytes((3 * 1024 * 1024) + 5000);
        var bad = new[] { (Start: 1_500_000L, Length: 100), (Start: (3L * 1024 * 1024) + 4097, Length: 1) };

        int Read(Memory<byte> buffer, long offset)
        {
            var end = offset + buffer.Length;
            if (bad.Any(b => b.Start < end && b.Start + b.Length > offset))
            {
                throw new IOException("Input/output error");
            }

            var count = (int)Math.Min(buffer.Length, content.Length - offset);
            content.AsSpan((int)offset, count).CopyTo(buffer.Span);

            return count;
        }

        var copyPath = _folder.Combine("copy");
        long unreadable;
        using (var copy = File.OpenHandle(copyPath, FileMode.CreateNew, FileAccess.Write))
        {
            unreadable = ContentRestorer.CopyReadable(Read, copy, content.Length);
        }

        // The 4 KiB pieces that hold a bad place are blank; everything else is as it was.
        var copied = File.ReadAllBytes(copyPath);
        Assert.Equal(content.Length, copied.Length);
        var blank = new HashSet<long>();
        foreach (var (start, length) in bad)
        {
            for (var piece = start / 4096 * 4096; piece < start + length; piece += 4096)
            {
                blank.Add(piece);
            }
        }

        Assert.Equal(blank.Sum(piece => Math.Min(4096, content.Length - piece)), unreadable);
        for (long piece = 0; piece < content.Length; piece += 4096)
        {
            var length = (int)Math.Min(4096, content.Length - piece);
            var expected = blank.Contains(piece) ? new byte[length] : content.AsSpan((int)piece, length).ToArray();
            Assert.True(expected.AsSpan().SequenceEqual(copied.AsSpan((int)piece, length)), $"the piece at {piece}");
        }
    }

    /// <summary>
    /// Second check of the public beta review, 7 December: with one place unreadable, the copy was written in small
    /// pieces, and a write that failed (a full disk) was counted as unreadable: the copy was kept, blank where the
    /// data had been good, and the file then written over. A copy that cannot be written fails.
    /// </summary>
    [Fact]
    public void A_copy_that_cannot_be_written_fails_rather_than_taking_good_data_for_unreadable()
    {
        var content = RandomNumberGenerator.GetBytes(1024 * 1024);
        int Read(Memory<byte> buffer, long offset)
        {
            if (offset <= 4096 && offset + buffer.Length > 4096)
            {
                throw new IOException("Input/output error");
            }

            var count = (int)Math.Min(buffer.Length, content.Length - offset);
            content.AsSpan((int)offset, count).CopyTo(buffer.Span);

            return count;
        }

        // A disk with room for 256 KiB of the copy.
        void Write(ReadOnlyMemory<byte> data, long offset)
        {
            if (offset + data.Length > 256 * 1024)
            {
                throw new IOException("No space left on device");
            }
        }

        long length = content.Length;
        Assert.Throws<IOException>(() => ContentRestorer.CopyReadable(Read, Write, ref length));
    }

    /// <summary>
    /// Second check of the public beta review, 7 December: something saved into the file while it was being repaired (the
    /// sync engine stops, other programs do not) was written over by the Drive's copy. It is now left as it is.
    /// </summary>
    [Fact]
    public void A_file_saved_into_while_it_is_repaired_is_left_with_what_was_saved()
    {
        var sync = Directory.CreateDirectory(_folder.Combine("sync")).FullName;
        var path = Path.Combine(sync, "notes.txt");
        File.WriteAllText(path, "damaged");
        var good = _folder.Combine("good");
        File.WriteAllText(good, "the Drive's copy");
        var trash = new FileSystem.Client.DesktopTrash(_folder.Combine("Trash"))
        {
            // As the damaged copy goes to the Trash, an editor saves into the file, in place.
            BeforeMove = () => File.WriteAllText(path, "saved just now"),
        };

        Assert.Throws<ContentRestorer.RefusedException>(() => ContentRestorer.Restore(sync, path, TestFolder.IdOf(path), good, DateTime.UtcNow, trash));

        Assert.Equal("saved just now", File.ReadAllText(path));
        Assert.Equal("damaged", File.ReadAllText(Assert.Single(Directory.GetFiles(_folder.Combine("Trash", "files")))));
    }

    /// <summary>
    /// Review of 2e7d00a, finding 1: a program with the file open could write into it while the Drive's copy went in, and
    /// what it wrote was lost under the Drive's copy without a word. With the file open, the Drive's copy is not put in.
    /// </summary>
    [Fact]
    public void A_file_a_program_has_open_is_not_written_into()
    {
        var sync = Directory.CreateDirectory(_folder.Combine("sync")).FullName;
        var path = Path.Combine(sync, "notes.txt");
        File.WriteAllText(path, "damaged");
        var good = _folder.Combine("good");
        File.WriteAllText(good, "the Drive's copy");
        var trash = new FileSystem.Client.DesktopTrash(_folder.Combine("Trash"));

        ContentRestorer.RefusedException refused;
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            refused = Assert.Throws<ContentRestorer.RefusedException>(() => ContentRestorer.Restore(sync, path, TestFolder.IdOf(path), good, DateTime.UtcNow, trash));
        }

        Assert.Contains("A program has the file open", refused.Message, StringComparison.Ordinal);
        Assert.Equal("damaged", File.ReadAllText(path));

        // Seen before anything is done: no copy of it is made either.
        Assert.False(Directory.Exists(_folder.Combine("Trash", "files")) && Directory.EnumerateFileSystemEntries(_folder.Combine("Trash", "files")).Any());
    }

    /// <summary>
    /// Review of c844157, finding 1: where the system gives no lease (a file of another user's that this one may write,
    /// a disk without leases), the Drive's copy went in all the same, and a program's save meanwhile was lost under it.
    /// Nothing is changed then, and the user is told how to put the Drive's copy in place.
    /// </summary>
    [Fact]
    public void A_file_no_lease_can_be_had_on_is_not_written_into()
    {
        var sync = Directory.CreateDirectory(_folder.Combine("sync")).FullName;
        var path = Path.Combine(sync, "notes.txt");
        File.WriteAllText(path, "damaged");
        var good = _folder.Combine("good");
        File.WriteAllText(good, "the Drive's copy");
        var trash = new FileSystem.Client.DesktopTrash(_folder.Combine("Trash"));

        var refused = Assert.Throws<ContentRestorer.RefusedException>(() => ContentRestorer.Restore(sync, path, TestFolder.IdOf(path), good, DateTime.UtcNow, trash, takeLease: _ => null));

        Assert.Contains("cannot keep other programs out", refused.Message, StringComparison.Ordinal);
        Assert.Equal("damaged", File.ReadAllText(path));
        Assert.False(Directory.Exists(_folder.Combine("Trash", "files")) && Directory.EnumerateFileSystemEntries(_folder.Combine("Trash", "files")).Any());
    }

    /// <summary>
    /// Review of 2e7d00a, finding 1: a program opening the file while the Drive's copy goes in waits until it is in, and
    /// then writes as it meant to; the file stays held, and nothing the program wrote is lost.
    /// </summary>
    [Fact]
    public void A_program_opening_the_file_while_it_is_put_right_waits_and_the_file_stays_held()
    {
        var sync = Directory.CreateDirectory(_folder.Combine("sync")).FullName;
        var path = Path.Combine(sync, "notes.txt");
        File.WriteAllText(path, "damaged");
        var good = _folder.Combine("good");
        File.WriteAllText(good, "the Drive's copy\n");
        var trash = new FileSystem.Client.DesktopTrash(_folder.Combine("Trash"));
        System.Diagnostics.Process? appender = null;

        var refused = Assert.Throws<ContentRestorer.RefusedException>(() => ContentRestorer.Restore(sync, path, TestFolder.IdOf(path), good, DateTime.UtcNow, trash, whileWriting: () =>
        {
            // Another program appends to the file: its open waits for the lease.
            appender = Programs.Start(new System.Diagnostics.ProcessStartInfo("sh", ["-c", "printf 'added by a program\n' >> \"$1\"", "sh", path]));
            // Waited for until it is in its open of the file (openat, 257 on x86-64), held there by the lease.
            Assert.True(SeenWithin(appender!, program => InOpen(program.Id)), "the program held in its open of the file");
        }));

        Assert.Contains("A program opened the file", refused.Message, StringComparison.Ordinal);
        Assert.True(appender!.WaitForExit(TimeSpan.FromSeconds(30)));
        Assert.Equal("the Drive's copy\nadded by a program\n", File.ReadAllText(path));
    }

    /// <summary>
    /// Review of c844157, finding 1: the lease was looked at only once the file was written whole and cut to length, so a
    /// program let in past the system's wait on a large file met it rewritten under it. The writing stops at the next
    /// piece.
    /// </summary>
    [Fact]
    public void A_program_opening_a_large_file_while_it_is_put_right_stops_the_writing_at_once()
    {
        const int piece = 1 << 20;
        var sync = Directory.CreateDirectory(_folder.Combine("sync")).FullName;
        var path = Path.Combine(sync, "large.bin");
        File.WriteAllBytes(path, Enumerable.Repeat((byte)'x', 3 * piece).ToArray());
        var good = _folder.Combine("good");
        File.WriteAllBytes(good, Enumerable.Repeat((byte)'D', 3 * piece).ToArray());
        var trash = new FileSystem.Client.DesktopTrash(_folder.Combine("Trash"));
        System.Diagnostics.Process? appender = null;

        var refused = Assert.Throws<ContentRestorer.RefusedException>(() => ContentRestorer.Restore(sync, path, TestFolder.IdOf(path), good, DateTime.UtcNow, trash, whileWriting: () =>
        {
            appender = Programs.Start(new System.Diagnostics.ProcessStartInfo("sh", ["-c", "printf 'added' >> \"$1\"", "sh", path]));
            Assert.True(SeenWithin(appender!, program => InOpen(program.Id)), "the program held in its open of the file");
        }));

        Assert.Contains("DA Drive stopped", refused.Message, StringComparison.Ordinal);
        Assert.True(appender!.WaitForExit(TimeSpan.FromSeconds(30)));

        // The first piece only was written: the rest is as it was, and what the program wrote follows it.
        var now = File.ReadAllBytes(path);
        Assert.Equal((3 * piece) + "added".Length, now.Length);
        Assert.All(now[..piece], b => Assert.Equal((byte)'D', b));
        Assert.All(now[piece..(3 * piece)], b => Assert.Equal((byte)'x', b));
        Assert.Equal("added"u8.ToArray(), now[(3 * piece)..]);
    }

    /// <summary>
    /// Review of 01a6a8d, finding 10, live on Fedora (19 December): GNOME's file indexer opens a file that changes, to
    /// read it, and every restore of a file large enough to take a few seconds stopped as if a program had opened it to
    /// write. A program that only reads waits until the Drive's copy is in, and then reads all of it.
    /// </summary>
    [Fact]
    public void A_program_reading_a_large_file_while_it_is_put_right_waits_until_the_Drives_copy_is_in()
    {
        const int piece = 1 << 20;
        var sync = Directory.CreateDirectory(_folder.Combine("sync")).FullName;
        var path = Path.Combine(sync, "large.bin");
        File.WriteAllBytes(path, Enumerable.Repeat((byte)'x', 3 * piece).ToArray());
        var good = _folder.Combine("good");
        File.WriteAllBytes(good, Enumerable.Repeat((byte)'D', 3 * piece).ToArray());
        var trash = new FileSystem.Client.DesktopTrash(_folder.Combine("Trash"));
        var read = _folder.Combine("as read");
        System.Diagnostics.Process? reader = null;

        ContentRestorer.Restore(sync, path, TestFolder.IdOf(path), good, DateTime.UtcNow, trash, whileWriting: () =>
        {
            // The shell opens the file itself, to read, so that it is the one held in its open.
            reader = Programs.Start(new System.Diagnostics.ProcessStartInfo("sh", ["-c", "exec 3<\"$1\"; cat <&3 > \"$2\"", "sh", path, read]));
            if (!SeenWithin(reader!, program => InOpen(program.Id)))
            {
                var exited = reader.HasExited;
                var bytes = File.Exists(read) ? File.ReadAllBytes(read) : [];
                var what = bytes.Length == 0 ? "nothing" : $"{bytes.Length} bytes, {bytes.Count(b => b == (byte)'x')} damaged and {bytes.Count(b => b == (byte)'D')} the Drive's";
                Assert.Fail($"the program was not held in its open of the file: exited {exited}{(exited ? $" with {reader.ExitCode}" : "")}, read {what}, lease {LeaseOf(path)}");
            }
        });

        Assert.True(reader!.WaitForExit(TimeSpan.FromSeconds(30)));
        Assert.Equal(File.ReadAllBytes(good), File.ReadAllBytes(path));
        Assert.Equal(File.ReadAllBytes(good), File.ReadAllBytes(read));
    }

    /// <summary>
    /// Review of 01a6a8d, finding 10: the lease is let go of while the damaged version is copied to the Trash, and a file
    /// indexer that opened the file meanwhile, for a moment, made the restore refuse. It is asked for again until the
    /// program lets go.
    /// </summary>
    [Fact]
    public void A_program_that_has_the_file_open_for_a_moment_while_it_goes_to_the_Trash_does_not_stop_the_restore()
    {
        var sync = Directory.CreateDirectory(_folder.Combine("sync")).FullName;
        var path = Path.Combine(sync, "notes.txt");
        File.WriteAllText(path, "damaged");
        var good = _folder.Combine("good");
        File.WriteAllText(good, "the Drive's copy");
        System.Diagnostics.Process? looker = null;
        var trash = new FileSystem.Client.DesktopTrash(_folder.Combine("Trash"))
        {
            BeforeMove = () =>
            {
                looker = Programs.Start(new System.Diagnostics.ProcessStartInfo("sh", ["-c", "exec 3<\"$1\"; sleep 0.5", "sh", path]));
                Assert.True(SeenWithin(looker!, program => HasOpen(program.Id, path)), "the program has the file open");
            },
        };

        ContentRestorer.Restore(sync, path, TestFolder.IdOf(path), good, DateTime.UtcNow, trash);

        Assert.True(looker!.WaitForExit(TimeSpan.FromSeconds(30)));
        Assert.Equal("the Drive's copy", File.ReadAllText(path));
    }

    /// <summary>
    /// Second check of the public beta review, 7 December: a file with another name outside the sync folder (a hard link
    /// in a backup folder) was written into, and changed under that name too. It is refused, and nothing is touched.
    /// </summary>
    [Fact]
    public void A_file_with_other_names_is_not_written_into()
    {
        var sync = Directory.CreateDirectory(_folder.Combine("sync")).FullName;
        var path = Path.Combine(sync, "notes.txt");
        File.WriteAllText(path, "damaged");
        var backup = _folder.Combine("backup of notes.txt");
        Assert.Equal(0, Link(path, backup));
        var good = _folder.Combine("good");
        File.WriteAllText(good, "the Drive's copy");
        var trash = new FileSystem.Client.DesktopTrash(_folder.Combine("Trash"));

        var refused = Assert.Throws<ContentRestorer.RefusedException>(() => ContentRestorer.Restore(sync, path, TestFolder.IdOf(path), good, DateTime.UtcNow, trash));

        Assert.Contains("hard links", refused.Message, StringComparison.Ordinal);
        Assert.Equal("damaged", File.ReadAllText(path));
        Assert.Equal("damaged", File.ReadAllText(backup));
        Assert.False(Directory.Exists(_folder.Combine("Trash", "files")) && Directory.GetFiles(_folder.Combine("Trash", "files")).Length > 0);
        Assert.Equal(["notes.txt"], Directory.GetFiles(sync).Select(Path.GetFileName));
    }

    /// <summary>Whether a process is in an openat call now (its first field in /proc, the call's number).</summary>
    private static bool HasOpen(int pid, string path)
    {
        try
        {
            return Directory.EnumerateFiles($"/proc/{pid}/fd").Any(fd => new FileInfo(fd).LinkTarget == path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

        /// <summary>
    /// Whether <paramref name="program"/> is seen as <paramref name="seen"/> says within ten seconds, while it runs. What
    /// was seen is the answer, not a second look: asked again a moment later, the system can say "running" of a program
    /// asleep in its open, as it wakes to look at the lease again. A reader held in its open, breaking the lease, was
    /// taken for one not held that way (once in 30 runs of this suite, six at once, on Fedora; release run of 19 December).
    /// </summary>
    private static bool SeenWithin(System.Diagnostics.Process program, Func<System.Diagnostics.Process, bool> seen)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!program.HasExited && waited.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (seen(program))
            {
                return true;
            }

            Thread.Sleep(20);
        }

        return false;
    }

    /// <summary>What lease another process sees on the file, from /proc/locks: for a failure's message.</summary>
    private static string LeaseOf(string path)
    {
        var inode = new FileInfo(path).Exists ? TestFolder.IdOf(path) : -1;
        var lines = File.ReadAllLines("/proc/locks").Where(l => l.Contains("LEASE", StringComparison.Ordinal) && l.Contains($":{inode} ", StringComparison.Ordinal)).ToList();
        return lines.Count == 0 ? "none" : string.Join(" | ", lines);
    }

    private static bool InOpen(int pid)
    {
        try
        {
            return File.ReadAllText($"/proc/{pid}/syscall").StartsWith("257 ", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string existing, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string made);

    [Fact]
    public void A_link_left_where_the_files_folder_was_does_not_lead_a_restore_or_a_new_time_out_of_the_sync_folder()
    {
        // A file is listed as damaged at Sync/Photos/a.jpg. Then its folder is moved out of the sync folder, and a
        // link to where it went is left in its place: the path still leads to that very file.
        var sync = Directory.CreateDirectory(_folder.Combine("Sync")).FullName;
        var photos = Directory.CreateDirectory(Path.Combine(sync, "Photos")).FullName;
        var path = Path.Combine(photos, "a.jpg");
        File.WriteAllText(path, "damaged");
        var id = TestFolder.IdOf(path);
        var before = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, before);
        var good = _folder.Combine("good");
        File.WriteAllText(good, "the Drive's copy");
        var trash = new FileSystem.Client.DesktopTrash(_folder.Combine("Trash"));

        var elsewhere = _folder.Combine("elsewhere");
        Directory.Move(photos, elsewhere);
        Directory.CreateSymbolicLink(photos, elsewhere);
        Assert.Equal(id, TestFolder.IdOf(path));

        // Neither writes anything there: not the content, not the temporary copy, not a new time.
        Assert.ThrowsAny<IOException>(() => ContentRestorer.Restore(sync, path, id, good, DateTime.UtcNow, trash));
        Assert.False(ContentRestorer.Touch(sync, path, id, DateTime.UtcNow));
        Assert.Equal("damaged", File.ReadAllText(Path.Combine(elsewhere, "a.jpg")));
        Assert.Equal(before, File.GetLastWriteTimeUtc(Path.Combine(elsewhere, "a.jpg")));
        Assert.Equal(["a.jpg"], Directory.GetFileSystemEntries(elsewhere).Select(Path.GetFileName));

        // Nor for a path that was never inside the sync folder.
        Assert.ThrowsAny<IOException>(() => ContentRestorer.Restore(sync, Path.Combine(elsewhere, "a.jpg"), id, good, DateTime.UtcNow, trash));
        Assert.False(ContentRestorer.Touch(sync, Path.Combine(elsewhere, "a.jpg"), id, DateTime.UtcNow));

        // Put back where it was, both work: the same file, with the Drive's content and then a new time.
        Directory.Delete(photos);
        Directory.Move(elsewhere, photos);
        ContentRestorer.Restore(sync, path, id, good, before, trash);
        Assert.Equal("the Drive's copy", File.ReadAllText(path));
        Assert.Equal(id, TestFolder.IdOf(path));
        Assert.True(ContentRestorer.Touch(sync, path, id, before.AddDays(1)));
        Assert.Equal(before.AddDays(1), File.GetLastWriteTimeUtc(path));
        Assert.False(ContentRestorer.Touch(sync, path, id + 1, DateTime.UtcNow), "another file under that name");
    }

    /// <summary>
    /// Sync-failure review of 6 December, item 78: the damaged copy's own name, the file's with more around it, was too
    /// long for a long name in a script of three bytes a character, and the repair failed.
    /// </summary>
    [Fact]
    public void A_file_with_a_long_name_of_many_bytes_is_repaired_and_its_damaged_copy_kept()
    {
        var sync = Directory.CreateDirectory(_folder.Combine("sync")).FullName;
        var name = string.Concat(Enumerable.Repeat("写真", 40)) + ".jpg";
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(name), 230, 255);
        var path = Path.Combine(sync, name);
        File.WriteAllText(path, "damaged");
        var good = _folder.Combine("good");
        File.WriteAllText(good, "the Drive's copy");
        var trash = new FileSystem.Client.DesktopTrash(_folder.Combine("Trash"));

        ContentRestorer.Restore(sync, path, TestFolder.IdOf(path), good, DateTime.UtcNow, trash);

        Assert.Equal("the Drive's copy", File.ReadAllText(path));
        Assert.Equal("damaged", File.ReadAllText(Assert.Single(Directory.GetFiles(_folder.Combine("Trash", "files")))));
        Assert.Equal([name], Directory.GetFiles(sync).Select(Path.GetFileName));

        // In the Trash under its own name, not the copy's hidden one (live test of 8 December).
        Assert.Equal([name], Directory.GetFiles(_folder.Combine("Trash", "files")).Select(Path.GetFileName));
    }
}
