// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;
using Proton.Drive.Shared.Extensions;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.Tests;

public sealed class LinuxFileSystemClientTests : IDisposable
{
    private static readonly DateTime SomeTime = new(2024, 3, 9, 14, 30, 15, DateTimeKind.Utc);

    private readonly TestFolder _folder = new();
    private readonly string _root;
    private readonly string _trash;
    private readonly LinuxFileSystemClient _client;

    public LinuxFileSystemClientTests()
    {
        _root = _folder.Combine("root");
        _trash = _folder.Combine("Trash");
        Directory.CreateDirectory(_root);

        var nothing = new NoExtras();
        _client = new LinuxFileSystemClient(nothing, nothing, nothing, new DesktopTrash(_trash), NullLoggerFactory.Instance, syncRootId: TestFolder.IdOf(_root), syncRootPath: _root);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task Listing_a_folder_gives_files_and_folders_with_ids_and_leaves_out_links_and_special_files()
    {
        WriteText(In("a.txt"), "12345");
        File.SetLastWriteTimeUtc(In("a.txt"), SomeTime);
        Directory.CreateDirectory(In("sub"));
        File.CreateSymbolicLink(In("link"), In("a.txt"));
        File.CreateSymbolicLink(In("dirlink"), In("sub"));
        Mkfifo(In("pipe"));
        Directory.CreateDirectory(In(".Trash-1000", "files"));

        var entries = await _client.EnumerateAsync(Folder(_root), Ct).ToListAsync(Ct);

        Assert.Equal(["a.txt", "sub"], entries.Select(e => e.Name).Order());
        var file = entries.Single(e => e.Name == "a.txt");
        Assert.Equal(TestFolder.IdOf(In("a.txt")), file.Id);
        Assert.Equal(TestFolder.IdOf(_root), file.ParentId);
        Assert.Equal(5, file.Size);
        Assert.Equal(SomeTime, file.LastWriteTimeUtc);
        Assert.False(file.Attributes.HasFlag(FileAttributes.Directory));
        Assert.True(entries.Single(e => e.Name == "sub").Attributes.HasFlag(FileAttributes.Directory));
    }

    [Fact]
    public async Task A_folder_of_files_with_several_names_is_listed_at_once_where_no_watcher_is_at_work()
    {
        // As the comparison before a folder's first sync lists it: through the folder's own client, before anything
        // watches the folder. Each of these files has a second name somewhere else (a deduplicated photo library, a
        // package store, a backup made with links).
        var elsewhere = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(_root)!, "elsewhere " + Path.GetFileName(_root))).FullName;
        try
        {
            for (var i = 0; i < 40; i++)
            {
                WriteText(In($"photo {i:00}.jpg"), $"photo {i}");
                TestFolder.HardLink(In($"photo {i:00}.jpg"), Path.Combine(elsewhere, $"copy {i:00}.jpg"));
            }

            var nothing = new NoExtras();
            var client = new LinuxFileSystemClient(nothing, nothing, nothing, new DesktopTrash(_trash), NullLoggerFactory.Instance, syncRootId: TestFolder.IdOf(_root), furtherNames: new FurtherNames(), syncRootPath: _root);
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var entries = await client.EnumerateAsync(Folder(_root), Ct).ToListAsync(Ct);

            // All of them, and not after half a minute for each (which it was: twenty minutes for these forty).
            Assert.Equal(40, entries.Count);
            Assert.InRange(System.Diagnostics.Stopwatch.GetElapsedTime(started), TimeSpan.Zero, TimeSpan.FromSeconds(10));
        }
        finally
        {
            Directory.Delete(elsewhere, recursive: true);
        }
    }

    [Fact]
    public async Task Links_special_files_and_files_named_as_temporary_ones_are_counted_so_that_nobody_takes_them_for_synced()
    {
        WriteText(In("a.txt"), "a");
        Directory.CreateDirectory(In("Downloads"));
        WriteText(In("Downloads", "film.mkv.part"), "half of it");
        WriteText(In("Downloads", "~$report.docx"), "lock");
        WriteText(In("Downloads", ".~photo.jpg-Temp-Ab12Cd.tmp"), "the engine's own, while a file comes down: not counted");
        File.CreateSymbolicLink(In("Downloads", "Music"), "/somewhere/else");
        Shell("mkfifo \"$1/Downloads/pipe\"", _root);
        var skipped = new SkippedEntries(_root) { Settle = TimeSpan.FromMilliseconds(20) };
        var nothing = new NoExtras();
        var client = new LinuxFileSystemClient(nothing, nothing, nothing, new DesktopTrash(_trash), NullLoggerFactory.Instance, syncRootId: TestFolder.IdOf(_root), skipped: skipped, syncRootPath: _root);

        await client.EnumerateAsync(Folder(_root), Ct).ToListAsync(Ct);
        Assert.Null(skipped.Describe());

        // The temporary-named files are listed (it is the engine that leaves them out); the link and the pipe are not.
        var entries = await client.EnumerateAsync(Folder(In("Downloads")), Ct).ToListAsync(Ct);
        Assert.Equal([".~photo.jpg-Temp-Ab12Cd.tmp", "film.mkv.part", "~$report.docx"], entries.Select(e => e.Name).Order(StringComparer.Ordinal));
        Assert.Equal(
            "Left out on purpose, so not on your Drive: 2 links or special files and 2 temporary files (names like .part, .tmp or ~$…), in Downloads among other places.",
            skipped.Describe());
        Assert.False(skipped.HasUnreadable);

        // The download finishes and the document is closed: counted again when the watcher says the folder changed.
        File.Move(In("Downloads", "film.mkv.part"), In("Downloads", "film.mkv"));
        File.Delete(In("Downloads", "~$report.docx"));
        File.Delete(In("Downloads", "pipe"));
        skipped.NamesChanged(In("Downloads"));
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (skipped.Describe() != "Left out on purpose, so not on your Drive: 1 link or special file, in Downloads." && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20, Ct);
        }

        Assert.Equal("Left out on purpose, so not on your Drive: 1 link or special file, in Downloads.", skipped.Describe());
    }

    [Fact]
    public async Task A_folder_that_cannot_be_read_and_a_name_that_is_not_text_are_left_out_and_told()
    {
        Assert.SkipWhen(Environment.UserName == "root", "root reads every folder");
        WriteText(In("a.txt"), "a");
        Directory.CreateDirectory(In("locked"));
        File.SetUnixFileMode(In("locked"), UnixFileMode.None);
        Shell("touch \"$1/$(printf 'caf\\351.txt')\"", _root);
        var skipped = new SkippedEntries(_root);
        var nothing = new NoExtras();
        var client = new LinuxFileSystemClient(nothing, nothing, nothing, new DesktopTrash(_trash), NullLoggerFactory.Instance, syncRootId: TestFolder.IdOf(_root), skipped: skipped, syncRootPath: _root);
        try
        {
            // Left out as a link is: listed and failing, it would stop every deletion in the sync folder from going up.
            var entries = await client.EnumerateAsync(Folder(_root), Ct).ToListAsync(Ct);
            Assert.Equal(["a.txt"], entries.Select(e => e.Name));
            await Assert.ThrowsAsync<FileSystemClientException<long>>(() => client.GetInfoAsync(Folder(In("locked")), Ct));

            Assert.Equal(
                "A folder here cannot be read, so it is not synced: locked. A name here is not valid text (UTF-8), so it is not synced: it is at the top of this folder.",
                skipped.Describe());

            // Put right, and listed again: nothing more to say.
            File.SetUnixFileMode(In("locked"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Shell("rm \"$1/$(printf 'caf\\351.txt')\"", _root);
            entries = await client.EnumerateAsync(Folder(_root), Ct).ToListAsync(Ct);
            Assert.Equal(["a.txt", "locked"], entries.Select(e => e.Name).Order(StringComparer.Ordinal));
            Assert.Null(skipped.Describe());
        }
        finally
        {
            File.SetUnixFileMode(In("locked"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void What_a_folder_leaves_out_is_said_for_each_kind_and_no_longer_when_it_is_gone()
    {
        var skipped = new SkippedEntries(_root);
        var changes = 0;
        skipped.Changed += (_, _) => changes++;

        // Another disk mounted in the folder, or a btrfs subvolume of its own: the user's files all the same, and not synced.
        skipped.Listed(_root, [], 0, ["Backups"]);
        Assert.Equal("A folder here is another disk or a btrfs subvolume of its own, so it is not synced: Backups.", skipped.Describe());
        skipped.Listed(In("Work"), [], 0, ["snapshots", "old disk"]);
        Assert.Equal("3 folders here are other disks or btrfs subvolumes of their own, so they are not synced, Backups among them.", skipped.Describe());
        Assert.Equal(2, changes);

        // Listed again the same: nothing new to tell. With the other kinds beside it, each is said.
        skipped.Listed(In("Work"), [], 0, ["old disk", "snapshots"]);
        Assert.Equal(2, changes);
        skipped.Listed(_root, ["locked"], 1, ["Backups"]);
        Assert.Equal(
            "A folder here cannot be read, so it is not synced: locked. 3 folders here are other disks or btrfs subvolumes of their own, so they are not synced, Backups among them. A name here is not valid text (UTF-8), so it is not synced: it is at the top of this folder.",
            skipped.Describe());

        // Gone (unmounted, removed): no longer said.
        skipped.Listed(_root, [], 0);
        skipped.Listed(In("Work"), [], 0, []);
        Assert.Null(skipped.Describe());
    }

    [Fact]
    public async Task A_btrfs_subvolume_in_a_sync_folder_is_left_out_and_said_also_when_it_is_made_or_removed_while_watching()
    {
        using (var top = LinuxFs.OpenDirectory(Interop.Libc.AT_FDCWD, _root))
        {
            if (LinuxFs.GetFileSystemType(top, out _) != 0x9123683E || !File.Exists("/usr/bin/btrfs"))
            {
                Assert.Skip("Needs a btrfs file system and the btrfs tool");
            }
        }

        void Btrfs(params string[] arguments)
        {
            using var run = Programs.Start(new System.Diagnostics.ProcessStartInfo("btrfs", arguments) { RedirectStandardOutput = true, RedirectStandardError = true });
            Assert.True(run.WaitForExit(20_000) && run.ExitCode == 0, $"btrfs {string.Join(' ', arguments)}");
        }

        // There before the folder is listed (seen on a real computer: left out, as the manual says, and nothing said).
        WriteText(In("a.txt"), "a");
        Btrfs("subvolume", "create", In("Snapshots"));
        WriteText(In("Snapshots", "inside.txt"), "the user's file all the same");
        var skipped = new SkippedEntries(_root);
        var nothing = new NoExtras();
        var client = new LinuxFileSystemClient(nothing, nothing, nothing, new DesktopTrash(_trash), NullLoggerFactory.Instance, syncRootId: TestFolder.IdOf(_root), skipped: skipped, syncRootPath: _root);
        try
        {
            Assert.Equal(["a.txt"], (await client.EnumerateAsync(Folder(_root), Ct).ToListAsync(Ct)).Select(e => e.Name));
            Assert.Equal("A folder here is another disk or a btrfs subvolume of its own, so it is not synced: Snapshots.", skipped.Describe());

            // One made, and one removed, while the folder is watched: no event for the engine, so no listing follows.
            Directory.CreateDirectory(In("Work"));
            using var watcher = new DADrive.Sync.Linux.FileSystem.Watcher.DirectoryTreeWatcher(_root, _ => { }, NullLogger.Instance, onUnnamable: skipped.NamesChanged);
            watcher.Start();
            await watcher.Ready.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            Btrfs("subvolume", "create", In("Work", "made later"));
            await SaysAsync("2 folders here are other disks or btrfs subvolumes of their own, so they are not synced, Snapshots among them.");
            // Removed as its owner removes it: emptied, and then as an empty folder is (deleting it as a subvolume is root's).
            File.Delete(In("Snapshots", "inside.txt"));
            Directory.Delete(In("Snapshots"));
            await SaysAsync("A folder here is another disk or a btrfs subvolume of its own, so it is not synced: Work/made later.");
            Directory.Delete(In("Work", "made later"));
            await SaysAsync(null);
        }
        finally
        {
            foreach (var left in new[] { In("Snapshots"), In("Work", "made later") }.Where(Directory.Exists))
            {
                Directory.Delete(left, recursive: true);
            }
        }

        async Task SaysAsync(string? wanted)
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            while (skipped.Describe() != wanted)
            {
                Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(15), $"still said: {skipped.Describe() ?? "nothing"}");
                await Task.Delay(50, Ct);
            }
        }
    }

    [Fact]
    public void An_entry_on_another_file_system_is_described_without_its_id()
    {
        // /proc gives no file handles, as FUSE, NFS and CIFS may not: reading its ID would fail, and fail the listing
        // of the folder holding the mount point.
        using var top = LinuxFs.OpenDirectory(Interop.Libc.AT_FDCWD, "/");
        var device = LinuxFs.Describe(top).Device;

        Assert.True(LinuxFs.TryDescribeAt(top.Value, "proc", out var proc, idOnlyOnDevice: device));
        Assert.NotEqual(device, proc.Device);
        Assert.Equal(0, proc.Id);
        Assert.False(SyncExclusions.TryDescribeSyncable(top.Value, "proc", device, inSyncRoot: false, out _, out var unreadable));
        Assert.False(unreadable);
    }

    [Fact]
    public async Task Below_the_top_of_the_sync_folder_a_folder_named_like_the_Trash_is_an_ordinary_folder()
    {
        // Such a name may come from the Drive. Left out here, it would be taken as removed and removed from the Drive.
        Directory.CreateDirectory(In("sub", ".Trash-1000"));
        Directory.CreateDirectory(In("sub", ".Trash"));
        var sub = await _client.GetInfoAsync(Folder(In("sub")), Ct);

        var entries = await _client.EnumerateAsync(Known(sub, In("sub")), Ct).ToListAsync(Ct);

        Assert.Equal([".Trash", ".Trash-1000"], entries.Select(e => e.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Listing_checks_that_the_folder_is_the_expected_one()
    {
        Directory.CreateDirectory(In("sub"));

        var error = await Assert.ThrowsAsync<FileSystemClientException<long>>(
            async () => await _client.EnumerateAsync(Folder(In("sub")).WithId(TestFolder.IdOf(_root)), Ct).ToListAsync(Ct));

        Assert.Equal(FileSystemErrorCode.IdentityMismatch, error.ErrorCode);
    }

    [Fact]
    public async Task Looking_at_one_entry_returns_it_or_says_precisely_why_not()
    {
        WriteText(In("a.txt"), "x");
        File.CreateSymbolicLink(In("link"), In("a.txt"));
        var id = TestFolder.IdOf(In("a.txt"));

        var info = await _client.GetInfoAsync(FileAt(In("a.txt")).WithId(id), Ct);
        Assert.Equal((id, "a.txt", TestFolder.IdOf(_root), 1L), (info.Id, info.Name, info.ParentId, info.Size));

        await AssertFails(FileSystemErrorCode.IdentityMismatch, () => _client.GetInfoAsync(FileAt(In("a.txt")).WithId(id + 1), Ct));
        await AssertFails(FileSystemErrorCode.PathNotFound, () => _client.GetInfoAsync(FileAt(In("missing")), Ct));
        await AssertFails(FileSystemErrorCode.PathNotFound, () => _client.GetInfoAsync(FileAt(In("link")), Ct));
        await AssertFails(FileSystemErrorCode.DirectoryNotFound, () => _client.GetInfoAsync(FileAt(In("no-such-folder", "a.txt")), Ct));
    }

    [Fact]
    public async Task Creating_a_folder_refuses_to_replace_anything_and_checks_its_parent()
    {
        var created = await _client.CreateDirectoryAsync(Folder(In("new")).WithName("new"), Ct);

        Assert.Equal(TestFolder.IdOf(In("new")), created.Id);
        Assert.Equal(TestFolder.IdOf(_root), created.ParentId);
        Assert.True(created.Attributes.HasFlag(FileAttributes.Directory));

        await AssertFails(FileSystemErrorCode.DuplicateName, () => _client.CreateDirectoryAsync(Folder(In("new")), Ct));
        await AssertFails(
            FileSystemErrorCode.IdentityMismatch,
            () => _client.CreateDirectoryAsync(Folder(In("other")).WithParentId(created.Id), Ct));
        Assert.False(Directory.Exists(In("other")));
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a/b")]
    [InlineData("/etc/cron.d/x")]
    [InlineData("../outside")]
    [InlineData("nul\0byte")]
    public async Task Names_that_could_lead_elsewhere_are_refused(string name)
    {
        Directory.CreateDirectory(In("a"));
        Directory.CreateDirectory(_folder.Combine("outside"));

        // This is how the engine builds a path from a name it received.
        var path = Path.Combine(_root, name);

        await AssertFails(FileSystemErrorCode.InvalidName, () => _client.CreateDirectoryAsync(Folder(path).WithName(name), Ct));
        await AssertFails(FileSystemErrorCode.InvalidName, () => _client.CreateFileAsync(FileAt(path).WithName(name), ".~t.tmp", null!, null!, null, Ct));
        WriteText(In("f"), "x");
        await AssertFails(FileSystemErrorCode.InvalidName, () => _client.MoveAsync(FileAt(In("f")), FileAt(path).WithName(name), Ct));

        Assert.Equal(["a", "f"], Directory.EnumerateFileSystemEntries(_root).Select(Path.GetFileName).Order());
        Assert.Empty(Directory.EnumerateFileSystemEntries(_folder.Combine("outside")));
    }

    /// <summary>
    /// A link made inside a sync folder (here to the user's Documents) is never followed on the way to an item: not by a
    /// create, a move, a removal, a look-up or a listing, and not even when the engine names, by its file ID, the folder
    /// the link leads to as the one it means. A path outside the sync folder is refused outright.
    /// </summary>
    [Fact]
    public async Task A_link_on_the_way_to_an_item_is_never_followed()
    {
        var documents = _folder.Combine("Documents");
        Directory.CreateDirectory(Path.Combine(documents, "inner"));
        WriteText(Path.Combine(documents, "inner", "letter.txt"), "mine");
        File.CreateSymbolicLink(In("Docs"), documents);
        WriteText(In("f"), "x");
        var f = Known(await _client.GetInfoAsync(FileAt(In("f")), Ct), In("f"));

        foreach (var parentId in (long[])[0, TestFolder.IdOf(Path.Combine(documents, "inner"))])
        {
            await AssertFailsAsNotThere(() => _client.CreateFileAsync(FileAt(In("Docs", "inner", "planted.txt")).WithName("planted.txt").WithParentId(parentId), ".~t.tmp", null!, null!, null, Ct));
            await AssertFailsAsNotThere(() => _client.CreateDirectoryAsync(Folder(In("Docs", "inner", "planted")).WithName("planted").WithParentId(parentId), Ct));
            await AssertFailsAsNotThere(() => _client.MoveAsync(f, FileAt(In("Docs", "inner", "f")).WithName("f").WithParentId(parentId), Ct));
            await AssertFailsAsNotThere(() => _client.DeleteAsync(FileAt(In("Docs", "inner", "letter.txt")).WithParentId(parentId), Ct));
            await AssertFailsAsNotThere(() => _client.GetInfoAsync(FileAt(In("Docs", "inner", "letter.txt")).WithParentId(parentId), Ct));
            await AssertFailsAsNotThere(async () => await _client.EnumerateAsync(Folder(In("Docs", "inner")).WithId(parentId), Ct).ToListAsync(Ct));
        }

        await AssertFails(FileSystemErrorCode.InvalidName, () => _client.GetInfoAsync(FileAt(Path.Combine(documents, "inner", "letter.txt")), Ct));
        await AssertFails(FileSystemErrorCode.InvalidName, () => _client.CreateFileAsync(FileAt(_root + "-elsewhere/x.txt").WithName("x.txt"), ".~t.tmp", null!, null!, null, Ct));

        Assert.Equal(["letter.txt"], Directory.EnumerateFileSystemEntries(Path.Combine(documents, "inner")).Select(Path.GetFileName));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(documents, "inner", "letter.txt")));
        Assert.Equal("x", File.ReadAllText(In("f")));

        static async Task AssertFailsAsNotThere(Func<Task> action)
        {
            var error = await Assert.ThrowsAsync<FileSystemClientException<long>>(action);
            Assert.Contains(error.ErrorCode, (FileSystemErrorCode[])[FileSystemErrorCode.DirectoryNotFound, FileSystemErrorCode.PathNotFound]);
        }
    }

    [Fact]
    public async Task A_name_longer_than_the_file_system_allows_is_refused_up_front()
    {
        var name = new string('é', 128); // 256 bytes

        await AssertFails(FileSystemErrorCode.InvalidName, () => _client.CreateDirectoryAsync(Folder(In(name)).WithName(name), Ct));
        Assert.True(NameValidator.IsValid(new string('é', 127)));
    }

    [Fact]
    public async Task A_downloaded_file_appears_complete_under_its_name_with_the_given_time()
    {
        var content = RandomNumberGenerator.GetBytes(300_000);
        var info = FileAt(In("photo.jpg")).WithName("photo.jpg").WithLastWriteTimeUtc(SomeTime).WithSize(content.Length);

        NodeInfo<long> result;
        await using (var revision = await _client.CreateFileAsync(info, ".~photo.jpg-Temp-abc123.tmp", null!, null!, null, Ct))
        {
            Assert.True(File.Exists(In(".~photo.jpg-Temp-abc123.tmp")));
            Assert.False(File.Exists(In("photo.jpg")));
            Assert.Equal(TestFolder.IdOf(In(".~photo.jpg-Temp-abc123.tmp")), revision.FileInfo.Id);

            await revision.WriteContentAsync(new MemoryStream(content), FileContentChecksum.Empty, Ct);
            result = await revision.FinishAsync(new FileContentChecksum { Sha1 = SHA1.HashData(content), Sha1Verified = true }, Ct);
        }

        Assert.Equal(content, File.ReadAllBytes(In("photo.jpg")));
        Assert.Equal(SomeTime, File.GetLastWriteTimeUtc(In("photo.jpg")));
        Assert.Equal(["photo.jpg"], Directory.EnumerateFileSystemEntries(_root).Select(Path.GetFileName));
        Assert.Equal((TestFolder.IdOf(In("photo.jpg")), "photo.jpg", TestFolder.IdOf(_root), (long)content.Length, SomeTime), (result.Id, result.Name, result.ParentId, result.Size, result.LastWriteTimeUtc));
    }

    /// <summary>
    /// 80 characters of Chinese are 240 bytes, a valid name. The engine's temporary name for it adds 18 characters and
    /// is limited to 255 characters, not bytes, so it is too long: the client uses a short one of its own instead.
    /// </summary>
    [Fact]
    public async Task A_long_name_in_a_script_of_three_bytes_a_character_downloads()
    {
        var name = new string('文', 76) + ".txt";
        Assert.Equal(232, Encoding.UTF8.GetByteCount(name));
        var engineTemp = $".~{name}-Temp-abc123def456.tmp";
        Assert.True(Encoding.UTF8.GetByteCount(engineTemp) > 255);

        await using (var revision = await _client.CreateFileAsync(FileAt(In(name)).WithName(name).WithLastWriteTimeUtc(SomeTime), engineTemp, null!, null!, null, Ct))
        {
            await revision.WriteContentAsync(new MemoryStream("content"u8.ToArray()), FileContentChecksum.Empty, Ct);
            await revision.FinishAsync(FileContentChecksum.Empty, Ct);
        }

        Assert.Equal("content", File.ReadAllText(In(name)));
        Assert.Equal([name], Directory.EnumerateFileSystemEntries(_root).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_backup_name_too_long_in_bytes_is_shortened_and_keeps_its_extension()
    {
        var name = new string('文', 80) + ".txt";
        WriteText(In(name), "local edits");
        var before = await _client.GetInfoAsync(FileAt(In(name)), Ct);
        var backupName = new string('文', 80) + " (Conflict 2026-12-01).txt";

        await using (var revision = await _client.CreateRevisionAsync(Known(before, In(name)), 6, SomeTime, ".~n.tmp", null!, null!, null, Ct))
        {
            revision.BackupInfo = FileAt(In(backupName)).WithName(backupName);
            await revision.WriteContentAsync(new MemoryStream("remote"u8.ToArray()), FileContentChecksum.Empty, Ct);
            await revision.FinishAsync(FileContentChecksum.Empty, Ct);
        }

        Assert.Equal("remote", File.ReadAllText(In(name)));
        var backup = Assert.Single(Directory.EnumerateFiles(_root), f => f != In(name));
        Assert.Equal("local edits", File.ReadAllText(backup));
        Assert.Equal(before.Id, TestFolder.IdOf(backup));
        Assert.InRange(Encoding.UTF8.GetByteCount(Path.GetFileName(backup)), 240, 255);
        Assert.EndsWith("….txt", backup, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_download_that_fails_its_checksum_never_gets_the_real_name()
    {
        var info = FileAt(In("doc.pdf")).WithName("doc.pdf");

        await using (var revision = await _client.CreateFileAsync(info, ".~doc.tmp", null!, null!, null, Ct))
        {
            await revision.WriteContentAsync(new MemoryStream("corrupted"u8.ToArray()), FileContentChecksum.Empty, Ct);

            await AssertFails(
                FileSystemErrorCode.IntegrityFailure,
                () => revision.FinishAsync(new FileContentChecksum { Sha1 = SHA1.HashData("expected"u8), Sha1Verified = true }, Ct));
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Fact]
    public async Task An_abandoned_download_leaves_nothing_behind()
    {
        await using (var revision = await _client.CreateFileAsync(FileAt(In("x.bin")), ".~x.tmp", null!, null!, null, Ct))
        {
            revision.GetContentStream().Write("partial"u8);
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Fact]
    public async Task A_new_download_never_replaces_a_file_that_appeared_under_its_name()
    {
        WriteText(In("taken.txt"), "mine");
        await AssertFails(FileSystemErrorCode.DuplicateName, () => _client.CreateFileAsync(FileAt(In("taken.txt")), ".~t.tmp", null!, null!, null, Ct));

        await using (var revision = await _client.CreateFileAsync(FileAt(In("late.txt")), ".~l.tmp", null!, null!, null, Ct))
        {
            await revision.WriteContentAsync(new MemoryStream("remote"u8.ToArray()), FileContentChecksum.Empty, Ct);
            WriteText(In("late.txt"), "created locally meanwhile");

            await AssertFails(FileSystemErrorCode.DuplicateName, () => revision.FinishAsync(FileContentChecksum.Empty, Ct));
        }

        Assert.Equal("created locally meanwhile", File.ReadAllText(In("late.txt")));
        Assert.Equal(["late.txt", "taken.txt"], Directory.EnumerateFileSystemEntries(_root).Select(Path.GetFileName).Order());
    }

    /// <summary>Shared with the group, made executable, or private: the new version is as the file was.</summary>
    private static bool CarriesTheDownloadMark(string path)
    {
        using var file = new SafeFd(Libc.OpenAt(Libc.AT_FDCWD, path, Libc.O_RDONLY, 0));

        return StaleTemporaries.IsMarked(file);
    }

    [Fact]
    public async Task The_file_a_download_replaces_is_never_taken_for_a_left_over_download_however_the_run_ends()
    {
        // The Trash is on another file system here (as for a sync folder in a subvolume of its own), so the version
        // replaced is copied there: the longest the user's file ever sits under the download's name.
        WriteText(In("thesis.odt"), "the user's version, edited an hour ago and not yet synced");
        File.SetLastWriteTimeUtc(In("thesis.odt"), DateTime.UtcNow.AddHours(-1));
        var before = await _client.GetInfoAsync(FileAt(In("thesis.odt")), Ct);
        const string TempName = ".~thesis.odt-Temp-k3j2h1.tmp";
        var looked = false;
        var otherDisk = Path.Combine("/dev/shm", "dadrive-test-" + Guid.NewGuid().ToString("N")[..10]);
        var homeTrash = Path.Combine(otherDisk, "Trash");
        var trash = new DesktopTrash(homeTrash, _ => false)
        {
            AfterCopy = () =>
            {
                // The run is killed here: this is what the next start finds, and what its cleaner would do.
                looked = true;
                Assert.Equal("the user's version, edited an hour ago and not yet synced", File.ReadAllText(In(TempName)));
                Assert.Equal("the Drive's version", File.ReadAllText(In("thesis.odt")));
                Assert.False(CarriesTheDownloadMark(In(TempName)));
                Assert.False(CarriesTheDownloadMark(In("thesis.odt")));
                using var folder = new SafeFd(Libc.OpenAt(Libc.AT_FDCWD, _root, Libc.O_RDONLY | Libc.O_DIRECTORY, 0));
                Assert.False(StaleTemporaries.TryRemove(folder, TempName, DateTime.UtcNow.AddHours(1)));
                Assert.True(File.Exists(In(TempName)));
            },
        };
        var nothing = new NoExtras();
        var client = new LinuxFileSystemClient(nothing, nothing, nothing, trash, NullLoggerFactory.Instance, syncRootId: TestFolder.IdOf(_root), syncRootPath: _root);

        try
        {
        await using (var revision = await client.CreateRevisionAsync(Known(before, In("thesis.odt")), 19, SomeTime, TempName, null!, null!, null, Ct))
        {
            // While it comes down it is marked as a download: a run killed now leaves a file the next one removes.
            await revision.WriteContentAsync(new MemoryStream("the Drive's version"u8.ToArray()), FileContentChecksum.Empty, Ct);
            Assert.True(CarriesTheDownloadMark(In(TempName)));
            File.SetLastWriteTimeUtc(In(TempName), DateTime.UtcNow.AddHours(-2));
            using (var folder = new SafeFd(Libc.OpenAt(Libc.AT_FDCWD, _root, Libc.O_RDONLY | Libc.O_DIRECTORY, 0)))
            {
                Assert.False(StaleTemporaries.TryRemove(folder, "thesis.odt", DateTime.UtcNow));
            }

            await revision.FinishAsync(FileContentChecksum.Empty, Ct);
        }

        Assert.True(looked);
        Assert.Equal("the Drive's version", File.ReadAllText(In("thesis.odt")));
        Assert.False(CarriesTheDownloadMark(In("thesis.odt")));
        Assert.Equal("the user's version, edited an hour ago and not yet synced", File.ReadAllText(Path.Combine(homeTrash, "files", "thesis.odt")));
        Assert.Equal(["thesis.odt"], Directory.EnumerateFileSystemEntries(_root).Select(Path.GetFileName));
        }
        finally
        {
            if (Directory.Exists(otherDisk))
            {
                Directory.Delete(otherDisk, recursive: true);
            }
        }
    }

    /// <summary>
    /// Review of 2e7d00a, finding 2: a file with an ACL (one colleague may write, the group only read) lost it to a new
    /// version, which took the mode's group bits, the ACL's mask, as the group's own: the whole group could then write.
    /// The new version has the ACL the file had.
    /// </summary>
    [Fact]
    public async Task A_new_version_keeps_the_files_ACL_and_opens_it_to_no_one_more()
    {
        WriteText(In("shared.txt"), "old");
        File.SetUnixFileMode(In("shared.txt"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        Assert.SkipUnless(Run("setfacl", "-m", "u:65534:rw", In("shared.txt")).Code == 0, "No ACLs here (setfacl missing, or a file system without them).");
        var acl = Run("getfacl", "--omit-header", "--absolute-names", In("shared.txt"));
        Assert.Contains("group::r--", acl.Output, StringComparison.Ordinal);
        Assert.Contains("mask::rw-", acl.Output, StringComparison.Ordinal);
        var before = await _client.GetInfoAsync(FileAt(In("shared.txt")), Ct);

        await using (var revision = await _client.CreateRevisionAsync(Known(before, In("shared.txt")), 11, SomeTime, ".~s.tmp", null!, null!, null, Ct))
        {
            await revision.WriteContentAsync(new MemoryStream("new version"u8.ToArray()), FileContentChecksum.Empty, Ct);
            await revision.FinishAsync(FileContentChecksum.Empty, Ct);
        }

        Assert.Equal("new version", File.ReadAllText(In("shared.txt")));
        Assert.Equal(acl.Output, Run("getfacl", "--omit-header", "--absolute-names", In("shared.txt")).Output);
    }

    /// <summary>
    /// Review of c844157, finding 2: the new version was written in a file with the old one's mode, whose group bits are
    /// an ACL's mask, so the group could read the download meanwhile; and in a folder with a default ACL it took that
    /// ACL, and kept it where the file had none, open to whom it names.
    /// </summary>
    [Fact]
    public async Task A_new_version_is_written_for_the_owner_alone_and_takes_no_ACL_from_its_folder()
    {
        WriteText(In("plain.txt"), "old");
        File.SetUnixFileMode(In("plain.txt"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        Assert.SkipUnless(Run("setfacl", "-d", "-m", "u:65534:rw", _root).Code == 0, "No ACLs here (setfacl missing, or a file system without them).");
        var before = await _client.GetInfoAsync(FileAt(In("plain.txt")), Ct);
        var acl = Run("getfacl", "--omit-header", "--absolute-names", In("plain.txt")).Output;
        Assert.DoesNotContain("user:65534", acl, StringComparison.Ordinal);

        await using (var revision = await _client.CreateRevisionAsync(Known(before, In("plain.txt")), 11, SomeTime, ".~p.tmp", null!, null!, null, Ct))
        {
            await revision.WriteContentAsync(new MemoryStream("new version"u8.ToArray()), FileContentChecksum.Empty, Ct);

            // Being written: the owner's alone, whatever the folder's default ACL names.
            var temporary = Directory.GetFiles(_root, ".~p*").Single();
            Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(temporary) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite));
            Assert.True(NamedUserCannotRead(temporary), Run("getfacl", "--omit-header", "--absolute-names", temporary).Output);

            await revision.FinishAsync(FileContentChecksum.Empty, Ct);
        }

        Assert.Equal("new version", File.ReadAllText(In("plain.txt")));
        Assert.Equal(acl, Run("getfacl", "--omit-header", "--absolute-names", In("plain.txt")).Output);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(In("plain.txt")));
    }

    /// <summary>Whether the user the tests' ACLs name (65534) is given nothing by the file's ACL, if it has one.</summary>
    private static bool NamedUserCannotRead(string path) =>
        Run("getfacl", "--omit-header", "--absolute-names", path).Output.Split('\n').FirstOrDefault(l => l.StartsWith("user:65534:", StringComparison.Ordinal)) is not { } named
        || named.Contains("#effective:---", StringComparison.Ordinal) || named.StartsWith("user:65534:---", StringComparison.Ordinal);

    private static (int Code, string Output) Run(string program, params string[] arguments)
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            using var process = System.Diagnostics.Process.Start(start)!;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();

            return (process.ExitCode, output);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return (-1, string.Empty);
        }
    }

    [Theory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute)]
    public async Task A_new_version_replaces_the_file_keeps_its_permissions_and_puts_the_old_one_in_the_Trash(UnixFileMode mode)
    {
        WriteText(In("notes.txt"), "old");
        File.SetUnixFileMode(In("notes.txt"), mode);
        var before = await _client.GetInfoAsync(FileAt(In("notes.txt")), Ct);

        NodeInfo<long> result;
        await using (var revision = await _client.CreateRevisionAsync(Known(before, In("notes.txt")), 11, SomeTime, ".~n.tmp", null!, null!, null, Ct))
        {
            await revision.WriteContentAsync(new MemoryStream("new version"u8.ToArray()), FileContentChecksum.Empty, Ct);
            Assert.Equal("old", File.ReadAllText(In("notes.txt")));
            result = await revision.FinishAsync(FileContentChecksum.Empty, Ct);
        }

        Assert.Equal("new version", File.ReadAllText(In("notes.txt")));
        Assert.Equal(SomeTime, File.GetLastWriteTimeUtc(In("notes.txt")));
        Assert.Equal(mode, File.GetUnixFileMode(In("notes.txt")));
        Assert.Equal(["notes.txt"], Directory.EnumerateFileSystemEntries(_root).Select(Path.GetFileName));
        Assert.Equal(TestFolder.IdOf(In("notes.txt")), result.Id);
        Assert.NotEqual(before.Id, result.Id);

        // The version replaced is in the Trash under its own name, recorded as coming from the file's place.
        Assert.Equal("old", File.ReadAllText(Path.Combine(_trash, "files", "notes.txt")));
        Assert.Equal(before.Id, TestFolder.IdOf(Path.Combine(_trash, "files", "notes.txt")));
        Assert.Contains($"Path={In("notes.txt")}\n", Uri.UnescapeDataString(File.ReadAllText(Path.Combine(_trash, "info", "notes.txt.trashinfo"))), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_version_is_not_put_in_place_when_the_old_one_cannot_go_to_the_Trash()
    {
        WriteText(In("notes.txt"), "old");
        var before = await _client.GetInfoAsync(FileAt(In("notes.txt")), Ct);

        // No usable Trash: where it should be, there is a file.
        WriteText(_trash, "not a folder");

        await using (var revision = await _client.CreateRevisionAsync(Known(before, In("notes.txt")), 6, SomeTime, ".~n.tmp", null!, null!, null, Ct))
        {
            await revision.WriteContentAsync(new MemoryStream("remote"u8.ToArray()), FileContentChecksum.Empty, Ct);
            await Assert.ThrowsAsync<FileSystemClientException<long>>(() => revision.FinishAsync(FileContentChecksum.Empty, Ct));
        }

        // Nothing destroyed, nothing left behind.
        Assert.Equal("old", File.ReadAllText(In("notes.txt")));
        Assert.Equal(before.Id, TestFolder.IdOf(In("notes.txt")));
        Assert.Equal(["notes.txt"], Directory.EnumerateFileSystemEntries(_root).Select(Path.GetFileName));
    }

    /// <summary>
    /// Public beta review of 7 December, second check: the download had the file's name, a program saved into it, and
    /// then the old version could not go to the Trash (a full disk). Putting the old version back removed the download
    /// with what was saved into it. Now what was saved is kept beside the file, whichever way it was saved.
    /// </summary>
    [Theory]
    [InlineData("nothing")]
    [InlineData("in place")]
    [InlineData("by rename")]
    public async Task A_save_made_while_a_new_version_had_the_files_name_survives_the_old_one_not_going_to_the_Trash(string save)
    {
        WriteText(In("notes.txt"), "old");
        var before = await _client.GetInfoAsync(FileAt(In("notes.txt")), Ct);
        var trash = new DesktopTrash(_trash)
        {
            BeforeMove = () =>
            {
                Assert.Equal("remote", File.ReadAllText(In("notes.txt")));
                if (save == "in place")
                {
                    WriteText(In("notes.txt"), "typed into the Drive's version");
                }
                else if (save == "by rename")
                {
                    WriteText(In("notes.txt.swp"), "saved by the editor");
                    File.Move(In("notes.txt.swp"), In("notes.txt"), overwrite: true);
                }

                throw new LinuxIoException(Libc.ENOSPC, "trash");
            },
        };
        var client = new LinuxFileSystemClient(new NoExtras(), new NoExtras(), new NoExtras(), trash, NullLoggerFactory.Instance, syncRootId: TestFolder.IdOf(_root), syncRootPath: _root);

        await using (var revision = await client.CreateRevisionAsync(Known(before, In("notes.txt")), 6, SomeTime, ".~n.tmp", null!, null!, null, Ct))
        {
            await revision.WriteContentAsync(new MemoryStream("remote"u8.ToArray()), FileContentChecksum.Empty, Ct);
            await Assert.ThrowsAsync<FileSystemClientException<long>>(() => revision.FinishAsync(FileContentChecksum.Empty, Ct));
        }

        var there = Directory.EnumerateFileSystemEntries(_root).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        switch (save)
        {
            case "nothing":
                // The download held only what the Drive has: it goes, and the file is as it was.
                Assert.Equal(["notes.txt"], there);
                Assert.Equal("old", File.ReadAllText(In("notes.txt")));
                Assert.Equal(before.Id, TestFolder.IdOf(In("notes.txt")));
                break;

            case "in place":
                Assert.Equal(["notes (kept by DA Drive).txt", "notes.txt"], there);
                Assert.Equal("old", File.ReadAllText(In("notes.txt")));
                Assert.Equal("typed into the Drive's version", File.ReadAllText(In("notes (kept by DA Drive).txt")));
                break;

            case "by rename":
                // The save keeps the name; the old version is kept beside it.
                Assert.Equal(["notes (kept by DA Drive).txt", "notes.txt"], there);
                Assert.Equal("saved by the editor", File.ReadAllText(In("notes.txt")));
                Assert.Equal("old", File.ReadAllText(In("notes (kept by DA Drive).txt")));
                break;
        }
    }

    [Fact]
    public async Task A_new_version_does_not_replace_a_file_that_was_edited_while_it_downloaded()
    {
        WriteText(In("notes.txt"), "old");
        var before = await _client.GetInfoAsync(FileAt(In("notes.txt")), Ct);

        await using (var revision = await _client.CreateRevisionAsync(Known(before, In("notes.txt")), 6, SomeTime, ".~n.tmp", null!, null!, null, Ct))
        {
            await revision.WriteContentAsync(new MemoryStream("remote"u8.ToArray()), FileContentChecksum.Empty, Ct);
            AppendText(In("notes.txt"), " plus what I just typed");

            await AssertFails(FileSystemErrorCode.MetadataMismatch, () => revision.FinishAsync(FileContentChecksum.Empty, Ct));
        }

        Assert.Equal("old plus what I just typed", File.ReadAllText(In("notes.txt")));
        Assert.Equal(["notes.txt"], Directory.EnumerateFileSystemEntries(_root).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Removing_a_file_needs_a_trusted_record_when_checksums_are_in_use()
    {
        var path = In("notes.txt");
        WriteText(path, "edit");
        var nothing = new NoExtras();
        var client = new LinuxFileSystemClient(nothing, nothing, nothing, new DesktopTrash(_trash), NullLoggerFactory.Instance, new RecordingWitness());
        var before = Known(await client.GetInfoAsync(FileAt(path), Ct), path);

        await AssertFails(FileSystemErrorCode.UnauthorizedAccess, () => client.DeleteAsync(before, Ct));

        Assert.Equal("edit", File.ReadAllText(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_version_leaves_a_same_size_same_time_edit_or_a_late_damage_hold_in_place(bool holdAtExchange)
    {
        var path = In("notes.txt");
        WriteText(path, "data");
        File.SetLastWriteTimeUtc(path, SomeTime);
        var original = TestFolder.IdOf(path);
        var watching = new WatchingState
        {
            // A hold arriving just as the download takes the file's name must roll the exchange back.
            FileHold = (id, name) => holdAtExchange && id == original && name == path && TestFolder.IdOf(path) != original ? "held" : null,
        };
        var nothing = new NoExtras();
        var client = new LinuxFileSystemClient(nothing, nothing, nothing, new DesktopTrash(_trash), NullLoggerFactory.Instance,
            new OriginalContent(original, SHA256.HashData("data"u8)), watchingState: watching);
        var before = Known(await client.GetInfoAsync(FileAt(path), Ct), path);

        await using (var revision = await client.CreateRevisionAsync(before, 6, SomeTime.AddHours(1), ".~n.tmp", null!, null!, null, Ct))
        {
            await revision.WriteContentAsync(new MemoryStream("remote"u8.ToArray()), FileContentChecksum.Empty, Ct);
            if (!holdAtExchange)
            {
                WriteText(path, "edit");
                File.SetLastWriteTimeUtc(path, SomeTime);
            }

            await AssertFails(FileSystemErrorCode.UnauthorizedAccess, () => revision.FinishAsync(FileContentChecksum.Empty, Ct));
        }

        Assert.Equal(original, TestFolder.IdOf(path));
        Assert.Equal(holdAtExchange ? "data" : "edit", File.ReadAllText(path));
        Assert.Equal(["notes.txt"], Directory.EnumerateFileSystemEntries(_root).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_new_version_does_not_replace_a_file_that_was_swapped_for_another_while_it_downloaded()
    {
        WriteText(In("notes.txt"), "old");
        var before = await _client.GetInfoAsync(FileAt(In("notes.txt")), Ct);

        await using (var revision = await _client.CreateRevisionAsync(Known(before, In("notes.txt")), 6, SomeTime, ".~n.tmp", null!, null!, null, Ct))
        {
            await revision.WriteContentAsync(new MemoryStream("remote"u8.ToArray()), FileContentChecksum.Empty, Ct);

            // An editor saving by "write a new file, rename it over the old one".
            WriteText(In("notes.txt.swp"), "saved by the editor");
            File.Move(In("notes.txt.swp"), In("notes.txt"), overwrite: true);

            var error = await Assert.ThrowsAsync<FileSystemClientException<long>>(() => revision.FinishAsync(FileContentChecksum.Empty, Ct));
            Assert.Contains(error.ErrorCode, new[] { FileSystemErrorCode.IdentityMismatch, FileSystemErrorCode.MetadataMismatch });
        }

        Assert.Equal("saved by the editor", File.ReadAllText(In("notes.txt")));
        Assert.Equal(["notes.txt"], Directory.EnumerateFileSystemEntries(_root).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_new_version_is_refused_at_once_when_the_file_is_not_as_the_engine_last_saw_it()
    {
        WriteText(In("notes.txt"), "old");
        var before = await _client.GetInfoAsync(FileAt(In("notes.txt")), Ct);
        AppendText(In("notes.txt"), "!");

        await AssertFails(
            FileSystemErrorCode.MetadataMismatch,
            () => _client.CreateRevisionAsync(Known(before, In("notes.txt")), 6, SomeTime, ".~n.tmp", null!, null!, null, Ct));

        Assert.Equal(["notes.txt"], Directory.EnumerateFileSystemEntries(_root).Select(Path.GetFileName));
    }

    [Fact]
    public async Task When_the_engine_asks_for_a_backup_the_old_file_is_kept_under_the_backup_name()
    {
        WriteText(In("notes.txt"), "local edits");
        var before = await _client.GetInfoAsync(FileAt(In("notes.txt")), Ct);

        await using (var revision = await _client.CreateRevisionAsync(Known(before, In("notes.txt")), 6, SomeTime, ".~n.tmp", null!, null!, null, Ct))
        {
            revision.BackupInfo = FileAt(In("notes (backup).txt")).WithName("notes (backup).txt");
            await revision.WriteContentAsync(new MemoryStream("remote"u8.ToArray()), FileContentChecksum.Empty, Ct);
            await revision.FinishAsync(FileContentChecksum.Empty, Ct);
        }

        Assert.Equal("remote", File.ReadAllText(In("notes.txt")));
        Assert.Equal("local edits", File.ReadAllText(In("notes (backup).txt")));
        Assert.Equal(before.Id, TestFolder.IdOf(In("notes (backup).txt")));
        Assert.Equal(2, Directory.EnumerateFileSystemEntries(_root).Count());
    }

    [Fact]
    public async Task A_file_opened_for_upload_is_read_from_the_same_file_and_notices_changes()
    {
        var content = RandomNumberGenerator.GetBytes(200_000);
        WriteBytes(In("up.bin"), content);
        var info = Known(await _client.GetInfoAsync(FileAt(In("up.bin")), Ct), In("up.bin"));

        using var revision = await _client.OpenFileForReadingAsync(info, Ct);

        Assert.Equal(content.Length, revision.Size);
        await revision.CheckReadabilityAsync(Ct);
        Assert.Equal(SHA1.HashData(content), (await revision.GetContentChecksumAsync(Ct)).Sha1!.Value.ToArray());

        // Renamed away and another file put in its place: the open file is still the one being uploaded.
        File.Move(In("up.bin"), In("moved.bin"));
        WriteText(In("up.bin"), "impostor");

        var copy = new MemoryStream();
        await revision.CopyContentToAsync(copy, Ct);
        Assert.Equal(content, copy.ToArray());

        Assert.True(revision.TryGetFileHasChanged(out var changed));
        Assert.False(changed);

        AppendText(In("moved.bin"), "more");
        Assert.True(revision.TryGetFileHasChanged(out changed));
        Assert.True(changed);
    }

    [Fact]
    public async Task The_content_of_every_file_read_for_upload_or_written_from_a_download_is_witnessed()
    {
        var witness = new RecordingWitness();
        var client = new LinuxFileSystemClient(new NoExtras(), new NoExtras(), new NoExtras(), new DesktopTrash(_trash), NullLoggerFactory.Instance, witness);

        // Read for upload.
        var up = RandomNumberGenerator.GetBytes(150_000);
        WriteBytes(In("up.bin"), up);
        File.SetLastWriteTimeUtc(In("up.bin"), SomeTime);
        using (var revision = await client.OpenFileForReadingAsync(Known(await client.GetInfoAsync(FileAt(In("up.bin")), Ct), In("up.bin")), Ct))
        {
            Assert.Equal(SHA1.HashData(up), (await revision.GetContentChecksumAsync(Ct)).Sha1!.Value.ToArray());
            await revision.CopyContentToAsync(Stream.Null, Ct);
            Assert.Empty(witness.Seen);
            revision.OnTransferCompleted();
        }

        // Written from a download: recorded under the file's final ID, with the time it was given.
        var down = RandomNumberGenerator.GetBytes(170_000);
        await using (var revision = await client.CreateFileAsync(FileAt(In("down.bin")).WithName("down.bin").WithLastWriteTimeUtc(SomeTime), ".~down.tmp", null!, null!, null, Ct))
        {
            await revision.WriteContentAsync(new MemoryStream(down), FileContentChecksum.Empty, Ct);
            await revision.FinishAsync(new FileContentChecksum { Sha1 = SHA1.HashData(down), Sha1Verified = true }, Ct);
        }

        Assert.Equal(
            [
                (TestFolder.IdOf(In("up.bin")), (long)up.Length, SomeTime, Convert.ToHexString(SHA256.HashData(up)), Convert.ToHexString(SHA1.HashData(up))),
                (TestFolder.IdOf(In("down.bin")), (long)down.Length, SomeTime, Convert.ToHexString(SHA256.HashData(down)), Convert.ToHexString(SHA1.HashData(down))),
            ],
            witness.Seen);
    }

    [Fact]
    public async Task Nothing_is_witnessed_for_a_file_that_changed_while_read_or_a_download_that_failed()
    {
        var witness = new RecordingWitness();
        var client = new LinuxFileSystemClient(new NoExtras(), new NoExtras(), new NoExtras(), new DesktopTrash(_trash), NullLoggerFactory.Instance, witness);

        WriteBytes(In("busy.bin"), RandomNumberGenerator.GetBytes(50_000));
        using (var revision = await client.OpenFileForReadingAsync(Known(await client.GetInfoAsync(FileAt(In("busy.bin")), Ct), In("busy.bin")), Ct))
        {
            AppendText(In("busy.bin"), "written meanwhile");
            await revision.GetContentChecksumAsync(Ct);
        }

        await using (var revision = await client.CreateFileAsync(FileAt(In("doc.pdf")).WithName("doc.pdf"), ".~doc.tmp", null!, null!, null, Ct))
        {
            await revision.WriteContentAsync(new MemoryStream("corrupted"u8.ToArray()), FileContentChecksum.Empty, Ct);
            await AssertFails(FileSystemErrorCode.IntegrityFailure, () => revision.FinishAsync(new FileContentChecksum { Sha1 = SHA1.HashData("expected"u8), Sha1Verified = true }, Ct));
        }

        Assert.Empty(witness.Seen);
    }

    [Fact]
    public async Task Opening_for_upload_fails_when_the_file_is_not_what_the_engine_expects()
    {
        WriteText(In("a.txt"), "content");
        Directory.CreateDirectory(In("folder"));
        File.CreateSymbolicLink(In("link"), In("a.txt"));
        Mkfifo(In("pipe"));
        var info = Known(await _client.GetInfoAsync(FileAt(In("a.txt")), Ct), In("a.txt"));

        await AssertFails(FileSystemErrorCode.MetadataMismatch, () => _client.OpenFileForReadingAsync(info.Copy().WithSize(3), Ct));
        await AssertFails(FileSystemErrorCode.MetadataMismatch, () => _client.OpenFileForReadingAsync(info.Copy().WithLastWriteTimeUtc(SomeTime), Ct));
        await AssertFails(FileSystemErrorCode.IdentityMismatch, () => _client.OpenFileForReadingAsync(info.Copy().WithId(info.Id + 1), Ct));
        await AssertFails(FileSystemErrorCode.MetadataMismatch, () => _client.OpenFileForReadingAsync(FileAt(In("folder")), Ct));
        await AssertFails(FileSystemErrorCode.PathNotFound, () => _client.OpenFileForReadingAsync(FileAt(In("link")), Ct));
        await AssertFails(FileSystemErrorCode.MetadataMismatch, () => _client.OpenFileForReadingAsync(FileAt(In("pipe")), Ct));
        await AssertFails(FileSystemErrorCode.PathNotFound, () => _client.OpenFileForReadingAsync(FileAt(In("missing")), Ct));
    }

    [Fact]
    public async Task Renaming_and_moving_keep_the_file_and_never_replace_another()
    {
        WriteText(In("a.txt"), "a");
        WriteText(In("b.txt"), "b");
        Directory.CreateDirectory(In("sub"));
        var a = Known(await _client.GetInfoAsync(FileAt(In("a.txt")), Ct), In("a.txt"));

        await AssertFails(FileSystemErrorCode.DuplicateName, () => _client.MoveAsync(a, NodeInfo<long>.File().WithName("b.txt"), Ct));
        Assert.Equal("b", File.ReadAllText(In("b.txt")));

        await _client.MoveAsync(a, NodeInfo<long>.File().WithName("c.txt"), Ct);
        Assert.Equal(a.Id, TestFolder.IdOf(In("c.txt")));

        var c = Known(await _client.GetInfoAsync(FileAt(In("c.txt")), Ct), In("c.txt"));
        await _client.MoveAsync(c, FileAt(In("sub", "d.txt")).WithName("d.txt").WithParentId(TestFolder.IdOf(In("sub"))), Ct);
        Assert.Equal(a.Id, TestFolder.IdOf(In("sub", "d.txt")));
        Assert.False(File.Exists(In("c.txt")));

        var sub = Known(await _client.GetInfoAsync(Folder(In("sub")), Ct), In("sub")).WithLastWriteTimeUtc(DateTime.MinValue);
        await _client.MoveAsync(sub, NodeInfo<long>.Directory().WithName("renamed"), Ct);
        Assert.True(File.Exists(In("renamed", "d.txt")));
    }

    [Fact]
    public async Task Moving_fails_when_the_file_changed_or_is_another_file()
    {
        WriteText(In("a.txt"), "a");
        var a = Known(await _client.GetInfoAsync(FileAt(In("a.txt")), Ct), In("a.txt"));

        await AssertFails(FileSystemErrorCode.IdentityMismatch, () => _client.MoveAsync(a.Copy().WithId(a.Id + 1), NodeInfo<long>.File().WithName("x"), Ct));
        await AssertFails(FileSystemErrorCode.MetadataMismatch, () => _client.MoveAsync(a.Copy().WithSize(99), NodeInfo<long>.File().WithName("x"), Ct));
        await AssertFails(FileSystemErrorCode.MetadataMismatch, () => _client.MoveAsync(a.Copy().WithAttributes(FileAttributes.Directory), NodeInfo<long>.Directory().WithName("x"), Ct));

        Assert.Equal(["a.txt"], Directory.EnumerateFileSystemEntries(_root).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Removing_moves_to_the_trash_with_a_record_of_where_it_was()
    {
        const string name = "report 100% é.txt";
        WriteText(In(name), "first");
        await _client.DeleteAsync(Known(await _client.GetInfoAsync(FileAt(In(name)), Ct), In(name)), Ct);

        WriteText(In(name), "second");
        await _client.DeleteAsync(Known(await _client.GetInfoAsync(FileAt(In(name)), Ct), In(name)), Ct);

        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
        Assert.Equal("first", File.ReadAllText(Path.Combine(_trash, "files", name)));
        Assert.Equal("second", File.ReadAllText(Path.Combine(_trash, "files", "report 100% é.2.txt")));

        var record = File.ReadAllLines(Path.Combine(_trash, "info", name + ".trashinfo"));
        Assert.Equal("[Trash Info]", record[0]);
        Assert.Equal("Path=" + Uri.EscapeDataString(In(name)).Replace("%2F", "/"), record[1]);
        Assert.Matches(@"^DeletionDate=\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d$", record[2]);
        Assert.True(File.Exists(Path.Combine(_trash, "info", "report 100% é.2.txt.trashinfo")));
    }

    [Fact]
    public async Task Removing_a_folder_moves_all_of_it_to_the_trash()
    {
        Directory.CreateDirectory(In("album", "inner"));
        WriteText(In("album", "inner", "p.jpg"), "x");
        var album = Known(await _client.GetInfoAsync(Folder(In("album")), Ct), In("album")).WithLastWriteTimeUtc(DateTime.MinValue);

        await _client.DeleteAsync(album, Ct);

        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
        Assert.Equal("x", File.ReadAllText(Path.Combine(_trash, "files", "album", "inner", "p.jpg")));
    }

    /// <summary>
    /// Third review, S45: a file removed on the Drive was checked here, then moved to the Trash by its name. A program
    /// that saved over it in between (a new file renamed over the old) had the new file go to the Trash. What was moved
    /// is now looked at, and what is not the file checked is put back.
    /// </summary>
    [Fact]
    public async Task A_file_saved_over_while_it_goes_to_the_Trash_is_put_back()
    {
        WriteText(In("Notes.odt"), "as the engine knows it");
        var trash = new DesktopTrash(_trash);
        var nothing = new NoExtras();
        var client = new LinuxFileSystemClient(nothing, nothing, nothing, trash, NullLoggerFactory.Instance, syncRootId: TestFolder.IdOf(_root), syncRootPath: _root);
        var known = Known(await client.GetInfoAsync(FileAt(In("Notes.odt")), Ct), In("Notes.odt"));

        trash.BeforeMove = () =>
        {
            trash.BeforeMove = null;
            WriteText(In(".Notes.odt.saving"), "saved just now");
            File.Move(In(".Notes.odt.saving"), In("Notes.odt"), overwrite: true);
        };

        var refused = await Assert.ThrowsAsync<FileSystemClientException<long>>(() => client.DeleteAsync(known, Ct));
        Assert.Equal(FileSystemErrorCode.IdentityMismatch, refused.ErrorCode);
        Assert.Equal("saved just now", File.ReadAllText(In("Notes.odt")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_trash, "files")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_trash, "info")));
    }

    /// <summary>
    /// Fifth review, D10: a document's placeholder whose time alone changed is seen with the time it was given, and has
    /// it again; one that holds anything else, or was never a placeholder, is left as it is.
    /// </summary>
    [Fact]
    public async Task A_placeholder_whose_time_alone_changed_has_its_time_put_back()
    {
        var info = FileAt(In("Plan.protondoc")).WithName("Plan.protondoc").WithLastWriteTimeUtc(SomeTime).WithSize(0);
        await using (var revision = await _client.CreateFileAsync(info, ".~p.tmp", null!, null!, null, Ct))
        {
            await revision.WriteContentAsync(new MemoryStream(), FileContentChecksum.Empty, Ct);
            await revision.FinishAsync(FileContentChecksum.Empty, Ct);
        }

        Assert.Equal(DocumentPlaceholders.Note, File.ReadAllText(In("Plan.protondoc")));
        Assert.Equal(SomeTime, File.GetLastWriteTimeUtc(In("Plan.protondoc")));

        File.SetLastWriteTimeUtc(In("Plan.protondoc"), SomeTime.AddDays(3));
        Assert.Equal(SomeTime, (await _client.GetInfoAsync(FileAt(In("Plan.protondoc")), Ct)).LastWriteTimeUtc);
        Assert.Equal(SomeTime, File.GetLastWriteTimeUtc(In("Plan.protondoc")));

        // A copy of it, which carries no mark, and the file itself once it holds something else: left as they are.
        CopyFile(In("Plan.protondoc"), In("Copy.protondoc"));
        File.SetLastWriteTimeUtc(In("Copy.protondoc"), SomeTime.AddDays(4));
        Assert.Equal(SomeTime.AddDays(4), (await _client.GetInfoAsync(FileAt(In("Copy.protondoc")), Ct)).LastWriteTimeUtc);

        File.SetUnixFileMode(In("Plan.protondoc"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        WriteText(In("Plan.protondoc"), DocumentPlaceholders.Note.ToUpperInvariant());
        var edited = File.GetLastWriteTimeUtc(In("Plan.protondoc"));
        Assert.Equal(edited, (await _client.GetInfoAsync(FileAt(In("Plan.protondoc")), Ct)).LastWriteTimeUtc);
    }

    /// <summary>
    /// Review of 2026-12-05: once the watcher has passed a new file on, its own count no longer has it, while a layer
    /// between it and the engine (late adoption) may still hold it back. What that layer says it holds in the folder
    /// keeps the folder, asked about by the folder's path.
    /// </summary>
    [Fact]
    public async Task A_folder_removed_on_the_Drive_stays_while_a_layer_above_the_watcher_still_holds_a_change_in_it()
    {
        Directory.CreateDirectory(In("Projects", "a"));
        WriteText(In("Projects", "a", "new.odt"), "passed on by the watcher, not yet to the engine");
        var watching = new WatchingState();
        watching.Watching(() => false);
        var asked = new List<string?>();
        var holding = true;
        watching.AlsoHeldBy(path =>
        {
            asked.Add(path);
            return holding;
        });
        var nothing = new NoExtras();
        var client = new LinuxFileSystemClient(nothing, nothing, nothing, new DesktopTrash(_trash), NullLoggerFactory.Instance, syncRootId: TestFolder.IdOf(_root), syncRootPath: _root, watchingState: watching);
        var projects = Known(await client.GetInfoAsync(Folder(In("Projects")), Ct), In("Projects"));

        var refused = await Assert.ThrowsAsync<FileSystemClientException<long>>(() => client.DeleteAsync(projects, Ct));
        Assert.Contains(WatchingState.NewFileRefusal, refused.Message, StringComparison.Ordinal);
        Assert.Equal([In("Projects")], asked);
        Assert.True(File.Exists(In("Projects", "a", "new.odt")));

        holding = false;
        await client.DeleteAsync(projects, Ct);
        Assert.False(Directory.Exists(In("Projects")));
    }

    /// <summary>
    /// Third review, S42: while changes here are not noticed (watching failed), or a new file is still held back, what
    /// the engine was never told of would go to the Trash with a folder removed on the Drive. Such a removal waits; a
    /// file's does not (its own size and time are checked).
    /// </summary>
    [Fact]
    public async Task A_folder_removed_on_the_Drive_stays_while_changes_here_are_not_noticed()
    {
        Directory.CreateDirectory(In("Projects", "a", "b"));
        WriteText(In("Projects", "a", "b", "new.odt"), "never seen by the engine");
        WriteText(In("loose.txt"), "x");
        var watching = new WatchingState();
        var nothing = new NoExtras();
        var client = new LinuxFileSystemClient(nothing, nothing, nothing, new DesktopTrash(_trash), NullLoggerFactory.Instance, syncRootId: TestFolder.IdOf(_root), syncRootPath: _root, watchingState: watching);
        var projects = Known(await client.GetInfoAsync(Folder(In("Projects")), Ct), In("Projects"));

        var refused = await Assert.ThrowsAsync<FileSystemClientException<long>>(() => client.DeleteAsync(projects, Ct));
        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, refused.ErrorCode);
        Assert.Contains(WatchingState.NotWatchingRefusal, refused.Message, StringComparison.Ordinal);

        var newFileHeld = true;
        watching.Watching(() => newFileHeld);
        refused = await Assert.ThrowsAsync<FileSystemClientException<long>>(() => client.DeleteAsync(projects, Ct));
        Assert.Contains(WatchingState.NewFileRefusal, refused.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(In("Projects", "a", "b", "new.odt")));

        // A file goes as before, whatever the watcher's state.
        watching.NotWatching();
        await client.DeleteAsync(Known(await client.GetInfoAsync(FileAt(In("loose.txt")), Ct), In("loose.txt")), Ct);
        Assert.False(File.Exists(In("loose.txt")));

        newFileHeld = false;
        watching.Watching(() => newFileHeld);
        await client.DeleteAsync(projects, Ct);
        Assert.False(Directory.Exists(In("Projects")));
        Assert.True(File.Exists(Path.Combine(_trash, "files", "Projects", "a", "b", "new.odt")));
    }

    /// <summary>
    /// A folder removed from the Drive goes to the Trash whole, and the Trash is emptied one day: what was never on the
    /// Drive must not go along unseen. The folder stays until that is moved out, and then goes as usual.
    /// </summary>
    [Theory]
    [InlineData("link")]
    [InlineData("pipe")]
    [InlineData("office lock file")]
    [InlineData("partial download")]
    [InlineData("name that is not text")]
    public async Task A_folder_holding_something_never_synced_is_left_where_it_is(string what)
    {
        Directory.CreateDirectory(In("album", "inner"));
        WriteText(In("album", "inner", "p.jpg"), "x");
        var inner = In("album", "inner");
        Action moveOut = what switch
        {
            "link" => Made(File.CreateSymbolicLink(Path.Combine(inner, "elsewhere"), "/etc").FullName),
            "pipe" => Made(Mkfifo(Path.Combine(inner, "pipe"))),
            "office lock file" => Made(Written(Path.Combine(inner, ".~lock.Report.odt#"))),
            "partial download" => Made(Written(Path.Combine(inner, "film.mkv.part"))),
            _ => MadeNamedInBytes(inner, "\\377x"),
        };
        var album = Known(await _client.GetInfoAsync(Folder(In("album")), Ct), In("album")).WithLastWriteTimeUtc(DateTime.MinValue);

        var refused = await Assert.ThrowsAsync<FileSystemClientException<long>>(() => _client.DeleteAsync(album, Ct));
        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, refused.ErrorCode);
        Assert.Contains(NeverSynced.Refusal, refused.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(In("album", "inner", "p.jpg")));
        Assert.False(Directory.Exists(Path.Combine(_trash, "files")) && Directory.EnumerateFileSystemEntries(Path.Combine(_trash, "files")).Any());

        moveOut();
        await _client.DeleteAsync(album, Ct);
        Assert.False(Directory.Exists(In("album")));
        Assert.Equal("x", File.ReadAllText(Path.Combine(_trash, "files", "album", "inner", "p.jpg")));

        static Action Made(string path) => () => File.Delete(path);

        static string Written(string path)
        {
            WriteText(path, "x");

            return path;
        }

        // A name that is not valid UTF-8 cannot be written as a .NET string; the shell writes (and removes) the bytes.
        static Action MadeNamedInBytes(string folder, string printfBytes)
        {
            Shell($"touch \"$1/$(printf '{printfBytes}')\"", folder);

            return () => Shell($"rm \"$1/$(printf '{printfBytes}')\"", folder);
        }
    }

    [Fact]
    public async Task Removing_fails_and_leaves_the_file_when_it_changed_since_the_engine_saw_it()
    {
        WriteText(In("a.txt"), "seen");
        var seen = Known(await _client.GetInfoAsync(FileAt(In("a.txt")), Ct), In("a.txt"));
        WriteText(In("a.txt"), "edited after");

        await AssertFails(FileSystemErrorCode.MetadataMismatch, () => _client.DeleteAsync(seen, Ct));
        await AssertFails(FileSystemErrorCode.MetadataMismatch, () => _client.DeletePermanentlyAsync(seen, Ct));

        Assert.Equal("edited after", File.ReadAllText(In("a.txt")));
        Assert.False(Directory.Exists(Path.Combine(_trash, "files")) && Directory.EnumerateFileSystemEntries(Path.Combine(_trash, "files")).Any());
    }

    [Fact]
    public async Task Permanent_removal_takes_a_file_or_an_empty_folder_but_never_a_folder_with_content()
    {
        WriteText(In("a.txt"), "x");
        Directory.CreateDirectory(In("empty"));
        Directory.CreateDirectory(In("full"));
        WriteText(In("full", "keep.txt"), "x");

        await _client.DeletePermanentlyAsync(Known(await _client.GetInfoAsync(FileAt(In("a.txt")), Ct), In("a.txt")), Ct);
        await _client.DeletePermanentlyAsync(Folder(In("empty")), Ct);
        await Assert.ThrowsAsync<FileSystemClientException<long>>(() => _client.DeletePermanentlyAsync(Folder(In("full")), Ct));

        Assert.Equal(["full"], Directory.EnumerateFileSystemEntries(_root).Select(Path.GetFileName));
        Assert.True(File.Exists(In("full", "keep.txt")));
    }

    [Fact]
    public async Task Paths_with_dot_segments_are_refused()
    {
        Directory.CreateDirectory(In("a"));
        WriteText(_folder.Combine("secret.txt"), "x");

        await AssertFails(FileSystemErrorCode.InvalidName, () => _client.GetInfoAsync(FileAt(_root + "/a/../../secret.txt"), Ct));
        await AssertFails(FileSystemErrorCode.InvalidName, () => _client.OpenFileForReadingAsync(FileAt(_root + "/a/../../secret.txt"), Ct));
        await AssertFails(
            FileSystemErrorCode.InvalidName,
            async () => await _client.EnumerateAsync(Folder(_root + "/a/../.."), Ct).ToListAsync(Ct));
    }

    private static NodeInfo<long> FileAt(string path) => NodeInfo<long>.File().WithPath(path);

    private static NodeInfo<long> Folder(string path) => NodeInfo<long>.Directory().WithPath(path);

    /// <summary>What the engine passes for something it has seen before: everything it was told, plus the path.</summary>
    private static NodeInfo<long> Known(NodeInfo<long> seen, string path) => seen.Copy().WithPath(path);

    private static async Task AssertFails(FileSystemErrorCode expected, Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<FileSystemClientException<long>>(action);
        Assert.Equal(expected, error.ErrorCode);
    }

    private static string Mkfifo(string path)
    {
        using var process = Programs.Start("mkfifo", [path]);
        process.WaitForExit(5000);
        Assert.Equal(0, process.ExitCode);

        return path;
    }

    /// <summary>Runs a bash command with one argument ($1), and waits a few seconds for it to succeed.</summary>
    private static void Shell(string command, string argument)
    {
        using var process = Programs.Start("bash", ["-c", command, "_", argument]);
        Assert.True(process.WaitForExit(5000));
        Assert.Equal(0, process.ExitCode);
    }

    private string In(params string[] parts) => Path.Combine([_root, .. parts]);

    // The file client leaves alone a file a program has open for writing (see Writers). A program another test starts
    // in this process holds, for an instant, every file this process has open: one written here meanwhile would be open
    // for writing when the client looks, a moment after it was closed. So files are written as Programs says, holding
    // its gate, which every start of a program holds too.
    private static void WriteText(string path, string text)
    {
        lock (Programs.Gate)
        {
            File.WriteAllText(path, text);
        }
    }

    private static void WriteBytes(string path, byte[] bytes)
    {
        lock (Programs.Gate)
        {
            File.WriteAllBytes(path, bytes);
        }
    }

    private static void AppendText(string path, string text)
    {
        lock (Programs.Gate)
        {
            File.AppendAllText(path, text);
        }
    }

    private static void CopyFile(string from, string to)
    {
        lock (Programs.Gate)
        {
            File.Copy(from, to);
        }
    }

    private sealed class NoExtras : IThumbnailGenerator, IFileMetadataGenerator, IPhotoTagsGenerator
    {
        public Task<ReadOnlyMemory<byte>?> TryGenerateThumbnailAsync(string filePath, int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken)
            => Task.FromResult<ReadOnlyMemory<byte>?>(null);

        public Task<FileMetadata?> GetMetadataAsync(string filePath) => Task.FromResult<FileMetadata?>(null);

        public Task<IReadOnlySet<PhotoTag>> GetPhotoTagsAsync(string filePath, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlySet<PhotoTag>>(new HashSet<PhotoTag>());
    }

    private sealed class OriginalContent(long id, byte[] hash) : IContentWitness
    {
        public void Saw(long fileId, long size, DateTime lastWriteTimeUtc, ContentHashes hashes) { }

        public (byte[] Sha256, DateTime SeenUtc)? SyncedRecord(long fileId, long size, DateTime lastWriteTimeUtc) =>
            fileId == id ? (hash, DateTime.UnixEpoch) : null;
    }

    private sealed class RecordingWitness : IContentWitness
    {
        public List<(long Id, long Size, DateTime Time, string Sha256, string Sha1)> Seen { get; } = [];

        public void Saw(long fileId, long size, DateTime lastWriteTimeUtc, ContentHashes hashes) =>
            Seen.Add((fileId, size, lastWriteTimeUtc, Convert.ToHexString(hashes.Sha256), Convert.ToHexString(hashes.Sha1)));
    }
}
