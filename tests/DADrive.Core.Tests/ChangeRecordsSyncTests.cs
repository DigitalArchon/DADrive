// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using DADrive.Core.Records;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Change records between two of the user's computers, on one stand-in Proton account: what one DA Drive does reaches
/// the other without asking, and a change neither made (from the web, a phone, or the server itself, signed with the
/// user's own key all the same) is held on both until the user accepts it.
/// </summary>
[Collection(nameof(ChangeRecordsCollection))]
public sealed class ChangeRecordsSyncTests : IDisposable
{
    private readonly ProtonDriveHarness _a = new();
    private readonly ProtonDriveHarness _b;

    public ChangeRecordsSyncTests()
    {
        _b = new ProtonDriveHarness(_a.Proton);
        DADriveService.RecordsWriteDelay = TimeSpan.FromMilliseconds(200);
        DADriveService.RecordsReadDelay = TimeSpan.FromMilliseconds(100);
        DADriveService.HeldChangeGrace = TimeSpan.Zero;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FakeDrive Server => _a.Proton.Drive;

    public void Dispose()
    {
        _b.Dispose();
        _a.Dispose();
    }

    [Fact]
    [Trait("Attack", "Records")]
    public async Task Each_computer_takes_the_others_changes_unasked_and_one_neither_made_is_held_on_both_until_accepted()
    {
        var (a, aLocal, remote) = await FirstComputerAsync();
        await using var _ = a;
        var (b, bLocal) = await SecondComputerAsync(a, remote);
        await using var __ = b;

        // What each DA Drive does goes to the other, and nothing is held.
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(aLocal, "from A.txt"), "made on A");
        await _a.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "from A.txt")), "A's file on B");
        Directory.CreateDirectory(Path.Combine(bLocal, "B's folder"));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(bLocal, "B's folder", "from B.txt"), "made on B");
        await _a.WaitUntilAsync(() => File.Exists(Path.Combine(aLocal, "B's folder", "from B.txt")), "B's file on A");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(aLocal, "from A.txt"), "edited on A");
        await _a.WaitUntilAsync(() => File.ReadAllText(Path.Combine(bLocal, "from A.txt")) == "edited on A", "A's edit on B");
        File.Move(Path.Combine(bLocal, "B's folder", "from B.txt"), Path.Combine(bLocal, "renamed on B.txt"));
        await _a.WaitUntilAsync(() => File.Exists(Path.Combine(aLocal, "renamed on B.txt")), "B's move on A");
        File.Delete(Path.Combine(aLocal, "before.txt"));
        await _a.WaitUntilAsync(() => !File.Exists(Path.Combine(bLocal, "before.txt")), "A's removal on B");
        Assert.Equal(0, a.GetState().Records!.HeldChangeCount);
        Assert.Equal(0, b.GetState().Records!.HeldChangeCount);

        // A file "made on the web": signed with the user's own key, as Proton's apps sign, but no DA Drive recorded it.
        using var key = _a.Proton.UnlockedAddressKey();
        var planted = ServerCrypto.PlantFile(Server, remote, "Invoice.pdf", Encoding.UTF8.GetBytes("not from a DA Drive"), key, FakeProton.Email);
        await _a.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 1 && b.GetState().Records!.HeldChangeCount == 1, "the file held on both");
        var held = Assert.Single(b.GetState().Records!.HeldChanges);
        Assert.Equal((planted.Id, "Invoice.pdf", "new", bLocal), (held.Id, held.Name, held.Change, held.Folder));
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        Assert.False(File.Exists(Path.Combine(aLocal, "Invoice.pdf")));
        Assert.False(File.Exists(Path.Combine(bLocal, "Invoice.pdf")));

        // Accepted on A: synced there, recorded with the content A received, and taken by B without asking.
        await a.AcceptHeldChangeAsync(planted.Id, Ct);
        await _a.WaitUntilAsync(() => File.Exists(Path.Combine(aLocal, "Invoice.pdf")), "the accepted file on A");
        await _a.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "Invoice.pdf")), "the accepted file on B, unasked");
        Assert.Equal("not from a DA Drive", await File.ReadAllTextAsync(Path.Combine(bLocal, "Invoice.pdf"), Ct));
        await _a.WaitUntilAsync(() => b.GetState().Records!.HeldChangeCount == 0, "nothing held on B");
        Assert.Contains(b.GetState().Records!.OtherComputers, c => c.Name == Environment.MachineName);
    }

    [Fact]
    [Trait("Attack", "Records")]
    public async Task A_new_version_or_a_removal_no_DA_Drive_made_is_held_and_the_copy_here_kept_until_accepted()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _ = a;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "keep.txt"), "keep me");
        await _a.WaitUntilAsync(async () => (await a.ListDriveAsync(remote, Ct)).Any(i => i.Name == "keep.txt"), "keep.txt uploaded");
        await _a.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "up to date");

        // The server offers a file's version again as a new one, and moves another to the trash.
        var listed = await a.ListDriveAsync(remote, Ct);
        var before = Server.Find(listed.Single(i => i.Name == "before.txt").Id)!;
        Server.ReplayAsNewRevision(before, _ => { });
        var keep = Server.Find(listed.Single(i => i.Name == "keep.txt").Id)!;
        keep.State = FakeDrive.LinkState.Trashed;
        Server.Changed(keep, FakeDrive.EventType.UpdateMetadata);

        await _a.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 2, "both held");
        var held = a.GetState().Records!.HeldChanges;
        Assert.Equal("changed", held.Single(h => h.Id == before.Id).Change);
        Assert.Equal(("removed", "keep.txt"), held.Single(h => h.Id == keep.Id) is var r ? (r.Change, r.Name) : default);
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        Assert.Equal("keep me", await File.ReadAllTextAsync(Path.Combine(local, "keep.txt"), Ct));

        // Accepted: the removal goes through (to the Trash), and nothing is held any more.
        await a.AcceptHeldChangesAsync(a.GetState().Folders.Single().Id, Ct);
        await _a.WaitUntilAsync(() => !File.Exists(Path.Combine(local, "keep.txt")), "the accepted removal made here");
        Assert.Contains(Directory.GetFiles(Path.Combine(_a.TrashPath, "files")), f => File.ReadAllText(f) == "keep me");
        await _a.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 0, "nothing held");
    }

    [Fact]
    [Trait("Attack", "Records")]
    public async Task A_wrong_code_and_a_record_file_altered_on_the_Drive_are_refused_and_vouch_for_nothing()
    {
        var (a, aLocal, remote) = await FirstComputerAsync();
        await using var _ = a;
        var code = a.ShowRecordsCode();
        var aRecent = (await RecordFilesAsync(a)).Single(i => i.Name.EndsWith(".recent", StringComparison.Ordinal)).Name;

        var b = await _b.StartServiceAsync();
        await using var __ = b;
        var wrong = await Assert.ThrowsAsync<ServiceException>(() => b.JoinRecordsAsync(RecordsCode.New().ToString(), Ct));
        Assert.Contains("does not open the change records", wrong.Message, StringComparison.Ordinal);
        await b.JoinRecordsAsync(code, Ct);
        var bLocal = Directory.CreateDirectory(_b.Folder.Combine("Sync on B")).FullName;
        await b.AddFolderAsync(bLocal, remote, "Sync", Ct);
        await _a.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "before.txt")) && b.GetState().Records is { Busy: false }, "B set up");

        // The server plants a file, and swaps A's record file for one that says A made it: A's real file of changes,
        // made anew with an entry for the planted file and one byte of it altered (the server has no code to lock it with).
        using var key = _a.Proton.UnlockedAddressKey();
        var planted = ServerCrypto.PlantFile(Server, remote, "Invoice.pdf", Encoding.UTF8.GetBytes("planted"), key, FakeProton.Email);
        var recentItem = (await RecordFilesAsync(a)).Single(i => i.Name == aRecent);
        var recent = Server.Find(recentItem.Id)!;
        var computer = Guid.ParseExact(recentItem.Name[..32], "N");
        var forged = RecordsFormat.Write(RecordsCode.Parse(code)!, new RecordsFile(RecordsFileKind.Recent, computer, "A", 1_000, 1, [
            new RecordEntry(IdKey.Of(planted.Id), IdKey.Of(remote), "Invoice.pdf", false, IdKey.Of(planted.ActiveRevisionId), SHA256.HashData("planted"u8), 1, false, DateTime.UtcNow)]));
        forged[^20] ^= 1;
        recent.State = FakeDrive.LinkState.Trashed;
        Server.Changed(recent, FakeDrive.EventType.UpdateMetadata);
        ServerCrypto.PlantFile(Server, recent.ParentId!, recentItem.Name, forged, key, FakeProton.Email);

        await _a.WaitUntilAsync(() => b.GetState().Records!.Problem is not null && b.GetState().Records!.HeldChangeCount == 1, "the altered record refused and the file held");
        Assert.Contains("changed by something other than DA Drive", b.GetState().Records!.Problem, StringComparison.Ordinal);
        Assert.Equal(planted.Id, Assert.Single(b.GetState().Records!.HeldChanges).Id);
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        Assert.False(File.Exists(Path.Combine(bLocal, "Invoice.pdf")));
    }

    /// <summary>A, with one synced folder holding before.txt, then change records turned on, the starting point read and written.</summary>
    private async Task<(DADriveService Service, string Local, string Remote)> FirstComputerAsync()
    {
        var a = await _a.StartServiceAsync();
        var remote = await a.CreateDriveFolderAsync(a.DriveRoot(), "Sync", Ct);
        var local = Directory.CreateDirectory(_a.Folder.Combine("Sync on A")).FullName;
        await a.AddFolderAsync(local, remote, "Sync", Ct);
        await _a.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "A first up to date");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "before.txt"), "from before");
        await _a.WaitUntilAsync(async () => (await a.ListDriveAsync(remote, Ct)).Any(i => i.Name == "before.txt"), "before.txt uploaded");
        await _a.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "A up to date");

        await a.StartRecordsAsync(Ct);
        await _a.WaitUntilAsync(() => a.GetState().Records is { On: true, Busy: false }, "A's starting point read");
        await _a.WaitUntilAsync(async () => (await RecordFilesAsync(a)).Count == 2, "A's record files on the Drive");

        return (a, local, remote);
    }

    /// <summary>The record files on the Drive, as the Drive page lists them (the server itself knows no names).</summary>
    private static async Task<IReadOnlyList<DriveItemInfo>> RecordFilesAsync(DADriveService service)
    {
        var folder = (await service.ListDriveAsync(service.DriveRoot(), Ct)).FirstOrDefault(i => i.Name == DADriveService.RecordsFolderName);

        return folder is null
            ? []
            : [.. (await service.ListDriveAsync(folder.Id, Ct)).Where(i => i.Name.EndsWith(".base", StringComparison.Ordinal) || i.Name.EndsWith(".recent", StringComparison.Ordinal))];
    }

    /// <summary>B, joined with A's code, syncing the same Drive folder into a folder of its own.</summary>
    private async Task<(DADriveService Service, string Local)> SecondComputerAsync(DADriveService a, string remote)
    {
        var b = await _b.StartServiceAsync();
        await b.JoinRecordsAsync(a.ShowRecordsCode(), Ct);
        var local = Directory.CreateDirectory(_b.Folder.Combine("Sync on B")).FullName;
        await b.AddFolderAsync(local, remote, "Sync", Ct);
        await _a.WaitUntilAsync(() => File.Exists(Path.Combine(local, "before.txt")) && b.GetState().Records is { Busy: false }, "B set up");

        return (b, local);
    }
}

/// <summary>Change records' tests set the service's records timings, so they do not run alongside each other.</summary>
[CollectionDefinition(nameof(ChangeRecordsCollection), DisableParallelization = true)]
public sealed class ChangeRecordsCollection;
