// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A change the user accepted is passed on to the sync engine until it has arrived, also when the Drive could not be
/// reached while it was accepted: a go in which the Drive did not answer is not counted as a try.
/// </summary>
public sealed class ChangeRecordsPassedOnTests : ChangeRecordsSyncBase
{
    // A record file that does not come is tried again now and then: soon here.
    private protected override Sync.RecordsTimings Timings => Quick with { ReReadInterval = TimeSpan.FromMilliseconds(500) };

    [Fact]
    [Trait("Attack", "Records")]
    public async Task A_record_file_that_does_not_come_is_tried_again_and_said_with_nothing_else_happening()
    {
        // Seen as an intermittent failure of the test below: the file was tried twice, as other computers' writes
        // happened to prompt a reading, and then never again, though nothing said so ("DA Drive keeps trying").
        var (a, _, remote) = await FirstComputerAsync();
        await using var _a = a;
        var (b, _) = await SecondComputerAsync(a, remote);
        await using var _b = b;
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "A up to date");

        var folder = (await a.ListDriveAsync(a.DriveRoot(), Ct)).Single(i => i.Name == DADriveService.RecordsFolderName).Id;
        using var key = A.Proton.UnlockedAddressKey();
        var stuck = ServerCrypto.PlantFile(Server, folder, "00000000000000000000000000000001.base", new byte[4_000], key, FakeProton.Email);
        var blobs = Server.Find(stuck.Id)!.Active!.Blocks.Values.Select(block => $"/storage/blobs/{block.BlobId}").ToHashSet(StringComparer.Ordinal);
        A.Proton.AnswerWith = request => blobs.Contains(request.RequestUri!.AbsolutePath) ? new HttpResponseMessage(System.Net.HttpStatusCode.UnprocessableEntity) : null;

        // One reading, and nothing more on either computer: the file is tried again by itself until it is said.
        a.ReadRecordsNow();
        await A.WaitUntilAsync(
            () => a.GetState().Records!.Problem?.Contains("could not be fetched from the Drive", StringComparison.Ordinal) == true,
            () => $"the record file that does not come said; it says: {a.GetState().Records!.Problem}");
    }

    [Fact]
    [Trait("Attack", "Records")]
    public async Task A_record_file_that_does_not_come_keeps_no_other_computers_records_from_being_read_and_is_said()
    {
        var (a, aLocal, remote) = await FirstComputerAsync();
        await using var _a = a;
        var (b, bLocal) = await SecondComputerAsync(a, remote);
        await using var _b = b;

        // A third record file on the Drive, named as a computer's and sorted before the others, whose content the
        // Drive never hands out (a file that fails, or a server that withholds it).
        var folder = (await a.ListDriveAsync(a.DriveRoot(), Ct)).Single(i => i.Name == DADriveService.RecordsFolderName).Id;
        using var key = A.Proton.UnlockedAddressKey();
        var stuck = ServerCrypto.PlantFile(Server, folder, "00000000000000000000000000000001.base", new byte[4_000], key, FakeProton.Email);
        var blobs = Server.Find(stuck.Id)!.Active!.Blocks.Values.Select(block => $"/storage/blobs/{block.BlobId}").ToHashSet(StringComparer.Ordinal);
        A.Proton.AnswerWith = request => blobs.Contains(request.RequestUri!.AbsolutePath) ? new HttpResponseMessage(System.Net.HttpStatusCode.UnprocessableEntity) : null;

        // What the second computer does from now on still reaches the first unasked: its record files are read, though
        // the reading meets the file that does not come first. (It ended there, and everything was held for good.)
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(bLocal, "made on B.txt"), "made on B after the third file appeared");
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(aLocal, "made on B.txt")), "B's new file on A, unasked");
        Assert.Equal(0, a.GetState().Records!.HeldChangeCount);

        // And the file that does not come is said, once it has not come a few times: it may hold a computer's changes.
        await A.WaitUntilAsync(
            () => a.GetState().Records!.Problem?.Contains("could not be fetched from the Drive", StringComparison.Ordinal) == true,
            () => $"the record file that does not come said; it says: {a.GetState().Records!.Problem}");

        // Handed out again (it is not one of this group's: nothing in it is used), nothing is said any more.
        A.Proton.AnswerWith = null;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(bLocal, "one more.txt"), "one more");
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(aLocal, "one more.txt")) && a.GetState().Records!.Problem is null, "nothing said once the file comes");
    }

    [Fact]
    [Trait("Attack", "Records")]
    public async Task Changes_accepted_one_after_another_while_the_Drive_cannot_be_reached_all_arrive_once_it_can()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _ = a;

        // Fourteen files made in the web app: none recorded by a DA Drive, all held.
        using var key = A.Proton.UnlockedAddressKey();
        var planted = Enumerable.Range(0, 14)
            .Select(i => ServerCrypto.PlantFile(Server, remote, $"scan {i:00}.pdf", Encoding.UTF8.GetBytes($"scan {i}"), key, FakeProton.Email))
            .ToList();
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 14, "all fourteen held");

        // The Drive stops answering for single items (the connection dropped), and the user goes down the list
        // accepting them one by one. Each accept tries to pass on everything accepted so far, and cannot.
        var failing = true;
        A.Proton.AnswerWith = request =>
            Volatile.Read(ref failing) && request.Method == HttpMethod.Get && planted.Any(p => request.RequestUri!.AbsolutePath.EndsWith("/links/" + p.Id, StringComparison.Ordinal))
                ? new HttpResponseMessage(System.Net.HttpStatusCode.UnprocessableEntity)
                {
                    // An answer that is not tried again by Proton's client, so that each go ends at once.
                    Content = new StringContent("""{"Code":2000,"Error":"not now"}""", Encoding.UTF8, "application/json"),
                }
                : null;
        foreach (var file in planted.Take(13))
        {
            await a.AcceptHeldChangeAsync(file.Id, a.GetState().Records!.HeldChanges.Single(h => h.Id == file.Id).Token, Ct);
        }

        Assert.Equal(1, a.GetState().Records!.HeldChangeCount);
        Assert.Empty(Directory.EnumerateFiles(local, "scan *"));

        // It answers again, and the last one is accepted: every one of them arrives. (The first of them had by then
        // been "tried" thirteen times without the Drive once answering, which counted as trying, and was given up.)
        Volatile.Write(ref failing, false);
        var last = planted[^1];
        await a.AcceptHeldChangeAsync(last.Id, a.GetState().Records!.HeldChanges.Single(h => h.Id == last.Id).Token, Ct);
        await A.WaitUntilAsync(
            () => Directory.EnumerateFiles(local, "scan *").Count() == 14,
            () => "all fourteen on this computer; there are: " + string.Join(", ", Directory.EnumerateFiles(local, "scan *").Select(Path.GetFileName).Order()));
        Assert.Equal("scan 0", await File.ReadAllTextAsync(Path.Combine(local, "scan 00.pdf"), Ct));
    }
}

/// <summary>A list of accepted changes too long to be passed on in one go.</summary>
public sealed class ChangeRecordsLongListTests : ChangeRecordsSyncBase
{
    // One go at passing changes on has three seconds, and the Drive takes 0.3 of one to answer for each item: the twelve
    // take more than one go. (With one second, an item slowed past it by a loaded machine made a go with no answer, which
    // is not followed by another at once, and the test waited for the regular go: on Fedora under the full run.)
    private protected override Sync.RecordsTimings Timings => Quick with { ReleaseLimit = TimeSpan.FromSeconds(3), ReReadInterval = TimeSpan.FromSeconds(1) };

    [Fact]
    [Trait("Attack", "Records")]
    public async Task A_list_of_accepted_changes_too_long_for_one_go_is_passed_on_over_several()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _ = a;

        // Twelve files made in the web app: none recorded by a DA Drive, all held.
        using var key = A.Proton.UnlockedAddressKey();
        var planted = Enumerable.Range(0, 12)
            .Select(i => ServerCrypto.PlantFile(Server, remote, $"scan {i:00}.pdf", Encoding.UTF8.GetBytes($"scan {i}"), key, FakeProton.Email))
            .ToList();
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 12, "all twelve held");
        var links = planted.Select(p => "/links/" + p.Id).ToList();
        A.Proton.DelayFor = path => links.Any(link => path.EndsWith(link, StringComparison.Ordinal)) ? TimeSpan.FromMilliseconds(300) : TimeSpan.Zero;

        // All accepted at once. A go gets to about ten of them before its time is up. (What it had fetched was thrown away
        // with the go, the next began at the first again, and none of the twelve ever arrived.)
        Assert.Equal(12, await a.AcceptHeldChangesAsync([.. a.GetState().Records!.HeldChanges.Select(h => (h.Id, h.Token))], Ct));
        await A.WaitWhileProgressingAsync(
            () => Directory.EnumerateFiles(local, "scan *").Count() == 12,
            () => Directory.EnumerateFiles(local, "scan *").Count(), "all twelve accepted files downloaded");
        Assert.Equal(0, a.GetState().Records!.HeldChangeCount);
    }
}

/// <summary>
/// What DA Drive reads of the Drive for itself is not taken for shown to the engine: a comparison of a new file here
/// with the Drive's of its name listed the folder while accepted changes waited to be passed on, and took them all for
/// passed on. One never reached the engine, and the folder said it was up to date without it (the long list above,
/// once in the full run of 14 December 2026: the engine's own download file, seen by the watcher, set it off).
/// </summary>
public sealed class ChangeRecordsOnlyLookingTests : ChangeRecordsSyncBase
{
    // A go every half second, so that the accepted change arrives soon once the Drive answers for it.
    private protected override Sync.RecordsTimings Timings => Quick with { ReReadInterval = TimeSpan.FromMilliseconds(500) };

    [Fact]
    [Trait("Attack", "Records")]
    public async Task A_listing_read_to_compare_a_new_file_here_does_not_count_as_passing_on_an_accepted_change()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _ = a;
        using var key = A.Proton.UnlockedAddressKey();
        var planted = ServerCrypto.PlantFile(Server, remote, "scan.pdf", Encoding.UTF8.GetBytes("scan"), key, FakeProton.Email);
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 1, "held");

        // The Drive does not answer for the item for now, so the accepted change waits to be passed on. Listings of
        // the sync folder's Drive folder are counted.
        var failing = true;
        var listings = 0;
        A.Proton.AnswerWith = request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith($"/folders/{remote}/children", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref listings);
            }

            return Volatile.Read(ref failing) && request.Method == HttpMethod.Get && path.EndsWith("/links/" + planted.Id, StringComparison.Ordinal)
                ? new HttpResponseMessage(System.Net.HttpStatusCode.UnprocessableEntity)
                {
                    Content = new StringContent("""{"Code":2000,"Error":"not now"}""", Encoding.UTF8, "application/json"),
                }
                : null;
        };
        await a.AcceptHeldChangeAsync(planted.Id, a.GetState().Records!.HeldChanges.Single().Token, Ct);
        Assert.Equal(1, a.PendingReleaseCount);

        // A new file here: whether it is the Drive's file of its name is found out first, by listing the folder, in
        // which the accepted item is now as recorded. Then it is uploaded.
        var listedBefore = Volatile.Read(ref listings);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "notes.txt"), "made here");
        await A.WaitUntilAsync(() => Volatile.Read(ref listings) > listedBefore, "the folder listed to compare the new file");
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(remote, Ct)).Any(i => i.Name == "notes.txt"), "the new file uploaded");

        // The engine was not shown the accepted item by that listing: it is still to be passed on.
        Assert.Equal(1, a.PendingReleaseCount);
        Assert.False(File.Exists(Path.Combine(local, "scan.pdf")));

        // The Drive answers again: the accepted change arrives.
        Volatile.Write(ref failing, false);
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(local, "scan.pdf")) && a.PendingReleaseCount == 0, "the accepted change on this computer");
        Assert.Equal("scan", await File.ReadAllTextAsync(Path.Combine(local, "scan.pdf"), Ct));
    }
}

/// <summary>
/// Goes at passing accepted changes on: the go is the service's, and goes on when the app stops waiting for its
/// request; and an item that is no longer on the Drive is let go of, not asked about at every go.
/// </summary>
public sealed class ChangeRecordsReleaseGoTests : ChangeRecordsSyncBase
{
    // A go has three seconds (less than the twelve take at 0.3 each, and more than one does on a loaded machine), and an
    // Accept waits a fifth of one for it. No regular go meanwhile (that is every five minutes).
    private protected override Sync.RecordsTimings Timings => Quick with { ReleaseLimit = TimeSpan.FromSeconds(3), AcceptWait = TimeSpan.FromMilliseconds(200) };

    [Fact]
    [Trait("Attack", "Records")]
    public async Task An_accept_the_app_stops_waiting_for_goes_on_until_the_whole_list_is_passed_on()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _ = a;
        using var key = A.Proton.UnlockedAddressKey();
        var planted = Enumerable.Range(0, 12)
            .Select(i => ServerCrypto.PlantFile(Server, remote, $"scan {i:00}.pdf", Encoding.UTF8.GetBytes($"scan {i}"), key, FakeProton.Email))
            .ToList();
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 12, "all twelve held");
        var links = planted.Select(p => "/links/" + p.Id).ToList();
        A.Proton.DelayFor = path => links.Any(link => path.EndsWith(link, StringComparison.Ordinal)) ? TimeSpan.FromMilliseconds(300) : TimeSpan.Zero;

        // The app gives up on its request (here at once). The go ran on the request's own token: it ended there,
        // counted nothing, and no go followed it; the rest waited for the regular go, five minutes on.
        using var gaveUp = new CancellationTokenSource();
        var accepting = a.AcceptHeldChangesAsync([.. a.GetState().Records!.HeldChanges.Select(h => (h.Id, h.Token))], gaveUp.Token);
        await gaveUp.CancelAsync();
        try
        {
            await accepting;
        }
        catch (OperationCanceledException)
        {
            // What the app sees: it stopped waiting. The changes were accepted all the same.
        }

        await A.WaitWhileProgressingAsync(
            () => Directory.EnumerateFiles(local, "scan *").Count() == 12,
            () => Directory.EnumerateFiles(local, "scan *").Count(), "all twelve accepted files downloaded");
        Assert.Equal(0, a.GetState().Records!.HeldChangeCount);
    }

    [Fact]
    [Trait("Attack", "Records")]
    public async Task An_accepted_item_no_longer_on_the_Drive_is_let_go_of_and_not_asked_about_at_every_go()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _ = a;
        using var key = A.Proton.UnlockedAddressKey();
        var gone = ServerCrypto.PlantFile(Server, remote, "gone.pdf", Encoding.UTF8.GetBytes("gone"), key, FakeProton.Email);
        ServerCrypto.PlantFile(Server, remote, "kept.pdf", Encoding.UTF8.GetBytes("kept"), key, FakeProton.Email);
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 2, "both held");

        // Deleted for good in the web app after it was held: Proton answers "not found" for it, with an error status.
        var asked = 0;
        A.Proton.DelayFor = path =>
        {
            if (path.EndsWith("/links/" + gone.Id, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref asked);
            }

            return TimeSpan.Zero;
        };
        Server.SaidGone.Add(gone.Id);

        // Both accepted. Such an item was never passed on and never counted, and every go that passed anything else on
        // was followed by another at once, each asking about every item.
        Assert.Equal(2, await a.AcceptHeldChangesAsync([.. a.GetState().Records!.HeldChanges.Select(h => (h.Id, h.Token))], Ct));
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(local, "kept.pdf")), "the other one on this computer");

        // Another change accepted later is another go: the gone item is not in it.
        ServerCrypto.PlantFile(Server, remote, "later.pdf", Encoding.UTF8.GetBytes("later"), key, FakeProton.Email);
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 1, "the later one held");
        Assert.Equal(1, await a.AcceptHeldChangesAsync([.. a.GetState().Records!.HeldChanges.Select(h => (h.Id, h.Token))], Ct));
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(local, "later.pdf")), "the later one on this computer");

        Assert.Equal(1, Volatile.Read(ref asked));
        Assert.False(File.Exists(Path.Combine(local, "gone.pdf")));
        Assert.Empty(A.Proton.Unexpected);
    }
}

/// <summary>
/// Accepted changes, passed on go after go, against the give-up rule: only the Drive's own answers about an item count
/// as tries, and the hour after which an item is given up can be set. (Which of the client's codes are not the Drive's
/// word, R12 of the fifth review, is in <see cref="ProtonAccountTests"/>: a failed connection takes the client a minute
/// of its own retries to give as a code, too long for a test of goes.)
/// </summary>
public sealed class ChangeRecordsGiveUpTests : ChangeRecordsSyncBase
{
    // A go every fifth of a second, so that many goes pass in a short test.
    private protected override Sync.RecordsTimings Timings => Quick with { ReReadInterval = TimeSpan.FromMilliseconds(200) };

    [Fact]
    [Trait("Attack", "Records")]
    public async Task An_accepted_change_is_never_given_up_for_answers_that_are_not_the_Drives_word_on_it()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _ = a;
        using var key = A.Proton.UnlockedAddressKey();
        var planted = ServerCrypto.PlantFile(Server, remote, "scan.pdf", Encoding.UTF8.GetBytes("scan"), key, FakeProton.Email);
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 1, "held");

        // Every answer about the item breaks off part-way (a connection that drops while it is answered). And an item
        // is given up after nought of time: only the count of tries stands in the way, and no go may count as one.
        a.ReleaseTriedFor = TimeSpan.Zero;
        var asked = 0;
        var failing = true;
        A.Proton.AnswerWith = request =>
        {
            if (!Volatile.Read(ref failing) || request.Method != HttpMethod.Get || !request.RequestUri!.AbsolutePath.EndsWith("/links/" + planted.Id, StringComparison.Ordinal))
            {
                return null;
            }

            Interlocked.Increment(ref asked);

            // An answer cut off part-way, its content unreadable: the client gives its HTTP status as the code. (Taken
            // for a dropped connection here before only because the stand-in's own answers ran into a null reference,
            // which the backend did not count; once they did not, it counted as the Drive's word. 14 December.)
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("""{"Code":1000,"Link":{"LinkID":""", Encoding.UTF8, "application/json") };
        };
        await a.AcceptHeldChangeAsync(planted.Id, a.GetState().Records!.HeldChanges.Single().Token, Ct);

        // Go after go, well past the dozen tries an item is given up after: it is still to be passed on.
        await A.WaitUntilAsync(() => Volatile.Read(ref asked) > 30, () => $"go after go; the Drive asked {Volatile.Read(ref asked)} times");
        Assert.Equal(1, a.PendingReleaseCount);

        // Answered whole again: the accepted change arrives.
        Volatile.Write(ref failing, false);
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(local, "scan.pdf")), "the accepted change on this computer once the Drive answers");
        Assert.Equal("scan", await File.ReadAllTextAsync(Path.Combine(local, "scan.pdf"), Ct));
    }
}

/// <summary>
/// Turning change records off passes on what they held, go after go, until each item has reached the engines (R13 of
/// the fifth review: it went in one go, and what that go did not reach was held no more and never synced).
/// </summary>
public sealed class ChangeRecordsTurnedOffTests : ChangeRecordsSyncBase
{
    // A go every fifth of a second, so that the passing on is seen to go on.
    private protected override Sync.RecordsTimings Timings => Quick with { ReReadInterval = TimeSpan.FromMilliseconds(200) };

    [Fact]
    [Trait("Attack", "Records")]
    public async Task What_was_held_when_records_are_turned_off_is_passed_on_until_it_arrives()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _ = a;
        using var key = A.Proton.UnlockedAddressKey();
        var planted = Enumerable.Range(0, 3)
            .Select(i => ServerCrypto.PlantFile(Server, remote, $"web {i}.txt", Encoding.UTF8.GetBytes($"made on the web {i}"), key, FakeProton.Email))
            .ToList();
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 3, "all three held");

        // The Drive answers for each item without it, for now; and records are turned off.
        var answering = 0;
        var failing = true;
        A.Proton.AnswerWith = request =>
        {
            if (!Volatile.Read(ref failing) || request.Method != HttpMethod.Get || !planted.Any(p => request.RequestUri!.AbsolutePath.EndsWith("/links/" + p.Id, StringComparison.Ordinal)))
            {
                return null;
            }

            Interlocked.Increment(ref answering);

            return new HttpResponseMessage(System.Net.HttpStatusCode.UnprocessableEntity)
            {
                Content = new StringContent("""{"Code":2000,"Error":"not now"}""", Encoding.UTF8, "application/json"),
            };
        };
        await a.StopRecordsAsync(Ct);

        // Several goes, and the three are still to be passed on.
        await A.WaitUntilAsync(() => Volatile.Read(ref answering) >= 9, "several goes at passing them on");
        Assert.Equal(3, a.PassOnAfterRecordsCount);
        Assert.Empty(Directory.EnumerateFiles(local, "web *"));

        // Answered again: all three arrive, and nothing is left to pass on.
        Volatile.Write(ref failing, false);
        await A.WaitUntilAsync(() => Directory.EnumerateFiles(local, "web *").Count() == 3 && a.PassOnAfterRecordsCount == 0, "all three on this computer");
    }
}

/// <summary>
/// A file manager's mark on a sync folder that holds a change for the user's answer: "waiting for your answer", never
/// "synced" (M1 of the fifth review: the marks took in damaged files only, and ticked the folder).
/// </summary>
public sealed class ChangeRecordsMarksTests : ChangeRecordsSyncBase
{
    [Fact]
    [Trait("Attack", "Records")]
    public async Task A_sync_folder_that_holds_a_change_for_the_users_answer_is_marked_held_not_synced()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _ = a;
        var above = Path.GetDirectoryName(local)!;
        var name = Path.GetFileName(local);
        await A.WaitUntilAsync(async () => (await a.ItemStatesAsync(above, Ct)).Items.GetValueOrDefault(name)?.State == ItemState.Synced, "the sync folder marked synced");

        // A file made in the web app: recorded by no DA Drive, held.
        using var key = A.Proton.UnlockedAddressKey();
        ServerCrypto.PlantFile(Server, remote, "from the web.txt", Encoding.UTF8.GetBytes("made on the web"), key, FakeProton.Email);
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 1, "held");
        await A.WaitUntilAsync(async () => (await a.ItemStatesAsync(above, Ct)).Items.GetValueOrDefault(name)?.State == ItemState.Held, "the sync folder marked as waiting for an answer");
        Assert.Contains(await a.SyncRootsAsync(Ct), r => r.LocalPath == local && r.State == ItemState.Held);

        // Accepted: it arrives, and the folder is synced again.
        await a.AcceptHeldChangeAsync(a.GetState().Records!.HeldChanges.Single().Id, a.GetState().Records!.HeldChanges.Single().Token, Ct);
        await A.WaitUntilAsync(
            async () => File.Exists(Path.Combine(local, "from the web.txt")) && (await a.ItemStatesAsync(above, Ct)).Items.GetValueOrDefault(name)?.State == ItemState.Synced,
            "synced again once accepted");
    }
}
