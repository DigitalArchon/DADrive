// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Encryption;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Two computers sync an encrypted folder with one code. A third is set up carelessly: with no code at all, with a
/// code of its own made there, or with a wrong one pasted. None of that may harm the folder or the two computers, the
/// third must be told what is wrong in words, and it must be possible to put right.
/// </summary>
public sealed class ThirdComputerTests : EncryptedFolderSyncBase
{
    private readonly ProtonDriveHarness _third;

    public ThirdComputerTests()
    {
        _third = new ProtonDriveHarness(A.Proton) { Options = Quick };
    }

    private async Task<Dictionary<string, byte[]?>> OnDriveAsync(Backend.IDriveBackend web, string folderId) =>
        await AsProtonSeesItOnceSettledAsync(web, folderId, Web.Folder.Combine("downloads")) ?? [];

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_third_computer_with_no_code_a_code_of_its_own_or_a_wrong_one_harms_nothing_and_can_be_put_right()
    {
        var (a, aLocal, folder, code) = await FirstComputerAsync(("kept.txt", Secret + "kept"), (Path.Combine("Papers", "will.txt"), Secret + "will"));
        await using var _a = a;
        var (b, bLocal) = await SecondComputerAsync(code, folder.RemoteFolderId);
        await using var _b = b;
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "Papers", "will.txt")), "B set up");
        var web = await Web.SignInAsync();
        await using var _web = web;
        var header = (await OnDriveAsync(web, folder.RemoteFolderId))[FolderHeader.FileName]!;
        var papers = (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Single(i => i.Name == "Papers").Id;
        var before = (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Select(i => (i.Id, i.Name)).Order().ToList();

        try
        {
            var c = await _third.StartServiceAsync();
            await using var _c = c;
            var cLocal = Directory.CreateDirectory(_third.Folder.Combine("Private on the third")).FullName;
            var cPlain = Directory.CreateDirectory(_third.Folder.Combine("Plain on the third")).FullName;

            // ---- No code at all. The folder is not to be had in any form: not as what it is, and not as scrambled files.
            Assert.False(c.GetState().Code!.Held);
            Assert.Contains("needs your DA Drive code", (await Assert.ThrowsAsync<ServiceException>(() => c.AddExistingEncryptedFolderAsync(cLocal, folder.RemoteFolderId, "Private", Ct))).Message, StringComparison.Ordinal);
            Assert.Contains("is an encrypted folder", (await Assert.ThrowsAsync<ServiceException>(() => c.AddFolderAsync(cPlain, folder.RemoteFolderId, "Private", Ct))).Message, StringComparison.Ordinal);
            var inside = await Assert.ThrowsAsync<ServiceException>(() => c.AddFolderAsync(cPlain, papers, "Papers", Ct));
            Assert.Contains("encrypted folder", inside.Message, StringComparison.Ordinal);
            Assert.Empty(c.GetState().Folders);
            Assert.Empty(Directory.EnumerateFileSystemEntries(cPlain));

            // On its Drive page the folder is marked, and everything in it is held, nameless; nothing goes into it.
            Assert.True((await c.ListDriveAsync(c.DriveRoot(), Ct)).Single(i => i.Id == folder.RemoteFolderId).Encrypted);
            Assert.All(await c.ListDriveAsync(folder.RemoteFolderId, Ct), i => Assert.True(i.Held && i.Name == "Unreadable item"));
            await Assert.ThrowsAsync<ServiceException>(() => c.CreateDriveFolderAsync(folder.RemoteFolderId, "put in from the third", Ct));
            var stray = _third.Folder.Combine("stray.txt");
            await File.WriteAllTextAsync(stray, "put in from a computer without the code", Ct);
            var upload = c.StartUpload(stray, folder.RemoteFolderId);
            await _third.WaitUntilAsync(() => c.GetState().Transfers.Single(t => t.Id == upload).Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting), "the upload refused");
            Assert.Equal(ActivityStatus.Failed, c.GetState().Transfers.Single(t => t.Id == upload).Status);
            Assert.Contains("this computer cannot open", c.GetState().Transfers.Single(t => t.Id == upload).Error, StringComparison.Ordinal);

            // The whole Drive synced as one folder there: everything else comes down, the encrypted folder does not,
            // in no form, and the card says so.
            var documents = await web.Browser.CreateFolderAsync(web.RootFolderId, "Documents", Ct);
            var plain = Web.Folder.Combine("plain.txt");
            await File.WriteAllTextAsync(plain, "a plain file elsewhere on the Drive", Ct);
            await web.Browser.UploadAsync(plain, documents, null, Ct);
            var whole = Directory.CreateDirectory(_third.Folder.Combine("Whole Drive")).FullName;
            await c.AddFolderAsync(whole, c.DriveRoot(), "My files", Ct);
            await _third.WaitUntilAsync(() => File.Exists(Path.Combine(whole, "Documents", "plain.txt")) && c.GetState().Folders.Single().EncryptionNote is not null, "the rest of the Drive on the third, and its card saying what is left out");
            Assert.StartsWith("An encrypted folder is inside this folder on the Drive. It is not synced through here", c.GetState().Folders.Single().EncryptionNote, StringComparison.Ordinal);
            await _third.WaitUntilAsync(() => c.GetState().Status == OverallStatus.UpToDate, "up to date");
            // The folder itself is there, by its own (plain) name, and empty: none of its scrambled names or content.
            Assert.Equal(["Documents", Path.Combine("Documents", "plain.txt"), "Private"], Snapshot(whole).Keys);

            // Something put into that empty folder there does not go up: it would be a plain file in an encrypted folder.
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(whole, "Private", "put in by mistake.txt"), "written into the empty folder on the third");
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(whole, "Documents", "beside.txt"), "an ordinary file made at the same time");
            await _third.WaitUntilAsync(async () => (await web.Browser.ListAsync(documents, Ct)).Any(i => i.Name == "beside.txt"), "the ordinary file up");
            await _third.WaitUntilAsync(() => c.GetState().Activity.Any(x => x.Name == "put in by mistake.txt" && x.Status == ActivityStatus.Failed), "the file for the encrypted folder refused");
            Assert.Equal("This is an encrypted folder, which is synced only as a sync folder of its own.", c.GetState().Activity.First(x => x.Name == "put in by mistake.txt" && x.Status == ActivityStatus.Failed).Error);
            Assert.Equal(
                $"An item here is not synced: {Path.Combine("Private", "put in by mistake.txt")} (it is in an encrypted folder, which is synced only as a sync folder of its own, with your DA Drive code). It is tried again every minute or so.",
                c.GetState().Folders.Single().NotSynced);
            Assert.Equal(before, (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Select(i => (i.Id, i.Name)).Order().ToList());
            File.Delete(Path.Combine(whole, "Private", "put in by mistake.txt"));

            // A file only opened (its time of last access changes, nothing else): nothing goes up for it. Shown by
            // what is made after it: that goes up, and the file opened has still only the version it had.
            foreach (var (computer, service, opened, marker, driveFolder) in new[]
            {
                (_third, c, Path.Combine(whole, "Documents", "plain.txt"), Path.Combine(whole, "Documents", "made after.txt"), documents),
                (A, a, Path.Combine(aLocal, "kept.txt"), Path.Combine(aLocal, "made after.txt"), folder.RemoteFolderId),
            })
            {
                var versions = A.Proton.Drive.All.Where(n => n.ParentId == driveFolder).ToDictionary(n => n.Id, n => n.Revisions.Count);
                File.SetLastAccessTimeUtc(opened, DateTime.UtcNow.AddMinutes(5));
                _ = await File.ReadAllBytesAsync(opened, Ct);
                await ProtonDriveHarness.WriteOldAsync(marker, "made after the other was opened");
                await computer.WaitUntilAsync(() => A.Proton.Drive.All.Count(n => n.ParentId == driveFolder && n.State == FakeDrive.LinkState.Active) == versions.Count + 1 && service.GetState().Folders.All(f => f.Status is FolderStatus.UpToDate or FolderStatus.Incomplete), "what was made after is up");
                Assert.All(versions, v => Assert.Equal(v.Value, A.Proton.Drive.Find(v.Key)!.Revisions.Count));
            }

            await c.RemoveFolderAsync(c.GetState().Folders.Single().Id, Ct);

            // ---- A code of its own, made there by mistake. It opens nothing of the folder, and changes nothing of it.
            var own = await c.CreateCodeAsync(Ct);
            Assert.NotEqual(code, own);
            Assert.NotEqual(a.GetState().Code!.Check, c.GetState().Code!.Check);
            var wrong = await Assert.ThrowsAsync<ServiceException>(() => c.AddExistingEncryptedFolderAsync(cLocal, folder.RemoteFolderId, "Private", Ct));
            Assert.Contains("This computer's DA Drive code does not open that folder", wrong.Message, StringComparison.Ordinal);
            Assert.Contains("four letters", wrong.Message, StringComparison.Ordinal);
            Assert.Empty(c.GetState().Folders);
            Assert.All(await c.ListDriveAsync(folder.RemoteFolderId, Ct), i => Assert.True(i.Held));

            // An encrypted folder of its own under that code: the other computers see one they cannot open, and that is all.
            var mineLocal = Directory.CreateDirectory(_third.Folder.Combine("Made under the wrong code")).FullName;
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(mineLocal, "third.txt"), Secret + "third");
            var mine = await c.AddNewEncryptedFolderAsync(mineLocal, "Made on the third", Ct);
            await _third.WaitUntilAsync(() => c.GetState().Status == OverallStatus.UpToDate, "the third's own folder up");
            Assert.True((await a.ListDriveAsync(a.DriveRoot(), Ct)).Single(i => i.Id == mine.RemoteFolderId).Encrypted);
            Assert.All(await a.ListDriveAsync(mine.RemoteFolderId, Ct), i => Assert.True(i.Held));
            var aOther = Directory.CreateDirectory(A.Folder.Combine("The third's on A")).FullName;
            Assert.Contains("does not open that folder", (await Assert.ThrowsAsync<ServiceException>(() => a.AddExistingEncryptedFolderAsync(aOther, mine.RemoteFolderId, "Made on the third", Ct))).Message, StringComparison.Ordinal);

            // The first two go on as before, and their folder is as it was: its header untouched, nothing added to it.
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(aLocal, "made meanwhile.txt"), Secret + "meanwhile");
            await B.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "made meanwhile.txt")), "A's new file on B");
            Assert.Equal(header, (await OnDriveAsync(web, folder.RemoteFolderId))[FolderHeader.FileName]);
            Assert.Null(a.GetState().Folders.Single().EncryptionNote);
            Assert.Null(b.GetState().Folders.Single().EncryptionNote);
            Assert.Equal(before.Count + 2, (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Count);

            // ---- Put right. The right code is not taken over the wrong one unasked, and the wrong one is not forgotten
            // while something there is locked with it.
            Assert.Contains("already has a DA Drive code, and it is not this one", (await Assert.ThrowsAsync<ServiceException>(() => c.EnterCodeAsync(code, Ct))).Message, StringComparison.Ordinal);
            Assert.Contains("encrypted folder synced here", (await Assert.ThrowsAsync<ServiceException>(() => c.ForgetCodeAsync(Ct))).Message, StringComparison.Ordinal);
            await c.RemoveFolderAsync(c.GetState().Folders.Single().Id, Ct);
            Assert.True(File.Exists(Path.Combine(mineLocal, "third.txt")));
            await c.ForgetCodeAsync(Ct);

            // A wrong code pasted (a real one, of someone else's making): taken, as none can be checked by itself, and
            // found out where it is used.
            await c.EnterCodeAsync(DADriveCode.New().ToString(), Ct);
            Assert.NotEqual(a.GetState().Code!.Check, c.GetState().Code!.Check);
            Assert.Contains("does not open that folder", (await Assert.ThrowsAsync<ServiceException>(() => c.AddExistingEncryptedFolderAsync(cLocal, folder.RemoteFolderId, "Private", Ct))).Message, StringComparison.Ordinal);
            await c.ForgetCodeAsync(Ct);
            Assert.Contains("is not a code DA Drive made", (await Assert.ThrowsAsync<ServiceException>(() => c.EnterCodeAsync("my own password 123", Ct))).Message, StringComparison.Ordinal);

            // The right one: the same four letters as on the others, and the folder comes down as they have it.
            await c.EnterCodeAsync(code, Ct);
            Assert.Equal(a.GetState().Code!.Check, c.GetState().Code!.Check);
            Assert.True((await c.AddExistingEncryptedFolderAsync(cLocal, folder.RemoteFolderId, "Private", Ct)).Encrypted);
            await _third.WaitUntilAsync(() => Snapshot(cLocal).SequenceEqual(Snapshot(aLocal)), "the folder on the third as on the first");
            Assert.Equal(Secret + "will", await File.ReadAllTextAsync(Path.Combine(cLocal, "Papers", "will.txt"), Ct));
            Assert.Null(c.GetState().Folders.Single().EncryptionNote);
            Assert.Equal(header, (await OnDriveAsync(web, folder.RemoteFolderId))[FolderHeader.FileName]);
            Assert.Empty(A.Proton.Unexpected);
        }
        finally
        {
            _third.Dispose();
        }
    }
}
