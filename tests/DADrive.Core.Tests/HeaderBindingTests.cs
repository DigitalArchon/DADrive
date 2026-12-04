// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Encryption;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A header says nothing of which Drive folder it belongs in, and the user's code opens every header of theirs: a
/// server can put one encrypted folder's header into another. No name or content is read that way, but a computer
/// that takes its key from such a header is on the wrong key for the folder. Each folder has check letters of its
/// own, each computer writes down which folder a sync folder is, and a header that is another folder's is refused.
/// </summary>
public sealed class HeaderBindingTests : EncryptedFolderSyncBase
{
    /// <summary>As a server would: the header file of one folder put in the place of another's.</summary>
    private async Task PutHeaderAsync(Backend.IDriveBackend web, string folderId, byte[] header)
    {
        foreach (var there in (await web.Browser.ListAsync(folderId, Ct)).Where(i => i.Name == FolderHeader.FileName))
        {
            await web.Browser.TrashAsync(there.Id, Ct);
        }

        var file = Path.Combine(Directory.CreateDirectory(Web.Folder.Combine("headers", Guid.NewGuid().ToString("N"))).FullName, FolderHeader.FileName);
        await File.WriteAllBytesAsync(file, header, Ct);
        await web.Browser.UploadAsync(file, folderId, null, Ct);
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task Each_encrypted_folder_has_check_letters_of_its_own_and_another_folders_header_is_not_taken_for_its_own()
    {
        // Two encrypted folders of one user, under one code. "Empty" holds nothing yet: nothing in it says whose key opens it.
        var (a, _, folder, code) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        var emptyLocal = Directory.CreateDirectory(A.Folder.Combine("Empty on A")).FullName;
        var empty = await a.AddNewEncryptedFolderAsync(emptyLocal, "Empty", Ct);
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "both up to date");
        var web = await Web.SignInAsync();
        await using var _web = web;

        // Four letters for each folder, on its card and on the recovery sheet: different for different folders.
        var checks = a.GetState().Folders.ToDictionary(f => f.RemoteFolderName, f => f.EncryptionCheck!);
        Assert.All(checks.Values, check => Assert.Matches("^[0-9A-Z]{4}$", check));
        Assert.NotEqual(checks["Private"], checks["Empty"]);
        var sheet = a.ShowRecoverySheet().Folders;
        Assert.Equal(checks, sheet.ToDictionary(f => f.Name, f => f.Check!));
        var headers = sheet.ToDictionary(f => f.Name, f => FolderHeader.FromText(f.Header)!);

        // The first computer is off (it would put its own headers back). The Drive now serves Private's header in Empty.
        await a.DisposeAsync();
        await PutHeaderAsync(web, empty.RemoteFolderId, headers["Private"]);

        // A second computer, with the code. Before it adds anything it is shown the folder's letters: for the folder
        // as it was made they are the ones on the first computer's card; for this one they are another folder's.
        var b = await B.StartServiceAsync();
        await using var _b = new Disposal(() => b);
        await b.EnterCodeAsync(code, Ct);
        Assert.Equal(new EncryptedFolderPreview(checks["Private"], null), await b.PreviewEncryptedFolderAsync(folder.RemoteFolderId, localPath: null, Ct));
        var shown = await b.PreviewEncryptedFolderAsync(empty.RemoteFolderId, localPath: null, Ct);
        Assert.Equal(checks["Private"], shown.Check);
        Assert.NotEqual(checks["Empty"], shown.Check);

        // Syncing Private already, it does not take Private's header for Empty's, though nothing in Empty says otherwise.
        var privateOnB = Directory.CreateDirectory(B.Folder.Combine("Private on B")).FullName;
        var added = await b.AddExistingEncryptedFolderAsync(privateOnB, folder.RemoteFolderId, "Private", Ct);
        Assert.Equal(checks["Private"], added.EncryptionCheck);
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(privateOnB, "kept.txt")), "Private on B");
        var emptyOnB = Directory.CreateDirectory(B.Folder.Combine("Empty on B")).FullName;
        var looked = await b.PreviewEncryptedFolderAsync(empty.RemoteFolderId, localPath: null, Ct);
        Assert.Null(looked.Check);
        Assert.Contains("is the header of \"Private\", another of your encrypted folders", looked.Problem, StringComparison.Ordinal);
        var refused = await Assert.ThrowsAsync<ServiceException>(() => b.AddExistingEncryptedFolderAsync(emptyOnB, empty.RemoteFolderId, "Empty", Ct));
        Assert.Contains("is the header of \"Private\", another of your encrypted folders", refused.Message, StringComparison.Ordinal);
        Assert.Single(b.GetState().Folders);

        // With its own header back, Empty is added, under its own letters.
        await PutHeaderAsync(web, empty.RemoteFolderId, headers["Empty"]);
        Assert.Equal(checks["Empty"], (await b.PreviewEncryptedFolderAsync(empty.RemoteFolderId, localPath: null, Ct)).Check);
        Assert.Equal(checks["Empty"], (await b.AddExistingEncryptedFolderAsync(emptyOnB, empty.RemoteFolderId, "Empty", Ct)).EncryptionCheck);

        // The computer loses a folder's key (its keyring item is gone) and has to have it again from the Drive, where
        // by now the other folder's header is served again: it knows which folder this one is, and does not take it.
        await b.DisposeAsync();

        // Something in Empty that Private's key did make, as a server holding both folders' items can arrange: the
        // names in the folder no longer give the swap away.
        var fromPrivate = (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).First(i => i.Name != FolderHeader.FileName);
        await web.Browser.MoveAsync(fromPrivate.Id, empty.RemoteFolderId, Ct);

        await PutHeaderAsync(web, empty.RemoteFolderId, headers["Private"]);
        var kept = Directory.EnumerateFiles(B.Paths.VaultDirectory, "encrypted-*").ToList();
        Assert.Equal(2, kept.Count);
        foreach (var item in kept)
        {
            File.Delete(item);
        }

        b = await B.StartServiceAsync(signIn: false);
        await B.WaitUntilAsync(() => b.GetState().Folders.Single(f => f.RemoteFolderName == "Empty").Problem is not null, "said on the card");
        var problem = b.GetState().Folders.Single(f => f.RemoteFolderName == "Empty").Problem!;
        Assert.Contains("it is not this folder's own", problem, StringComparison.Ordinal);
        Assert.Contains("recovery sheet", problem, StringComparison.Ordinal);
        Assert.Null(b.GetState().Folders.Single(f => f.RemoteFolderName == "Empty").EncryptionCheck);
        Assert.Empty(Directory.EnumerateFileSystemEntries(emptyOnB));

        // Private, whose own header is where it belongs, has its key again from it.
        await B.WaitUntilAsync(() => b.GetState().Folders.Single(f => f.RemoteFolderName == "Private").EncryptionCheck == checks["Private"], "Private's key had again");
    }
}
