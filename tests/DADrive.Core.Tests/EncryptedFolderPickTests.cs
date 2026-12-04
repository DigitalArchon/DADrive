// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Choosing the encrypted folder to sync on a second computer, as it went on a real account: the code pasted, the
/// folder looked through on the Drive page, and then "Add a folder".
/// </summary>
public sealed class EncryptedFolderPickTests : EncryptedFolderSyncBase
{
    [Fact]
    public async Task A_folder_looked_through_on_the_Drive_page_first_is_added_all_the_same_and_one_that_is_not_it_says_what_it_is()
    {
        var (a, _, folder, code) = await FirstComputerAsync(("will.txt", Secret + "the will"), (Path.Combine("Papers", "tax.txt"), Secret + "the tax return"));
        await using var _a = a;
        var b = await B.StartServiceAsync();
        await using var _b = b;
        await b.EnterCodeAsync(code, Ct);

        // Looked through on the Drive page first: in plain, without its header.
        var top = await b.ListDriveAsync(b.DriveRoot()!, Ct);
        Assert.True(top.Single(i => i.Id == folder.RemoteFolderId).Encrypted);
        var inside = await b.ListDriveAsync(folder.RemoteFolderId, Ct);
        Assert.Equal(["Papers", "will.txt"], inside.Select(i => i.Name).Order());
        var papers = inside.Single(i => i.Name == "Papers").Id;
        Assert.Equal(["tax.txt"], (await b.ListDriveAsync(papers, Ct)).Select(i => i.Name));

        // The folder itself: opened, with its check letters, and added.
        var preview = await b.PreviewEncryptedFolderAsync(folder.RemoteFolderId, localPath: null, Ct);
        Assert.Equal((a.GetState().Folders.Single().EncryptionCheck, (string?)null), (preview.Check, preview.Problem));

        // Not the folder itself: the top of the Drive (what a picker left at "My files" names), or a folder inside the
        // encrypted one. Each says what was chosen and what to choose, not that "that folder has no header file".
        var atTop = await b.PreviewEncryptedFolderAsync(b.DriveRoot()!, localPath: null, Ct);
        Assert.Null(atTop.Check);
        Assert.Contains("\"My files\" itself", atTop.Problem, StringComparison.Ordinal);
        var within = await b.PreviewEncryptedFolderAsync(papers, localPath: null, Ct);
        Assert.Null(within.Check);
        Assert.Contains("inside the encrypted folder \"Private\"", within.Problem, StringComparison.Ordinal);
        var local = Directory.CreateDirectory(B.Folder.Combine("Private on B")).FullName;
        Assert.Contains("\"My files\" itself", (await Assert.ThrowsAsync<ServiceException>(() => b.AddExistingEncryptedFolderAsync(local, b.DriveRoot()!, "My files", Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("inside the encrypted folder \"Private\"", (await Assert.ThrowsAsync<ServiceException>(() => b.AddExistingEncryptedFolderAsync(local, papers, "Papers", Ct))).Message, StringComparison.Ordinal);
        Assert.Empty(b.GetState().Folders);

        Assert.True((await b.AddExistingEncryptedFolderAsync(local, folder.RemoteFolderId, "Private", Ct)).Encrypted);
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(local, "Papers", "tax.txt")) && File.Exists(Path.Combine(local, "will.txt")), "the files here, in plain");
        Assert.Equal(Secret + "the will", await File.ReadAllTextAsync(Path.Combine(local, "will.txt"), Ct));
        Assert.Empty(A.Proton.Unexpected);
    }
}
