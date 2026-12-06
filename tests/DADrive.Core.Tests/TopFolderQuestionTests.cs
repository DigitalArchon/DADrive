// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Encryption;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// The Drive page and the folders at the top of the Drive that this computer cannot place by itself (review of 6
/// December, point 3): an encrypted folder not set up here is known only by its header, which a server that has the
/// account's keys could leave out. So the user is asked once whether such a folder is plain, before anything is put into
/// it or changed there; a folder made here is known plain, and a header seen once is not forgotten.
/// </summary>
public sealed class TopFolderQuestionTests : EncryptedFolderSyncBase
{
    private async Task<string> UploadedAsync(DADriveService service, ProtonDriveHarness computer, string folderId, string name)
    {
        var sources = Directory.CreateDirectory(computer.Folder.Combine("sources")).FullName;
        await File.WriteAllTextAsync(Path.Combine(sources, name), Secret + name, Ct);
        var upload = service.StartUpload(Path.Combine(sources, name), folderId);
        await computer.WaitUntilAsync(() => service.GetState().Transfers.Single(t => t.Id == upload).Status is ActivityStatus.Done or ActivityStatus.Failed, "the upload ended");

        return service.GetState().Transfers.Single(t => t.Id == upload) is { Status: ActivityStatus.Done } ? "done" : service.GetState().Transfers.Single(t => t.Id == upload).Error ?? "failed";
    }

    [Fact]
    public async Task A_folder_at_the_top_made_elsewhere_is_asked_about_once_and_nothing_goes_into_it_before()
    {
        await using var a = await A.StartServiceAsync();
        var web = await Web.SignInAsync();
        await using var _web = web;
        var photos = await web.Browser.CreateFolderAsync(web.RootFolderId, "Photos", Ct);
        var secret = await web.Browser.CreateFolderAsync(web.RootFolderId, "Secret stuff", Ct);

        // Not known here: asked about, and nothing goes in before the answer.
        Assert.Equal(new TopFolderQuestionInfo(photos, "Photos"), await a.TopFolderQuestionAsync(photos, Ct));
        Assert.Contains("does not know yet", await UploadedAsync(a, A, photos, "first.txt"), StringComparison.Ordinal);
        Assert.Contains("does not know yet", (await Assert.ThrowsAsync<ServiceException>(() => a.CreateDriveFolderAsync(photos, "Inside", Ct))).Message, StringComparison.Ordinal);
        Assert.Empty(await a.ListDriveAsync(photos, Ct));

        // Plain, by the user's word: asked no more, and written to.
        await a.AnswerTopFolderAsync(photos, encrypted: false, Ct);
        Assert.Null(await a.TopFolderQuestionAsync(photos, Ct));
        Assert.Equal("done", await UploadedAsync(a, A, photos, "second.txt"));

        // One of the user's encrypted folders, by their word, though no header shows: nothing goes in from here.
        await a.AnswerTopFolderAsync(secret, encrypted: true, Ct);
        Assert.Null(await a.TopFolderQuestionAsync(secret, Ct));
        Assert.Contains("one of your encrypted folders", await UploadedAsync(a, A, secret, "third.txt"), StringComparison.Ordinal);
        Assert.Empty(await a.ListDriveAsync(secret, Ct));

        // Made at the top here: known plain, not asked about.
        var made = await a.CreateDriveFolderAsync(a.DriveRoot()!, "Made here", Ct);
        Assert.Null(await a.TopFolderQuestionAsync(made, Ct));
        Assert.Equal("done", await UploadedAsync(a, A, made, "fourth.txt"));

        // Kept: after a restart, still known.
        await a.DisposeAsync();
        await using var again = await A.StartServiceAsync(signIn: false);
        await A.WaitUntilAsync(() => again.GetState().Account.SignedIn, "signed in again");
        Assert.Null(await again.TopFolderQuestionAsync(photos, Ct));
        Assert.Contains("one of your encrypted folders", await UploadedAsync(again, A, secret, "fifth.txt"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Adding_a_folder_at_the_top_as_a_plain_sync_folder_is_the_answer_and_one_said_encrypted_is_not_added_so()
    {
        await using var a = await A.StartServiceAsync();
        var web = await Web.SignInAsync();
        await using var _web = web;
        var music = await web.Browser.CreateFolderAsync(web.RootFolderId, "Music", Ct);
        var secret = await web.Browser.CreateFolderAsync(web.RootFolderId, "Secret stuff", Ct);

        // Chosen as a plain sync folder: the user's word that it is plain. Not asked about on the Drive page after.
        var local = Directory.CreateDirectory(A.Folder.Combine("Music here")).FullName;
        await a.AddFolderAsync(local, music, "Music", Ct);
        Assert.Null(await a.TopFolderQuestionAsync(music, Ct));

        // Said to be encrypted: not added as a plain one.
        await a.AnswerTopFolderAsync(secret, encrypted: true, Ct);
        var elsewhere = Directory.CreateDirectory(A.Folder.Combine("Secret here")).FullName;
        Assert.Contains("You said", (await Assert.ThrowsAsync<ServiceException>(() => a.AddFolderAsync(elsewhere, secret, "Secret stuff", Ct))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_encrypted_folder_of_another_computers_whose_header_is_hidden_later_is_not_taken_for_plain()
    {
        // The second of the two openings in point 3: the header left out of a listing once the folder had been seen.
        var (a, _, folder, code) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        var b = await B.StartServiceAsync();
        await b.EnterCodeAsync(code, Ct);

        // B looks at the top of the Drive: the header is seen, and the folder known as encrypted for good.
        Assert.Contains(await b.ListDriveAsync(b.DriveRoot()!, Ct), i => i.Id == folder.RemoteFolderId);
        Assert.Null(await b.TopFolderQuestionAsync(folder.RemoteFolderId, Ct));
        await b.DisposeAsync();

        // The server hides the header from then on; B starts again, with nothing of the session before. (A is stopped
        // first: syncing the folder, it would put the header back, and B would rightly see an encrypted folder.)
        await a.DisposeAsync();
        var web = await Web.SignInAsync();
        await using var _web = web;
        var header = (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Single(item => item.Name == FolderHeader.FileName);
        A.Proton.Drive.Find(header.Id)!.State = FakeDrive.LinkState.Trashed;

        await using var bAgain = await B.StartServiceAsync(signIn: false);
        await B.WaitUntilAsync(() => bAgain.GetState().Account.SignedIn, "B signed in again");
        Assert.Null(await bAgain.TopFolderQuestionAsync(folder.RemoteFolderId, Ct));
        Assert.Contains("one of your encrypted folders", await UploadedAsync(bAgain, B, folder.RemoteFolderId, "leaked.txt"), StringComparison.Ordinal);
        Assert.DoesNotContain(await web.Browser.ListAsync(folder.RemoteFolderId, Ct), i => i.Name == "leaked.txt");
    }
}
