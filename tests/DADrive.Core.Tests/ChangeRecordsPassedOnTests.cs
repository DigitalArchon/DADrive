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
    // One go at passing changes on has a second, and the Drive takes a third of one to answer for each item.
    private protected override Sync.RecordsTimings Timings => Quick with { ReleaseLimit = TimeSpan.FromSeconds(1), ReReadInterval = TimeSpan.FromSeconds(1) };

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

        // All accepted at once. A go gets to three of them before its time is up. (What it had fetched was thrown away
        // with the go, the next began at the first again, and none of the twelve ever arrived.)
        Assert.Equal(12, await a.AcceptHeldChangesAsync([.. a.GetState().Records!.HeldChanges.Select(h => (h.Id, h.Token))], Ct));
        await A.WaitUntilAsync(
            () => Directory.EnumerateFiles(local, "scan *").Count() == 12,
            () => "all twelve on this computer; there are: " + string.Join(", ", Directory.EnumerateFiles(local, "scan *").Select(Path.GetFileName).Order()));
        Assert.Equal(0, a.GetState().Records!.HeldChangeCount);
    }
}
