// SPDX-License-Identifier: GPL-3.0-or-later

using System.Reflection;
using DADrive.Core.Encrypted;
using DADrive.Encryption;
using DADrive.Sync.Linux.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Extensions;
using Proton.Drive.Shared.IO;
using Proton.Drive.Shared.Repository;

namespace DADrive.Core.Tests;

/// <summary>
/// The guard that keeps a plain sync folder out of an encrypted folder found inside it, on its own: what it shows the
/// engine, what it refuses, and what it remembers. <c>EncryptedFolderTests</c> has it under the real engine.
/// </summary>
public sealed class EncryptedFolderGuardTests : IDisposable
{
    private readonly TestFolder _folder = new();
    private readonly Scripted _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task Forgetting_one_folder_syncs_its_items_as_plain_and_survives_restart()
    {
        var state = _folder.Combine("found.json");
        using var guard = new EncryptedFolderGuard(state, NullLogger.Instance);
        var client = guard.Wrap(new Factory(_drive)).CreateClient(default);
        _drive.Children["private"] = [File("header", "private", FolderHeader.FileName), Folder("sub", "private", "sub")];
        _drive.Children["sub"] = [File("note", "sub", "note.txt")];
        _drive.Children["other"] = [File("header2", "other", FolderHeader.FileName)];
        Assert.All(await ListAsync(client, "private"), file => Assert.True(file.IsHeld));
        Assert.All(await ListAsync(client, "other"), file => Assert.True(file.IsHeld));
        await guard.ForgetAsync("private", Ct);
        using var restarted = new EncryptedFolderGuard(state, NullLogger.Instance);
        client = restarted.Wrap(new Factory(_drive)).CreateClient(default);
        Assert.Equal(["other"], restarted.Found);
        Assert.All(await ListAsync(client, "private"), file => Assert.False(file.IsHeld));
        Assert.False(Assert.Single(await ListAsync(client, "sub")).IsHeld);
        await client.CreateDirectoryAsync(Folder(null, "sub", "ordinary"), Ct);
        Assert.True(Assert.Single(await ListAsync(client, "other")).IsHeld);
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task Forgetting_a_folder_releases_only_what_was_in_it_then_and_what_this_computer_makes_there()
    {
        // Found by the review of rc.10: everything that came into a forgotten folder later was released with it, an
        // encrypted folder made or moved there included, and its scrambled content came down while what was put in it
        // went up unencrypted.
        var state = _folder.Combine("found.json");
        using var guard = new EncryptedFolderGuard(state, NullLogger.Instance);
        var client = guard.Wrap(new Factory(_drive)).CreateClient(default);
        _drive.Children["private"] = [File("header", "private", FolderHeader.FileName), Folder("sub", "private", "sub")];
        _drive.Children["sub"] = [File("note", "sub", "note.txt")];
        await ListAsync(client, "private");
        await guard.ForgetAsync("private", Ct);

        // What was there, and what this computer makes there, is released; a header goes only into the forgotten folder.
        await client.CreateDirectoryAsync(Folder("mine", "sub", "mine"), Ct);
        _drive.Children["mine"] = [Folder("mine-sub", "mine", "kA3x0kA3x0")];
        Assert.False(Assert.Single(await ListAsync(client, "mine")).IsHeld);
        var extras = new NoExtras();
        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, (await Assert.ThrowsAsync<FileSystemClientException<string>>(() =>
            client.CreateFileAsync(File(null, "sub", FolderHeader.FileName).WithSize(3), null, extras, extras, null, Ct))).ErrorCode);

        // An encrypted folder that comes into it later is one, as anywhere else.
        _drive.Children["private"] = [.. _drive.Children["private"], Folder("late", "private", "Late")];
        _drive.Children["late"] = [File("late-header", "late", FolderHeader.FileName), File("secret", "late", "kA3x0")];
        await ListAsync(client, "private");
        Assert.All(await ListAsync(client, "late"), item => Assert.True(item.IsHeld));
        Assert.Contains("late", guard.Found);

        // So is a released folder that a header turns up in.
        _drive.Children["sub"] = [.. _drive.Children["sub"], File("sub-header", "sub", FolderHeader.FileName)];
        Assert.All(await ListAsync(client, "sub"), item => Assert.True(item.IsHeld));
        Assert.Contains("sub", guard.Found);
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_folder_holding_a_header_is_shown_held_with_all_in_it_and_nothing_goes_in_or_out_or_away()
    {
        var guard = new EncryptedFolderGuard(_folder.Combine("found.json"), NullLogger.Instance);
        var client = guard.Wrap(new Factory(_drive)).CreateClient(default);
        var found = 0;
        guard.Changed += (_, _) => found++;

        // The header comes last in the listing: nothing before it may have gone to the engine as a file to download.
        _drive.Children["root"] = [Folder("private", "root", "Private"), Folder("docs", "root", "Documents")];
        _drive.Children["private"] = [File("one", "private", "kA3x0"), Folder("sub", "private", "p9Zq"), File("header", "private", FolderHeader.FileName)];
        _drive.Children["docs"] = [File("a", "docs", "a.txt"), Folder(".dadrive-encrypted-folder", "docs", FolderHeader.FileName)];

        Assert.All(await ListAsync(client, "root"), item => Assert.False(item.IsHeld));
        var inside = await ListAsync(client, "private");
        Assert.Equal(["header", "one", "sub"], inside.Select(i => i.Id).Order());
        Assert.All(inside, item => Assert.True(item.IsHeld && item.Name.Length == 0));
        Assert.Equal(["private"], guard.Found);
        Assert.Equal(1, found);

        // A folder called like the header is no header, and a folder without one is listed as it is.
        Assert.Equal([FolderHeader.FileName, "a.txt"], (await ListAsync(client, "docs")).Select(i => i.Name).Order(StringComparer.Ordinal));

        // From then on the folder itself comes up held where its parent is listed, and is not answered for.
        Assert.Equal([("docs", false), ("private", true)], (await ListAsync(client, "root")).Select(i => (i.Id!, i.IsHeld)).Order());
        Assert.Equal(FileSystemErrorCode.IntegrityFailure, (await Assert.ThrowsAsync<FileSystemClientException<string>>(() => client.GetInfoAsync(Folder("private", "root", "Private"), Ct))).ErrorCode);
        Assert.Equal(FileSystemErrorCode.IntegrityFailure, (await Assert.ThrowsAsync<FileSystemClientException<string>>(() => client.GetInfoAsync(File("one", "private", "kA3x0"), Ct))).ErrorCode);

        // Nothing is made in it, moved into it, read out of it, or renamed, moved or removed: the folder and what is in it.
        var into = File(null, "private", "new.txt").WithSize(3);
        var extras = new NoExtras();
        Task[] refused =
        [
            client.CreateDirectoryAsync(Folder(null, "private", "New"), Ct),
            client.CreateFileAsync(into, null, extras, extras, null, Ct),
            client.CreateRevisionAsync(File("one", "private", "kA3x0"), 3, default, null, extras, extras, null, Ct),
            client.OpenFileForReadingAsync(File("one", "private", "kA3x0"), Ct),
            client.MoveAsync(File("a", "docs", "a.txt"), File("a", "private", "a.txt"), Ct),
            client.MoveAsync([File("a", "docs", "a.txt")], Folder("private", "root", "Private"), Ct),
            client.MoveAsync(File("one", "private", "kA3x0"), File("one", "docs", "kA3x0"), Ct),
            client.MoveAsync(Folder("private", "root", "Private"), Folder("private", "root", "Renamed"), Ct),
            client.MoveAsync(Folder("private", "root", "Private"), Folder("private", "docs", "Private"), Ct),
            client.DeleteAsync(Folder("private", "root", "Private"), Ct),
            client.DeletePermanentlyAsync(Folder("private", "root", "Private"), Ct),
            client.DeleteAsync(File("one", "private", "kA3x0"), Ct),
            client.DeleteRevisionAsync(File("one", "private", "kA3x0"), Ct),
        ];
        foreach (var call in refused)
        {
            Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, (await Assert.ThrowsAsync<FileSystemClientException<string>>(() => call)).ErrorCode);
        }

        Assert.Empty(_drive.Calls);

        // A header never goes up from a plain folder, as a new file or by a rename; a folder of that name may.
        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, (await Assert.ThrowsAsync<FileSystemClientException<string>>(() => client.CreateFileAsync(File(null, "docs", FolderHeader.FileName).WithSize(3), null, extras, extras, null, Ct))).ErrorCode);
        Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, (await Assert.ThrowsAsync<FileSystemClientException<string>>(() => client.MoveAsync(File("a", "docs", "a.txt"), File("a", "docs", FolderHeader.FileName), Ct))).ErrorCode);
        Assert.Empty(_drive.Calls);
        await client.CreateDirectoryAsync(Folder(null, "docs", FolderHeader.FileName), Ct);
        await client.MoveAsync(File("a", "docs", "a.txt"), File("a", "docs", "b.txt"), Ct);
        await client.DeleteAsync(File("a", "docs", "b.txt"), Ct);
        Assert.Equal(["CreateDirectoryAsync", "MoveAsync", "DeleteAsync"], _drive.Calls);

        // Remembered with the sync folder's state: another start has it without any listing.
        var later = new EncryptedFolderGuard(_folder.Combine("found.json"), NullLogger.Instance);
        Assert.Equal(["private"], later.Found);
        await Assert.ThrowsAsync<FileSystemClientException<string>>(() => later.Wrap(new Factory(_drive)).CreateClient(default).CreateDirectoryAsync(Folder(null, "private", "New"), Ct));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task What_is_below_an_encrypted_folder_at_any_depth_is_guarded_though_the_engine_knew_it_before_the_header_was_seen()
    {
        var guard = new EncryptedFolderGuard(_folder.Combine("found.json"), NullLogger.Instance);
        var client = guard.Wrap(new Factory(_drive)).CreateClient(default);
        var feed = new Feed();
        var gated = guard.Wrap(feed).CreateClientForVolume("volume", null!, TimeSpan.FromSeconds(1));
        var passed = new PassedOn();
        gated.LogEntriesReceived += passed.Take;

        // A folder synced as a plain one, three levels deep, before any header was there.
        _drive.Children["root"] = [Folder("shared", "root", "Shared")];
        _drive.Children["shared"] = [Folder("sub", "shared", "Sub"), File("x", "shared", "x.txt")];
        _drive.Children["sub"] = [Folder("deeper", "sub", "Deeper"), File("y", "sub", "y.txt")];
        _drive.Children["deeper"] = [File("z", "deeper", "z.txt")];
        Assert.All(await ListAsync(client, "shared"), item => Assert.False(item.IsHeld));
        Assert.All(await ListAsync(client, "sub"), item => Assert.False(item.IsHeld));
        Assert.Empty(guard.Found);

        // The header comes (the feed tells of it). The engine never lists "sub" or "deeper" again; what concerns them
        // names only their own parent. They are guarded all the same.
        feed.Raise(new EventLogEntry<string>(EventLogChangeType.Created) { Id = "header", ParentId = "shared", Name = FolderHeader.FileName });
        await guard.ReadyAsync(Ct);
        Assert.Empty(await passed.AfterAsync());
        Assert.Equal(["shared"], guard.Found);

        var extras = new NoExtras();
        Task[] refused =
        [
            client.CreateFileAsync(File(null, "sub", "new.txt").WithSize(3), null, extras, extras, null, Ct),
            client.CreateFileAsync(File(null, "deeper", "new.txt").WithSize(3), null, extras, extras, null, Ct),
            client.CreateDirectoryAsync(Folder(null, "deeper", "New"), Ct),
            client.CreateRevisionAsync(File("z", "deeper", "z.txt"), 3, default, null, extras, extras, null, Ct),
            client.OpenFileForReadingAsync(File("y", "sub", "y.txt"), Ct),
            client.DeleteAsync(File("y", "sub", "y.txt"), Ct),
            client.DeleteAsync(File("z", "deeper", "z.txt"), Ct),
            client.DeleteAsync(Folder("deeper", "sub", "Deeper"), Ct),
            client.MoveAsync(File("z", "deeper", "z.txt"), File("z", "root", "z.txt"), Ct),
            client.MoveAsync(Folder("sub", "shared", "Sub"), Folder("sub", "root", "Sub"), Ct),
        ];
        foreach (var call in refused)
        {
            Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, (await Assert.ThrowsAsync<FileSystemClientException<string>>(() => call)).ErrorCode);
        }

        Assert.Empty(_drive.Calls);
        Assert.All(await ListAsync(client, "sub"), item => Assert.True(item.IsHeld));
        Assert.All(await ListAsync(client, "deeper"), item => Assert.True(item.IsHeld));

        // What the feed says of items at any depth is dropped; a folder made there later, and what is put in it, too.
        feed.Raise(
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "new in sub", ParentId = "sub", Name = "kA3x0" },
            new EventLogEntry<string>(EventLogChangeType.Changed) { Id = "z", ParentId = "deeper", Name = "z.txt" },
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "made later", ParentId = "deeper", Name = "p9Zq", Attributes = FileAttributes.Directory },
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "in it", ParentId = "made later", Name = "q7Lm" },
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "elsewhere", ParentId = "root", Name = "plain.txt" });
        await guard.ReadyAsync(Ct);
        Assert.Equal(["elsewhere"], await passed.AfterAsync());
        await Assert.ThrowsAsync<FileSystemClientException<string>>(() => client.CreateFileAsync(File(null, "made later", "new.txt").WithSize(3), null, extras, extras, null, Ct));

        // All of it is remembered: another start has it without reading anything.
        var later = new EncryptedFolderGuard(_folder.Combine("found.json"), NullLogger.Instance, "root", engineHasState: true);
        var laterClient = later.Wrap(new Factory(new Scripted())).CreateClient(default);
        foreach (var parent in new[] { "shared", "sub", "deeper", "made later" })
        {
            await Assert.ThrowsAsync<FileSystemClientException<string>>(() => laterClient.CreateFileAsync(File(null, parent, "new.txt").WithSize(3), null, extras, extras, null, Ct));
        }
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_record_that_could_not_be_saved_does_not_leave_the_one_before_to_be_trusted_at_the_next_start()
    {
        // A first start: the record is written, with nothing in it.
        var file = _folder.Combine("found.json");
        var guard = new EncryptedFolderGuard(file, NullLogger.Instance, "root", engineHasState: false);
        var client = guard.Wrap(new Factory(_drive)).CreateClient(default);
        await guard.ReadyAsync(Ct);
        Assert.True(System.IO.File.Exists(file));

        // An encrypted folder is found (another computer made one inside this sync folder), and the record cannot be
        // written: the disk is full, here stood in for by something in the way of the file it is written through.
        Directory.CreateDirectory(file + ".new");
        _drive.Children["root"] = [Folder("private", "root", "Private")];
        _drive.Children["private"] = [File("header", "private", FolderHeader.FileName), File("one", "private", "kA3x0")];
        await ListAsync(client, "root");
        await ListAsync(client, "private");
        Assert.Equal(["private"], guard.Found);

        // The record from before is gone: it said "no encrypted folder here", and would have been believed.
        Assert.False(System.IO.File.Exists(file));

        // The next start, with the engine's own state there, reads the folders again before anything is passed on, and
        // finds the encrypted folder.
        Directory.Delete(file + ".new");
        var later = new EncryptedFolderGuard(file, NullLogger.Instance, "root", engineHasState: true);
        later.Wrap(new Factory(_drive)).CreateClient(default);
        await later.ReadyAsync(Ct);
        Assert.Equal(["private"], later.Found);
        Assert.True(System.IO.File.Exists(file));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task With_its_record_lost_the_guard_reads_the_sync_folder_again_before_anything_is_passed_on()
    {
        _drive.Children["root"] = [Folder("docs", "root", "Documents"), Folder("private", "root", "Private")];
        _drive.Children["docs"] = [File("a", "docs", "a.txt"), Folder("nested", "docs", "Nested")];
        _drive.Children["nested"] = [Folder("moved here", "nested", "Moved here")];
        _drive.Children["moved here"] = [File("header 2", "moved here", FolderHeader.FileName), Folder("inner", "moved here", "kA3x0")];
        _drive.Children["private"] = [File("header", "private", FolderHeader.FileName), Folder("sub", "private", "p9Zq")];
        var extras = new NoExtras();

        // The record gone or unreadable, with the engine's own state there: the engine will not list the folders
        // again, so nothing may be taken to be plain until the guard has read them itself.
        foreach (var damage in new[] { "missing", "broken" })
        {
            var file = _folder.Combine(damage + ".json");
            if (damage == "broken")
            {
                await System.IO.File.WriteAllTextAsync(file, "{ not json", Ct);
            }

            var release = new TaskCompletionSource();
            var slow = new Scripted { Children = _drive.Children, Before = release.Task };
            var guard = new EncryptedFolderGuard(file, NullLogger.Instance, "root", engineHasState: true);
            var client = guard.Wrap(new Factory(slow)).CreateClient(default);
            var feed = new Feed();
            var gated = guard.Wrap(feed).CreateClientForVolume("volume", null!, TimeSpan.FromSeconds(1));
            var passed = new PassedOn();
            gated.LogEntriesReceived += passed.Take;

            // While the Drive has not answered: an upload into what will turn out to be an encrypted folder waits, and
            // so does everything the feed says.
            var upload = client.CreateFileAsync(File(null, "sub", "new.txt").WithSize(3), null, extras, extras, null, Ct);
            var plain = client.CreateDirectoryAsync(Folder(null, "docs", "New"), Ct);
            feed.Raise(
                new EventLogEntry<string>(EventLogChangeType.Created) { Id = "new in inner", ParentId = "inner", Name = "q7Lm" },
                new EventLogEntry<string>(EventLogChangeType.Created) { Id = "b", ParentId = "docs", Name = "b.txt" });
            await Task.Delay(300, Ct);
            Assert.False(upload.IsCompleted || plain.IsCompleted);
            Assert.Empty(passed.Now);
            Assert.Empty(slow.Calls);

            release.SetResult();
            await guard.ReadyAsync(Ct);
            Assert.Equal(["moved here", "private"], guard.Found.Order());
            Assert.Equal(FileSystemErrorCode.UnauthorizedAccess, (await Assert.ThrowsAsync<FileSystemClientException<string>>(() => upload)).ErrorCode);
            await plain;
            Assert.Equal(["CreateDirectoryAsync"], slow.Calls);
            Assert.Equal(["b"], await passed.AfterAsync());
        }

        // A sync folder's first start has no record yet and nothing to lose: it reads nothing, and writes its record.
        var first = new EncryptedFolderGuard(_folder.Combine("first.json"), NullLogger.Instance, "root", engineHasState: false);
        await first.ReadyAsync(Ct);
        Assert.True(System.IO.File.Exists(_folder.Combine("first.json")));
    }

    [Fact]
    public async Task A_header_the_feed_tells_of_elsewhere_on_the_Drive_is_none_of_this_sync_folders_business_and_many_found_at_once_are_all_kept()
    {
        // The sync folder is "Documents"; the feed is the whole Drive's.
        _drive.Children["docs"] = [.. Enumerable.Range(0, 20).Select(i => Folder($"f{i}", "docs", $"Folder {i}"))];
        for (var i = 0; i < 20; i++)
        {
            _drive.Children[$"f{i}"] = [File($"h{i}", $"f{i}", FolderHeader.FileName)];
        }

        _drive.Parents["private"] = "top";
        _drive.Parents["top"] = null;
        _drive.Parents["f3"] = "docs";
        var guard = new EncryptedFolderGuard(_folder.Combine("found.json"), NullLogger.Instance, "docs");
        var client = guard.Wrap(new Factory(_drive)).CreateClient(default);
        var said = 0;
        guard.Changed += (_, _) => Interlocked.Increment(ref said);
        var feed = new Feed();
        guard.Wrap(feed).CreateClientForVolume("volume", null!, TimeSpan.FromSeconds(1)).LogEntriesReceived += (_, _) => { };

        // An encrypted folder made at the top of the Drive, beside the sync folder: not found "inside" it, and not said.
        feed.Raise(new EventLogEntry<string>(EventLogChangeType.Created) { Id = "header", ParentId = "private", Name = FolderHeader.FileName });
        await guard.ReadyAsync(Ct);
        Assert.Empty(guard.Found);
        Assert.Equal(0, said);

        // One the feed tells of that is in the sync folder is.
        feed.Raise(new EventLogEntry<string>(EventLogChangeType.Created) { Id = "h3", ParentId = "f3", Name = FolderHeader.FileName });
        await guard.ReadyAsync(Ct);
        Assert.Equal(["f3"], guard.Found);
        Assert.Equal(1, said);

        // Twenty found at once (a first pass over a Drive with many): each is in the record, none lost to another's write.
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => ListAsync(client, $"f{i}"), Ct)));
        Assert.Equal(20, guard.Found.Count);
        var later = new EncryptedFolderGuard(_folder.Combine("found.json"), NullLogger.Instance, "docs", engineHasState: true);
        Assert.Equal(20, later.Found.Count);
    }

    [Fact]
    public async Task Folders_made_in_an_encrypted_folder_elsewhere_on_the_Drive_are_asked_about_once_not_each()
    {
        // The sync folder is "Documents". An encrypted folder of this computer's is at the top of the Drive, beside it,
        // and a tree of folders is copied into it: each has a name that opens with a key here, and the feed (which is
        // the whole Drive's) tells this sync folder of every one of them.
        _drive.Parents["private"] = "top";
        _drive.Parents["top"] = null;
        _drive.Parents["new 0"] = "private";
        var guard = new EncryptedFolderGuard(_folder.Combine("found.json"), NullLogger.Instance, "docs") { IsOwnName = name => name.StartsWith("enc ", StringComparison.Ordinal) };
        guard.Wrap(new Factory(_drive)).CreateClient(default);
        var feed = new Feed();
        var passed = new PassedOn();
        guard.Wrap(feed).CreateClientForVolume("volume", null!, TimeSpan.FromSeconds(1)).LogEntriesReceived += passed.Take;

        // The first one: the Drive is asked where it is, folder by folder up to the top. Not in this sync folder.
        feed.Raise(new EventLogEntry<string>(EventLogChangeType.Created) { Id = "new 0", ParentId = "private", Name = "enc 0", Attributes = FileAttributes.Directory });
        await guard.ReadyAsync(Ct);
        Assert.Equal(["new 0", "private", "top"], _drive.AskedAbout);
        Assert.Empty(guard.Found);

        // The rest of the tree, in the encrypted folder and in folders made in it a moment ago: nothing is asked of the
        // Drive for any of them, and nothing of this sync folder's is held up meanwhile.
        for (var i = 1; i <= 300; i++)
        {
            feed.Raise(new EventLogEntry<string>(EventLogChangeType.Created) { Id = $"new {i}", ParentId = i % 3 == 0 ? "private" : $"new {i - 1}", Name = $"enc {i}", Attributes = FileAttributes.Directory });
            Assert.True(guard.ReadyAsync(Ct).IsCompleted, $"held up by folder {i}");
        }

        Assert.Equal(3, _drive.AskedAbout.Count);
        Assert.Empty(guard.Found);

        // What the feed says of this sync folder's own goes through as ever.
        feed.Raise(new EventLogEntry<string>(EventLogChangeType.Created) { Id = "b", ParentId = "docs", Name = "b.txt" });
        Assert.Contains("b", passed.Now);

        // And a folder of that kind made inside this sync folder is still found, and held.
        _drive.Parents["planted"] = "docs";
        feed.Raise(new EventLogEntry<string>(EventLogChangeType.Created) { Id = "planted", ParentId = "docs", Name = "enc planted", Attributes = FileAttributes.Directory });
        await guard.ReadyAsync(Ct);
        Assert.Equal(["planted"], guard.Found);
    }

    /// <summary>
    /// Seen live (2026-12-05): a folder made in a folder of an encrypted folder that the plain sync folder had never heard
    /// of. Asked about, it was found elsewhere, but the folder it is in was not remembered as elsewhere with it; judged
    /// again, it was taken for moved and asked about again, and again, a few hundred times a minute, while everything
    /// the feed said after it waited: the plain sync folder took no change from the Drive until DA Drive was restarted.
    /// </summary>
    [Fact]
    public async Task A_folder_made_below_a_folder_of_an_encrypted_folder_never_heard_of_is_asked_about_once_and_the_feed_goes_on()
    {
        _drive.Parents["private"] = "top";
        _drive.Parents["top"] = null;
        _drive.Parents["new 0"] = "private";
        _drive.Parents["older"] = "private";
        _drive.Parents["inside"] = "older";
        using var guard = new EncryptedFolderGuard(_folder.Combine("found.json"), NullLogger.Instance, "docs") { IsOwnName = name => name.StartsWith("enc ", StringComparison.Ordinal) };
        guard.Wrap(new Factory(_drive)).CreateClient(default);
        var feed = new Feed();
        var passed = new List<string?>();
        guard.Wrap(feed).CreateClientForVolume("volume", null!, TimeSpan.FromSeconds(1)).LogEntriesReceived += (_, e) =>
        {
            lock (passed)
            {
                passed.AddRange(e.Entries.Select(entry => entry.Id));
            }
        };

        // Up to the top once: the encrypted folder and the top of the Drive are known to be elsewhere from then on.
        feed.Raise(new EventLogEntry<string>(EventLogChangeType.Created) { Id = "new 0", ParentId = "private", Name = "enc 0", Attributes = FileAttributes.Directory });
        await guard.ReadyAsync(Ct);
        Assert.Equal(["new 0", "private", "top"], Asked());

        // A folder made in "older", a folder of the encrypted folder this sync folder never heard of; in the same batch, a
        // change of this sync folder's own.
        lock (_drive.AskedAbout)
        {
            _drive.AskedAbout.Clear();
        }

        feed.Raise(
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "inside", ParentId = "older", Name = "enc inside", Attributes = FileAttributes.Directory },
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "b", ParentId = "docs", Name = "b.txt" });
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!Passed("b"))
        {
            Assert.True(DateTime.UtcNow < deadline, $"the feed did not go on; the Drive was asked about {Asked().Count} folders meanwhile");
            await Task.Delay(20, Ct);
        }

        await guard.ReadyAsync(Ct);
        Assert.Equal(["inside", "older"], Asked());
        Assert.Empty(guard.Found);

        // And the next folder made there is not asked about at all: "older" is known to be elsewhere now.
        feed.Raise(new EventLogEntry<string>(EventLogChangeType.Created) { Id = "inside 2", ParentId = "older", Name = "enc inside 2", Attributes = FileAttributes.Directory });
        Assert.True(guard.ReadyAsync(Ct).IsCompleted);
        Assert.Equal(["inside", "older"], Asked());

        List<string> Asked()
        {
            lock (_drive.AskedAbout)
            {
                return [.. _drive.AskedAbout];
            }
        }

        bool Passed(string id)
        {
            lock (passed)
            {
                return passed.Contains(id);
            }
        }
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task The_feed_says_nothing_of_an_encrypted_folder_or_of_what_is_in_it()
    {
        var guard = new EncryptedFolderGuard(null, NullLogger.Instance);
        guard.Wrap(new Factory(_drive)).CreateClient(default);
        var feed = new Feed();
        var gated = guard.Wrap(feed).CreateClientForVolume("volume", null!, TimeSpan.FromSeconds(1));
        var passed = new PassedOn();
        gated.LogEntriesReceived += passed.Take;

        // One batch: a new folder, items in it, and its header last. All of it is dropped, the folder's own entry too.
        feed.Raise(
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "private", ParentId = "root", Name = "Private", Attributes = FileAttributes.Directory },
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "one", ParentId = "private", Name = "kA3x0" },
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "docs", ParentId = "root", Name = "Documents", Attributes = FileAttributes.Directory },
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "a", ParentId = "docs", Name = "a.txt" },
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "header", ParentId = "private", Name = FolderHeader.FileName });

        // Kept back while what is below the folder is read from the Drive, then passed on without what concerns it.
        await guard.ReadyAsync(Ct);
        Assert.Equal(["docs", "a"], await passed.AfterAsync());
        Assert.Equal(["private"], guard.Found);

        // Later: more in it, its removal, a change to the folder itself. And what does not mark a folder: a folder called
        // like the header, and a header's removal.
        feed.Raise(
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "two", ParentId = "private", Name = "p9Zq" },
            new EventLogEntry<string>(EventLogChangeType.Deleted) { Id = "one", ParentId = "private" },
            new EventLogEntry<string>(EventLogChangeType.Moved) { Id = "private", ParentId = "docs", Name = "Private", Attributes = FileAttributes.Directory },
            new EventLogEntry<string>(EventLogChangeType.Deleted) { Id = "private", ParentId = "root" },
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "named", ParentId = "docs", Name = FolderHeader.FileName, Attributes = FileAttributes.Directory },
            new EventLogEntry<string>(EventLogChangeType.Deleted) { Id = "gone", ParentId = "docs", Name = FolderHeader.FileName },
            new EventLogEntry<string>(EventLogChangeType.Changed) { Id = "a", ParentId = "docs", Name = "a.txt" });
        Assert.Equal(["named", "gone", "a"], await passed.AfterAsync());
        Assert.Equal(["private"], guard.Found);
    }

    private static NodeInfo<string> File(string? id, string parent, string name) =>
        NodeInfo<string>.File().WithId(id).WithParentId(parent).WithName(name);

    private static NodeInfo<string> Folder(string? id, string parent, string name) =>
        NodeInfo<string>.Directory().WithId(id).WithParentId(parent).WithName(name);

    private static async Task<List<NodeInfo<string>>> ListAsync(IFileSystemClient<string> client, string folder)
    {
        var listed = new List<NodeInfo<string>>();
        await foreach (var child in client.EnumerateAsync(NodeInfo<string>.Directory().WithId(folder), Ct))
        {
            listed.Add(child);
        }

        return listed;
    }

    private sealed class NoExtras : IThumbnailProvider, IFileMetadataProvider
    {
        public DateTime CreationTimeUtc => default;

        public DateTime LastWriteTimeUtc => default;

        public Task<ReadOnlyMemory<byte>?> TryGetThumbnailAsync(int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);

        public Task<FileMetadata?> GetMetadataAsync() => Task.FromResult<FileMetadata?>(null);

        public Task<IReadOnlySet<Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos.PhotoTag>> GetPhotoTagsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlySet<Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos.PhotoTag>>(new HashSet<Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos.PhotoTag>());
    }

    /// <summary>The Drive's listings as the test sets them; every change asked of it is noted, and none is expected to fail.</summary>
    private sealed class Scripted() : FileSystemClientDecoratorBase<string>(DispatchProxy.Create<IFileSystemClient<string>, NotScripted>())
    {
        public Dictionary<string, List<NodeInfo<string>>> Children { get; init; } = [];

        /// <summary>The folder each folder is in, for those the test says it of (null: at the top of the Drive).</summary>
        public Dictionary<string, string?> Parents { get; } = [];

        public List<string> Calls { get; } = [];

        /// <summary>Nothing is answered before this completes: a Drive that takes its time.</summary>
        public Task Before { get; init; } = Task.CompletedTask;

        /// <summary>The folders the Drive was asked about, one by one.</summary>
        public List<string> AskedAbout { get; } = [];

        public override async Task<NodeInfo<string>> GetInfoAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            await Before.WaitAsync(cancellationToken);
            lock (AskedAbout)
            {
                AskedAbout.Add(info.Id!);
            }

            return NodeInfo<string>.Directory().WithId(info.Id).WithParentId(Parents.GetValueOrDefault(info.Id!));
        }

        public override async IAsyncEnumerable<NodeInfo<string>> EnumerateAsync(NodeInfo<string> info, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Before.WaitAsync(cancellationToken);
            await Task.Yield();
            foreach (var child in Children.GetValueOrDefault(info.Id!) ?? [])
            {
                yield return child.Copy();
            }
        }

        public override Task<NodeInfo<string>> CreateDirectoryAsync(NodeInfo<string> info, CancellationToken cancellationToken) => Noted(info, nameof(CreateDirectoryAsync));

        public override Task MoveAsync(NodeInfo<string> info, NodeInfo<string> destinationInfo, CancellationToken cancellationToken) => Noted(info, nameof(MoveAsync));

        public override Task DeleteAsync(NodeInfo<string> info, CancellationToken cancellationToken) => Noted(info, nameof(DeleteAsync));

        private Task<NodeInfo<string>> Noted(NodeInfo<string> info, string call)
        {
            Calls.Add(call);

            return Task.FromResult(info);
        }
    }

    private sealed class Factory(IFileSystemClient<string> client) : IRemoteFileSystemClientFactory
    {
        public IFileSystemClient<string> CreateClient(FileSystemClientParameters parameters) => client;
    }

    /// <summary>
    /// What a guarded feed passed on. A batch kept back while folders are read is passed on by whichever thread ends the
    /// reading, a moment after the guard says it is ready: a test waits for the batch itself. (Looked at right after
    /// "ready", the list was still empty once on a busy lab machine.)
    /// </summary>
    private sealed class PassedOn
    {
        private readonly List<string?> _ids = [];
        private readonly SemaphoreSlim _batches = new(0);

        /// <summary>What has been passed on and not been taken by <see cref="AfterAsync"/> yet, without waiting.</summary>
        public List<string?> Now
        {
            get
            {
                lock (_ids)
                {
                    return [.. _ids];
                }
            }
        }

        public void Take(object? sender, EventLogEntriesReceivedEventArgs<string> e)
        {
            lock (_ids)
            {
                _ids.AddRange(e.Entries.Select(entry => entry.Id));
            }

            _batches.Release();
        }

        /// <summary>Everything passed on since the last time, once one more batch has been.</summary>
        public async Task<List<string?>> AfterAsync()
        {
            Assert.True(await _batches.WaitAsync(TimeSpan.FromSeconds(30), Ct), "a batch from the feed was not passed on");
            lock (_ids)
            {
                List<string?> all = [.. _ids];
                _ids.Clear();

                return all;
            }
        }
    }

    private sealed class Feed : IRemoteEventLogClientFactory, IEventLogClient<string>
    {
        public event EventHandler<EventLogEntriesReceivedEventArgs<string>>? LogEntriesReceived;

        public IEventLogClient<string> CreateClientForShare(string shareId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) => this;

        public IEventLogClient<string> CreateClientForVolume(string volumeId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) => this;

        public void Enable()
        {
        }

        public void Disable()
        {
        }

        public Task GetEventsAsync() => Task.CompletedTask;

        public void Raise(params EventLogEntry<string>[] entries) =>
            LogEntriesReceived?.Invoke(this, new EventLogEntriesReceivedEventArgs<string>(entries));
    }

    /// <summary>Anything the tests do not script is not expected to be asked: a call that gets here was not refused.</summary>
    private class NotScripted : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new NotSupportedException(targetMethod?.Name);
    }
}
