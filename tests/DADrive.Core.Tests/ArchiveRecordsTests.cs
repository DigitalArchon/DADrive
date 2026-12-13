// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Records;
using DADrive.Encryption;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

public sealed class ArchiveRecordsTests : EncryptedFolderSyncBase
{
    private static FolderInfo Card(DADriveService a) => a.GetState().Archives!.Single();

    [Fact]
    public async Task Account_records_do_not_reveal_names_from_a_locked_archive()
    {
        await using var a = await A.StartServiceAsync();
        var accountCode = DADriveCode.Parse(await a.CreateCodeAsync(Ct))!;
        await a.StartRecordsAsync(Ct);
        await A.WaitUntilAsync(() => a.GetState().Records is { On: true, Busy: false }, "started records");
        var local = Directory.CreateDirectory(A.Folder.Combine("source")).FullName;
        const string filename = "confidential-filename.txt";
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, filename), "example");
        var secret = DADriveCode.New().ToString();
        await a.ArchiveFolderAsync(new ArchiveRequest(local, "Box", ArchiveEncryption.OwnCode, secret, KeepKey: false), Ct);
        await A.WaitUntilAsync(() => Card(a) is { Paused: true, Archive.KeyHere: false }, "locked after archiving");
        var card = Card(a);
        await a.UnlockArchiveAsync(card.Id, secret, false, false, Ct);
        var browserItem = await a.CreateDriveFolderAsync(card.RemoteFolderId, "private-browser-folder", Ct);
        a.LockArchive(card.Id);
        Assert.False(Card(a).Archive!.KeyHere);
        // Flush the last revision before the second computer lists and downloads it. Otherwise a new
        // revision can legitimately arrive between those two requests.
        await a.StopRecordsAsync(Ct);
        await using var b = await B.SignInAsync();
        var records = (await b.Browser.ListAsync(b.RootFolderId, Ct)).Single(i => i.Name == DADriveService.RecordsFolderName);
        var target = B.Folder.Combine("recordcopy");
        var copies = await AsProtonSeesItAsync(b, records.Id, target);
        var entries = copies.Values.SelectMany(data => RecordsFormat.Read(accountCode, data!).Entries).ToList();
        Assert.DoesNotContain(entries, e => e.Name == filename || e.Name == "private-browser-folder");
        Assert.Contains(entries, e => e.Item == IdKey.Of(browserItem) && NameCipher.HasEncryptedForm(e.Name));
        var plainHash = System.Security.Cryptography.SHA256.HashData("example"u8);
        Assert.DoesNotContain(entries, e => e.Sha256?.SequenceEqual(plainHash) == true);
        Assert.Contains(entries, e => !e.IsFolder && NameCipher.HasEncryptedForm(e.Name) && e.Sha256 != null);
    }

    [Fact]
    public async Task Declining_a_folder_removal_leaves_an_actionable_archive()
    {
        await using var a = await A.StartServiceAsync();
        var local = Directory.CreateDirectory(A.Folder.Combine("source")).FullName;
        var sub = Directory.CreateDirectory(Path.Combine(local, "Old")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(sub, "save.txt"), "saved");
        var card = await a.ArchiveFolderAsync(new ArchiveRequest(local, "Box", ArchiveEncryption.None), Ct);
        await A.WaitUntilAsync(() => Card(a).Paused, "archived");
        Directory.Move(sub, A.Folder.Combine("out"));
        await a.UpdateArchiveAsync(card.Id, null, false, Ct);
        await A.WaitUntilAsync(() => a.GetState().HeldFolderRemovals.Count > 0 || Card(a).Paused, "missing folder decision");
        var held = Assert.Single(a.GetState().HeldFolderRemovals);
        a.DeclineFolderRemoval(held.RemoteFolderId);
        await A.WaitUntilAsync(() => Card(a).Declined > 0, "decision acknowledged");
        Assert.Empty(a.GetState().HeldFolderRemovals);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "after-decline.txt"), "after");
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(card.RemoteFolderId, Ct)).Any(i => i.Name == "after-decline.txt"), "saw next local change");
        Assert.False(Card(a).Paused);
        Assert.Empty(a.GetState().HeldFolderRemovals);
        a.AskAgain(card.Id);
        var asked = Assert.Single(a.GetState().HeldFolderRemovals);
        Assert.Equal(held.RemoteFolderId, asked.RemoteFolderId);
        a.ConfirmFolderRemoval(asked.RemoteFolderId);
        await A.WaitUntilAsync(() => Card(a).Paused, "update can finish after asking again through service");
    }
}
