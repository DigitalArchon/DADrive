// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// The DA Drive code replaced, by the steps the manual gives for a code that has got out: the files go up again under a
/// new code as a new encrypted folder, the other computer downloads it into an empty folder, and the old folder is
/// deleted from the Drive for good. Nothing is doubled, nothing is uploaded twice, and nothing is lost.
/// </summary>
public sealed class CodeReplacedTests : EncryptedFolderSyncBase
{
    private const string Ledger = "the ledger, as it was first written down, in forty bytes or more";

    private static SortedDictionary<string, string> Files(string root) =>
        new(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToDictionary(p => Path.GetRelativePath(root, p), File.ReadAllText), StringComparer.Ordinal);

    [Fact]
    public async Task The_manuals_steps_for_a_code_that_got_out_leave_both_computers_in_sync_under_a_new_code_with_nothing_doubled()
    {
        var (a, aLocal, old, oldCode) = await FirstComputerAsync(("ledger.txt", Ledger), (Path.Combine("Taxes", "2025.txt"), "the tax return for 2025"));
        await using var _a = a;
        var (b, bLocal) = await SecondComputerAsync(oldCode, old.RemoteFolderId);
        await using var _b = b;
        await A.WaitUntilAsync(() => Files(bLocal).Count == 2 && a.GetState().Status == OverallStatus.UpToDate && b.GetState().Status == OverallStatus.UpToDate, "both computers in sync under the first code");
        var before = Files(aLocal);
        Assert.Equal(before, Files(bLocal));

        // While the folder is synced, the code stays: each step that would strand the folder is refused, and says what to do.
        Assert.Contains("Remove it from the list of sync folders first", (await Assert.ThrowsAsync<ServiceException>(() => a.ForgetCodeAsync(Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("is synced with", (await Assert.ThrowsAsync<ServiceException>(() => a.TrashDriveItemAsync(old.RemoteFolderId, Ct))).Message, StringComparison.Ordinal);

        // 1. On every computer: the folder off the list (its files stay), then the code forgotten.
        await a.RemoveFolderAsync(a.GetState().Folders.Single().Id, Ct);
        await b.RemoveFolderAsync(b.GetState().Folders.Single().Id, Ct);
        await a.ForgetCodeAsync(Ct);
        await b.ForgetCodeAsync(Ct);
        Assert.Equal(before, Files(aLocal));
        Assert.Equal(before, Files(bLocal));

        // 2. A new code on one computer, and the files there up again under it, as a new encrypted folder.
        var newCode = await a.CreateCodeAsync(Ct);
        Assert.NotEqual(oldCode, newCode);
        var folder = await a.AddNewEncryptedFolderAsync(aLocal, "Private, again", Ct);
        Assert.True(folder.Encrypted);
        Assert.NotEqual(old.RemoteFolderId, folder.RemoteFolderId);
        await A.WaitUntilAsync(
            async () => a.GetState().Status == OverallStatus.UpToDate && (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Count == 2,
            "the files up again under the new code");
        Assert.Equal(before, Files(aLocal));

        // 3. The new code on the other computer, and the new folder added there into an empty local folder: everything
        // comes down, and nothing goes up. Its old copy cannot be linked to the new folder (an encrypted folder is never
        // compared with files already here); it is deleted once the new one is in sync.
        await b.EnterCodeAsync(newCode, Ct);
        var upBefore = A.Proton.Requests.Count(r => r.Uri.AbsolutePath.StartsWith("/storage/blocks", StringComparison.Ordinal));
        Assert.StartsWith(DADriveService.BothSidesHoldFiles, (await Assert.ThrowsAsync<ServiceException>(() => b.AddExistingEncryptedFolderAsync(bLocal, folder.RemoteFolderId, "Private, again", Ct))).Message, StringComparison.Ordinal);
        Assert.Equal(before, Files(bLocal));
        var oldCopy = bLocal;
        bLocal = Directory.CreateDirectory(B.Folder.Combine("Private, again")).FullName;
        Assert.True((await b.AddExistingEncryptedFolderAsync(bLocal, folder.RemoteFolderId, "Private, again", Ct)).Encrypted);
        await A.WaitUntilAsync(() => Files(bLocal).Count == 2 && b.GetState().Status == OverallStatus.UpToDate && a.GetState().Status == OverallStatus.UpToDate, "the other computer in sync under the new code");
        Assert.Equal(before, Files(bLocal));
        Assert.Equal(before, Files(aLocal));
        Assert.Equal(upBefore, A.Proton.Requests.Count(r => r.Uri.AbsolutePath.StartsWith("/storage/blocks", StringComparison.Ordinal)));
        Directory.Delete(oldCopy, recursive: true);

        // 4. The old folder, with everything locked under the old code, to the trash and deleted for good.
        var everythingOld = A.Proton.Drive.All.Where(n => n.Id == old.RemoteFolderId || Under(n.ParentId, old.RemoteFolderId)).Select(n => n.Id).ToList();
        Assert.Equal(5, everythingOld.Count);
        await a.TrashDriveItemAsync(old.RemoteFolderId, Ct);
        var inTrash = Assert.Single(await TrashListing.ReadAsync(a, Ct));
        Assert.Equal((old.RemoteFolderId, "Private", "My files"), (inTrash.Id, inTrash.Name, await TrashListing.PlaceAsync(a, inTrash, Ct)));
        Assert.Equal(1, (await a.DeleteFromTrashAsync([inTrash.Id], Ct)).Done);
        Assert.Equal(everythingOld.Order(), A.Proton.Drive.DeletedForGood.Order());

        // From here on the two sync as before, under the new code; and nothing was doubled anywhere on the way.
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(bLocal, "written after.txt"), "written on the other computer, after");
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(aLocal, "written after.txt")), "a new file from the other computer");
        Assert.Equal("written on the other computer, after", await File.ReadAllTextAsync(Path.Combine(aLocal, "written after.txt"), Ct));
        await A.WaitUntilAsync(() => b.GetState().Status == OverallStatus.UpToDate && a.GetState().Status == OverallStatus.UpToDate, "both up to date at the end");
        Assert.Equal(3, Files(aLocal).Count);
        Assert.Equal(Files(aLocal), Files(bLocal));
        Assert.DoesNotContain(Files(aLocal).Keys.Concat(Files(bLocal).Keys), k => k.Contains("(#", StringComparison.Ordinal));
        Assert.Null(a.GetState().Folders.Single().NotEncrypted);
        Assert.Null(b.GetState().Folders.Single().NotEncrypted);
        Assert.Empty(A.Proton.Unexpected);

        bool Under(string? parentId, string folderId)
        {
            for (var id = parentId; id is not null; id = A.Proton.Drive.Find(id)?.ParentId)
            {
                if (id == folderId)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
