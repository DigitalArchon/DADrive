// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using DADrive.Core.Records;
using DADrive.Encryption;
using DADrive.Ipc;

namespace DADrive.Core.Tests;
/// <summary>
/// Two of the user's computers on one stand-in Proton account, with change records' waits shortened (for these two
/// services only, so the classes below run alongside each other and everything else).
/// </summary>
public abstract class ChangeRecordsSyncBase : IDisposable
{
    /// <summary>
    /// Waits until the change feed has been read twice more: past a hold, the engines have had their chance to act on
    /// what came after it. (A fixed five seconds stood for that.)
    /// </summary>
    private protected Task FeedWentOnAsync()
    {
        var read = A.Proton.FeedRequests.Count;

        return A.WaitUntilAsync(() => A.Proton.FeedRequests.Count >= read + 2, "the change feed read twice more");
    }

    private protected static readonly Sync.RecordsTimings Quick = new()
    {
        WriteDelay = TimeSpan.FromMilliseconds(200),
        ReadDelay = TimeSpan.FromMilliseconds(100),
        HeldChangeGrace = TimeSpan.Zero,
        StartingRetryDelay = TimeSpan.FromMilliseconds(300),
    };

    private protected ChangeRecordsSyncBase()
    {
        A = new ProtonDriveHarness { Records = Timings, Name = "A" };
        B = new ProtonDriveHarness(A.Proton) { Records = Timings, Name = "B" };

        // A wait that runs out keeps both computers' logs: what one waits for is the other's to do.
        A.Others.Add(B);
        B.Others.Add(A);
    }

    /// <summary>The records' timings for both computers; a class of tests may want its own.</summary>
    private protected virtual Sync.RecordsTimings Timings => Quick;

    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    private protected ProtonDriveHarness A { get; }

    private protected ProtonDriveHarness B { get; }

    private protected FakeDrive Server => A.Proton.Drive;

    public void Dispose()
    {
        B.Dispose();
        A.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>A, with one synced folder holding before.txt, then change records turned on, the starting point read and written.</summary>
    private protected async Task<(DADriveService Service, string Local, string Remote)> FirstComputerAsync()
    {
        var a = await A.StartServiceAsync();
        var remote = await a.CreateDriveFolderAsync(a.DriveRoot(), "Sync", Ct);
        var local = Directory.CreateDirectory(A.Folder.Combine("Sync on A")).FullName;
        await a.AddFolderAsync(local, remote, "Sync", Ct);
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "A first up to date");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "before.txt"), "from before");
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(remote, Ct)).Any(i => i.Name == "before.txt"), "before.txt uploaded");
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "A up to date");

        await a.CreateCodeAsync(Ct);
        await a.StartRecordsAsync(Ct);
        await A.WaitUntilAsync(() => a.GetState().Records is { On: true, Busy: false }, "A's starting point read");
        await A.WaitUntilAsync(async () => (await RecordFilesAsync(a)).Count == 2, "A's record files on the Drive");
        _recordsFolder = (await a.ListDriveAsync(a.DriveRoot(), Ct)).Single(i => i.Name == DADriveService.RecordsFolderName).Id;

        return (a, local, remote);
    }

    /// <summary>The record files on the Drive, as the Drive page lists them (the server itself knows no names).</summary>
    private protected static async Task<IReadOnlyList<DriveItemInfo>> RecordFilesAsync(DADriveService service)
    {
        var folder = (await service.ListDriveAsync(service.DriveRoot(), Ct)).FirstOrDefault(i => i.Name == DADriveService.RecordsFolderName);

        return folder is null
            ? []
            : [.. (await service.ListDriveAsync(folder.Id, Ct)).Where(i => i.Name.EndsWith(".base", StringComparison.Ordinal) || i.Name.EndsWith(".recent", StringComparison.Ordinal))];
    }

    /// <summary>
    /// Whether the request is an upload's last, and of a file of the user's: DA Drive's own record files are uploaded
    /// too, at any moment, and a test that waited for the user's file to be at its end took one of those for it.
    /// </summary>
    private protected bool EndsAnUpload(HttpRequestMessage request) =>
        request.Method == HttpMethod.Put
        && request.RequestUri!.AbsolutePath.Split('/') is [.., "files", var link, "revisions", _]
        && _recordsFolder is { } records
        && !(Server.Find(link)?.ParentId is { } parent && records.EndsWith(parent, StringComparison.Ordinal));

    private string? _recordsFolder;

    /// <summary>B, joined with A's code, syncing the same Drive folder into a folder of its own.</summary>
    private protected async Task<(DADriveService Service, string Local)> SecondComputerAsync(DADriveService a, string remote)
    {
        var b = await B.StartServiceAsync();
        await b.EnterCodeAsync(a.ShowCode(), Ct);

        // The other computer may be writing its record files this very moment: reading one as it is replaced fails, and
        // joining says to try again, as a person would.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await b.JoinRecordsAsync(Ct);
                break;
            }
            catch (ServiceException ex) when (attempt < 5 && ex.Message.Contains("Try again", StringComparison.Ordinal))
            {
                await Task.Delay(TimeSpan.FromSeconds(1), Ct);
            }
        }

        var local = Directory.CreateDirectory(B.Folder.Combine("Sync on B")).FullName;
        await b.AddFolderAsync(local, remote, "Sync", Ct);
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(local, "before.txt")) && b.GetState().Records is { Busy: false }, "B set up");

        return (b, local);
    }
}

/// <summary>
/// Change records between two of the user's computers, on one stand-in Proton account: what one DA Drive does reaches
/// the other without asking, and a change neither made (from the web, a phone, or the server itself, signed with the
/// user's own key all the same) is held on both until the user accepts it.
/// </summary>
public sealed class ChangeRecordsSyncTests : ChangeRecordsSyncBase
{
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
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "from A.txt")), "A's file on B");
        Directory.CreateDirectory(Path.Combine(bLocal, "B's folder"));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(bLocal, "B's folder", "from B.txt"), "made on B");
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(aLocal, "B's folder", "from B.txt")), "B's file on A");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(aLocal, "from A.txt"), "edited on A");
        await A.WaitUntilAsync(() => File.ReadAllText(Path.Combine(bLocal, "from A.txt")) == "edited on A", "A's edit on B");
        File.Move(Path.Combine(bLocal, "B's folder", "from B.txt"), Path.Combine(bLocal, "renamed on B.txt"));
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(aLocal, "renamed on B.txt")), "B's move on A");
        File.Delete(Path.Combine(aLocal, "before.txt"));
        await A.WaitUntilAsync(() => !File.Exists(Path.Combine(bLocal, "before.txt")), "A's removal on B");
        Assert.Equal(0, a.GetState().Records!.HeldChangeCount);
        Assert.Equal(0, b.GetState().Records!.HeldChangeCount);

        // A file "made on the web": signed with the user's own key, as Proton's apps sign, but no DA Drive recorded it.
        using var key = A.Proton.UnlockedAddressKey();
        var planted = ServerCrypto.PlantFile(Server, remote, "Invoice.pdf", Encoding.UTF8.GetBytes("not from a DA Drive"), key, FakeProton.Email);
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 1 && b.GetState().Records!.HeldChangeCount == 1, "the file held on both");
        var held = Assert.Single(b.GetState().Records!.HeldChanges);
        Assert.Equal((planted.Id, "Invoice.pdf", "new", bLocal), (held.Id, held.Name, held.Change, held.Folder));
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        Assert.False(File.Exists(Path.Combine(aLocal, "Invoice.pdf")));
        Assert.False(File.Exists(Path.Combine(bLocal, "Invoice.pdf")));

        // Accepted on A: synced there, recorded with the content A received, and taken by B without asking.
        await a.AcceptHeldChangeAsync(planted.Id, a.GetState().Records!.HeldChanges.Single(h => h.Id == planted.Id).Token, Ct);
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(aLocal, "Invoice.pdf")), "the accepted file on A");
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "Invoice.pdf")), "the accepted file on B, unasked");
        Assert.Equal("not from a DA Drive", await File.ReadAllTextAsync(Path.Combine(bLocal, "Invoice.pdf"), Ct));
        await A.WaitUntilAsync(() => b.GetState().Records!.HeldChangeCount == 0, "nothing held on B");
        Assert.Contains(b.GetState().Records!.OtherComputers, c => c.Name == Environment.MachineName);
    }
}

/// <summary>A change no DA Drive made to something already synced: held, with the copy here kept, until accepted.</summary>
public sealed class ChangeRecordsHeldSyncTests : ChangeRecordsSyncBase
{
    [Fact]
    [Trait("Attack", "Records")]
    public async Task A_new_version_or_a_removal_no_DA_Drive_made_is_held_and_the_copy_here_kept_until_accepted()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _ = a;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "keep.txt"), "keep me");
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(remote, Ct)).Any(i => i.Name == "keep.txt"), "keep.txt uploaded");
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "up to date");

        // The server offers a file's version again as a new one, and moves another to the trash.
        var listed = await a.ListDriveAsync(remote, Ct);
        var before = Server.Find(listed.Single(i => i.Name == "before.txt").Id)!;
        Server.ReplayAsNewRevision(before, _ => { });
        var keep = Server.Find(listed.Single(i => i.Name == "keep.txt").Id)!;
        keep.State = FakeDrive.LinkState.Trashed;
        Server.Changed(keep, FakeDrive.EventType.UpdateMetadata);

        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 2, "both held");
        var held = a.GetState().Records!.HeldChanges;
        Assert.Equal("changed", held.Single(h => h.Id == before.Id).Change);
        Assert.Equal(("removed", "keep.txt"), held.Single(h => h.Id == keep.Id) is var r ? (r.Change, r.Name) : default);
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        Assert.Equal("keep me", await File.ReadAllTextAsync(Path.Combine(local, "keep.txt"), Ct));

        // Accepted: the removal goes through (to the Trash), and nothing is held any more.
        Assert.Equal(2, await a.AcceptHeldChangesAsync([.. a.GetState().Records!.HeldChanges.Select(h => (h.Id, h.Token))], Ct));
        await A.WaitUntilAsync(() => !File.Exists(Path.Combine(local, "keep.txt")), "the accepted removal made here");
        Assert.Contains(Directory.GetFiles(Path.Combine(A.TrashPath, "files")), f => File.ReadAllText(f) == "keep me");
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 0, "nothing held");

        // Both seen to pass, the removal too: nothing is left to pass on. (The removal stayed on that list, and went to
        // every engine again for an hour.)
        await A.WaitUntilAsync(() => a.PendingReleaseCount == 0, () => $"nothing left to pass on; {a.PendingReleaseCount} still are");
    }

    /// <summary>
    /// Third review, R6: a file deleted here while a newer version of it on the Drive, which no DA Drive recorded, is
    /// held: the removal took that version to the Drive's trash unseen, and cleared its hold. It now waits for the
    /// user's answer, and the folder says so.
    /// </summary>
    [Fact]
    [Trait("Attack", "Records")]
    public async Task A_file_removed_here_while_its_newer_version_on_the_Drive_is_held_waits_for_the_answer()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _ = a;
        var before = Server.Find((await a.ListDriveAsync(remote, Ct)).Single(i => i.Name == "before.txt").Id)!;
        Server.ReplayAsNewRevision(before, _ => { });
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 1, "the new version held");

        File.Delete(Path.Combine(local, "before.txt"));
        await A.WaitUntilAsync(
            () => a.GetState().Folders.Single().NotSynced?.Contains("is held for you to look at", StringComparison.Ordinal) == true,
            () => $"the removal waiting, and said ({a.GetState().Folders.Single().NotSynced})");
        Assert.Null(before.TrashTime);
        Assert.Equal(1, a.GetState().Records!.HeldChangeCount);

        // Answered, the newer version is the file's, seen: what the engine then does is its own rule for a file
        // removed on one side and changed on the other. The removal may go through (to the Drive's trash), or the
        // newer version come back here; which one comes first is the engine's timing. Either way, nothing is held.
        Assert.Equal(1, await a.AcceptHeldChangesAsync([.. a.GetState().Records!.HeldChanges.Select(h => (h.Id, h.Token))], Ct));
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(local, "before.txt")) || Server.Find(before.Id)!.TrashTime is not null, "the answer acted on");
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 0, () => $"nothing held once it was ({a.GetState().Records!.HeldChangeCount} held)");
    }
}

/// <summary>
/// The record files themselves, under a server that changes them: a wrong code, a file altered, an older one put back.
/// </summary>
public sealed class ChangeRecordsFilesSyncTests : ChangeRecordsSyncBase
{
    [Fact]
    [Trait("Attack", "Records")]
    public async Task A_wrong_code_and_a_record_file_altered_on_the_Drive_are_refused_and_vouch_for_nothing()
    {
        var (a, aLocal, remote) = await FirstComputerAsync();
        await using var _ = a;
        var code = a.ShowCode();
        var aRecent = (await RecordFilesAsync(a)).Single(i => i.Name.EndsWith(".recent", StringComparison.Ordinal)).Name;

        var b = await B.StartServiceAsync();
        await using var __ = b;
        var none = await Assert.ThrowsAsync<ServiceException>(() => b.JoinRecordsAsync(Ct));
        Assert.Contains("Your DA Drive code comes first", none.Message, StringComparison.Ordinal);

        // A code that is not the other computer's (mistyped, say): it joins nothing, and stays replaceable.
        await b.EnterCodeAsync(DADriveCode.New().ToString(), Ct);
        Assert.NotEqual(a.GetState().Code!.Check, b.GetState().Code!.Check);
        var wrong = await Assert.ThrowsAsync<ServiceException>(() => b.JoinRecordsAsync(Ct));
        Assert.Contains("does not open the change records", wrong.Message, StringComparison.Ordinal);
        Assert.False(b.GetState().Records!.On);
        var other = await Assert.ThrowsAsync<ServiceException>(() => b.EnterCodeAsync(code, Ct));
        Assert.Contains("already has a DA Drive code", other.Message, StringComparison.Ordinal);
        await b.ForgetCodeAsync(Ct);
        await b.EnterCodeAsync(code, Ct);
        Assert.Equal(a.GetState().Code!.Check, b.GetState().Code!.Check);
        await b.JoinRecordsAsync(Ct);
        var bLocal = Directory.CreateDirectory(B.Folder.Combine("Sync on B")).FullName;
        await b.AddFolderAsync(bLocal, remote, "Sync", Ct);
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "before.txt")) && b.GetState().Records is { Busy: false }, "B set up");

        // The server plants a file, and swaps A's record file for one that says A made it: A's real file of changes,
        // made anew with an entry for the planted file and one byte of it altered (the server has no code to lock it with).
        using var key = A.Proton.UnlockedAddressKey();
        var planted = ServerCrypto.PlantFile(Server, remote, "Invoice.pdf", Encoding.UTF8.GetBytes("planted"), key, FakeProton.Email);
        var recentItem = (await RecordFilesAsync(a)).Single(i => i.Name == aRecent);
        var recent = Server.Find(recentItem.Id)!;
        var computer = Guid.ParseExact(recentItem.Name[..32], "N");
        var forged = RecordsFormat.Write(DADriveCode.Parse(code)!, new RecordsFile(RecordsFileKind.Recent, computer, "A", 1_000, 1, [
            new RecordEntry(IdKey.Of(planted.Id), IdKey.Of(remote), "Invoice.pdf", false, IdKey.Of(planted.ActiveRevisionId), SHA256.HashData("planted"u8), 1, false, DateTime.UtcNow)]));
        forged[^20] ^= 1;
        recent.State = FakeDrive.LinkState.Trashed;
        Server.Changed(recent, FakeDrive.EventType.UpdateMetadata);
        ServerCrypto.PlantFile(Server, recent.ParentId!, recentItem.Name, forged, key, FakeProton.Email);

        await A.WaitUntilAsync(() => b.GetState().Records!.Problem is not null && b.GetState().Records!.HeldChangeCount == 1, "the altered record refused and the file held");
        Assert.Contains("changed by something other than DA Drive", b.GetState().Records!.Problem, StringComparison.Ordinal);
        Assert.Equal(planted.Id, Assert.Single(b.GetState().Records!.HeldChanges).Id);
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        Assert.False(File.Exists(Path.Combine(bLocal, "Invoice.pdf")));
    }

    [Fact]
    [Trait("Attack", "Records")]
    public async Task A_known_computers_record_file_whose_header_was_changed_is_reported_not_passed_over_as_another_codes()
    {
        var (a, _, remote) = await FirstComputerAsync();
        var code = DADriveCode.Parse(a.ShowCode())!;
        var aFiles = await RecordFilesAsync(a);
        var nameOfBase = aFiles.Single(f => f.Name.EndsWith(".base", StringComparison.Ordinal)).Name;
        var computerA = Guid.ParseExact(nameOfBase[..32], "N");
        var aBase = Server.Find(aFiles.Single(f => f.Name == nameOfBase).Id)!;
        var (b, _) = await SecondComputerAsync(a, remote);
        await using var __ = b;
        await A.WaitUntilAsync(() => b.GetState().Records!.OtherComputers.Count == 1, "A's records read on B");
        using var key = A.Proton.UnlockedAddressKey();
        await a.DisposeAsync();

        // One byte changed where the header says which code's group the file is of: it then looked like a file of
        // another code's, and was passed over at every reading with nothing said.
        var altered = RecordsFormat.Write(code, new RecordsFile(RecordsFileKind.Base, computerA, "A", 1_000, 1_000, []));
        altered[8] ^= 1;
        Assert.False(RecordsFormat.IsOfGroup(code, altered));
        aBase.State = FakeDrive.LinkState.Trashed;
        Server.Changed(aBase, FakeDrive.EventType.UpdateMetadata);
        ServerCrypto.PlantFile(Server, aBase.ParentId!, nameOfBase, altered, key, FakeProton.Email);

        await A.WaitUntilAsync(
            () => b.GetState().Records!.Problem?.Contains("changed by something other than DA Drive", StringComparison.Ordinal) == true,
            () => "the altered file reported; the records say: " + b.GetState().Records!.Problem);
    }

    [Fact]
    [Trait("Attack", "Records")]
    public async Task A_record_file_that_does_not_check_out_stays_reported_whatever_else_reads_right_and_so_does_an_older_one_put_back()
    {
        var (a, aLocal, remote) = await FirstComputerAsync();
        var code = DADriveCode.Parse(a.ShowCode())!;
        var aFiles = await RecordFilesAsync(a);
        var nameOfBase = aFiles.Single(f => f.Name.EndsWith(".base", StringComparison.Ordinal)).Name;
        var computerA = Guid.ParseExact(nameOfBase[..32], "N");
        var aBase = Server.Find(aFiles.Single(f => f.Name == nameOfBase).Id)!;
        var aRecent = Server.Find(aFiles.Single(f => f.Name.EndsWith(".recent", StringComparison.Ordinal)).Id)!;
        var (b, bLocal) = await SecondComputerAsync(a, remote);
        await using var __ = b;
        await A.WaitUntilAsync(() => b.GetState().Records!.OtherComputers.Count == 1, "A's records read on B");
        using var key = A.Proton.UnlockedAddressKey();

        // A is switched off from here. Left running it sees its own file gone from the Drive and writes it again,
        // rightly: whether B then reads the altered file first, or A's new one, is a matter of which is quicker (it
        // failed on a lab machine under load, where A was). What B makes of what the server does is the test.
        await a.DisposeAsync();

        // A's file of all entries is swapped for one with a byte changed, and A's file of changes, untouched, is offered
        // as a new version: one file that does not check out, and then one that does.
        var altered = RecordsFormat.Write(code, new RecordsFile(RecordsFileKind.Base, computerA, "A", 1_000, 1_000, []));
        altered[^20] ^= 1;
        aBase.State = FakeDrive.LinkState.Trashed;
        Server.Changed(aBase, FakeDrive.EventType.UpdateMetadata);
        var planted = ServerCrypto.PlantFile(Server, aBase.ParentId!, nameOfBase, altered, key, FakeProton.Email);
        Server.ReplayAsNewRevision(aRecent, _ => { });
        Server.Changed(aRecent, FakeDrive.EventType.Update);

        await A.WaitUntilAsync(() => b.GetState().Records!.Problem is not null, "the altered file reported");
        Assert.Contains("changed by something other than DA Drive", b.GetState().Records!.Problem, StringComparison.Ordinal);

        // Every later reading leaves it reported: the good file does not speak for the bad one.
        b.ReadRecordsNow();
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        b.ReadRecordsNow();
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        Assert.Contains("changed by something other than DA Drive", b.GetState().Records!.Problem, StringComparison.Ordinal);

        // The server now puts an older file of A's there instead: rightly locked (A wrote it once), and older than the
        // one B has read. That file reads right, so it is no longer "changed"; it is reported as put back, and not used.
        var older = RecordsFormat.Write(code, new RecordsFile(RecordsFileKind.Base, computerA, "A", 0, 0, []));
        planted.State = FakeDrive.LinkState.Trashed;
        Server.Changed(planted, FakeDrive.EventType.UpdateMetadata);
        ServerCrypto.PlantFile(Server, aBase.ParentId!, nameOfBase, older, key, FakeProton.Email);

        await A.WaitUntilAsync(() => b.GetState().Records!.Problem?.Contains("older copy", StringComparison.Ordinal) == true, "the older file reported");
        Assert.True(File.Exists(Path.Combine(bLocal, "before.txt")));
        Assert.True(File.Exists(Path.Combine(aLocal, "before.txt")));
    }
}

/// <summary>
/// Answers of the Drive that say more than a listing of what is there: an item shown where it is not, a folder said not
/// to exist.
/// </summary>
public sealed class ChangeRecordsAnswersSyncTests : ChangeRecordsSyncBase
{
    [Fact]
    [Trait("Attack", "Records")]
    public async Task An_item_shown_in_another_folder_while_it_names_its_own_is_held_where_it_was()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _ = a;
        Directory.CreateDirectory(Path.Combine(local, "Other"));
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(remote, Ct)).Any(i => i.Name == "Other"), "the folder uploaded");
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "up to date");
        var listed = await a.ListDriveAsync(remote, Ct);
        var before = Server.Find(listed.Single(i => i.Name == "before.txt").Id)!;
        var other = Server.Find(listed.Single(i => i.Name == "Other").Id)!;

        // The server shows the file in the other folder: same ID, same version, readable there (the server holds the
        // keys), while the item still names the folder DA Drive recorded it in. Its own folder no longer lists it.
        using var key = A.Proton.UnlockedAddressKey();
        var shown = ServerCrypto.MakeFile(Server, other.Id, "before.txt", Encoding.UTF8.GetBytes("the server's"), key, FakeProton.Email, id: before.Id, revisionId: before.ActiveRevisionId);
        shown.ParentId = remote;
        Server.NotListed.Add(before.Id);
        Server.AlsoListed[other.Id] = [shown];
        A.Proton.RefreshOnce = true;

        var movedTo = Path.Combine(local, "Other", "before.txt");
        await A.WaitUntilAsync(
            () =>
            {
                Assert.False(File.Exists(movedTo), "moved to where the server showed it");

                return a.GetState().Records!.HeldChanges.Any(h => h.Id == before.Id);
            },
            "the change held");
        await FeedWentOnAsync();
        Assert.False(File.Exists(movedTo), "moved to where the server showed it");
        Assert.Equal("from before", await File.ReadAllTextAsync(Path.Combine(local, "before.txt"), Ct));
        Assert.Equal(before.Id, Assert.Single(a.GetState().Records!.HeldChanges).Id);
    }

    [Fact]
    [Trait("Attack", "Records")]
    public async Task A_folder_answered_as_not_existing_is_held_and_kept_with_all_in_it()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _ = a;
        Directory.CreateDirectory(Path.Combine(local, "Papers"));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "Papers", "will.txt"), "keep me");
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(remote, Ct)).Any(i => i.Name == "Papers"), "the folder uploaded");
        var papers = (await a.ListDriveAsync(remote, Ct)).Single(i => i.Name == "Papers");
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(papers.Id, Ct)).Any(i => i.Name == "will.txt"), "the file uploaded");
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "up to date");

        // The server tells the client to look at everything again, and answers for the folder that it does not exist.
        Server.SaidGone.Add(papers.Id);
        A.Proton.RefreshOnce = true;

        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChanges.Any(h => h.Id == papers.Id), "the removal held");
        var held = a.GetState().Records!.HeldChanges.Single(h => h.Id == papers.Id);
        Assert.Equal(("removed", "Papers"), (held.Change, held.Name));
        await FeedWentOnAsync();
        Assert.Equal("keep me", await File.ReadAllTextAsync(Path.Combine(local, "Papers", "will.txt"), Ct));
        Assert.Empty(Directory.Exists(Path.Combine(A.TrashPath, "files")) ? Directory.GetFileSystemEntries(Path.Combine(A.TrashPath, "files")) : []);
    }
}

/// <summary>
/// What keeps change records going when the Drive does not help: their folder removed, the starting point not read.
/// </summary>
public sealed class ChangeRecordsUpkeepSyncTests : ChangeRecordsSyncBase
{
    [Fact]
    public async Task When_the_folder_of_record_files_is_removed_it_is_made_again_and_the_records_written_to_it()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _ = a;
        var folder = (await a.ListDriveAsync(a.DriveRoot(), Ct)).Single(i => i.Name == DADriveService.RecordsFolderName);

        // Removed on the web (or by the server): to the trash, with the record files in it.
        var removed = Server.Find(folder.Id)!;
        removed.State = FakeDrive.LinkState.Trashed;
        Server.Changed(removed, FakeDrive.EventType.UpdateMetadata);

        // The next change this computer records cannot be written there.
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "after.txt"), "made after");

        string? again = null;
        await A.WaitUntilAsync(
            async () => (again = (await a.ListDriveAsync(a.DriveRoot(), Ct)).FirstOrDefault(i => i.Name == DADriveService.RecordsFolderName && i.Id != folder.Id)?.Id) is not null,
            "the folder made again");

        // Listed by its own ID. Found again by its name, the removed one could be listed in its place, which fails: this
        // wait once ended so, on a busy test machine, with "It did not work".
        await A.WaitUntilAsync(
            async () => (await a.ListDriveAsync(again!, Ct)).Count(i => i.Name.EndsWith(".base", StringComparison.Ordinal) || i.Name.EndsWith(".recent", StringComparison.Ordinal)) == 2,
            "this computer's records written to it");

        // Said while they were being written, and no more once they are; the log keeps that it happened.
        await A.WaitUntilAsync(() => a.GetState().Records!.Problem?.Contains("was removed, not by DA Drive", StringComparison.Ordinal) != true, "the warning taken away");
        Assert.Contains(A.Log.Lines, l => l.Contains("Warning The folder of record files was not where it was on the Drive", StringComparison.Ordinal));

        // And they are whole: another computer joining reads them, and takes this computer's file without asking.
        var (b, bLocal) = await SecondComputerAsync(a, remote);
        await using var __ = b;
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "after.txt")), "the file on B");
        Assert.Equal(0, b.GetState().Records!.HeldChangeCount);
    }

    /// <summary>
    /// The folder of record files was called "DA Drive records" before 1.3.0-beta.1. A computer of this version taking its
    /// records up gives it its new name in place, with the same ID, so that a computer of an earlier version (which keeps
    /// to the ID) goes on with it; and records go on as before.
    /// </summary>
    [Fact]
    public async Task The_folder_of_record_files_under_its_old_name_is_renamed_in_place_at_the_next_start()
    {
        var (a, local, remote) = await FirstComputerAsync();
        var folder = (await a.ListDriveAsync(a.DriveRoot(), Ct)).Single(i => i.Name == DADriveService.RecordsFolderName);

        // As an earlier version left it, while A is not running.
        await a.DisposeAsync();
        await using (var web = await A.SignInAsync())
        {
            await web.Browser.RenameAsync(folder.Id, DADriveService.OldRecordsFolderName, Ct);
        }

        a = await A.StartServiceAsync(signIn: false);
        await using var _ = a;
        await A.WaitUntilAsync(
            async () => (await a.ListDriveAsync(a.DriveRoot(), Ct)).Any(i => i.Id == folder.Id && i.Name == DADriveService.RecordsFolderName),
            "the folder renamed in place");

        // Records go on into the same folder: B joins and takes a file made on A since without asking.
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "after.txt"), "made after");
        var (b, bLocal) = await SecondComputerAsync(a, remote);
        await using var __ = b;
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "after.txt")), "the file on B");
        Assert.Equal(0, b.GetState().Records!.HeldChangeCount);
        Assert.Equal([folder.Id], (await a.ListDriveAsync(a.DriveRoot(), Ct)).Where(i => DADriveService.IsRecordsFolderName(i.Name)).Select(i => i.Id));
    }

    /// <summary>A computer joining while the folder still has its old name (no computer of this version has started yet) finds it, and renames it.</summary>
    [Fact]
    public async Task A_computer_joining_finds_the_folder_of_record_files_under_its_old_name_and_renames_it()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _ = a;
        var folder = (await a.ListDriveAsync(a.DriveRoot(), Ct)).Single(i => i.Name == DADriveService.RecordsFolderName);
        await using (var web = await A.SignInAsync())
        {
            await web.Browser.RenameAsync(folder.Id, DADriveService.OldRecordsFolderName, Ct);
        }

        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "after.txt"), "made after");
        var (b, bLocal) = await SecondComputerAsync(a, remote);
        await using var __ = b;
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "after.txt")), "the file on B");
        Assert.Equal(0, b.GetState().Records!.HeldChangeCount);
        await A.WaitUntilAsync(
            async () => (await a.ListDriveAsync(a.DriveRoot(), Ct)).Where(i => DADriveService.IsRecordsFolderName(i.Name)).Select(i => (i.Id, i.Name)).SequenceEqual([(folder.Id, DADriveService.RecordsFolderName)]),
            "the folder renamed by the computer joining, and no other made");
    }

    [Fact]
    public async Task A_change_held_before_its_record_was_read_goes_through_when_the_record_is_there_though_nothing_said_so()
    {
        var (a, _, remote) = await FirstComputerAsync();
        await using var _a = a;
        var code = DADriveCode.Parse(a.ShowCode())!;
        var aBase = (await RecordFilesAsync(a)).Single(f => f.Name.EndsWith(".base", StringComparison.Ordinal));
        var computerA = Guid.ParseExact(aBase.Name[..32], "N");
        var (b, bLocal) = await SecondComputerAsync(a, remote);
        await using var _b = b;
        await A.WaitUntilAsync(() => b.GetState().Records!.OtherComputers.Count == 1, "A's records read on B");

        // A file that A's records vouch for arrives on B before B has read that record, and the change feed never
        // shows B the record being written (B began watching the feed a moment too late, say). Here the file and A's
        // record of it are put on the Drive by hand, the record without a word in the feed.
        using var key = A.Proton.UnlockedAddressKey();
        var content = Encoding.UTF8.GetBytes("made on A");
        var file = ServerCrypto.PlantFile(Server, remote, "from A.txt", content, key, FakeProton.Email);
        var record = RecordsFormat.Write(code, new RecordsFile(RecordsFileKind.Base, computerA, "A", 1_000_000, 1_000_000, [
            new RecordEntry(IdKey.Of(file.Id), IdKey.Of(remote), "from A.txt", false, IdKey.Of(file.ActiveRevisionId), SHA256.HashData(content), 1, false, DateTime.UtcNow)]));
        var folder = Server.Find(aBase.Id)!.ParentId!;
        Server.Find(aBase.Id)!.State = FakeDrive.LinkState.Trashed;
        Server.PlantQuietly(ServerCrypto.MakeFile(Server, folder, aBase.Name, record, key, FakeProton.Email));

        // B holds the file at first, reads the records again by itself a little later, and takes the file unasked.
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "from A.txt")), "the file on B");
        Assert.Equal("made on A", await File.ReadAllTextAsync(Path.Combine(bLocal, "from A.txt"), Ct));
        await A.WaitUntilAsync(() => b.GetState().Records!.HeldChangeCount == 0, "nothing held on B");
    }

    [Fact]
    [Trait("Attack", "Records")]
    public async Task A_sync_folder_that_could_not_be_read_at_the_start_is_read_again_until_it_is_checked()
    {
        var a = await A.StartServiceAsync();
        await using var _ = a;
        var remote = await a.CreateDriveFolderAsync(a.DriveRoot(), "Sync", Ct);
        var local = Directory.CreateDirectory(A.Folder.Combine("Sync on A")).FullName;
        await a.AddFolderAsync(local, remote, "Sync", Ct);
        Directory.CreateDirectory(Path.Combine(local, "Sub"));
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(remote, Ct)).Any(i => i.Name == "Sub"), "the folder uploaded");
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "up to date");
        var sub = (await a.ListDriveAsync(remote, Ct)).Single(i => i.Name == "Sub");

        // The server fails one listing while the sync folder is read as found: until the folder has been read through,
        // nothing in it is checked, so one failure must not leave it that way.
        Server.SaidGone.Add(sub.Id);
        await a.CreateCodeAsync(Ct);
        await a.StartRecordsAsync(Ct);
        await A.WaitUntilAsync(() => a.GetState().Records!.Problem?.Contains("keeps trying", StringComparison.Ordinal) == true, "the failure said");
        Assert.True(a.GetState().Records!.Busy);

        Server.SaidGone.Remove(sub.Id);
        await A.WaitUntilAsync(() => a.GetState().Records is { Busy: false, Problem: null }, "read through on a later try");

        // Checked from here on: a file no DA Drive made is held.
        using var key = A.Proton.UnlockedAddressKey();
        ServerCrypto.PlantFile(Server, remote, "Invoice.pdf", Encoding.UTF8.GetBytes("planted"), key, FakeProton.Email);
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 1, "the planted file held");
        Assert.False(File.Exists(Path.Combine(local, "Invoice.pdf")));
    }
}

/// <summary>
/// Seen live (2026-12-05, four computers, change records on): a folder moved on one computer from one of its sync folders
/// into a new folder in another reached two computers within two minutes and the third only when it was restarted,
/// sixteen minutes later, with nothing said.
/// </summary>
public sealed class ChangeRecordsAcrossFoldersSyncTests : ChangeRecordsSyncBase
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_folder_moved_on_one_computer_from_one_sync_folder_into_a_new_folder_of_another_reaches_the_other_unasked(bool fromEncrypted)
    {
        var (a, aLocal, remote) = await FirstComputerAsync();
        await using var _a = a;
        var aOther = Directory.CreateDirectory(A.Folder.Combine("Other on A")).FullName;
        string otherRemote;
        if (fromEncrypted)
        {
            otherRemote = (await a.AddNewEncryptedFolderAsync(aOther, "Other", Ct)).RemoteFolderId;
        }
        else
        {
            otherRemote = await a.CreateDriveFolderAsync(a.DriveRoot(), "Other", Ct);
            await a.AddFolderAsync(aOther, otherRemote, "Other", Ct);
        }

        var (b, bLocal) = await SecondComputerAsync(a, remote);
        await using var _b = b;
        var bOther = Directory.CreateDirectory(B.Folder.Combine("Other on B")).FullName;
        if (fromEncrypted)
        {
            await b.AddExistingEncryptedFolderAsync(bOther, otherRemote, "Other", Ct);
        }
        else
        {
            await b.AddFolderAsync(bOther, otherRemote, "Other", Ct);
        }

        // A tree made on A in the other folder, on both computers.
        Directory.CreateDirectory(Path.Combine(aOther, "sub", "deep"));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(aOther, "sub", "deep", "a.txt"), "deep in the other folder");
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(bOther, "sub", "deep", "a.txt")), "the tree on B");
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate && b.GetState().Status == OverallStatus.UpToDate, "both up to date");
        var sourceOnDrive = Server.All.Single(n => n.ParentId == otherRemote && n.Type == FakeDrive.LinkType.Folder);

        // B moves it into a new folder of the first sync folder: an upload there, a removal from the other.
        Directory.CreateDirectory(Path.Combine(bLocal, "two"));
        Directory.Move(Path.Combine(bOther, "sub"), Path.Combine(bLocal, "two", "sub"));

        // The destination can arrive well before the source reaches the Drive's Trash. Allow a full
        // observation period from either milestone for A to receive and apply the remaining change.
        var destination = Path.Combine(aLocal, "two", "sub", "deep", "a.txt");
        var source = Path.Combine(aOther, "sub");
        await A.WaitWhileProgressingAsync(
            () => File.Exists(destination) && !Directory.Exists(source),
            () => (File.Exists(destination), sourceOnDrive.State, Directory.Exists(source)),
            "the destination file to arrive and the source directory to disappear on A");
        Assert.Equal("deep in the other folder", await File.ReadAllTextAsync(destination, Ct));
        await A.WaitUntilAsync(
            () => a.GetState().Records!.HeldChangeCount == 0 && b.GetState().Records!.HeldChangeCount == 0,
            () => $"nothing held; held on A: {Held(a)}; on B: {Held(b)}\nA's log:\n{Records(A)}\nB's log:\n{Records(B)}");

        static string Records(ProtonDriveHarness computer) => string.Join("\n", computer.Log.Lines
            .Where(l => l.Contains("Change records", StringComparison.Ordinal) || l.Contains("put back in the change feed", StringComparison.Ordinal))
            .TakeLast(60));

        static string Held(DADriveService service) =>
            string.Join(", ", service.GetState().Records!.HeldChanges.Select(h => $"{h.Name} ({h.Change}, {(h.Folder.Contains("Other", StringComparison.Ordinal) ? "other folder" : "first folder")})"));
    }
}

/// <summary>
/// Seen live (2026-12-09): after a start, the sync folders said they were up to date for a minute and more, with files
/// another computer had made meanwhile still to come.
/// </summary>
public sealed class ChangeRecordsAtStartTests : ChangeRecordsSyncBase
{
    [Fact]
    public async Task What_another_computer_did_while_this_one_was_off_comes_soon_after_the_start_and_the_folder_says_it_is_syncing()
    {
        var (a, aLocal, remote) = await FirstComputerAsync();
        await using var _a = a;
        var (b, bLocal) = await SecondComputerAsync(a, remote);
        await b.DisposeAsync();

        // While B is off: a file made on A, on the Drive and in A's records.
        int Finished() => A.Proton.Requests.Count(r => r.Method == HttpMethod.Put && r.Uri.AbsolutePath.Contains("/revisions/", StringComparison.Ordinal));
        var before = Finished();
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(aLocal, "while off.txt"), "made while B was off");
        await A.WaitUntilAsync(() => Finished() >= before + 2 && a.GetState().Status == OverallStatus.UpToDate, "A's file and its record of it on the Drive");

        // B starts, with the change feed looked at as in use, in proportion: every 40 seconds or so (90 in use), and at
        // most once in 3 (20 in use). B reads the feed and A's records at the same moment: the file is held for the
        // instant the records take, and the look asked for when it is passed on is refused, the feed having just been
        // read. It waited for the next regular look, and the folder said "up to date" meanwhile.
        B.Options = options => options with { EventsPollingInterval = TimeSpan.FromSeconds(40), EventsThrottleInterval = TimeSpan.FromSeconds(3) };
        var started = System.Diagnostics.Stopwatch.StartNew();
        var again = await B.StartServiceAsync(signIn: false);
        await using var _b = again;
        var file = Path.Combine(bLocal, "while off.txt");

        // Once B has passed the file on to its engine, and until it is there, the folder does not say "up to date".
        // (Looked at twice: between the engine being handed the file and saying so itself, there is an instant.)
        await B.WaitUntilAsync(() => File.Exists(file) || B.Log.Lines.Any(l => l.Contains("put in the change feed for the sync engines", StringComparison.Ordinal)), "B passing the file on");
        var said = new List<FolderStatus>();
        for (var look = 0; look < 2 && !File.Exists(file); look++)
        {
            await Task.Delay(300, Ct);
            said.Add(again.GetState().Folders.Single().Status);
        }

        Assert.True(File.Exists(file) || said.Contains(FolderStatus.Syncing), $"with the file still to come, the folder said: {string.Join(", ", said)}");

        await B.WaitUntilAsync(() => File.Exists(file), "A's file on B");
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(25), $"the file came {started.Elapsed.TotalSeconds:F0} s after the start: at a regular look at the change feed, not when it was passed on");
        Assert.Equal("made while B was off", await File.ReadAllTextAsync(file, Ct));
        await B.WaitUntilAsync(() => again.GetState().Folders.Single().Status == FolderStatus.UpToDate, "B up to date once it has the file");
    }
}

