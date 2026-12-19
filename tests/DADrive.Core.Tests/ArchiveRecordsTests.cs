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

    /// <summary>
    /// Review of 01a6a8d, finding 5: with change records on, a file removed from the archive's copy on the Drive (in the
    /// web app) was held by the records, so the engine never saw it and refused nothing; past the grace a held change no
    /// longer counted, and the update ended and was dated with the Drive's copy short of the file. It does not end, and
    /// the card says why.
    /// </summary>
    [Fact]
    public async Task A_change_to_the_archives_copy_held_by_change_records_keeps_its_update_from_ending()
    {
        await using var a = await A.StartServiceAsync();
        await a.CreateCodeAsync(Ct);
        await a.StartRecordsAsync(Ct);
        await A.WaitUntilAsync(() => a.GetState().Records is { On: true, Busy: false }, "started records");
        var local = Directory.CreateDirectory(A.Folder.Combine("source")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "kept.txt"), "kept");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "notes.txt"), "notes");
        var card = await a.ArchiveFolderAsync(new ArchiveRequest(local, "Box", ArchiveEncryption.None), Ct);
        await A.WaitUntilAsync(() => Card(a) is { Paused: true, Archive.DoneUtc: not null }, "archived");
        var done = Card(a).Archive!.DoneUtc;

        await using (var web = await Web.SignInAsync())
        {
            var notes = (await web.Browser.ListAsync(card.RemoteFolderId, Ct)).Single(i => i.Name == "notes.txt");
            await web.Browser.TrashAsync(notes.Id, Ct);
        }

        await a.UpdateArchiveAsync(card.Id, null, false, Ct);
        await A.WaitUntilAsync(
            () => Card(a) is { Status: FolderStatus.Incomplete, NotSynced: { } why } && why.Contains("held by change records", StringComparison.Ordinal),
            () => $"the card saying why the update does not end: {Card(a)}");
        Assert.Contains(a.GetState().Records!.HeldChanges, h => h.Name == "notes.txt");
        Assert.False(Card(a).Paused);
        Assert.Equal(done, Card(a).Archive!.DoneUtc);
        Assert.True(File.Exists(Path.Combine(local, "notes.txt")));
    }

    /// <summary>
    /// Review of 01a6a8d, finding 6: a change to the archive's copy on the Drive is refused, so its update never ends; the
    /// card said "Stop the update", and nothing did that: the engine ran on, mirroring the folder, at every start. Stop
    /// the update leaves it stopped, with the date of its last update that ended, also after a restart.
    /// </summary>
    [Fact]
    public async Task An_update_the_archive_cannot_end_is_stopped_on_the_users_word_and_stays_stopped()
    {
        var a = await A.StartServiceAsync();
        var local = Directory.CreateDirectory(A.Folder.Combine("source")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "notes.txt"), "notes");
        var card = await a.ArchiveFolderAsync(new ArchiveRequest(local, "Box", ArchiveEncryption.None), Ct);
        await A.WaitUntilAsync(() => Card(a) is { Paused: true, Archive.DoneUtc: not null }, "archived");
        var done = Card(a).Archive!.DoneUtc;

        // Changed on the Drive, in the web app: the archive never takes it, and the update does not end.
        await using (var web = await Web.SignInAsync())
        {
            var notes = Assert.Single(await web.Browser.ListAsync(card.RemoteFolderId, Ct));
            var source = Web.Folder.Combine("elsewhere.txt");
            await File.WriteAllTextAsync(source, "changed on the web", Ct);
            await web.Browser.UploadNewVersionAsync(notes.Id, source, null, Ct);
        }

        await a.UpdateArchiveAsync(card.Id, null, false, Ct);
        await A.WaitUntilAsync(
            () => Card(a).NotSynced?.Contains("an archive never changes the folder on this computer", StringComparison.Ordinal) == true,
            () => $"the change refused: {Card(a)}");

        await a.StopArchiveUpdateAsync(card.Id, Ct);
        Assert.True(Card(a).Paused);
        Assert.Equal(done, Card(a).Archive!.DoneUtc);
        Assert.Null(a.EngineOf(card.Id));
        Assert.Equal("notes", await File.ReadAllTextAsync(Path.Combine(local, "notes.txt"), Ct));
        await a.DisposeAsync();

        await using var again = await A.StartServiceAsync(signIn: false);
        await A.WaitUntilAsync(() => again.GetState().Account.SignedIn, "signed in again");
        Assert.True(Card(again).Paused);
        Assert.Equal(done, Card(again).Archive!.DoneUtc);
        Assert.Null(again.EngineOf(card.Id));
    }
}
