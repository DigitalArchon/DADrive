// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using DADrive.Encryption;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// The name of an encrypted folder's header file belongs to that file. A file of that name in a plain folder has
/// every computer that syncs the folder take it for an encrypted one: the Drive page neither makes one nor carries
/// one about, and the real header is not handled as an item DA Drive did not make.
/// </summary>
public sealed class HeaderNameOnDrivePageTests : EncryptedFolderSyncBase
{
    private const string Marks = "marks an encrypted folder";

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task Nothing_is_made_named_or_moved_under_the_header_files_name_from_the_Drive_page()
    {
        var (a, _, folder, _) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;
        var documents = await a.CreateDriveFolderAsync(a.DriveRoot()!, "Documents", Ct);
        var inner = await a.CreateDriveFolderAsync(documents, "Inner", Ct);
        var other = await a.CreateDriveFolderAsync(a.DriveRoot()!, "Other", Ct);
        var sources = Directory.CreateDirectory(A.Folder.Combine("sources")).FullName;

        async Task<TransferInfo> UploadedAsync(string name, string parent)
        {
            await File.WriteAllTextAsync(Path.Combine(sources, name), "whatever it holds", Ct);
            var transfer = a.StartUpload(Path.Combine(sources, name), parent);
            await A.WaitUntilAsync(() => a.GetState().Transfers.Any(t => t.Id == transfer && t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting)), "the upload over");

            return a.GetState().Transfers.Single(t => t.Id == transfer);
        }

        // Uploaded under the name (a file a sync folder refused, tried here instead): refused, and nothing is there.
        var refused = await UploadedAsync(FolderHeader.FileName, documents);
        Assert.Equal(ActivityStatus.Failed, refused.Status);
        Assert.Contains(Marks, refused.Error, StringComparison.Ordinal);
        Assert.Equal(["Inner"], (await a.ListDriveAsync(documents, Ct)).Select(i => i.Name));

        // Uploaded under another name and then given this one; a folder made with it: refused.
        Assert.Equal(ActivityStatus.Done, (await UploadedAsync("notes.txt", documents)).Status);
        var notes = (await a.ListDriveAsync(documents, Ct)).Single(i => i.Name == "notes.txt");
        Assert.Contains(Marks, (await Assert.ThrowsAsync<ServiceException>(() => a.RenameDriveItemAsync(notes.Id, FolderHeader.FileName, Ct))).Message, StringComparison.Ordinal);
        Assert.Contains(Marks, (await Assert.ThrowsAsync<ServiceException>(() => a.CreateDriveFolderAsync(documents, FolderHeader.FileName, Ct))).Message, StringComparison.Ordinal);

        // One that has the name already, put there in the web app, is not carried into another folder. (The folder it
        // is in is taken for an encrypted one this computer cannot open, which refuses it as well.)
        using var key = A.Proton.UnlockedAddressKey();
        var planted = ServerCrypto.PlantFile(A.Proton.Drive, inner, FolderHeader.FileName, Encoding.UTF8.GetBytes("not a header"), key, FakeProton.Email);
        await Assert.ThrowsAsync<ServiceException>(() => a.MoveDriveItemAsync(planted.Id, other, Ct));
        Assert.Empty(await a.ListDriveAsync(other, Ct));
        Assert.Equal(["Inner", "notes.txt"], (await a.ListDriveAsync(documents, Ct)).Select(i => i.Name).Order(StringComparer.Ordinal));

        // The encrypted folder's real header is DA Drive's own: not trashed, moved out or taken in as an item it did not make.
        var listed = (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var header = A.Proton.Drive.All.Single(n => n.ParentId == folder.RemoteFolderId && !listed.Contains(n.Id));
        const string Own = "own header file";
        Assert.Contains(Own, (await Assert.ThrowsAsync<ServiceException>(() => a.TrashNotEncryptedAsync(header.Id, Ct))).Message, StringComparison.Ordinal);
        Assert.Contains(Own, (await Assert.ThrowsAsync<ServiceException>(() => a.MoveNotEncryptedOutAsync(header.Id, documents, Ct))).Message, StringComparison.Ordinal);
        Assert.Contains(A.Proton.Drive.All, n => n.Id == header.Id && n.ParentId == folder.RemoteFolderId);

        // A file with the header's name put into a folder below the top of the encrypted folder (in the web app) is an
        // item DA Drive did not make, like any other there. It is not moved out under that name: the plain folder it
        // landed in would be an encrypted folder for every computer.
        var below = await a.CreateDriveFolderAsync(folder.RemoteFolderId, "Papers", Ct);
        var inBelow = ServerCrypto.PlantFile(A.Proton.Drive, below, FolderHeader.FileName, Encoding.UTF8.GetBytes("not a header either"), key, FakeProton.Email);
        Assert.Contains(Marks, (await Assert.ThrowsAsync<ServiceException>(() => a.MoveNotEncryptedOutAsync(inBelow.Id, other, Ct))).Message, StringComparison.Ordinal);
        Assert.Empty(await a.ListDriveAsync(other, Ct));

        // Nor is a folder made there in the web app with such a file at its top: moved out, the folder would be one
        // that looks encrypted, inside a plain one.
        var webFolder = ServerCrypto.PlantFolder(A.Proton.Drive, below, "From the web", key, FakeProton.Email, out _);
        ServerCrypto.PlantFile(A.Proton.Drive, webFolder.Id, FolderHeader.FileName, Encoding.UTF8.GetBytes("not a header"), key, FakeProton.Email);
        Assert.Contains("holds a file called", (await Assert.ThrowsAsync<ServiceException>(() => a.MoveNotEncryptedOutAsync(webFolder.Id, other, Ct))).Message, StringComparison.Ordinal);
        Assert.Empty(await a.ListDriveAsync(other, Ct));

        // Nor one with such a file in a folder below its top: only the top was looked through, and the folder below
        // would have been the one that looks encrypted.
        var deeper = ServerCrypto.PlantFolder(A.Proton.Drive, below, "Deeper", key, FakeProton.Email, out _);
        var sub = ServerCrypto.PlantFolder(A.Proton.Drive, deeper.Id, "sub", key, FakeProton.Email, out _);
        ServerCrypto.PlantFile(A.Proton.Drive, sub.Id, FolderHeader.FileName, Encoding.UTF8.GetBytes("not a header"), key, FakeProton.Email);
        Assert.Contains("or a folder in it, holds a file called", (await Assert.ThrowsAsync<ServiceException>(() => a.MoveNotEncryptedOutAsync(deeper.Id, other, Ct))).Message, StringComparison.Ordinal);
        Assert.Empty(await a.ListDriveAsync(other, Ct));

        // And one in the Drive's trash that was in a plain folder is not put back there. (The real header of an
        // encrypted folder, trashed in the web app, is: that is how the folder is put right.)
        planted.State = FakeDrive.LinkState.Trashed;
        planted.TrashTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        A.Proton.Drive.Changed(planted, FakeDrive.EventType.Delete);
        Assert.Contains(await TrashListing.ReadAsync(a, Ct), item => item.Id == planted.Id);
        var restore = await a.RestoreFromTrashAsync([planted.Id], Ct);
        Assert.Equal(0, restore.Done);
        Assert.Contains("stays in the trash", Assert.Single(restore.Failed).Problem, StringComparison.Ordinal);
        Assert.Equal(FakeDrive.LinkState.Trashed, A.Proton.Drive.Find(planted.Id)!.State);
        Assert.Empty(A.Proton.Unexpected);
    }
    /// <summary>
    /// Fifth review, E12: in an encrypted folder a file of the user's may have the header's name below its top: on the
    /// Drive its name is another, encrypted. In the Drive's trash it was listed in plain, taken for one that marks a
    /// folder, and never put back. It is judged by the name the Drive has.
    /// </summary>
    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_file_of_the_users_named_like_the_header_in_an_encrypted_folder_comes_back_from_the_trash()
    {
        var (a, aLocal, folder, _) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;
        Directory.CreateDirectory(Path.Combine(aLocal, "Papers"));
        var named = Path.Combine(aLocal, "Papers", FolderHeader.FileName);
        await ProtonDriveHarness.WriteOldAsync(named, Secret + "a file of mine");
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).SingleOrDefault(i => i.Name == "Papers") is { } papers && (await a.ListDriveAsync(papers.Id, Ct)).Any(i => i.Name == FolderHeader.FileName), "uploaded, encrypted");
        await A.WaitUntilAsync(() => a.GetState().Status == DADrive.Ipc.OverallStatus.UpToDate, "up to date");

        File.Delete(named);
        DriveItemInfo? trashed = null;
        await A.WaitUntilAsync(async () => (trashed = (await TrashListing.ReadAsync(a, Ct)).SingleOrDefault(i => i.Name == FolderHeader.FileName)) is not null, "in the Drive's trash");

        var restore = await a.RestoreFromTrashAsync([trashed!.Id], Ct);
        Assert.Equal((1, 0), (restore.Done, restore.Failed.Count));
        await A.WaitUntilAsync(() => File.Exists(named), "back on this computer");
    }
}
