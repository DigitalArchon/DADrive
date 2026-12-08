// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Encryption;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Review finding F12: a plain sync folder, and adding a Drive folder as a plain one, knew an encrypted folder only by
/// its header file, which a server can leave out. Where the computer has an encrypted folder's key, that folder's
/// items are also known by their names, which only its key opens.
/// </summary>
public sealed class EncryptedNamesGiveItAwayTests : EncryptedFolderSyncBase
{
    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task Items_of_an_encrypted_folder_shown_elsewhere_without_a_header_are_not_synced_as_plain()
    {
        var (a, _, folder, code) = await FirstComputerAsync(("kept.txt", Secret + "kept"), ("loose.txt", Secret + "loose"), (Path.Combine("Papers", "will.txt"), Secret + "the will"));
        await using var _a = a;
        var web = await Web.SignInAsync();
        await using var _web = web;
        using var names = new NameCipher(FolderHeader.Open(DADriveCode.Parse(code)!, FolderHeader.FromText(a.ShowRecoverySheet().Folders.Single().Header)!, TestContext.Current.CancellationToken));

        // A plain sync folder on the same computer, in sync.
        var documents = await a.CreateDriveFolderAsync(a.DriveRoot()!, "Documents", Ct);
        var local = Directory.CreateDirectory(A.Folder.Combine("Documents")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "plain.txt"), "plain");
        await a.AddFolderAsync(local, documents, "Documents", Ct);
        await A.WaitUntilAsync(async () => a.GetState().Folders.All(f => f.Status == FolderStatus.UpToDate) && (await a.ListDriveAsync(documents, Ct)).Count == 1, "the plain folder in sync");

        // The server (or someone in the web app) puts a folder of the encrypted folder's, with what is in it, into the
        // plain one: no header anywhere near it. It is known by its name all the same: nothing of it comes down as a
        // file, nothing goes into it from here, and the plain folder's card says what it found.
        var papers = (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Single(i => i.Name == names.Encrypt("Papers"));
        await web.Browser.MoveAsync(papers.Id, documents, Ct);
        await A.WaitUntilAsync(
            () => a.GetState().Folders.Single(f => f.RemoteFolderId == documents).EncryptionNote?.Contains("An encrypted folder is inside this folder on the Drive", StringComparison.Ordinal) == true,
            "said on the plain folder's card");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "written after.txt"), "after");
        await A.WaitUntilAsync(async () => (await web.Browser.ListAsync(documents, Ct)).Any(i => i.Name == "written after.txt"), "the plain folder still syncing its own");
        Assert.Equal(["plain.txt", "written after.txt"], Directory.GetFileSystemEntries(local, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(local, p)).Order(StringComparer.Ordinal));

        // A single file of the encrypted folder's put there: it does not come down as a file of scrambled content
        // either, and the plain folder it was put in goes on syncing (one item does not switch a folder off).
        var loose = (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Single(i => i.Name == names.Encrypt("loose.txt"));
        await web.Browser.MoveAsync(loose.Id, documents, Ct);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "written later still.txt"), "later");
        await A.WaitUntilAsync(async () => (await web.Browser.ListAsync(documents, Ct)).Any(i => i.Name == "written later still.txt"), "the plain folder syncing on");
        await A.WaitUntilAsync(() => a.GetState().Folders.Single(f => f.RemoteFolderId == documents).Status is FolderStatus.UpToDate or FolderStatus.Incomplete, "the plain folder settled");
        Assert.Equal(["plain.txt", "written after.txt", "written later still.txt"], Directory.GetFileSystemEntries(local, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(local, p)).Order(StringComparer.Ordinal));

        // A folder holding such items, with no header, is not added as a plain sync folder either.
        var shadow = await web.Browser.CreateFolderAsync(web.RootFolderId, "Shadow", Ct);
        var kept = (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Single(i => i.Name == names.Encrypt("kept.txt"));
        await web.Browser.MoveAsync(kept.Id, shadow, Ct);
        var other = Directory.CreateDirectory(A.Folder.Combine("Shadow")).FullName;
        var refused = await Assert.ThrowsAsync<ServiceException>(() => a.AddFolderAsync(other, shadow, "Shadow", Ct));
        Assert.Contains("holds items of an encrypted folder of yours", refused.Message, StringComparison.Ordinal);
        Assert.Equal(2, a.GetState().Folders.Count);

        // A folder with nothing of the kind in it is added as before.
        var ordinary = await web.Browser.CreateFolderAsync(web.RootFolderId, "Ordinary", Ct);
        await a.AddFolderAsync(other, ordinary, "Ordinary", Ct);
        Assert.Equal(3, a.GetState().Folders.Count);
    }
}
