// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core.Tests;

/// <summary>Reads the Drive's trash through the service as the app does: started, then fetched in pages until done.</summary>
internal static class TrashListing
{
    /// <summary>Where an item in the trash was, as the app asks when the item is selected: the path of the folder it was in.</summary>
    public static async Task<string> PlaceAsync(DADriveService service, DriveItemInfo item, CancellationToken cancellationToken) =>
        string.Join('/', (await service.DrivePathAsync(item.ParentId, cancellationToken)).Folders.Select(f => f.Name));

    public static async Task<IReadOnlyList<DriveItemInfo>> ReadAsync(DADriveService service, CancellationToken cancellationToken)
    {
        var listing = service.StartTrashListing();
        var items = new List<DriveItemInfo>();
        while (true)
        {
            var page = service.ListingPage(listing, items.Count);
            items.AddRange(page.Items);
            if (page.Done)
            {
                Assert.Null(page.Problem);

                return items;
            }

            if (page.Items.Count == 0)
            {
                await Task.Delay(20, cancellationToken);
            }
        }
    }
}

/// <summary>
/// The Drive's trash on the Drive page: what is in it and where each item was, putting an item back, and deleting for
/// good, which only ever takes what a look at the trash has shown.
/// </summary>
public sealed class DriveTrashTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Checks_before_moves_and_deletions_never_accept_a_partial_path(bool throughTrash)
    {
        var client = new EncryptionLayerTests.Drive();
        var browser = new ProtonDriveBrowser(_ => Task.FromResult<IFileSystemClient<string>>(client));
        Task<IReadOnlyList<string>> ReadAsync(string id) =>
            throughTrash ? browser.AncestryThroughTrashAsync(id, Ct) : browser.AncestryAsync(id, Ct);

        client.Info["root"] = NodeInfo<string>.Directory().WithId("root");
        var parent = "root";
        for (var i = 1; i <= 256; i++)
        {
            var id = $"folder-{i}";
            client.Info[id] = NodeInfo<string>.Directory().WithId(id).WithParentId(parent);
            parent = id;
        }

        Assert.Equal("root", (await ReadAsync("folder-255"))[^1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync("folder-256"));
        client.Info["root"] = client.Info["root"].WithParentId("folder-1");
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync("folder-1"));
    }

    private async Task<(DADriveService Service, string Local, string Remote)> SyncedAsync(params string[] files)
    {
        var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        foreach (var file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(local, file))!);
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, file), "content of " + file);
        }

        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        return (service, local, remote);
    }

    /// <summary>How many times Proton was asked about the account (which is where how much is used comes from).</summary>
    private int UserRequests() => _drive.Proton.Requests.Count(r => r.Uri.AbsolutePath == "/core/v4/users");

    private static async Task<DriveItemInfo> OnDriveAsync(DADriveService service, string folderId, params string[] path)
    {
        DriveItemInfo? found = null;
        foreach (var name in path)
        {
            found = (await service.ListDriveAsync(folderId, Ct)).Single(i => i.Name == name);
            folderId = found.Id;
        }

        return found!;
    }

    [Fact]
    public async Task What_went_to_the_trash_is_listed_with_where_it_was_and_put_back_it_is_synced_again_without_a_copy()
    {
        var (service, local, remote) = await SyncedAsync("a.txt", "Papers/b.txt", "Papers/Old/c.txt", "Papers/Old/d.txt");
        await using var _ = service;
        Assert.Empty(await TrashListing.ReadAsync(service, Ct));

        // One removed on this computer (sync moves it to the Drive's trash), one moved there on the Drive page, and a
        // folder with what is in it.
        File.Delete(Path.Combine(local, "a.txt"));
        var b = await OnDriveAsync(service, remote, "Papers", "b.txt");
        await service.TrashDriveItemAsync(b.Id, Ct);
        var old = await OnDriveAsync(service, remote, "Papers", "Old");
        await service.TrashDriveItemAsync(old.Id, Ct);
        await _drive.WaitUntilAsync(
            async () => (await TrashListing.ReadAsync(service, Ct)).Count == 3 && !File.Exists(Path.Combine(local, "Papers", "b.txt")) && !Directory.Exists(Path.Combine(local, "Papers", "Old")),
            "the three in the Drive's trash, and gone from this computer");

        // Each with its name, what it is, how large and when it went. What is in the folder is not listed. Where each
        // was is asked for the one that is looked at, by the folder it was in.
        var trash = (await TrashListing.ReadAsync(service, Ct)).OrderBy(i => i.Name, StringComparer.Ordinal).ToList();
        Assert.Equal(["Old", "a.txt", "b.txt"], trash.Select(i => i.Name));
        Assert.Equal([true, false, false], trash.Select(i => i.IsFolder));
        Assert.Equal([null, "content of a.txt".Length, "content of Papers/b.txt".Length], trash.Select(i => i.Size));
        Assert.Equal(["My files/Sync/Papers", "My files/Sync", "My files/Sync/Papers"], await Task.WhenAll(trash.Select(i => TrashListing.PlaceAsync(service, i, Ct))));
        Assert.All(trash, i => Assert.InRange(i.TrashedUtc!.Value, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(1)));
        Assert.All(trash, i => Assert.False(i.Held));

        // Put back, the file is where it was on the Drive and comes back to this computer; so does the folder, whole.
        var restored = await service.RestoreFromTrashAsync([b.Id], Ct);
        Assert.Equal((1, 0), (restored.Done, restored.Failed.Count));
        await _drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "Papers", "b.txt")), "b.txt back on this computer");
        Assert.Equal("content of Papers/b.txt", await File.ReadAllTextAsync(Path.Combine(local, "Papers", "b.txt"), Ct));
        Assert.Equal(1, (await service.RestoreFromTrashAsync([old.Id], Ct)).Done);
        await _drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "Papers", "Old", "c.txt")) && File.Exists(Path.Combine(local, "Papers", "Old", "d.txt")), "the folder back, with what was in it");
        Assert.Equal(["a.txt"], (await TrashListing.ReadAsync(service, Ct)).Select(i => i.Name));

        // Something of the same name is there by now: the one in the trash stays there, and the answer says why.
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "a.txt"), "a new a.txt");
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "a.txt"), "the new a.txt on the Drive");
        var a = (await TrashListing.ReadAsync(service, Ct)).Single();
        var refused = await service.RestoreFromTrashAsync([a.Id], Ct);
        Assert.Equal(0, refused.Done);
        Assert.Contains("Something of the same name", Assert.Single(refused.Failed).Problem, StringComparison.Ordinal);
        Assert.Equal(["a.txt"], (await TrashListing.ReadAsync(service, Ct)).Select(i => i.Name));

        // And nothing was doubled on the way, here or on the Drive.
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date at the end");
        Assert.Equal("a new a.txt", await File.ReadAllTextAsync(Path.Combine(local, "a.txt"), Ct));
        Assert.DoesNotContain(Directory.EnumerateFileSystemEntries(local, "*", SearchOption.AllDirectories), p => p.Contains("(#", StringComparison.Ordinal));
        Assert.Equal(4, Directory.GetFiles(local, "*", SearchOption.AllDirectories).Length);
        Assert.Empty(_drive.Proton.Unexpected);
    }

    [Fact]
    public async Task Deleting_for_good_takes_only_what_the_trash_was_shown_to_hold_and_it_is_gone_from_the_Drive()
    {
        var (service, local, remote) = await SyncedAsync("keep.txt", "one.txt", "two.txt", "Gone/three.txt");
        await using var _ = service;
        var keep = await OnDriveAsync(service, remote, "keep.txt");
        var one = await OnDriveAsync(service, remote, "one.txt");
        var two = await OnDriveAsync(service, remote, "two.txt");
        var gone = await OnDriveAsync(service, remote, "Gone");
        var three = await OnDriveAsync(service, gone.Id, "three.txt");
        await service.TrashDriveItemAsync(one.Id, Ct);

        // Not shown in the trash yet: nothing is deleted on the word of the request alone, least of all a file in use.
        var notShown = await Assert.ThrowsAsync<ServiceException>(() => service.DeleteFromTrashAsync([one.Id], Ct));
        Assert.Contains("Open it again", notShown.Message, StringComparison.Ordinal);
        Assert.Equal(["one.txt"], (await TrashListing.ReadAsync(service, Ct)).Select(i => i.Name));
        await Assert.ThrowsAsync<ServiceException>(() => service.DeleteFromTrashAsync([keep.Id], Ct));
        await Assert.ThrowsAsync<ServiceException>(() => service.DeleteFromTrashAsync([one.Id, keep.Id], Ct));
        await Assert.ThrowsAsync<ServiceException>(() => service.DeleteFromTrashAsync([], Ct));
        await Assert.ThrowsAsync<ServiceException>(() => service.DeleteFromTrashAsync([.. Enumerable.Range(0, DADriveService.TrashActionMost + 1).Select(i => $"id-{i}")], Ct));
        Assert.Empty(_drive.Proton.Drive.DeletedForGood);

        // A server that lists a file in use as being in the trash: it is not shown there, so it cannot be chosen.
        _drive.Proton.Drive.SaidTrashed.Add(keep.Id);
        Assert.Equal(["one.txt"], (await TrashListing.ReadAsync(service, Ct)).Select(i => i.Name));
        await Assert.ThrowsAsync<ServiceException>(() => service.DeleteFromTrashAsync([keep.Id], Ct));
        _drive.Proton.Drive.SaidTrashed.Clear();

        // Shown, and deleted: gone from the Drive, and from the trash.
        // Proton counts what was deleted a little after saying it is deleted: asked at once, it says what it said
        // before. It is asked once more a while later, and the figure shown is then the new one.
        Assert.Equal(1234, service.GetState().Account.UsedBytes);
        service.StorageSettlesAfter = TimeSpan.FromMilliseconds(300);
        var askedBefore = UserRequests();
        _drive.Proton.UsedSpaceFirst.Enqueue(1234);
        _drive.Proton.UsedSpace = 1000;
        var deleted = await service.DeleteFromTrashAsync([one.Id], Ct);
        Assert.Equal((1, 0), (deleted.Done, deleted.Failed.Count));
        Assert.Equal([one.Id], _drive.Proton.Drive.DeletedForGood);
        Assert.Empty(await TrashListing.ReadAsync(service, Ct));
        await _drive.WaitUntilAsync(() => service.GetState().Account.UsedBytes == 1000, "the figure after the delete, once Proton has counted");
        Assert.Equal(askedBefore + 2, UserRequests());

        // Asked for twice (the button pressed again): the second is not taken as a new wish.
        await Assert.ThrowsAsync<ServiceException>(() => service.DeleteFromTrashAsync([one.Id], Ct));

        // The whole trash, as it was shown: a file and a folder, with what is in the folder.
        await service.TrashDriveItemAsync(two.Id, Ct);
        await service.TrashDriveItemAsync(gone.Id, Ct);
        var shown = await TrashListing.ReadAsync(service, Ct);
        Assert.Equal(2, shown.Count);
        Assert.Equal(2, (await service.DeleteFromTrashAsync([.. shown.Select(i => i.Id)], Ct)).Done);
        Assert.Equal(new[] { one.Id, two.Id, gone.Id, three.Id }.Order(), _drive.Proton.Drive.DeletedForGood.Order());
        Assert.Empty(await TrashListing.ReadAsync(service, Ct));

        // What was not in the trash is as it was, on the Drive and here.
        await _drive.WaitUntilAsync(
            () => Directory.GetFileSystemEntries(local).Length == 1,
            () => "only keep.txt left here; there is: " + string.Join(", ", Directory.EnumerateFileSystemEntries(local, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(local, p))));
        await _drive.WaitUntilAsync(
            () => service.GetState().Status == OverallStatus.UpToDate,
            () => "up to date at the end; the folder says: " + System.Text.Json.JsonSerializer.Serialize(service.GetState().Folders.Single()));
        Assert.Equal("content of keep.txt", await File.ReadAllTextAsync(Path.Combine(local, "keep.txt"), Ct));
        Assert.Equal(["keep.txt"], (await service.ListDriveAsync(remote, Ct)).Select(i => i.Name));
        Assert.Empty(_drive.Proton.Unexpected);
    }

    [Fact]
    public async Task An_older_listing_finishing_late_cannot_change_when_the_newer_one_saw_an_item_trashed()
    {
        await using var service = await _drive.StartServiceAsync();
        var scratch = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Scratch", Ct);
        await service.TrashDriveItemAsync(scratch, Ct);
        var node = _drive.Proton.Drive.Find(scratch)!;
        node.TrashTime = DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeSeconds();

        // Hold the first list of IDs before the item's details are read. Only the newer view is on screen.
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.Proton.HoldAnswer = request =>
            request.RequestUri!.AbsolutePath.EndsWith("/trash", StringComparison.Ordinal) && waiting.TrySetResult() ? release.Task : null;
        try
        {
            var older = TrashListing.ReadAsync(service, Ct);
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            var shown = Assert.Single(await TrashListing.ReadAsync(service, Ct));
            node.TrashTime += 86400; // Put back and trashed again. Both times are old enough for deletion.
            release.TrySetResult();
            Assert.NotEqual(shown.TrashedUtc, Assert.Single(await older).TrashedUtc);

            var kept = await service.DeleteFromTrashAsync([scratch], Ct);
            Assert.Equal(0, kept.Done);
            Assert.Contains("changed since the trash was shown", Assert.Single(kept.Failed).Problem, StringComparison.Ordinal);
            Assert.Empty(_drive.Proton.Drive.DeletedForGood);
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
            release.TrySetResult();
        }
    }

    /// <summary>
    /// Public beta review of 7 December, second check: an empty folder was shown in the trash; from another computer it
    /// was put back, given a file, and trashed again; deleting it for good on the first look took the new file too.
    /// </summary>
    [Fact]
    public async Task An_item_put_back_and_trashed_again_since_it_was_shown_is_not_deleted_on_that_look()
    {
        var service = await _drive.StartServiceAsync();
        await using var _ = service;
        var scratch = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Scratch", Ct);
        await service.TrashDriveItemAsync(scratch, Ct);
        var shown = Assert.Single(await TrashListing.ReadAsync(service, Ct));
        Assert.Equal(scratch, shown.Id);

        // Another computer: back, a file into it, and to the trash again (a second later at least, as Proton counts).
        var other = await _drive.SignInAsync();
        await other.Browser.RestoreFromTrashAsync([scratch], Ct);
        var later = _drive.Folder.Combine("later.txt");
        await File.WriteAllTextAsync(later, "made after the look", Ct);
        await other.Browser.UploadAsync(later, scratch, null, Ct);
        var second = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await _drive.WaitUntilAsync(() => DateTimeOffset.UtcNow.ToUnixTimeSeconds() > second, "the next second");
        await other.Browser.TrashAsync(scratch, Ct);

        var kept = await service.DeleteFromTrashAsync([scratch], Ct);
        Assert.Equal(0, kept.Done);
        Assert.Contains("changed since the trash was shown", Assert.Single(kept.Failed).Problem, StringComparison.Ordinal);
        Assert.Empty(_drive.Proton.Drive.DeletedForGood);

        // Looked at again, it is the user's to delete.
        var again = Assert.Single(await TrashListing.ReadAsync(service, Ct));
        Assert.Equal(1, (await service.DeleteFromTrashAsync([again.Id], Ct)).Done);
        Assert.Equal(2, _drive.Proton.Drive.DeletedForGood.Count);
    }

    /// <summary>
    /// Public beta review of 7 December, second check: a sync folder's Drive folder was protected from deleting for good
    /// only by its own ID, and went when a folder above it was deleted.
    /// </summary>
    [Fact]
    public async Task A_folder_in_the_trash_that_holds_a_sync_folders_Drive_folder_is_not_deleted_for_good()
    {
        var service = await _drive.StartServiceAsync();
        await using var _ = service;
        var outer = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Outer", Ct);
        var remote = await service.CreateDriveFolderAsync(outer, "Sync root", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "paper.txt"), "paper");
        await service.AddFolderAsync(local, remote, "Sync root", Ct);
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == 1, "the file on the Drive");

        var other = await _drive.SignInAsync();
        await other.Browser.TrashAsync(outer, Ct);
        var shown = Assert.Single(await TrashListing.ReadAsync(service, Ct));
        Assert.Equal(outer, shown.Id);

        var kept = await service.DeleteFromTrashAsync([outer], Ct);
        Assert.Equal(0, kept.Done);
        Assert.Contains("holds the Drive folder synced with", Assert.Single(kept.Failed).Problem, StringComparison.Ordinal);
        Assert.Empty(_drive.Proton.Drive.DeletedForGood);
        Assert.True(File.Exists(Path.Combine(local, "paper.txt")));

        // The same folder as one that cannot be read here (its name is not signed by the account): it is listed with
        // nothing of it shown. It is not deleted on that (review of 15 December: it was, as "not a folder"). Where it
        // was and that it is a folder are what Proton gives in plain, so the sync folder is found in it all the same
        // (before the second review of that day nothing was taken from that, and it was kept as "could not be told").
        _drive.Proton.Drive.Find(outer)!.NameSignatureEmail = "someone-else@example.com";
        var unreadable = Assert.Single(await TrashListing.ReadAsync(service, Ct));
        Assert.Equal((outer, "Unreadable item", true), (unreadable.Id, unreadable.Name, unreadable.Held));
        var keptUnread = await service.DeleteFromTrashAsync([outer], Ct);
        Assert.Equal(0, keptUnread.Done);
        Assert.Contains("holds the Drive folder synced with", Assert.Single(keptUnread.Failed).Problem, StringComparison.Ordinal);
        Assert.Empty(_drive.Proton.Drive.DeletedForGood);
    }

    [Fact]
    public async Task A_sync_folders_own_Drive_folder_in_the_trash_is_not_deleted_for_good_from_here_and_restored_it_syncs_again()
    {
        var (service, local, remote) = await SyncedAsync("paper.txt");
        await using var _ = service;

        // Moved to the trash in Proton's web app.
        var web = await _drive.SignInAsync();
        await web.Browser.TrashAsync(remote, Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Problem?.Contains("is no longer there", StringComparison.Ordinal) == true, "the folder saying its Drive folder is gone");

        var inTrash = Assert.Single(await TrashListing.ReadAsync(service, Ct));
        Assert.Equal(("Sync", true, "My files"), (inTrash.Name, inTrash.IsFolder, await TrashListing.PlaceAsync(service, inTrash, Ct)));
        var kept = await service.DeleteFromTrashAsync([inTrash.Id], Ct);
        Assert.Equal(0, kept.Done);
        Assert.Contains("is synced with", Assert.Single(kept.Failed).Problem, StringComparison.Ordinal);
        Assert.Empty(_drive.Proton.Drive.DeletedForGood);

        // Put back from the Drive page, it syncs again by itself: what is made here from then on goes up.
        Assert.Equal(1, (await service.RestoreFromTrashAsync([inTrash.Id], Ct)).Done);
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single() is { Problem: null, Status: FolderStatus.UpToDate }, "the folder syncing again once its Drive folder is back");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "made after.txt"), "made after");
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == 2, "a file made after that on the Drive");
        Assert.Equal(2, Directory.GetFiles(local).Length);
        Assert.Empty(await TrashListing.ReadAsync(service, Ct));
        Assert.Empty(_drive.Proton.Unexpected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_trash_of_many_pages_is_listed_whole_each_item_once_and_a_server_that_never_pages_does_not_keep_it_going(bool neverPages)
    {
        // Seen on a real account: Proton's own C# SDK asked for the pages in a way the servers do not take, got the first
        // page every time, and listed the same five hundred items until a hundred thousand were counted.
        var names = Enumerable.Range(0, 7).Select(i => $"paper {i}.txt").ToArray();
        var (service, _, remote) = await SyncedAsync(names);
        await using var __ = service;
        foreach (var item in await service.ListDriveAsync(remote, Ct))
        {
            await service.TrashDriveItemAsync(item.Id, Ct);
        }

        _drive.Proton.Drive.TrashPageSize = 3;
        _drive.Proton.Drive.TrashNeverPages = neverPages;
        var trash = await TrashListing.ReadAsync(service, Ct);

        // Paged: all seven, each once. Never paged: the first page, once, and then it ends.
        Assert.Equal(trash.Count, trash.Select(i => i.Id).Distinct().Count());
        Assert.Equal(neverPages ? 3 : 7, trash.Count);
        Assert.All(trash, i => Assert.Contains(i.Name, names));
        Assert.Empty(_drive.Proton.Unexpected);
    }

    [Fact]
    public async Task No_more_of_a_page_of_the_trash_is_taken_than_was_asked_for_and_the_user_is_told_it_is_not_all()
    {
        // A server can send a page of any length its answer's limit allows: its first item, said again and again past the
        // page size, takes the whole page, and the items after it are not taken from it (review of 10 December). What
        // was not taken was dropped without a word, and the trash shown as if it were whole (the second review of that day).
        var (service, _, remote) = await SyncedAsync("a.txt", "b.txt");
        await using var __ = service;
        foreach (var item in await service.ListDriveAsync(remote, Ct))
        {
            await service.TrashDriveItemAsync(item.Id, Ct);
        }

        _drive.Proton.Drive.TrashNeverPages = true;
        _drive.Proton.Drive.TrashSaidTimes = Backend.ProtonAccount.ProtonDriveTrash.TrashPageSize + 1;
        var listing = service.StartTrashListing();
        var items = new List<DriveItemInfo>();
        string? problem;
        while (true)
        {
            var page = service.ListingPage(listing, items.Count);
            items.AddRange(page.Items);
            if (page.Done)
            {
                problem = page.Problem;

                break;
            }

            if (page.Items.Count == 0)
            {
                await Task.Delay(20, Ct);
            }
        }

        Assert.Single(items);
        Assert.Equal(Backend.ProtonAccount.ProtonDriveTrash.NotWholeText, problem);
        Assert.Empty(_drive.Proton.Unexpected);
    }

    [Fact]
    public async Task An_item_in_the_trash_that_does_not_check_out_is_listed_without_a_name_and_the_rest_are_as_they_are()
    {
        var (service, _, remote) = await SyncedAsync("good.txt", "bad.txt");
        await using var __ = service;
        var good = await OnDriveAsync(service, remote, "good.txt");
        var bad = await OnDriveAsync(service, remote, "bad.txt");
        await service.TrashDriveItemAsync(good.Id, Ct);
        await service.TrashDriveItemAsync(bad.Id, Ct);

        // The server gives the one in the trash a name of its own making: not signed by the account, so not shown.
        var node = _drive.Proton.Drive.Find(bad.Id)!;
        node.NameSignatureEmail = "someone-else@example.com";

        var trash = await TrashListing.ReadAsync(service, Ct);
        Assert.Equal(2, trash.Count);
        Assert.Equal(("good.txt", false), trash.Single(i => i.Id == good.Id) is var g ? (g.Name, g.Held) : default);
        Assert.Equal(("Unreadable item", true, (long?)null), trash.Single(i => i.Id == bad.Id) is var b ? (b.Name, b.Held, b.Size) : default);

        // When it went to the trash is Proton's word for it as for any item, though nothing else of it is shown:
        // that is what says whether it may be deleted for good yet.
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(node.TrashTime!.Value).UtcDateTime, trash.Single(i => i.Id == bad.Id).TrashedUtc);

        // It can still be deleted for good, by what it is: an item in the trash.
        Assert.Equal(1, (await service.DeleteFromTrashAsync([bad.Id], Ct)).Done);
        Assert.Equal(["good.txt"], (await TrashListing.ReadAsync(service, Ct)).Select(i => i.Name));
    }
}

/// <summary>The trash and encrypted folders: names are shown in plain where this computer has the key, and nowhere else.</summary>
/// <summary>
/// Deleting for good is the one thing asked of the service that cannot be undone, and any program of the user's can ask
/// it. Nothing is deleted that has not been in the trash for three days, by Proton's word of when it went there: days in
/// which it is missing from the Drive and can be put back.
/// </summary>
public sealed class DriveTrashWaitTests : IDisposable
{
    /// <summary>The wait as it ships; the stand-in's items are given the time they went to the trash.</summary>
    private readonly ProtonDriveHarness _drive = new() { Options = options => options with { DeleteForGoodAfter = null } };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    /// <summary>A request as a program on the service's socket would send it.</summary>
    private static async Task<TrashActionResult> DeleteAsync(DADriveService service, params string[] ids) =>
        Protocol.FromNode<TrashActionResult>(await new RequestDispatcher(service, () => { }).HandleAsync(Methods.DeleteFromTrash, Protocol.ToNode(new RemoteIdsRequest(ids)), Ct))!;

    private void WentToTrash(string id, TimeSpan ago) => _drive.Proton.Drive.Find(id)!.TrashTime = DateTimeOffset.UtcNow.Subtract(ago).ToUnixTimeSeconds();

    /// <summary>How many requests Proton was sent about the trash or about single items: what deleting for good asks, and nothing that goes on by itself.</summary>
    private int Requests() => _drive.Proton.Requests.Count(request => request.Uri.AbsolutePath.Contains("/trash", StringComparison.Ordinal) || request.Uri.AbsolutePath.EndsWith("/links", StringComparison.Ordinal));

    [Fact]
    [Trait("Attack", "Ransomware")]
    public async Task Nothing_is_deleted_for_good_that_has_not_been_in_the_trash_for_three_days_whoever_asks()
    {
        Assert.Equal(TimeSpan.FromDays(3), TrashRules.DeleteForGoodAfter);
        var service = await _drive.StartServiceAsync();
        await using var _ = service;
        var root = service.DriveRoot()!;
        var fresh = await service.CreateDriveFolderAsync(root, "Trashed just now", Ct);
        var almost = await service.CreateDriveFolderAsync(root, "Trashed nearly three days ago", Ct);
        var old = await service.CreateDriveFolderAsync(root, "Trashed over three days ago", Ct);
        var inOld = await service.CreateDriveFolderAsync(old, "In it", Ct);
        var ahead = await service.CreateDriveFolderAsync(root, "Trashed tomorrow, by Proton's clock", Ct);
        foreach (var id in new[] { fresh, almost, old, ahead })
        {
            await service.TrashDriveItemAsync(id, Ct);
        }

        // (An hour short, so that a machine that stalls for minutes changes nothing here.)
        WentToTrash(almost, TimeSpan.FromDays(3) - TimeSpan.FromHours(1));
        WentToTrash(old, TimeSpan.FromDays(3) + TimeSpan.FromMinutes(2));
        WentToTrash(ahead, TimeSpan.FromDays(-1));
        Assert.Equal(4, (await TrashListing.ReadAsync(service, Ct)).Count);

        // Asked for what went there too lately: refused without a word to Proton, each with when it can be deleted.
        var before = Requests();
        var soon = await DeleteAsync(service, fresh, almost, ahead);
        Assert.Equal((0, 3), (soon.Done, soon.Failed.Count));
        Assert.Equal(before, Requests());
        Assert.All(soon.Failed, failure => Assert.Contains("less than three days ago", failure.Problem, StringComparison.Ordinal));
        var from = soon.Failed.ToDictionary(failure => failure.Id, failure => failure.DeletableFromUtc!.Value);
        Assert.InRange(from[fresh], DateTime.UtcNow.AddDays(3).AddMinutes(-30), DateTime.UtcNow.AddDays(3));
        Assert.InRange(from[almost], DateTime.UtcNow.AddMinutes(30), DateTime.UtcNow.AddHours(1));
        Assert.InRange(from[ahead], DateTime.UtcNow.AddDays(4).AddMinutes(-30), DateTime.UtcNow.AddDays(4));
        Assert.Empty(_drive.Proton.Drive.DeletedForGood);

        // Asked for all of it, as "Empty the trash" does: what has been there long enough goes, and only that.
        var all = await DeleteAsync(service, fresh, almost, old, ahead);
        Assert.Equal((1, 3), (all.Done, all.Failed.Count));
        Assert.Equal(new[] { old, inOld }.Order(), _drive.Proton.Drive.DeletedForGood.Order());
        Assert.DoesNotContain(all.Failed, failure => failure.Id == old);

        // Put back and trashed again, it has been there since then: no request brings the day forward. (The trash is
        // looked at again first, or it would be refused as changed since it was shown.)
        WentToTrash(almost, TimeSpan.FromDays(5));
        var changed = await DeleteAsync(service, almost);
        Assert.Equal(0, changed.Done);
        Assert.Contains("less than three days ago", Assert.Single(changed.Failed).Problem, StringComparison.Ordinal);
        await service.RestoreFromTrashAsync([almost], Ct);
        await service.TrashDriveItemAsync(almost, Ct);
        Assert.Equal(3, (await TrashListing.ReadAsync(service, Ct)).Count);
        Assert.Equal(0, (await DeleteAsync(service, almost)).Done);

        // Three days on, and shown again: it is the user's to delete.
        WentToTrash(almost, TimeSpan.FromDays(3) + TimeSpan.FromSeconds(5));
        Assert.Equal(0, (await DeleteAsync(service, almost)).Done);
        Assert.Contains(await TrashListing.ReadAsync(service, Ct), item => item.Id == almost);
        var gone = await DeleteAsync(service, almost);
        Assert.Equal((1, 0), (gone.Done, gone.Failed.Count));
        Assert.Equal(new[] { old, inOld, almost }.Order(), _drive.Proton.Drive.DeletedForGood.Order());
        Assert.Equal(new[] { fresh, ahead }.Order(), (await TrashListing.ReadAsync(service, Ct)).Select(item => item.Id).Order());
        Assert.Empty(_drive.Proton.Unexpected);
    }

    /// <summary>
    /// A request DA Drive refuses is told to the user, whoever asked: a program on the service's socket is told why in
    /// its answer, which the user never sees. The service keeps how many items it kept and why, for the app to say.
    /// </summary>
    [Fact]
    [Trait("Attack", "Ransomware")]
    public async Task A_refused_request_to_delete_for_good_is_kept_for_the_user_with_how_many_items_and_why()
    {
        var service = await _drive.StartServiceAsync();
        await using var _ = service;
        var root = service.DriveRoot()!;
        var fresh = await service.CreateDriveFolderAsync(root, "Trashed just now", Ct);
        var other = await service.CreateDriveFolderAsync(root, "And this", Ct);
        var old = await service.CreateDriveFolderAsync(root, "Trashed long ago", Ct);
        var older = await service.CreateDriveFolderAsync(root, "And longer ago", Ct);
        foreach (var id in new[] { fresh, other, old, older })
        {
            await service.TrashDriveItemAsync(id, Ct);
        }

        WentToTrash(old, TimeSpan.FromDays(30));
        WentToTrash(older, TimeSpan.FromDays(40));
        Assert.Null(service.GetState().RefusedDeletions);

        // Asked without a look at the trash, as a program that knows the IDs would: refused whole, and said.
        var changes = 0;
        service.Changed += (_, _) => Interlocked.Increment(ref changes);
        await Assert.ThrowsAsync<ServiceException>(() => DeleteAsync(service, fresh, other, old));
        var unseen = Assert.Single(service.GetState().RefusedDeletions!);
        Assert.Equal((3, "The trash has changed since it was shown. Open it again."), (unseen.Items, unseen.Why));
        Assert.True(Volatile.Read(ref changes) > 0, "the app was not told of the refusal");
        Assert.Empty(_drive.Proton.Drive.DeletedForGood);

        // Refused in part: what was kept is said, with when it can be deleted; what was deleted is not.
        await TrashListing.ReadAsync(service, Ct);
        var part = await DeleteAsync(service, fresh, other, old);
        Assert.Equal((1, 2), (part.Done, part.Failed.Count));
        var refused = service.GetState().RefusedDeletions!;
        Assert.Equal(2, refused.Count);
        Assert.Equal(2, refused[0].Items);
        Assert.StartsWith("They went to the trash less than three days ago, and DA Drive deletes for good only what has been there that long", refused[0].Why, StringComparison.Ordinal);
        Assert.Contains("They can all be deleted here from ", refused[0].Why, StringComparison.Ordinal);
        Assert.True(refused[0].AtUtc > refused[1].AtUtc);
        Assert.Same(unseen, refused[1]);

        // A request that is done as asked adds nothing.
        var whole = await DeleteAsync(service, older);
        Assert.Equal((1, 0), (whole.Done, whole.Failed.Count));
        Assert.Equal(2, service.GetState().RefusedDeletions!.Count);

        // One item, and then more requests than are kept: the newest stay, each later than the one before.
        Assert.Equal(0, (await DeleteAsync(service, fresh)).Done);
        Assert.StartsWith("It went to the trash less than three days ago", service.GetState().RefusedDeletions![0].Why, StringComparison.Ordinal);
        Assert.Contains("It can be deleted here from ", service.GetState().RefusedDeletions![0].Why, StringComparison.Ordinal);
        for (var i = 0; i < DADriveService.RefusedDeletionsKept; i++)
        {
            await DeleteAsync(service, other);
        }

        var kept = service.GetState().RefusedDeletions!;
        Assert.Equal(DADriveService.RefusedDeletionsKept, kept.Count);
        Assert.All(kept, k => Assert.Equal(1, k.Items));
        Assert.Equal(kept.OrderByDescending(k => k.AtUtc), kept);
        Assert.Equal(kept.Count, kept.Select(k => k.AtUtc).Distinct().Count());
        Assert.Equal(new[] { old, older }.Order(), _drive.Proton.Drive.DeletedForGood.Order());
    }

    [Fact]
    public void Why_items_were_kept_is_said_for_one_for_many_and_for_those_kept_for_different_reasons()
    {
        var from = new DateTime(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
        static (DADriveService.KeptBecause, DateTime?) Kept(DADriveService.KeptBecause why, DateTime? from = null) => (why, from);

        // Many for one reason: the day is the one from which all of them can be deleted.
        var soon = DADriveService.WhyKept([Kept(DADriveService.KeptBecause.TooSoon, from), Kept(DADriveService.KeptBecause.TooSoon, from.AddHours(5))]);
        Assert.StartsWith("They went to the trash less than three days ago", soon, StringComparison.Ordinal);
        Assert.EndsWith($"They can all be deleted here from {from.AddHours(5).ToLocalTime():d MMM yyyy, HH:mm}.", soon, StringComparison.Ordinal);

        Assert.Equal(
            "It is, or holds, the Drive folder of one of this computer's sync folders. Restore it to sync again, or take the folder off the list of sync folders first.",
            DADriveService.WhyKept([Kept(DADriveService.KeptBecause.SyncFolder)]));
        Assert.Equal(
            "It is, or may be, the header file of an encrypted folder that has no header in place on the Drive now: without it your code alone cannot open the folder. Restore it instead.",
            DADriveService.WhyKept([Kept(DADriveService.KeptBecause.OnlyHeader)]));
        Assert.Equal("They could not be checked on the Drive just now, so they were not deleted.", DADriveService.WhyKept([Kept(DADriveService.KeptBecause.NotChecked), Kept(DADriveService.KeptBecause.NotChecked)]));
        Assert.Equal(
            "It went to the trash at a time that is not known, and DA Drive deletes for good only what has been in the trash for three days. Proton's web app can delete it.",
            DADriveService.WhyKept([Kept(DADriveService.KeptBecause.TimeNotKnown)]));

        // For different reasons: the one most of them share, and how many the others are.
        var mixed = DADriveService.WhyKept([Kept(DADriveService.KeptBecause.Changed), Kept(DADriveService.KeptBecause.TooSoon, from), Kept(DADriveService.KeptBecause.Changed), Kept(DADriveService.KeptBecause.SyncFolder)]);
        Assert.Equal("2 of them changed since the trash was shown: put back, or moved to the trash again, perhaps from another computer. The other 2 were kept for other reasons.", mixed);
        var two = DADriveService.WhyKept([Kept(DADriveService.KeptBecause.SyncFolder), Kept(DADriveService.KeptBecause.OnlyHeader)]);
        Assert.StartsWith("One of them is, or holds, the Drive folder", two, StringComparison.Ordinal);
        Assert.EndsWith("The other 1 was kept for other reasons.", two, StringComparison.Ordinal);
    }

    /// <summary>
    /// A folder in the trash is deleted with all that is in it, by when the folder went there: what was moved into it
    /// afterwards would not have waited its own three days. Nothing is moved into a folder in the trash, or below one.
    /// </summary>
    [Fact]
    [Trait("Attack", "Ransomware")]
    public async Task Nothing_is_moved_into_a_folder_that_is_in_the_trash_or_below_one()
    {
        var service = await _drive.StartServiceAsync();
        await using var _ = service;
        var root = service.DriveRoot()!;
        var old = await service.CreateDriveFolderAsync(root, "Thrown away long ago", Ct);
        var inOld = await service.CreateDriveFolderAsync(old, "In it", Ct);
        var wanted = await service.CreateDriveFolderAsync(root, "Wanted", Ct);
        var elsewhere = await service.CreateDriveFolderAsync(root, "Elsewhere", Ct);
        await service.TrashDriveItemAsync(old, Ct);
        WentToTrash(old, TimeSpan.FromDays(30));

        var dispatcher = new RequestDispatcher(service, () => { });
        foreach (var into in new[] { old, inOld })
        {
            foreach (var isFolder in new bool?[] { null, true, false })
            {
                var refused = await Assert.ThrowsAsync<ServiceException>(() => dispatcher.HandleAsync(Methods.MoveDriveItem, Protocol.ToNode(new MoveRequest(wanted, into, isFolder)), Ct));
                Assert.Contains("nothing is moved into the trash", refused.Message, StringComparison.Ordinal);
                Assert.Equal(root, _drive.Proton.Drive.Find(wanted)!.ParentId);
            }
        }

        // So deleting the old folder for good takes what it held when it went, and nothing else.
        Assert.Equal(old, Assert.Single(await TrashListing.ReadAsync(service, Ct)).Id);
        Assert.Equal(1, (await DeleteAsync(service, old)).Done);
        Assert.Equal(new[] { old, inOld }.Order(), _drive.Proton.Drive.DeletedForGood.Order());

        // A move to a folder that is where it should be goes on as ever.
        await service.MoveDriveItemAsync(wanted, elsewhere, Ct, isFolder: true);
        Assert.Equal(elsewhere, _drive.Proton.Drive.Find(wanted)!.ParentId);
        Assert.Empty(_drive.Proton.Unexpected);
    }

    /// <summary>
    /// An item that cannot be read (its name is not signed by the account) waits like any other, and is deleted like
    /// any other once it has: when it went to the trash is known of it all the same. One for which Proton gives no
    /// time is not deleted from here at all.
    /// </summary>
    [Fact]
    [Trait("Attack", "Ransomware")]
    public async Task An_item_that_cannot_be_read_waits_its_three_days_too_and_one_without_a_time_is_not_deleted()
    {
        var service = await _drive.StartServiceAsync();
        await using var _ = service;
        var bad = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Not signed by the account", Ct);
        await service.TrashDriveItemAsync(bad, Ct);
        var node = _drive.Proton.Drive.Find(bad)!;
        node.NameSignatureEmail = "someone-else@example.com";

        var shown = Assert.Single(await TrashListing.ReadAsync(service, Ct));
        Assert.Equal((bad, "Unreadable item", true), (shown.Id, shown.Name, shown.Held));
        Assert.NotNull(shown.TrashedUtc);
        var soon = await DeleteAsync(service, bad);
        Assert.Equal(0, soon.Done);
        Assert.Contains("less than three days ago", Assert.Single(soon.Failed).Problem, StringComparison.Ordinal);
        Assert.Empty(_drive.Proton.Drive.DeletedForGood);

        // No time given for it (as a server could leave it out): not known to have been there long enough.
        var went = node.TrashTime;
        node.TrashTime = null;
        Assert.Null(Assert.Single(await TrashListing.ReadAsync(service, Ct)).TrashedUtc);
        var unknown = await DeleteAsync(service, bad);
        Assert.Equal(0, unknown.Done);
        Assert.Contains("is not known", Assert.Single(unknown.Failed).Problem, StringComparison.Ordinal);
        Assert.Null(unknown.Failed[0].DeletableFromUtc);
        Assert.Empty(_drive.Proton.Drive.DeletedForGood);

        // Four days in the trash, and shown so: deleted, by what it is.
        node.TrashTime = went - (long)TimeSpan.FromDays(4).TotalSeconds;
        Assert.Single(await TrashListing.ReadAsync(service, Ct));
        Assert.Equal(1, (await DeleteAsync(service, bad)).Done);
        Assert.Equal([bad], _drive.Proton.Drive.DeletedForGood);
        Assert.Empty(_drive.Proton.Unexpected);
    }

    /// <summary>The wait is not a setting: nothing the service can be asked changes it.</summary>
    [Fact]
    [Trait("Attack", "Ransomware")]
    public async Task No_setting_shortens_the_wait_and_a_restart_does_not_either()
    {
        var service = await _drive.StartServiceAsync();
        var scratch = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Scratch", Ct);
        await service.TrashDriveItemAsync(scratch, Ct);
        await TrashListing.ReadAsync(service, Ct);

        // Every limit a request can set, set as low or as high as it goes.
        var settings = service.GetState().Settings;
        await service.UpdateSettingsAsync(settings with { MassRemovalThreshold = 1_000_000, MassRemovalWindowMinutes = 1, JournalEnabled = false }, Ct);
        Assert.Equal(0, (await DeleteAsync(service, scratch)).Done);
        await service.DisposeAsync();

        await using var again = await _drive.StartServiceAsync(signIn: false);
        await Assert.ThrowsAsync<ServiceException>(() => DeleteAsync(again, scratch));
        await TrashListing.ReadAsync(again, Ct);
        Assert.Equal(0, (await DeleteAsync(again, scratch)).Done);
        Assert.Empty(_drive.Proton.Drive.DeletedForGood);
    }
}

public sealed class DriveTrashEncryptedTests : EncryptedFolderSyncBase
{
    [Fact]
    public async Task An_item_from_an_encrypted_folder_is_listed_in_plain_and_put_back_it_is_one_of_the_folders_own_again()
    {
        var (a, local, folder, _) = await FirstComputerAsync(("ledger.ods", "the ledger, forty bytes of it at the least"), ("Taxes/2025.pdf", "taxes"));
        await using var _a = a;
        var ledger = (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Single(i => i.Name == "ledger.ods");
        var taxes = (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Single(i => i.Name == "Taxes");
        var pdf = (await a.ListDriveAsync(taxes.Id, Ct)).Single(i => i.Name == "2025.pdf");
        await a.TrashDriveItemAsync(ledger.Id, Ct);
        await a.TrashDriveItemAsync(pdf.Id, Ct);
        await A.WaitUntilAsync(() => !File.Exists(Path.Combine(local, "ledger.ods")) && !File.Exists(Path.Combine(local, "Taxes", "2025.pdf")), "both gone from this computer");

        // On the computer with the key: the names and sizes the user knows, and where each was (in plain too).
        var trash = (await TrashListing.ReadAsync(a, Ct)).OrderBy(i => i.Name, StringComparer.Ordinal).ToList();
        Assert.Equal(["2025.pdf", "ledger.ods"], trash.Select(i => i.Name));
        Assert.Equal(["taxes".Length, "the ledger, forty bytes of it at the least".Length], trash.Select(i => i.Size));
        Assert.Equal(["My files/Private/Taxes", "My files/Private"], await Task.WhenAll(trash.Select(i => TrashListing.PlaceAsync(a, i, Ct))));

        // On a computer of the same account without the code: the items are there as Proton has them, under names and
        // sizes that say nothing of the real ones.
        await using var b = await B.StartServiceAsync();
        var elsewhere = await TrashListing.ReadAsync(b, Ct);
        Assert.Equal(2, elsewhere.Count);
        Assert.All(elsewhere, i => Assert.DoesNotContain(i.Name, (string[])["2025.pdf", "ledger.ods", "Taxes"]));
        Assert.All(elsewhere, i => Assert.DoesNotContain(i.Name, i2 => i2 == '.'));
        Assert.Empty(elsewhere.Select(i => i.Size).Intersect(trash.Select(i => i.Size)));

        // Put back, they are the folder's own again: synced here, in plain, with nothing said to be not encrypted.
        Assert.Equal(2, (await a.RestoreFromTrashAsync([ledger.Id, pdf.Id], Ct)).Done);
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(local, "ledger.ods")) && File.Exists(Path.Combine(local, "Taxes", "2025.pdf")), "both back on this computer");
        Assert.Equal("the ledger, forty bytes of it at the least", await File.ReadAllTextAsync(Path.Combine(local, "ledger.ods"), Ct));
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "up to date");
        Assert.Null(a.GetState().Folders.Single().NotEncrypted);
        Assert.Empty(await TrashListing.ReadAsync(a, Ct));
        Assert.Empty(A.Proton.Unexpected);
    }
}

/// <summary>The trash and change records: what one computer puts back is its own doing, and no computer holds it.</summary>
public sealed class DriveTrashRecordsTests : ChangeRecordsSyncBase
{
    [Fact]
    public async Task What_one_computer_puts_back_from_the_trash_reaches_the_other_without_being_held()
    {
        var (a, aLocal, remote) = await FirstComputerAsync();
        await using var _a = a;

        // A folder moved into the sync folder with its file in it, as one: made in place and filled afterwards, the
        // folder's own time changes under the engine, which then waits a minute before it removes it here.
        var box = Directory.CreateDirectory(A.Folder.Combine("Box, being made")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(box, "inside.txt"), "inside the box");
        Directory.Move(box, Path.Combine(aLocal, "Box"));
        var (b, bLocal) = await SecondComputerAsync(a, remote);
        await using var _b = b;
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "Box", "inside.txt")), "the box on B");

        // A moves a file and a folder to the trash on its Drive page: gone from both computers.
        var listed = await a.ListDriveAsync(remote, Ct);
        var before = listed.Single(i => i.Name == "before.txt");
        var onDrive = listed.Single(i => i.Name == "Box");
        await a.TrashDriveItemAsync(before.Id, Ct);
        await a.TrashDriveItemAsync(onDrive.Id, Ct);
        await A.WaitUntilAsync(
            () => !File.Exists(Path.Combine(bLocal, "before.txt")) && !Directory.Exists(Path.Combine(bLocal, "Box"))
                && !File.Exists(Path.Combine(aLocal, "before.txt")) && !Directory.Exists(Path.Combine(aLocal, "Box")),
            "both gone from both computers");

        // B puts them back: its own doing, recorded, so they come back on A too, and nothing is held on either.
        Assert.Equal(2, (await TrashListing.ReadAsync(b, Ct)).Count);
        Assert.Equal(2, (await b.RestoreFromTrashAsync([before.Id, onDrive.Id], Ct)).Done);
        await A.WaitUntilAsync(
            () => File.Exists(Path.Combine(aLocal, "before.txt")) && File.Exists(Path.Combine(aLocal, "Box", "inside.txt"))
                && File.Exists(Path.Combine(bLocal, "before.txt")) && File.Exists(Path.Combine(bLocal, "Box", "inside.txt")),
            "both back on both computers");
        Assert.Equal("from before", await File.ReadAllTextAsync(Path.Combine(aLocal, "before.txt"), Ct));
        Assert.Equal("inside the box", await File.ReadAllTextAsync(Path.Combine(bLocal, "Box", "inside.txt"), Ct));
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate && b.GetState().Status == OverallStatus.UpToDate, "both up to date");
        Assert.Equal((0, 0), (a.GetState().Records!.HeldChangeCount, b.GetState().Records!.HeldChangeCount));
        Assert.DoesNotContain(Directory.EnumerateFileSystemEntries(aLocal, "*", SearchOption.AllDirectories).Concat(Directory.EnumerateFileSystemEntries(bLocal, "*", SearchOption.AllDirectories)), p => p.Contains("(#", StringComparison.Ordinal));
        Assert.Empty(A.Proton.Unexpected);
    }
}
