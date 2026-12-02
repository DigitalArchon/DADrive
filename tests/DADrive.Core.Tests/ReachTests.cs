// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// That Proton cannot be reached is said, and taken back. In a class of its own: it is said only after requests have
/// gone unanswered for a while, which the test of the whole service waits out beside the other classes.
/// </summary>
public sealed class ReachTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Not_reached_is_said_after_requests_went_unanswered_for_a_while_and_taken_back_by_the_first_answer()
    {
        var time = new ManualTime();
        var watch = new ReachWatch(time);
        var changes = 0;
        watch.Changed += (_, _) => changes++;

        // A moment's hiccup: two requests unanswered within a second, then an answer. Never said.
        watch.Unanswered();
        time.Advance(TimeSpan.FromSeconds(1));
        watch.Unanswered();
        Assert.False(watch.Unreachable);
        watch.Answered();
        Assert.Equal(0, changes);

        // One request unanswered, however long ago, is one request.
        watch.Unanswered();
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.False(watch.Unreachable);

        // The next one too: said, once.
        watch.Unanswered();
        Assert.True(watch.Unreachable);
        watch.Unanswered();
        Assert.Equal(1, changes);

        // An answer of any kind (a refusal is one): reached again. And the count starts over.
        watch.Answered();
        Assert.False(watch.Unreachable);
        Assert.Equal(2, changes);
        time.Advance(ReachWatch.SaidAfter);
        watch.Unanswered();
        Assert.False(watch.Unreachable);
        time.Advance(ReachWatch.SaidAfter - TimeSpan.FromSeconds(1));
        watch.Unanswered();
        Assert.False(watch.Unreachable);
        time.Advance(TimeSpan.FromSeconds(1));
        watch.Unanswered();
        Assert.True(watch.Unreachable);
    }

    [Fact]
    public async Task A_computer_cut_off_while_syncing_says_that_Proton_cannot_be_reached_and_goes_on_when_it_can()
    {
        using var drive = new ProtonDriveHarness();
        await using var service = await drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        Assert.Null(service.GetState().Problem);

        // Cut off (seen on a real account: "syncing" for as long as it lasted, and nothing else said).
        drive.Proton.AnswerWith = _ => throw new HttpRequestException("No route to host");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "made while cut off.txt"), "made while Proton could not be reached");
        await drive.WaitUntilAsync(() => service.GetState().Problem?.Contains(ProtonDriveBackend.UnreachableText, StringComparison.Ordinal) == true, "said that Proton cannot be reached");
        Assert.Equal(OverallStatus.Offline, service.GetState().Status);
        Assert.True(service.GetState().Account.SignedIn);

        // Back: no longer said, and what was made meanwhile goes up.
        drive.Proton.AnswerWith = null;
        await drive.WaitUntilAsync(() => service.GetState().Problem is null, "no longer said");
        await drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "made while cut off.txt"), "the file made meanwhile on the Drive");
        await drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date again");
    }

    private sealed class ManualTime : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }
}
