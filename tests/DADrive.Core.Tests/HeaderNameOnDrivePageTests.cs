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
        Assert.Empty(A.Proton.Unexpected);
    }
}
