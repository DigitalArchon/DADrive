// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json.Nodes;
using DADrive.Encryption;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// An encrypted folder's header is the only place its random key is kept outside each computer's vault and the
/// recovery sheet. No request to the service takes it away from the folder, one that is gone is put back however
/// often it goes, and one that is in the trash is not deleted for good while the folder has no other.
/// (docs/ransomware-hardening-plan.md, part 2.)
/// </summary>
public sealed class HeaderStaysOnDriveTests : EncryptedFolderSyncBase
{
    /// <summary>A request as a program on the service's socket would send it: by its name, with its parameters as JSON.</summary>
    private static Task<JsonNode?> AskAsync(DADriveService service, string method, object parameters) =>
        new RequestDispatcher(service, () => { }).HandleAsync(method, Protocol.ToNode(parameters), Ct);

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task No_request_trashes_moves_or_renames_an_encrypted_folders_header()
    {
        var (a, _, folder, _) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;
        var plain = await a.CreateDriveFolderAsync(a.DriveRoot()!, "Documents", Ct);
        var inside = await a.CreateDriveFolderAsync(folder.RemoteFolderId, "Papers", Ct);

        // The header is not listed, so a program has to come by its ID some other way; with it, it gets no further.
        var listed = (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var header = A.Proton.Drive.All.Single(n => n.ParentId == folder.RemoteFolderId && !listed.Contains(n.Id));
        var asWas = (header.ParentId, header.State, header.Name, header.ActiveRevisionId);

        (string Method, object Parameters)[] requests =
        [
            (Methods.TrashDriveItem, new RemoteIdRequest(header.Id)),
            (Methods.MoveDriveItem, new MoveRequest(header.Id, plain)),
            (Methods.MoveDriveItem, new MoveRequest(header.Id, plain, IsFolder: false)),
            (Methods.MoveDriveItem, new MoveRequest(header.Id, inside, IsFolder: false)),
            (Methods.MoveDriveItem, new MoveRequest(header.Id, a.DriveRoot()!, IsFolder: false)),
            (Methods.RenameDriveItem, new RenameRequest(header.Id, "header.old")),
            (Methods.TrashNotEncrypted, new RemoteIdRequest(header.Id)),
            (Methods.MoveNotEncryptedOut, new MoveRequest(header.Id, plain)),
        ];
        foreach (var (method, parameters) in requests)
        {
            await Assert.ThrowsAsync<ServiceException>(() => AskAsync(a, method, parameters));
            var now = A.Proton.Drive.Find(header.Id)!;
            Assert.True((now.ParentId, now.State, now.Name, now.ActiveRevisionId) == asWas, $"the header is as it was after {method}");
        }

        // Nothing went to the trash, so there is nothing of it to delete for good either.
        Assert.Empty(await TrashListing.ReadAsync(a, Ct));
        Assert.Empty(A.Proton.Drive.DeletedForGood);
        Assert.Null(a.GetState().Folders.Single().EncryptionNote);
        Assert.Empty(A.Proton.Unexpected);
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_header_in_the_trash_is_deleted_for_good_only_once_the_folder_has_its_header_in_place()
    {
        var (a, _, folder, _) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;
        var web = await Web.SignInAsync();
        await using var _web = web;
        var kept = FolderHeader.FromText(a.ShowRecoverySheet().Folders.Single().Header)!;

        // Removed in the web app, and the server will not have another: the one in the trash is the folder's only header.
        // (No new file and no new version of one: DA Drive can put nothing in the header's place meanwhile.)
        static bool Uploads(HttpRequestMessage request) =>
            MakesAFile(request) || (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/revisions", StringComparison.Ordinal));
        A.Proton.AnswerWith = request => Uploads(request) ? Refusal() : null;
        var header = (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Single(item => item.Name == FolderHeader.FileName);
        await web.Browser.TrashAsync(header.Id, Ct);
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().EncryptionNote?.Contains("could not put this computer's copy back yet", StringComparison.Ordinal) == true, "known to be missing");

        var inTrash = Assert.Single(await TrashListing.ReadAsync(a, Ct));
        Assert.Equal((header.Id, FolderHeader.FileName), (inTrash.Id, inTrash.Name));
        var refused = Protocol.FromNode<TrashActionResult>(await AskAsync(a, Methods.DeleteFromTrash, new RemoteIdsRequest([header.Id])))!;
        Assert.Equal(0, refused.Done);
        Assert.Contains("has no header in place", Assert.Single(refused.Failed).Problem, StringComparison.Ordinal);
        Assert.Contains("Restore it instead", refused.Failed[0].Problem, StringComparison.Ordinal);
        Assert.Empty(A.Proton.Drive.DeletedForGood);
        Assert.Equal(FakeDrive.LinkState.Trashed, A.Proton.Drive.Find(header.Id)!.State);

        // A header of that name put there by someone else, which does not give this folder's key, is not one either.
        using (var key = A.Proton.UnlockedAddressKey())
        {
            var forged = ServerCrypto.PlantFile(A.Proton.Drive, folder.RemoteFolderId, FolderHeader.FileName, FolderHeader.Seal(DADriveCode.New(), FolderKey.New()), key, FakeProton.Email);
            Assert.Contains(await TrashListing.ReadAsync(a, Ct), item => item.Id == header.Id);
            var notOurs = await a.DeleteFromTrashAsync([header.Id], Ct);
            Assert.Equal(0, notOurs.Done);
            Assert.Contains("has no header in place", Assert.Single(notOurs.Failed).Problem, StringComparison.Ordinal);
            Assert.Empty(A.Proton.Drive.DeletedForGood);
            Assert.Equal(FakeDrive.LinkState.Active, forged.State);
        }

        // Whether the folder has one cannot be read (the Drive does not answer for the folder): not deleted either.
        Assert.Contains(await TrashListing.ReadAsync(a, Ct), item => item.Id == header.Id);
        A.Proton.AnswerWith = request => Uploads(request) || request.RequestUri!.AbsolutePath.EndsWith($"/folders/{folder.RemoteFolderId}/children", StringComparison.Ordinal) ? Refusal() : null;
        var unread = await a.DeleteFromTrashAsync([header.Id], Ct);
        Assert.Equal(0, unread.Done);
        Assert.Contains("could not be read just now", Assert.Single(unread.Failed).Problem, StringComparison.Ordinal);
        Assert.Empty(A.Proton.Drive.DeletedForGood);

        // Once DA Drive has put this computer's copy back, the one in the trash is a spare, and goes like anything else.
        A.Proton.AnswerWith = null;
        await A.WaitUntilAsync(
            async () => (await AsProtonSeesItOnceSettledAsync(web, folder.RemoteFolderId, Web.Folder.Combine("downloads")))?.GetValueOrDefault(FolderHeader.FileName) is { } now && now.AsSpan().SequenceEqual(kept),
            "the header put back");
        Assert.Contains(await TrashListing.ReadAsync(a, Ct), item => item.Id == header.Id);
        var deleted = await a.DeleteFromTrashAsync([header.Id], Ct);
        Assert.Equal((1, 0), (deleted.Done, deleted.Failed.Count));
        Assert.Equal([header.Id], A.Proton.Drive.DeletedForGood);
        Assert.Equal(kept, (await AsProtonSeesItAsync(web, folder.RemoteFolderId, Web.Folder.Combine("downloads")))[FolderHeader.FileName]);
    }

    /// <summary>
    /// What is left between two tries when a header keeps going: nothing the first time, then as long as a failed try
    /// waits, twice that each time after, and never more than the time between two looks with no reason to.
    /// </summary>
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 5)]
    [InlineData(2, 10)]
    [InlineData(3, 20)]
    [InlineData(6, 160)]
    [InlineData(7, 320)]
    [InlineData(8, 360)]
    [InlineData(40, 360)]
    [InlineData(int.MaxValue, 360)]
    public void The_pause_before_a_header_is_put_back_again_doubles_up_to_the_time_between_two_looks(int times, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), DADriveService.HeaderPause(times, TimeSpan.FromMinutes(5), TimeSpan.FromHours(6)));

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_header_that_goes_missing_over_and_over_is_put_back_every_time()
    {
        var (a, _, folder, code) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;
        var web = await Web.SignInAsync();
        await using var _web = web;
        var kept = FolderHeader.FromText(a.ShowRecoverySheet().Folders.Single().Header)!;
        string? Note() => a.GetState().Folders.Single().EncryptionNote;

        // More times than a header is put back over one that was changed (three): there is nobody to give way to here.
        var removed = new List<string>();
        for (var round = 1; round <= 5; round++)
        {
            var header = (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Single(item => item.Name == FolderHeader.FileName);
            Assert.DoesNotContain(header.Id, removed);
            removed.Add(header.Id);
            if (round % 2 == 0)
            {
                // Taken away without a word in the change feed, as a server can: found at the next look all the same.
                A.Proton.Drive.Find(header.Id)!.State = FakeDrive.LinkState.Trashed;
            }
            else
            {
                await web.Browser.TrashAsync(header.Id, Ct);
            }

            await A.WaitUntilAsync(
                async () => (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).SingleOrDefault(item => item.Name == FolderHeader.FileName) is { } back && !removed.Contains(back.Id)
                    && (await AsProtonSeesItOnceSettledAsync(web, folder.RemoteFolderId, Web.Folder.Combine("downloads")))?.GetValueOrDefault(FolderHeader.FileName) is { } now && now.AsSpan().SequenceEqual(kept),
                $"put back, time {round}");
        }

        await A.WaitUntilAsync(() => Note()?.Contains("5 times now since it started", StringComparison.Ordinal) == true, () => $"said on the card; it says: {Note()}");
        Assert.Contains("Something keeps removing it", Note(), StringComparison.Ordinal);
        Assert.DoesNotContain("no longer put back", Note(), StringComparison.Ordinal);

        // And the folder still opens with the code on a computer added afterwards.
        var (b, bLocal) = await SecondComputerAsync(code, folder.RemoteFolderId);
        await using var _b = b;
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "kept.txt")), "the file on B");
    }
}
