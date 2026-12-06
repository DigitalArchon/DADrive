// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// "Check my Drive": every item read the way syncing reads it, without syncing anything, so that what would be held
/// is known beforehand (for an older account, whose early items may not pass DA Drive's checks).
/// </summary>
public sealed class DriveCheckTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private FakeDrive Server => _drive.Proton.Drive;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task The_check_reads_the_whole_drive_and_lists_what_would_be_held_with_where_it_is()
    {
        await using var service = await _drive.StartServiceAsync();
        var root = service.DriveRoot();
        var photos = await service.CreateDriveFolderAsync(root, "Photos", Ct);
        var year = await service.CreateDriveFolderAsync(photos, "2019", Ct);
        await service.CreateDriveFolderAsync(root, "Documents", Ct);

        // Read: My files, Photos, 2019 and Documents (four folders), holding four items. Deep in the tree, one that does
        // not check out: a folder "signed by you" with a key of the server's.
        using var serverKey = ServerCrypto.NewKey(FakeProton.Email);
        var planted = ServerCrypto.PlantFolder(Server, year, "Holiday", serverKey, FakeProton.Email, out var plantedKey);
        using var _ = plantedKey;
        var before = Server.Nodes.Count;

        service.StartDriveCheck();
        await _drive.WaitUntilAsync(() => service.GetState().DriveCheck is { Running: false, FinishedUtc: not null }, "the check finished");

        var state = service.GetState();
        Assert.Equal(new DriveCheckInfo(false, 4, 4, state.DriveCheck!.FinishedUtc, null), state.DriveCheck);
        var held = Assert.Single(state.HeldDriveItems!);
        Assert.Equal(planted.Id, held.Id);
        Assert.Equal("My files/Photos/2019", held.Location);
        Assert.True(held.IsFolder);
        Assert.StartsWith("It is not signed by any of your keys.", held.Problem, StringComparison.Ordinal);

        // Nothing was changed on the Drive, and nothing synced (there are no sync folders).
        Assert.Equal(before, Server.Nodes.Count);
        Assert.Empty(state.Folders);
    }

    [Fact]
    public async Task A_folder_whose_hash_key_an_older_proton_app_signed_with_your_address_key_is_trusted()
    {
        await using var service = await _drive.StartServiceAsync();
        var root = service.DriveRoot();
        var old = await service.CreateDriveFolderAsync(root, "Old", Ct);

        // As Proton's older apps made folders: the hash key signed with the address key, not the folder's own key. (Found
        // on a real account made years ago, whose "My files" was held for it.)
        using var addressKey = _drive.Proton.UnlockedAddressKey();
        var folder = Server.Find(old)!;
        folder.NodeHashKey = ServerCrypto.EncryptToLocked(folder.NodeKey, System.Text.Encoding.ASCII.GetBytes(Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))), addressKey);

        service.StartDriveCheck();
        await _drive.WaitUntilAsync(() => service.GetState().DriveCheck is { Running: false, FinishedUtc: not null }, "the check finished");
        Assert.Empty(service.GetState().HeldDriveItems!);

        // And it is used: a folder made in it here goes into it.
        var inside = await service.CreateDriveFolderAsync(old, "New", Ct);
        Assert.Equal(old, Server.Find(inside)!.ParentId);
    }

    [Fact]
    public async Task When_my_files_itself_does_not_check_out_the_check_says_so_in_words()
    {
        await using var service = await _drive.StartServiceAsync();

        using var serverKey = ServerCrypto.NewKey(FakeProton.Email);
        var root = Server.Find(Server.RootId!)!;
        root.NodeHashKey = ServerCrypto.EncryptToLocked(root.NodeKey, System.Text.Encoding.ASCII.GetBytes("a hash key of the server's making"), serverKey);

        service.StartDriveCheck();
        await _drive.WaitUntilAsync(() => service.GetState().DriveCheck is { Running: false }, "the check stopped");

        var check = service.GetState().DriveCheck!;
        Assert.Null(check.FinishedUtc);
        Assert.StartsWith("Stopped: \"My files\" could not be read or verified, so nothing in it could be checked (", check.Problem, StringComparison.Ordinal);
        // A folder's hash key is part of its key: one part, which says so.
        Assert.Contains("its key is not signed by its author", check.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_folder_that_stalls_is_tried_again_then_named_and_the_rest_is_still_checked()
    {
        await using var service = await _drive.StartServiceAsync();
        var root = service.DriveRoot();
        var slow = await service.CreateDriveFolderAsync(root, "Slow", Ct);
        var fine = await service.CreateDriveFolderAsync(root, "Fine", Ct);
        await service.CreateDriveFolderAsync(fine, "Inside", Ct);

        // Proton stops answering for that one folder's listing, longer than the check waits for a next item.
        _drive.Proton.DelayFor = path => path.Contains($"/folders/{slow}/children", StringComparison.Ordinal) ? TimeSpan.FromSeconds(30) : TimeSpan.Zero;
        // This service's own limit: no other test's listing or check is given a second by it.
        service.DriveCheckStallLimit = TimeSpan.FromSeconds(1);
        service.StartDriveCheck();
        await _drive.WaitUntilAsync(() => service.GetState().DriveCheck is { Running: false }, "the check finished");

        var check = service.GetState().DriveCheck!;
        Assert.NotNull(check.FinishedUtc);
        Assert.Equal(["My files/Slow"], check.NotChecked);
        Assert.Equal("1 folder could not be read, even when tried again. The rest was checked.", check.Problem);

        // My files, Fine and Inside were read: three folders, holding Slow, Fine and Inside.
        Assert.Equal((3, 3), (check.Folders, check.Items));
    }

    [Fact]
    public async Task A_listing_for_the_drive_page_that_stalls_ends_with_what_came_and_why()
    {
        await using var service = await _drive.StartServiceAsync();
        var slow = await service.CreateDriveFolderAsync(service.DriveRoot(), "Slow", Ct);
        _drive.Proton.DelayFor = path => path.Contains($"/folders/{slow}/children", StringComparison.Ordinal) ? TimeSpan.FromSeconds(30) : TimeSpan.Zero;
        service.ListingStallLimit = TimeSpan.FromSeconds(1);
        try
        {
            var listing = service.StartListing(slow);
            await _drive.WaitUntilAsync(() => service.ListingPage(listing, 0).Done, "the listing given up");

            var page = service.ListingPage(listing, 0);
            Assert.Empty(page.Items);
            Assert.StartsWith("The Drive stopped sending this folder's items.", page.Problem, StringComparison.Ordinal);
        }
        finally
        {
            _drive.Proton.DelayFor = null;
        }
    }

    [Fact]
    [Trait("Attack", "H19")]
    public async Task One_folder_with_more_items_than_are_checked_in_one_ends_the_check_and_says_where()
    {
        await using var service = await _drive.StartServiceAsync();
        var root = service.DriveRoot();
        var endless = await service.CreateDriveFolderAsync(root, "Endless", Ct);
        using var serverKey = ServerCrypto.NewKey(FakeProton.Email);
        for (var i = 0; i < 30; i++)
        {
            ServerCrypto.PlantFolder(Server, endless, $"Planted {i}", serverKey, FakeProton.Email, out var plantedKey);
            plantedKey.Dispose();
        }

        // Thirty stand for a server sending one folder's items without end (unreadable ones need no signature): the
        // cap was looked at between folders only, and the check went on reading, its lists growing, while items came.
        // (This service's own cap; the real one is a million.)
        service.DriveCheckMostInOneFolder = 20;
        service.StartDriveCheck();
        await _drive.WaitUntilAsync(() => service.GetState().DriveCheck is { Running: false }, "the check ended");

        var check = service.GetState().DriveCheck!;
        Assert.Equal("Stopped after 1 folder: a folder on the Drive holds more items than DA Drive checks in one (My files/Endless). What was read so far was checked.", check.Problem);
    }

    [Fact]
    public async Task However_many_items_are_held_the_state_lists_the_first_hundred_and_says_how_many_there_are()
    {
        await using var service = await _drive.StartServiceAsync();
        var root = service.DriveRoot();
        using var serverKey = ServerCrypto.NewKey(FakeProton.Email);
        for (var i = 0; i < 150; i++)
        {
            ServerCrypto.PlantFolder(Server, root, $"Planted {i}", serverKey, FakeProton.Email, out var plantedKey);
            plantedKey.Dispose();
        }

        service.StartDriveCheck();
        await _drive.WaitUntilAsync(() => service.GetState().DriveCheck is { Running: false, FinishedUtc: not null }, "the check finished");

        var state = service.GetState();
        Assert.Equal(150, state.HeldDriveItemCount);
        Assert.Equal(ServiceState.ListedAtMost, state.HeldDriveItems!.Count);
    }

    [Fact]
    public async Task A_check_can_be_stopped_and_says_it_did_not_finish()
    {
        await using var service = await _drive.StartServiceAsync();
        var root = service.DriveRoot();
        for (var i = 0; i < 20; i++)
        {
            await service.CreateDriveFolderAsync(root, $"Folder {i}", Ct);
        }

        // Each listing answered slowly, so that the check is still going when it is stopped.
        _drive.Proton.Delay = TimeSpan.FromMilliseconds(200);
        service.StartDriveCheck();
        await _drive.WaitUntilAsync(() => service.GetState().DriveCheck is { Running: true, Folders: > 0 }, "the check under way");

        var stopped = DateTime.UtcNow;
        service.StopDriveCheck();
        await _drive.WaitUntilAsync(() => service.GetState().DriveCheck is { Running: false }, "the check stopped");

        Assert.True(DateTime.UtcNow - stopped < TimeSpan.FromSeconds(3));
        var check = service.GetState().DriveCheck!;
        Assert.Null(check.FinishedUtc);
        Assert.Equal("Stopped before the end.", check.Problem);
        Assert.InRange(check.Folders, 1, 20);
    }

    [Fact]
    public async Task What_was_held_is_still_listed_after_a_restart_and_forgotten_on_signing_out()
    {
        string planted;
        await using (var service = await _drive.StartServiceAsync())
        {
            var photos = await service.CreateDriveFolderAsync(service.DriveRoot(), "Photos", Ct);
            using var serverKey = ServerCrypto.NewKey(FakeProton.Email);
            planted = ServerCrypto.PlantFolder(Server, photos, "Holiday", serverKey, FakeProton.Email, out var plantedKey).Id;
            plantedKey.Dispose();

            service.StartDriveCheck();
            await _drive.WaitUntilAsync(() => service.GetState().DriveCheck is { Running: false, FinishedUtc: not null }, "the check finished");
            Assert.Equal(planted, Assert.Single(service.GetState().HeldDriveItems!).Id);
        }

        // Nothing reads it again after the restart (there is no sync folder): it is listed because it was kept, with where it is.
        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            var held = Assert.Single(service.GetState().HeldDriveItems!);
            Assert.Equal((planted, "My files/Photos", true), (held.Id, held.Location, held.IsFolder));
            Assert.StartsWith("It is not signed by any of your keys.", held.Problem, StringComparison.Ordinal);

            await service.SignOutAsync(Ct);
            Assert.Empty(service.GetState().HeldDriveItems!);
        }

        await using (var service = await _drive.StartServiceAsync())
        {
            Assert.Empty(service.GetState().HeldDriveItems!);
        }
    }

    [Fact]
    public async Task Signing_out_forgets_the_check()
    {
        await using var service = await _drive.StartServiceAsync();
        service.StartDriveCheck();
        await _drive.WaitUntilAsync(() => service.GetState().DriveCheck is { Running: false }, "the check finished");

        await service.SignOutAsync(Ct);

        Assert.Null(service.GetState().DriveCheck);
    }
}
