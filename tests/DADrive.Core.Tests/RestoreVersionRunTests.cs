// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Putting versions back, run after run and against a Drive that changes meanwhile (review of beta.3): which version
/// is "the oldest Proton keeps" when a put-back copy is among those kept, a version found gone only while putting
/// back, a file saved from elsewhere between the look at its versions and its upload, and a version restored on the
/// Drive page.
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
        var other = await _drive.SignInAsync();
        var file = _drive.Proton.Drive.Find((await service.ListDriveAsync(remote, Ct)).Single().Id)!;
        await SaveElsewhereAsync(service, other, file, copy, "second", "third", "fourth");
        await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.VersionsGone == 1);
        service.StartRestore(folderId, oldestIfGone: true);
        var first = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed");
        Assert.True(first.Stage == "done", first.Text + " | " + string.Join("; ", first.Details));
        await _drive.WaitUntilAsync(async () => await File.ReadAllTextAsync(copy, Ct) == "second" && service.GetState().Status == OverallStatus.UpToDate, "the oldest kept version here");
        var putBack = file.ActiveRevisionId!;
        await _drive.WaitUntilAsync(async () => await service.HistoryHasSeenVersionAsync(file.Id, putBack, Ct), "the history to know the version put back");

        // Saved once more: kept now are "fourth" and the copy of "second" put back, and "fifth" as the file is.
        await SaveElsewhereAsync(service, other, file, copy, "fifth");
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

    /// <summary>
    /// Review of beta.3: the choice to give the oldest kept version is offered whenever the look gives a file a version
    /// back, also with Proton's limits read and nothing foreseen gone (it was not, and a file whose version turned out
    /// gone while putting back could never be given the oldest: each look said the same). Here a version is deleted on
    /// Proton's website, which the history cannot know.
    /// </summary>
    [Fact]
    public async Task A_version_found_gone_only_while_putting_back_can_be_given_the_oldest_kept()
    {
        var (service, local, remote, folderId) = await SyncedWithHistoryAsync(("a.txt", "first"));
        await using var _ = service;
        var moment = await RestoreSteps.MomentAllSeenAsync(_drive, service, folderId);
        var copy = Path.Combine(local, "a.txt");
        var other = await _drive.SignInAsync();
        var file = _drive.Proton.Drive.Find((await service.ListDriveAsync(remote, Ct)).Single().Id)!;
        await SaveElsewhereAsync(service, other, file, copy, "second", "third");

        // The version from then, deleted for good by hand: by Proton's limits and the history, it is kept.
        Assert.NotNull(await service.VersionLimitsAsync(Ct));
        file.Revisions.RemoveAt(0);
        var looked = await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.Text.Contains("1 file given back", StringComparison.Ordinal));
        Assert.Equal((0, 1, false), (looked.VersionsGone, looked.VersionsUnforeseen, looked.NothingToPutBack));
        Assert.DoesNotContain("likely", looked.Text, StringComparison.Ordinal);
        Assert.Contains("Whether Proton still keeps each version from then is known for sure only as it is put back", looked.Text, StringComparison.Ordinal);
        Assert.Contains("A file whose version from then turns out to be gone is left as it is, or given the oldest version Proton still keeps if you choose that.", looked.Text, StringComparison.Ordinal);

        // Without the user's word, it is left as it is; and the next look offers the choice again.
        service.StartRestore(folderId);
        var failed = await RestoreSteps.RestoreReachesAsync(_drive, service, "failed", "done");
        Assert.Contains("a.txt: the version it had then is no longer kept by the Drive", failed.Details);
        Assert.Equal("third", await File.ReadAllTextAsync(copy, Ct));
        var again = await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.Text.Contains("1 file given back", StringComparison.Ordinal));
        Assert.Equal(1, again.VersionsUnforeseen);

        // With it, the oldest Proton keeps.
        service.StartRestore(folderId, oldestIfGone: true);
        var done = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed");
        Assert.True(done.Stage == "done", done.Text + " | " + string.Join("; ", done.Details));
        Assert.Contains("1 file given the oldest version Proton still keeps, as the one from then is gone", done.Text, StringComparison.Ordinal);
        await _drive.WaitUntilAsync(async () => await File.ReadAllTextAsync(copy, Ct) == "second", "the oldest kept version here");
    }

    /// <summary>
    /// Review of beta.3: a file saved from elsewhere after its own versions were listed (which is where a save made
    /// before that is caught) and before its version goes up is not put back over: the upload itself is made over the
    /// version the file had when the Drive was read, and refuses another. The save is kept, and the file listed.
    /// </summary>
    [Fact]
    public async Task A_file_saved_elsewhere_between_the_look_at_its_versions_and_its_upload_is_not_put_back_over()
    {
        var (service, local, remote, folderId) = await SyncedWithHistoryAsync(("a.txt", "a then"));
        await using var _ = service;
        var moment = await RestoreSteps.MomentAllSeenAsync(_drive, service, folderId);
        var a = await SaveVersionsAsync(service, remote, local, "a.txt", "a since");
        await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.Text.Contains("1 file given back", StringComparison.Ordinal));

        // While the version from then comes down (its versions were listed just before), the file is saved from elsewhere.
        var other = await _drive.SignInAsync();
        var newer = _drive.Folder.Combine("newer.txt");
        await File.WriteAllTextAsync(newer, "a saved elsewhere", Ct);
        var listed = 0;
        var held = 0;
        string? saved = null;
        _drive.Proton.HoldAnswer = request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method != HttpMethod.Get)
            {
                return null;
            }

            if (path.EndsWith($"/files/{a.Id}/revisions", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref listed);

                return null;
            }

            return path.Contains($"/files/{a.Id}/revisions/", StringComparison.Ordinal) && Volatile.Read(ref listed) > 0 && Interlocked.Exchange(ref held, 1) == 0
                ? Task.Run(async () => saved = await other.Browser.UploadNewVersionAsync(a.Id, newer, null, Ct))
                : null;
        };
        RestoreInfo failed;
        try
        {
            service.StartRestore(folderId);
            failed = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed");
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
        }

        Assert.Equal(1, held);
        Assert.True(failed.Stage == "failed", failed.Text + " | " + string.Join("; ", failed.Details));
        Assert.Contains($"a.txt: {IDriveBrowser.ChangedSince}", failed.Details);
        Assert.DoesNotContain("given back the version from then", failed.Text, StringComparison.Ordinal);
        Assert.NotNull(saved);
        Assert.Equal(saved, a.ActiveRevisionId);
        await _drive.WaitUntilAsync(async () => await File.ReadAllTextAsync(Path.Combine(local, "a.txt"), Ct) == "a saved elsewhere", "the file as saved elsewhere, here too");
        Assert.Equal(saved, a.ActiveRevisionId);
    }

    /// <summary>
    /// Review of beta.3: a version restored on the Drive page is noted in the Drive history as holding what that version
    /// held, as a put-back's own are. It was not: putting the folder back to a moment the file had that version put
    /// another copy of it up.
    /// </summary>
    [Fact]
    public async Task A_version_restored_on_the_Drive_page_is_known_to_hold_what_it_held()
    {
        var (service, local, remote, folderId) = await SyncedWithHistoryAsync(("a.txt", "a then"));
        await using var _ = service;
        var moment = await RestoreSteps.MomentAllSeenAsync(_drive, service, folderId);
        var a = await SaveVersionsAsync(service, remote, local, "a.txt", "a since");
        await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.Text.Contains("1 file given back", StringComparison.Ordinal));
        service.DismissRestore();

        var then = a.Revisions.Single(r => r.State == FakeDrive.RevisionState.Obsolete).Id;
        var restored = service.StartRestoreVersion(a.Id, then, "a.txt");
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == restored && t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting)), "restored");
        Assert.Equal(ActivityStatus.Done, service.GetState().Transfers.Single(t => t.Id == restored).Status);
        var made = a.ActiveRevisionId!;
        await _drive.WaitUntilAsync(async () => await service.HistoryHasSeenVersionAsync(a.Id, made, Ct) && await File.ReadAllTextAsync(Path.Combine(local, "a.txt"), Ct) == "a then", "the version restored here, and known to the history");

        var looked = await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.NothingToPutBack);
        Assert.Contains("there is nothing to put back", looked.Text, StringComparison.Ordinal);
    }
}
