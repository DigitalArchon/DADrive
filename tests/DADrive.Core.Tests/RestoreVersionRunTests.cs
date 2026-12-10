// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Putting versions back, run after run (review of beta.3): which version is "the oldest Proton keeps" when a copy put
/// back before is among those kept.
/// </summary>
public sealed class RestoreVersionRunTests : RestoreVersionBase
{
    /// <summary>
    /// Review of beta.3: with the file saved once more between two runs with "give the oldest", the second run gave the
    /// next oldest version by date, one further from the moment (and so on at each save and run): the copy the first
    /// run put back, still kept, holds older content than any version kept beside it, but is newer by its date. It is
    /// what the second run gives; and a third finds the file has it already.
    /// </summary>
    [Fact]
    public async Task Saved_between_two_runs_a_file_is_given_what_the_first_run_put_back_not_a_later_version()
    {
        // Proton keeps two old versions of a file besides its current one.
        _drive.Proton.Drive.MaxRevisionCount = 2;
        var (service, local, remote, folderId) = await SyncedWithHistoryAsync(("a.txt", "first"));
        await using var _ = service;
        var moment = await RestoreSteps.MomentAllSeenAsync(_drive, service, folderId);
        var copy = Path.Combine(local, "a.txt");

        // Kept: "second" and "third", and "fourth" as the file is. The first run gives "second", the oldest kept, as a
        // new version, which pushes "second" itself out.
        var file = await SaveVersionsAsync(service, remote, local, "a.txt", "second", "third", "fourth");
        await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.VersionsGone == 1);
        service.StartRestore(folderId, oldestIfGone: true);
        var first = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed");
        Assert.True(first.Stage == "done", first.Text + " | " + string.Join("; ", first.Details));
        await _drive.WaitUntilAsync(async () => await File.ReadAllTextAsync(copy, Ct) == "second" && service.GetState().Status == OverallStatus.UpToDate, "the oldest kept version here");
        var putBack = file.ActiveRevisionId!;
        await _drive.WaitUntilAsync(async () => await service.HistoryHasSeenVersionAsync(file.Id, putBack, Ct), "the history to know the version put back");

        // Saved once more: kept now are "fourth" and the copy of "second" put back, and "fifth" as the file is.
        await SaveVersionsAsync(service, remote, local, "a.txt", "fifth");
        Assert.Equal(2, file.Revisions.Count(r => r.State == FakeDrive.RevisionState.Obsolete));
        Assert.Contains(file.Revisions, r => r.Id == putBack && r.State == FakeDrive.RevisionState.Obsolete);

        // The second run: "second" again, from the copy; not "fourth", the oldest by its date.
        var copied = DateTimeOffset.FromUnixTimeSeconds(file.Revisions.Single(r => r.Id == putBack).CreateTime).LocalDateTime.ToString("d MMM yyyy, HH:mm", System.Globalization.CultureInfo.CurrentCulture);
        await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.VersionsGone == 1);
        service.StartRestore(folderId, oldestIfGone: true);
        var second = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed");
        Assert.True(second.Stage == "done", second.Text + " | " + string.Join("; ", second.Details));
        Assert.Contains($"a.txt: the version from then is no longer kept by the Drive; given the oldest it keeps (a copy of an older version, put back on {copied})", second.Details);
        await _drive.WaitUntilAsync(async () => await File.ReadAllTextAsync(copy, Ct) == "second", () => $"what the first run put back here again; the file holds: {File.ReadAllText(copy)}");

        // A third: the file has it already, and is left as it is.
        var given = file.ActiveRevisionId!;
        await _drive.WaitUntilAsync(async () => await service.HistoryHasSeenVersionAsync(file.Id, given, Ct) && service.GetState().Status == OverallStatus.UpToDate, "the history to know the version put back again");
        await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.VersionsGone == 1);
        service.StartRestore(folderId, oldestIfGone: true);
        var third = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed");
        Assert.True(third.Stage == "done", third.Text + " | " + string.Join("; ", third.Details));
        Assert.Contains("1 file whose version from then is gone left as it is", third.Text, StringComparison.Ordinal);
        Assert.Equal(given, file.ActiveRevisionId);
        Assert.Equal("second", await File.ReadAllTextAsync(copy, Ct));
    }
}
