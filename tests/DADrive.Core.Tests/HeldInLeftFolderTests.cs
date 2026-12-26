// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using DADrive.Core.Records;
using DADrive.Encryption;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A change held in a folder that leaves the sync folder: the change feed speaks of the folder only, and the change
/// stayed on the list, with the folder not up to date, for good (found 26 December 2026).
/// </summary>
public sealed class HeldInLeftFolderTests
{
    private const string Root = "sync-root";
    private const string OtherRoot = "other-root";

    private DateTime _now = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
    private readonly ChangeRecords _records;

    public HeldInLeftFolderTests()
    {
        _records = Records(DADriveCode.New(), "this computer");
        _records.MarkStarted(Root);
        _records.MarkStarted(OtherRoot);
        _records.AddStarting("trips", Root, "Trips", true, null);
        _records.AddStarting("japan", "trips", "Japan", true, null);
        _records.AddStarting("plan", "japan", "plan.txt", false, "v1");
        _records.AddStarting("photos", OtherRoot, "Photos", true, null);
    }

    private IEnumerable<string> Shown => _records.Held.Select(h => h.Id);

    private ChangeRecords Records(DADriveCode code, string name) => new(code, Guid.NewGuid(), name, () => _now);

    private static ObservedItem File(string id, string parent, string name = "x", string version = "v1") => new(IdKey.Of(id), IdKey.Of(parent), name, false, IdKey.Of(version), false);

    private void HoldNew(string id = "web", string parent = "japan", int folder = 1) => _records.Hold(id, folder, File(id, parent), "web.txt");

    [Theory]
    [InlineData("japan")]
    [InlineData("trips")]
    public void One_in_a_folder_moved_to_the_trash_no_longer_counts_and_does_again_once_that_is_restored(string trashed)
    {
        HoldNew();
        Assert.Equal(["web"], Shown);
        var said = 0;
        _records.HeldChanged += (_, _) => said++;

        _records.RecordRemoved(trashed);
        Assert.Empty(Shown);
        Assert.Equal(1, said);

        // Kept: what brings the folder back may not speak of what is in it.
        Assert.Equal(["web"], _records.HeldOrLeft.Select(h => h.Id));
        _records.RecordRestored(trashed, trashed == "trips" ? Root : "trips", "back", isFolder: true, null);
        Assert.Equal(["web"], Shown);
        Assert.Equal(2, said);
    }

    [Fact]
    public void One_in_a_folder_moved_out_of_the_sync_folders_no_longer_counts_and_does_in_another_place_inside()
    {
        HoldNew();

        _records.RecordMoved("japan", "a folder of the Drive no one syncs", "Japan", isFolder: true);
        Assert.Empty(Shown);

        // Elsewhere in the same one, then in another sync folder: still there to be answered.
        _records.RecordMoved("japan", Root, "Japan", isFolder: true);
        Assert.Equal(["web"], Shown);
        _records.RecordMoved("japan", "photos", "Japan", isFolder: true);
        Assert.Equal(["web"], Shown);

        // The other folder's engine finds it: from then on it is that one's.
        HoldNew(folder: 2);
        Assert.Equal(2, Assert.Single(_records.Held).FolderId);
        _records.ForgetFolder(1);
        Assert.Equal(["web"], Shown);
    }

    [Fact]
    public void A_removal_recorded_by_another_computer_counts_as_one_made_here()
    {
        HoldNew();
        var entry = ObservedItem.Gone(IdKey.Of("trips"), isFolder: true).ToEntry(null, 1, _now);

        Assert.Equal(ReceivedFile.Taken, _records.Received(new RecordsFile(RecordsFileKind.Base, Guid.NewGuid(), "laptop", 1, 1, [entry])));

        Assert.Empty(Shown);
    }

    [Fact]
    [Trait("Attack", "Records")]
    public void What_the_server_says_of_a_place_hides_no_change_to_what_is_here()
    {
        // Known, and here: said to be in a folder nobody knows, to be gone, to be another version, all with no record.
        _records.Hold("plan", 1, File("plan", "somewhere else", "plan.txt"), "plan.txt");
        Assert.Equal(HeldChangeKind.Moved, Assert.Single(_records.Held).Kind);
        _records.Hold("plan", 1, ObservedItem.Gone(IdKey.Of("plan"), isFolder: false), "plan.txt");
        Assert.Equal(HeldChangeKind.Removed, Assert.Single(_records.Held).Kind);
        _records.SeenOutside(IdKey.Of("plan"), 1);
        Assert.Equal(["plan"], Shown);

        // The folder it is in said to be gone, too: that removal is itself held, and hides nothing.
        _records.Hold("japan", 1, ObservedItem.Gone(IdKey.Of("japan"), isFolder: true), "Japan");
        HoldNew();
        Assert.Equal(["japan", "plan", "web"], Shown.Order());

        // A new item in a folder no DA Drive knows of: nothing says that this is not in a sync folder.
        HoldNew("other", parent: "unknown");
        Assert.Contains("other", Shown);

        // Its folder removed by a DA Drive: with it went whatever was held of what was in it.
        _records.RecordRemoved("trips");
        Assert.Equal(["other"], Shown);
    }

    [Fact]
    public void After_a_restart_it_is_as_before()
    {
        HoldNew();
        HoldNew("elsewhere", parent: "photos", folder: 2);
        _records.RecordRemoved("japan");

        var again = Records(_records.Code, "this computer");
        again.Restore(_records.Serialize());

        Assert.Equal(["elsewhere"], again.Held.Select(h => h.Id));
        again.RecordRestored("japan", "trips", "Japan", isFolder: true, null);
        Assert.Equal(["elsewhere", "web"], again.Held.Select(h => h.Id).Order());
    }

    [Fact]
    public void It_does_not_come_back_when_the_record_of_the_folders_removal_is_dropped_after_its_time()
    {
        HoldNew();
        _records.RecordRemoved("japan");
        Write();
        Assert.Single(_records.HeldOrLeft);

        _now += ChangeRecords.RemovalKeptFor + TimeSpan.FromDays(1);
        HoldNew("later", parent: "photos", folder: 2);
        _records.WriteAllAgain();
        Write();

        Assert.False(_records.Knows(IdKey.Of("japan")));
        Assert.Equal(["later"], Shown);
        Assert.Equal(["later"], _records.HeldOrLeft.Select(h => h.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void One_held_for_months_is_kept_when_its_folder_leaves_and_counts_again_with_it_back(bool movedOut)
    {
        HoldNew();
        _now += ChangeRecords.RemovalKeptFor + TimeSpan.FromDays(10);
        if (movedOut)
        {
            // However long it stays out: the record of a move is not dropped, and may bring it back any day.
            _records.RecordMoved("japan", "a folder of the Drive no one syncs", "Japan", isFolder: true);
            _now += ChangeRecords.RemovalKeptFor + TimeSpan.FromDays(10);
        }
        else
        {
            _records.RecordRemoved("japan");
            _now += TimeSpan.FromDays(1);
        }

        Write();
        Assert.Empty(Shown);
        Assert.False(_records.HoldsIn(1));

        _records.RecordRestored("japan", "trips", "Japan", isFolder: true, null);
        Assert.Equal(["web"], Shown);
        Assert.True(_records.HoldsIn(1));
        Assert.False(_records.HoldsIn(2));
        Assert.False(_records.HoldsIn(1, after: _now));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Two_computers_that_put_its_folder_in_different_places_at_once_do_not_hide_it(bool outHere)
    {
        // Neither had read the other's records: one moved the folder out, the other to another place inside.
        HoldNew();
        _records.RecordMoved("japan", outHere ? "a folder of the Drive no one syncs" : Root, "Japan", isFolder: true);
        var theirs = new ObservedItem(IdKey.Of("japan"), IdKey.Of(outHere ? Root : "a folder of the Drive no one syncs"), "Japan", true, UInt128.Zero, false).ToEntry(null, 1, _now);
        Assert.Equal(ReceivedFile.Taken, _records.Received(new RecordsFile(RecordsFileKind.Base, Guid.NewGuid(), "laptop", 1, 1, [theirs])));

        Assert.Equal(["web"], Shown);
    }

    private void Write()
    {
        var count = _records.ChangeCount;
        _records.Written(_records.NextFiles(), count);
    }
}

/// <summary>The same with the whole service, on two computers.</summary>
public sealed class HeldInLeftFolderSyncTests : ChangeRecordsSyncBase
{
    [Fact]
    public async Task A_folder_with_a_held_file_in_it_moved_to_the_trash_leaves_nothing_to_answer_and_restored_asks_again()
    {
        var (a, localOnA, remote) = await FirstComputerAsync();
        await using var _a = a;
        var (b, localOnB) = await SecondComputerAsync(a, remote);
        await using var _b = b;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(localOnA, "Trip")).FullName, "mine.txt"), "mine");
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(localOnB, "Trip", "mine.txt")), "the folder on both");
        var trip = (await a.ListDriveAsync(remote, Ct)).Single(i => i.Name == "Trip").Id;

        using var key = A.Proton.UnlockedAddressKey();
        ServerCrypto.PlantFile(Server, trip, "web.txt", Encoding.UTF8.GetBytes("made on the web"), key, FakeProton.Email);
        await A.WaitUntilAsync(() => Held(a) == 1 && Held(b) == 1, "the file held on both");
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.NeedsAttention, "A asking about it");

        await a.TrashDriveItemAsync(trip, Ct);
        foreach (var (service, local) in new[] { (a, localOnA), (b, localOnB) })
        {
            await A.WaitUntilAsync(() => !Directory.Exists(Path.Combine(local, "Trip")), "the folder gone here too");
            await A.WaitUntilAsync(() => Held(service) == 0 && service.GetState().Status == OverallStatus.UpToDate, () => $"nothing to answer, and up to date: {Held(service)} held, {service.GetState().Status}");
        }

        Assert.Contains(await TrashListing.ReadAsync(a, Ct), i => i.Id == trip);
        Assert.Empty((await a.RestoreFromTrashAsync([trip], Ct)).Failed);
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(localOnA, "Trip", "mine.txt")) && File.Exists(Path.Combine(localOnB, "Trip", "mine.txt")), "the folder back on both");
        await A.WaitUntilAsync(() => Held(a) == 1 && Held(b) == 1, "the file held again on both");
        Assert.False(File.Exists(Path.Combine(localOnA, "Trip", "web.txt")));

        var asked = Assert.Single(a.GetState().Records!.HeldChanges);
        await a.AcceptHeldChangeAsync(asked.Id, asked.Token, Ct);
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(localOnA, "Trip", "web.txt")) && File.Exists(Path.Combine(localOnB, "Trip", "web.txt")), "the file on both, once accepted");
        await A.WaitUntilAsync(() => Held(b) == 0, "nothing held on B");

        static int Held(DADriveService service) => service.GetState().Records!.HeldChangeCount;
    }
}
