// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json.Nodes;
using DADrive.Encryption;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// An encrypted folder's header is the only place its random key is kept outside each computer's vault and the
/// recovery sheet. No request to the service takes it away from the folder, one that is gone is put back however
/// often it goes, and one that is in the trash is not deleted for good while the folder has no other.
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
    /// Review of 15 December: an item in the trash that cannot be read on this computer shows nothing of itself, not its
    /// name and (as it was read) not the folder it was in, so it was never taken for a header and was deleted for good
    /// with nothing asked. It may be one: it is kept as a header is where the folder it was in, which Proton gives in
    /// plain, is an encrypted folder with no header in place. One from any other folder goes as before.
    /// </summary>
    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task An_item_in_the_trash_that_cannot_be_read_and_was_in_an_encrypted_folder_is_kept_as_the_header_it_may_be()
    {
        var (a, _, folder, _) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;
        var web = await Web.SignInAsync();
        await using var _web = web;
        var plain = await a.CreateDriveFolderAsync(a.DriveRoot()!, "Documents", Ct);
        FakeDrive.Node other;
        using (var key = A.Proton.UnlockedAddressKey())
        {
            other = ServerCrypto.PlantFile(A.Proton.Drive, plain, "old notes.txt", "notes"u8.ToArray(), key, FakeProton.Email);
        }

        // The header removed in the web app, with nothing to be put in its place; and both items made unreadable here
        // (their names not signed by the account), as a server can make them.
        static bool Uploads(HttpRequestMessage request) =>
            MakesAFile(request) || (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/revisions", StringComparison.Ordinal));
        A.Proton.AnswerWith = request => Uploads(request) ? Refusal() : null;
        var header = (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Single(item => item.Name == FolderHeader.FileName);
        await web.Browser.TrashAsync(header.Id, Ct);
        await web.Browser.TrashAsync(other.Id, Ct);
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().EncryptionNote?.Contains("could not put this computer's copy back yet", StringComparison.Ordinal) == true, "known to be missing");
        A.Proton.Drive.Find(header.Id)!.NameSignatureEmail = "someone-else@example.com";
        other.NameSignatureEmail = "someone-else@example.com";

        var inTrash = await TrashListing.ReadAsync(a, Ct);
        Assert.Equal(2, inTrash.Count);
        Assert.All(inTrash, item => Assert.Equal(("Unreadable item", true), (item.Name, item.Held)));

        var result = await a.DeleteFromTrashAsync([header.Id, other.Id], Ct);
        Assert.Equal(1, result.Done);
        var kept = Assert.Single(result.Failed);
        Assert.Equal(header.Id, kept.Id);
        Assert.Contains("it may be the folder's header file", kept.Problem, StringComparison.Ordinal);
        Assert.Equal([other.Id], A.Proton.Drive.DeletedForGood);
        Assert.Equal(FakeDrive.LinkState.Trashed, A.Proton.Drive.Find(header.Id)!.State);

        // It can still be put back, as any item that cannot be read can.
        Assert.Contains(await TrashListing.ReadAsync(a, Ct), item => item.Id == header.Id);
        Assert.Equal(1, (await a.RestoreFromTrashAsync([header.Id], Ct)).Done);
        Assert.Equal(FakeDrive.LinkState.Active, A.Proton.Drive.Find(header.Id)!.State);
    }

    /// <summary>
    /// Review of 15 December: the header's last copy was kept only for the folders this computer syncs. A computer has
    /// the key of others too: one opened on the Drive page with a code given for it (for the session), and one the
    /// Drive page opened with the DA Drive code. Their headers are kept the same way.
    /// </summary>
    [Theory]
    [Trait("Attack", "Encrypted")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_last_header_of_a_folder_opened_for_the_session_only_is_not_deleted_for_good_either(bool withACodeGivenForIt)
    {
        var (a, _, folder, code) = await FirstComputerAsync(("kept.txt", Secret + "kept"));

        // The first computer is off: nothing puts the header back.
        await a.DisposeAsync();
        var web = await Web.SignInAsync();
        await using var _web = web;
        var b = await B.StartServiceAsync();
        await using var _b = b;
        if (withACodeGivenForIt)
        {
            await b.UnlockDriveFolderAsync(folder.RemoteFolderId, code, false, Ct);
        }
        else
        {
            await b.EnterCodeAsync(code, Ct);
        }

        // Opened on the Drive page: its names read in plain.
        Assert.Contains(await b.ListDriveAsync(folder.RemoteFolderId, Ct), item => item.Name == "kept.txt");

        var header = (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Single(item => item.Name == FolderHeader.FileName);
        await web.Browser.TrashAsync(header.Id, Ct);
        Assert.Equal(header.Id, Assert.Single(await TrashListing.ReadAsync(b, Ct)).Id);
        var refused = await b.DeleteFromTrashAsync([header.Id], Ct);
        Assert.Equal(0, refused.Done);
        Assert.Contains("has no header in place", Assert.Single(refused.Failed).Problem, StringComparison.Ordinal);
        Assert.Empty(B.Proton.Drive.DeletedForGood);

        // Put back, it is in place again; a second copy of it in the trash would then be a spare. (Restored here.)
        Assert.Equal(1, (await b.RestoreFromTrashAsync([header.Id], Ct)).Done);
        Assert.Equal(FakeDrive.LinkState.Active, B.Proton.Drive.Find(header.Id)!.State);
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
