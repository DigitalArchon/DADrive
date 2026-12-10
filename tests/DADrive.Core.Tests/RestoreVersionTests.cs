// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Core.Restore;
using DADrive.Ipc;
using DADrive.Sync.Journal;

namespace DADrive.Core.Tests;

/// <summary>A synced folder with the Drive history on, and a file's versions saved one after another, for tests of putting versions back.</summary>
public abstract class RestoreVersionBase : IDisposable
{
    private protected readonly ProtonDriveHarness _drive = new();

    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    private protected async Task<(DADriveService Service, string Local, string Remote, int FolderId)> SyncedWithHistoryAsync(params (string Name, string Content)[] files)
    {
        var service = await _drive.StartServiceAsync();
        await service.UpdateSettingsAsync(service.GetState().Settings with { JournalEnabled = true }, Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        foreach (var (name, content) in files)
        {
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, name), content);
        }

        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        var folderId = service.GetState().Folders.Single().Id;
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == files.Length && service.GetState().Status == OverallStatus.UpToDate, "the folder synced");

        return (service, local, remote, folderId);
    }

    /// <summary>Saves each of <paramref name="contents"/> in turn as a new version of a synced file, and waits for the Drive and the history to have it.</summary>
    private protected async Task<FakeDrive.Node> SaveVersionsAsync(DADriveService service, string remote, string local, string name, params string[] contents)
    {
        var copy = Path.Combine(local, name);
        var file = _drive.Proton.Drive.Find((await service.ListDriveAsync(remote, Ct)).Single(i => i.Name == name).Id)!;
        foreach (var content in contents)
        {
            var active = file.ActiveRevisionId;
            await ProtonDriveHarness.WriteOldAsync(copy, content);
            await _drive.WaitUntilAsync(() => file.ActiveRevisionId != active && service.GetState().Status == OverallStatus.UpToDate, "the new version uploaded");
            var made = file.ActiveRevisionId;
            await _drive.WaitUntilAsync(async () => await service.HistoryHasArrivedAsync(file.Id, Ct) && await service.HistoryHasSeenVersionAsync(file.Id, made!, Ct), "the history to know the new version");
        }

        return file;
    }

    /// <summary>
    /// Saves each of <paramref name="contents"/> in turn as a new version of a synced file from another computer, and
    /// waits for the history to have seen it and for it to be here. For a file that needs several versions: saved here
    /// one after another, Proton's engine spaces its uploads further apart each time, and four of them take minutes.
    /// </summary>
    private protected async Task SaveElsewhereAsync(DADriveService service, IDriveBackend other, FakeDrive.Node file, string copy, params string[] contents)
    {
        foreach (var content in contents)
        {
            var source = _drive.Folder.Combine($"elsewhere-{Guid.NewGuid():N}.txt");
            await File.WriteAllTextAsync(source, content, Ct);
            var made = await other.Browser.UploadNewVersionAsync(file.Id, source, null, Ct);
            Assert.NotNull(made);
            await _drive.WaitUntilAsync(
                async () => await service.HistoryHasSeenVersionAsync(file.Id, made, Ct) && await File.ReadAllTextAsync(copy, Ct) == content && service.GetState().Status == OverallStatus.UpToDate,
                "the version saved elsewhere here, and known to the history");
        }
    }
}

/// <summary>
/// Putting a folder back to a moment whose versions Proton may no longer keep: the look says ahead which files' version
/// from then is likely gone, by the account's limits and the versions the Drive history saw since, and on the user's
/// word those files get the oldest version Proton still keeps. A moment that would empty most of the folder is said
/// plainly first.
/// </summary>
public sealed class RestoreVersionTests : RestoreVersionBase
{
    [Fact]
    public async Task A_version_from_then_Proton_keeps_no_more_is_said_ahead_and_given_the_oldest_kept_only_on_the_users_word()
    {
        _drive.Proton.Drive.MaxRevisionCount = 1;
        var (service, local, remote, folderId) = await SyncedWithHistoryAsync(("a.txt", "first"));
        await using var _ = service;
        var moment = await RestoreSteps.MomentAllSeenAsync(_drive, service, folderId);
        var copy = Path.Combine(local, "a.txt");

        // Proton keeps one old version of a file besides its current one: the first, the one from then, goes.
        var other = await _drive.SignInAsync();
        var file = _drive.Proton.Drive.Find((await service.ListDriveAsync(remote, Ct)).Single().Id)!;
        await SaveElsewhereAsync(service, other, file, copy, "second", "third");

        // Said ahead, from the history and the account's limits, without asking for each file's versions; and not
        // counted as given back the version it had then.
        var looked = await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.VersionsGone == 1);
        Assert.Contains("For 1 file, the version from then is likely no longer kept by Proton (for your account, it keeps old versions for 3,650 days, at most 1 old version of a file)", looked.Text, StringComparison.Ordinal);
        Assert.Contains("Version from then likely gone: a.txt", looked.Details);
        Assert.DoesNotContain("Version from then: a.txt", looked.Details);
        Assert.DoesNotContain("given back the version they had then", looked.Text, StringComparison.Ordinal);
        Assert.Contains("1 file whose version from then is likely gone given the oldest version Proton still keeps, if you choose that", looked.Text, StringComparison.Ordinal);

        // Not "nothing is deleted for good": the version put back pushes the file's oldest out.
        Assert.DoesNotContain("Nothing is deleted for good", looked.Text, StringComparison.Ordinal);
        Assert.Contains("Proton keeps at most 1 old version of a file, so for a file that has that many, the version put back pushes its oldest out for good.", looked.Text, StringComparison.Ordinal);

        // Without the user's word, the file is left as it is.
        service.StartRestore(folderId);
        var failed = await RestoreSteps.RestoreReachesAsync(_drive, service, "failed");
        Assert.Contains("a.txt: the version it had then is no longer kept by the Drive", failed.Details);
        Assert.Equal("third", await File.ReadAllTextAsync(copy, Ct));

        // With it, the oldest version Proton keeps.
        var second = file.Revisions.Single(r => r.State == FakeDrive.RevisionState.Obsolete);
        var secondMade = DateTimeOffset.FromUnixTimeSeconds(second.CreateTime).LocalDateTime.ToString("d MMM yyyy, HH:mm", System.Globalization.CultureInfo.CurrentCulture);
        await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.VersionsGone == 1);
        service.StartRestore(folderId, oldestIfGone: true);
        var done = await RestoreSteps.RestoreReachesAsync(_drive, service, "done");
        Assert.Contains("1 file given the oldest version Proton still keeps, as the one from then is gone", done.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("given back the version from then", done.Text, StringComparison.Ordinal);

        // Which version that is: its date, as the Drive gives it.
        Assert.Contains($"a.txt: the version from then is no longer kept by the Drive; given the oldest it keeps (of {secondMade})", done.Details);
        await _drive.WaitUntilAsync(async () => await File.ReadAllTextAsync(copy, Ct) == "second", "the oldest kept version here");

        // Review of beta.2, P1: done again (after a Stop, or some files failed), the file is not given the oldest kept
        // again. The one it has pushed "second" out: the oldest kept now is "third", one further from then each time.
        var given = file.ActiveRevisionId;
        await _drive.WaitUntilAsync(async () => await service.HistoryHasSeenVersionAsync(file.Id, given!, Ct), "the history to know the version put back");

        // The look says so ahead, as far as the history can tell (review of beta.3: it said "given the oldest, if you
        // choose that" of a file it would leave as it is).
        var lookedAgain = await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.VersionsGone == 1);
        Assert.Contains("1 file whose version from then is likely gone left as it is: it already has an older version than any Proton still keeps, put back before", lookedAgain.Text, StringComparison.Ordinal);
        Assert.Contains("It already has an older version, put back before, and is left as it is.", lookedAgain.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("if you choose that", lookedAgain.Text, StringComparison.Ordinal);
        Assert.Contains("Version from then likely gone, left with the older one it has: a.txt", lookedAgain.Details);
        service.StartRestore(folderId, oldestIfGone: true);
        var again = await RestoreSteps.RestoreReachesAsync(_drive, service, "done");
        Assert.Contains("1 file whose version from then is gone left as it is, as it already has the oldest version Proton still keeps, or an older one", again.Text, StringComparison.Ordinal);
        Assert.Contains("a.txt: the version from then is no longer kept by the Drive, and the file already has one older than any it keeps (put back before); left as it is", again.Details);
        Assert.Equal(given, file.ActiveRevisionId);
        Assert.Equal("second", await File.ReadAllTextAsync(copy, Ct));
    }

    /// <summary>
    /// Review of beta.2, P4: stopped after a file was given the oldest version Proton keeps, the summary and the lines
    /// say so, as they do when all is done (they said it was given the version from then).
    /// </summary>
    [Fact]
    public async Task Stopped_after_a_file_was_given_the_oldest_kept_version_it_is_said()
    {
        _drive.Proton.Drive.MaxRevisionCount = 1;
        var (service, local, remote, folderId) = await SyncedWithHistoryAsync(("a.txt", "a then"), ("b.txt", "b then"));
        await using var _ = service;
        var moment = await RestoreSteps.MomentAllSeenAsync(_drive, service, folderId);
        var other = await _drive.SignInAsync();
        var a = _drive.Proton.Drive.Find((await service.ListDriveAsync(remote, Ct)).Single(i => i.Name == "a.txt").Id)!;
        await SaveElsewhereAsync(service, other, a, Path.Combine(local, "a.txt"), "a second", "a third");
        var b = await SaveVersionsAsync(service, remote, local, "b.txt", "b second");
        await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.VersionsGone == 1 && r.Text.Contains("1 file given back", StringComparison.Ordinal));

        // Stopped while the second file's versions are asked for.
        var never = new TaskCompletionSource();
        _drive.Proton.HoldAnswer = request =>
        {
            if (request.Method != HttpMethod.Get || !request.RequestUri!.AbsolutePath.EndsWith($"/files/{b.Id}/revisions", StringComparison.Ordinal))
            {
                return null;
            }

            service.StopRestore();

            return never.Task;
        };
        try
        {
            service.StartRestore(folderId, oldestIfGone: true);
            var stopped = await RestoreSteps.RestoreReachesAsync(_drive, service, "stopped", "done", "failed");
            Assert.True(stopped.Stage == "stopped", stopped.Text + " | " + string.Join("; ", stopped.Details));
            Assert.Contains("1 file given the oldest version Proton still keeps, as the one from then is gone", stopped.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("given back the version from then", stopped.Text, StringComparison.Ordinal);
            Assert.Contains(stopped.Details, d => d.StartsWith("a.txt: the version from then is no longer kept by the Drive; given the oldest it keeps (of ", StringComparison.Ordinal));
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
            never.SetResult();
        }
    }

    /// <summary>
    /// Review of beta.2, P3: a file saved from elsewhere after the Drive was read again at the start of putting back, and
    /// before its own step, is left as it is (it was put back over, unseen by the look), and said so.
    /// </summary>
    [Fact]
    public async Task A_file_saved_elsewhere_during_putting_back_is_left_as_it_is()
    {
        var (service, local, remote, folderId) = await SyncedWithHistoryAsync(("a.txt", "a then"), ("b.txt", "b then"));
        await using var _ = service;
        var moment = await RestoreSteps.MomentAllSeenAsync(_drive, service, folderId);
        var a = await SaveVersionsAsync(service, remote, local, "a.txt", "a since");
        var b = await SaveVersionsAsync(service, remote, local, "b.txt", "b since");
        await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.Text.Contains("2 files given back", StringComparison.Ordinal));

        // While the first file is put back, the second is saved from elsewhere.
        var other = await _drive.SignInAsync();
        var newer = _drive.Folder.Combine("newer.txt");
        await File.WriteAllTextAsync(newer, "b saved elsewhere", Ct);
        var held = 0;
        _drive.Proton.HoldAnswer = request =>
            request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith($"/files/{a.Id}/revisions", StringComparison.Ordinal) && Interlocked.Exchange(ref held, 1) == 0
                ? Task.Run(() => other.Browser.UploadNewVersionAsync(b.Id, newer, null, Ct))
                : null;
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
        Assert.Contains($"b.txt: {IDriveBrowser.ChangedSince}", failed.Details);
        Assert.Contains("1 file given back the version from then", failed.Text, StringComparison.Ordinal);
        await _drive.WaitUntilAsync(async () => await File.ReadAllTextAsync(Path.Combine(local, "a.txt"), Ct) == "a then" && await File.ReadAllTextAsync(Path.Combine(local, "b.txt"), Ct) == "b saved elsewhere", "a put back, and b as saved elsewhere");
    }

    /// <summary>
    /// Putting a version back up to the Drive is given up when nothing goes up for the stall limit, as its download is
    /// (it was waited for without a limit, until Stop).
    /// </summary>
    [Fact]
    public async Task Putting_a_version_back_up_that_makes_no_progress_is_given_up()
    {
        var (service, local, remote, folderId) = await SyncedWithHistoryAsync(("a.txt", "a then"));
        await using var _ = service;
        var moment = await RestoreSteps.MomentAllSeenAsync(_drive, service, folderId);
        var a = await SaveVersionsAsync(service, remote, local, "a.txt", "a since");
        await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.Text.Contains("1 file given back", StringComparison.Ordinal));

        var never = new TaskCompletionSource();
        _drive.Proton.HoldAnswer = request => request.RequestUri!.AbsolutePath == "/storage/blocks" ? never.Task : null;
        service.UploadStallLimit = TimeSpan.FromSeconds(2);
        try
        {
            var active = a.ActiveRevisionId;
            service.StartRestore(folderId);
            var failed = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed");
            Assert.True(failed.Stage == "failed", failed.Text + " | " + string.Join("; ", failed.Details));
            Assert.Contains("a.txt: putting the version up to the Drive made no progress for some minutes, so it was given up. Try again", failed.Details);
            Assert.Equal(active, a.ActiveRevisionId);
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
            never.SetResult();
        }
    }

    /// <summary>
    /// Limits Proton answers with but says nothing in are as not said: the look says Proton did not say, and that a
    /// version from then is found out only as it is put back, so the user's word on the oldest is asked (review of
    /// beta.2: they showed as nothing, with no note, and with no way to choose the oldest).
    /// </summary>
    [Fact]
    public async Task Limits_that_say_nothing_are_as_not_said_and_the_oldest_is_offered()
    {
        _drive.Proton.AnswerWith = request => request.RequestUri!.AbsolutePath is "/drive/entitlements" or "/drive/me/settings"
            ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"Code\":1000}", System.Text.Encoding.UTF8, "application/json") }
            : null;
        var (service, local, remote, folderId) = await SyncedWithHistoryAsync(("a.txt", "a then"));
        await using var _ = service;
        Assert.Null(await service.VersionLimitsAsync(Ct));

        var moment = await RestoreSteps.MomentAllSeenAsync(_drive, service, folderId);
        var nothing = await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.Text.Contains("there is nothing to put back", StringComparison.Ordinal));
        Assert.True(nothing.NothingToPutBack);
        await SaveVersionsAsync(service, remote, local, "a.txt", "a since");
        var looked = await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.Text.Contains("1 file given back", StringComparison.Ordinal));
        Assert.Contains("Proton did not say how long it keeps old versions for your account", looked.Text, StringComparison.Ordinal);
        Assert.Equal((0, 1, false), (looked.VersionsGone, looked.VersionsUnforeseen, looked.NothingToPutBack));
    }

    [Fact]
    public async Task A_moment_that_would_send_most_of_the_folder_to_the_trash_is_said_plainly_first()
    {
        var (service, local, remote, folderId) = await SyncedWithHistoryAsync(("kept.txt", "there then"));
        await using var _ = service;
        var moment = await RestoreSteps.MomentAllSeenAsync(_drive, service, folderId);
        foreach (var name in (string[])["1.txt", "2.txt", "3.txt"])
        {
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, name), "made since");
        }

        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == 4 && service.GetState().Status == OverallStatus.UpToDate, "synced");
        var looked = await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.Text.Contains("3 items made since", StringComparison.Ordinal));
        Assert.StartsWith("Look carefully: this moves 3 of the 4 items in the folder now to the Drive's trash.", looked.Text, StringComparison.Ordinal);
        Assert.Contains("the folder held 1 item, as far as the Drive history knows", looked.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_accounts_version_limits_are_its_own_setting_within_what_its_plan_allows()
    {
        await using var service = await _drive.StartServiceAsync();
        var drive = _drive.Proton.Drive;
        (drive.MaxRevisionDays, drive.MaxRevisionCount, drive.RevisionRetentionDays, drive.DefaultRevisionRetentionDays) = (3650, 50, 30, 7);
        Assert.Equal(new VersionLimitsInfo(30, 50), await service.VersionLimitsAsync(Ct));
    }

    [Theory]
    [InlineData(2, null, 3, null, true)] // Three newer versions seen, two old ones kept at most besides the current.
    [InlineData(2, null, 2, null, false)]
    [InlineData(1, null, 0, 40, false)] // No newer version seen: nothing known of it.
    [InlineData(null, 30, 1, 40, true)] // Replaced 40 days ago, kept 30.
    [InlineData(null, 30, 1, 20, false)]
    [InlineData(null, 0, 1, 1, true)] // None kept.
    public void A_version_is_said_likely_gone_only_where_the_history_and_the_limits_show_it(int? maxVersions, int? days, int newer, int? replacedDaysAgo, bool gone)
    {
        var now = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        var seen = new List<(string, DateTime)> { ("v0", now.AddDays(-100)) };
        for (var i = 1; i <= newer; i++)
        {
            seen.Add(($"v{i}", replacedDaysAgo is { } ago && i == 1 ? now.AddDays(-ago) : now.AddDays(-1)));
        }

        Assert.Equal(gone, RestorePlanner.LikelyGone(View(now, seen), "f", "v0", new VersionLimits(days, maxVersions), now));
    }

    [Fact]
    public void A_version_the_history_never_saw_or_with_no_limits_from_Proton_is_not_said_gone()
    {
        var now = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        var view = View(now, [("v0", now.AddDays(-100)), ("v1", now.AddDays(-90)), ("v2", now.AddDays(-80))]);
        Assert.False(RestorePlanner.LikelyGone(view, "f", "never seen", new VersionLimits(7, 1), now));
        Assert.False(RestorePlanner.LikelyGone(view, "f", "v0", null, now));
        Assert.True(RestorePlanner.LikelyGone(view, "f", "v0", new VersionLimits(7, 1), now));
    }

    /// <summary>
    /// Review of beta.2, P2: a version kept that is noted as holding what the one from then held (an earlier put-back's
    /// copy) is as good as it: not said likely gone, and put back as the version from then, not passed over for the
    /// oldest kept.
    /// </summary>
    [Fact]
    public void A_kept_copy_of_the_version_from_then_is_taken_for_it()
    {
        var now = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        var seen = new List<(string, DateTime)> { ("then", now.AddDays(-10)), ("v1", now.AddDays(-9)), ("copy", now.AddDays(-8)), ("v3", now.AddDays(-7)) };
        var view = View(now, seen, new Dictionary<string, string> { ["copy"] = "then" });
        Assert.False(RestorePlanner.LikelyGone(view, "f", "then", new VersionLimits(null, 2), now));
        Assert.True(RestorePlanner.LikelyGone(view, "f", "then", new VersionLimits(null, 0), now));

        var kept = Versions(now, ("v3", -7, true), ("copy", -8, false), ("v1", -9, false));
        Assert.Equal(new ChosenVersion(VersionChoice.Then, "copy", now.AddDays(-8)), RestorePlanner.ChooseVersion(view, "f", "then", "v3", kept, oldestIfGone: true));
        Assert.Equal(VersionChoice.Then, RestorePlanner.ChooseVersion(view, "f", "then", "v3", kept, oldestIfGone: false).Choice);
    }

    /// <summary>
    /// Review of beta.2, P1: a file whose version from then is gone, that already holds the oldest kept version's content
    /// or an older one (put back before), is left as it is; otherwise it gets the oldest kept, by the Drive's times.
    /// With no time for some kept version, which is oldest cannot be told, and nothing is chosen (the first listed was).
    /// A file with another version than when the Drive was read is left as it is (P3).
    /// </summary>
    [Fact]
    public void Which_version_is_put_back_where_the_one_from_then_is_gone()
    {
        var now = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        var kept = Versions(now, ("current", -1, true), ("newer", -3, false), ("oldest", -5, false));
        var plain = View(now, [], null);
        Assert.Equal(new ChosenVersion(VersionChoice.Oldest, "oldest", now.AddDays(-5)), RestorePlanner.ChooseVersion(plain, "f", "then", "current", kept, oldestIfGone: true));
        Assert.Equal(VersionChoice.Gone, RestorePlanner.ChooseVersion(plain, "f", "then", "current", kept, oldestIfGone: false).Choice);
        Assert.Equal(VersionChoice.Changed, RestorePlanner.ChooseVersion(plain, "f", "then", "saved before", kept, oldestIfGone: true).Choice);
        Assert.Equal(VersionChoice.NoneOlder, RestorePlanner.ChooseVersion(plain, "f", "then", "current", Versions(now, ("current", -1, true)), oldestIfGone: true).Choice);

        // Already the oldest kept's content, or an older one's since pushed out.
        Assert.Equal(new ChosenVersion(VersionChoice.HasOldest, "oldest", now.AddDays(-5)), RestorePlanner.ChooseVersion(View(now, [], new Dictionary<string, string> { ["current"] = "oldest" }), "f", "then", "current", kept, oldestIfGone: true));
        Assert.Equal(VersionChoice.HasOlder, RestorePlanner.ChooseVersion(View(now, [], new Dictionary<string, string> { ["current"] = "pushed out" }), "f", "then", "current", kept, oldestIfGone: true).Choice);
        Assert.Equal(VersionChoice.Oldest, RestorePlanner.ChooseVersion(View(now, [], new Dictionary<string, string> { ["current"] = "newer" }), "f", "then", "current", kept, oldestIfGone: true).Choice);

        // None of those listed marked as the one the file has (left out by the server, or past the most listed): not
        // "saved since", which is not known, and nothing chosen: any of them may be the one it has.
        var unmarked = Versions(now, ("newer", -3, false), ("oldest", -5, false));
        Assert.Equal(VersionChoice.CurrentNotListed, RestorePlanner.ChooseVersion(plain, "f", "then", "current", unmarked, oldestIfGone: true).Choice);
        Assert.Equal(VersionChoice.CurrentNotListed, RestorePlanner.ChooseVersion(plain, "f", "then", null, unmarked, oldestIfGone: true).Choice);
        Assert.Equal(VersionChoice.CurrentNotListed, RestorePlanner.ChooseVersion(plain, "f", "oldest", "current", unmarked, oldestIfGone: false).Choice);

        // Without the user's word for the oldest: left as it is; and where it has the oldest already, or an older one,
        // that is said, not that its version is gone and it could not be put back.
        Assert.Equal(VersionChoice.HasOldest, RestorePlanner.ChooseVersion(View(now, [], new Dictionary<string, string> { ["current"] = "oldest" }), "f", "then", "current", kept, oldestIfGone: false).Choice);
        Assert.Equal(VersionChoice.HasOlder, RestorePlanner.ChooseVersion(View(now, [], new Dictionary<string, string> { ["current"] = "pushed out" }), "f", "then", "current", kept, oldestIfGone: false).Choice);
        Assert.Equal(VersionChoice.Gone, RestorePlanner.ChooseVersion(View(now, [], new Dictionary<string, string> { ["current"] = "newer" }), "f", "then", "current", kept, oldestIfGone: false).Choice);
        Assert.Equal(VersionChoice.Gone, RestorePlanner.ChooseVersion(plain, "f", "then", "current", Versions(now, ("current", -1, true)), oldestIfGone: false).Choice);

        // No time given for one: refused, not the first listed.
        var untimed = new List<DriveVersion>(kept) { new("untimed", null, 1, false) };
        Assert.Equal(VersionChoice.NoTimes, RestorePlanner.ChooseVersion(plain, "f", "then", "current", untimed, oldestIfGone: true).Choice);
    }

    /// <summary>
    /// Review of beta.3: which kept version is "the oldest" goes by what each holds. A copy put back before, of a version
    /// since pushed out, holds older content than any version a save made that is still kept, though it is newer by its
    /// date; and what the file already has is measured against that.
    /// </summary>
    [Fact]
    public void The_oldest_kept_is_the_one_holding_the_oldest_content_not_the_one_made_first()
    {
        var now = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);

        // "copy" was put back three days ago from "pushed out"; the file was saved since ("current").
        var kept = Versions(now, ("current", -1, true), ("copy", -3, false), ("newer", -5, false), ("older", -7, false));
        var view = View(now, [("pushed out", now.AddDays(-20))], new Dictionary<string, string> { ["copy"] = "pushed out" });
        Assert.Equal(new ChosenVersion(VersionChoice.Oldest, "copy", now.AddDays(-3), Copy: true), RestorePlanner.ChooseVersion(view, "f", "then", "current", kept, oldestIfGone: true));

        // The same where the history never saw the version it was put back from.
        Assert.Equal("copy", RestorePlanner.ChooseVersion(View(now, [], new Dictionary<string, string> { ["copy"] = "pushed out" }), "f", "then", "current", kept, oldestIfGone: true).RevisionId);

        // The file has that content already: as another copy of the same version, or as a copy of the copy.
        var sibling = View(now, [], new Dictionary<string, string> { ["copy"] = "pushed out", ["current"] = "pushed out" });
        Assert.Equal(new ChosenVersion(VersionChoice.HasOldest, "copy", now.AddDays(-3), Copy: true), RestorePlanner.ChooseVersion(sibling, "f", "then", "current", kept, oldestIfGone: true));
        var copyOfCopy = View(now, [], new Dictionary<string, string> { ["copy"] = "pushed out", ["current"] = "copy" });
        Assert.Equal(VersionChoice.HasOldest, RestorePlanner.ChooseVersion(copyOfCopy, "f", "then", "current", kept, oldestIfGone: true).Choice);

        // Two copies kept, of two versions since pushed out: the one of the earlier content, by when the history saw each.
        var two = Versions(now, ("current", -1, true), ("copy of later", -4, false), ("copy of earlier", -3, false), ("older", -7, false));
        var both = new Dictionary<string, string> { ["copy of later"] = "later", ["copy of earlier"] = "earlier" };
        var seen = new List<(string, DateTime)> { ("earlier", now.AddDays(-30)), ("later", now.AddDays(-20)) };
        Assert.Equal("copy of earlier", RestorePlanner.ChooseVersion(View(now, seen, both), "f", "then", "current", two, oldestIfGone: true).RevisionId);

        // The file holds the later of those (put back for another moment): given the earlier, not left as "older already".
        var hasLater = new Dictionary<string, string>(both) { ["current"] = "later" };
        Assert.Equal(new ChosenVersion(VersionChoice.Oldest, "copy of earlier", now.AddDays(-3), Copy: true), RestorePlanner.ChooseVersion(View(now, seen, hasLater), "f", "then", "current", two, oldestIfGone: true));

        // It holds one older than both: left as it is.
        var hasOlder = new Dictionary<string, string>(both) { ["current"] = "older still" };
        Assert.Equal(VersionChoice.HasOlder, RestorePlanner.ChooseVersion(View(now, [.. seen, ("older still", now.AddDays(-40))], hasOlder), "f", "then", "current", two, oldestIfGone: true).Choice);

        // A copy of a version still kept holds what that one holds: no older than it.
        var ofKept = View(now, [], new Dictionary<string, string> { ["copy"] = "newer" });
        Assert.Equal(new ChosenVersion(VersionChoice.Oldest, "older", now.AddDays(-7)), RestorePlanner.ChooseVersion(ofKept, "f", "then", "current", kept, oldestIfGone: true));
    }

    /// <summary>
    /// Review of beta.3: two copies put back from one version hold the same, though neither was put back from the other
    /// (a third copy went up for it); and a copy of a copy holds what the first held.
    /// </summary>
    [Fact]
    public void Two_copies_of_one_version_hold_the_same()
    {
        var now = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        var view = View(now, [], new Dictionary<string, string> { ["a"] = "origin", ["b"] = "origin", ["c"] = "b", ["x"] = "other" });
        Assert.True(view.IsSameVersion("a", "b"));
        Assert.True(view.IsSameVersion("b", "a"));
        Assert.True(view.IsSameVersion("c", "a"));
        Assert.True(view.IsSameVersion("origin", "c"));
        Assert.True(view.IsSameVersion("c", "origin"));
        Assert.False(view.IsSameVersion("a", "x"));
        Assert.False(view.IsSameVersion("a", "other"));
        Assert.False(view.IsSameVersion(null, "a"));
        Assert.Equal("origin", view.OriginOf("c"));
        Assert.Equal("unknown", view.OriginOf("unknown"));

        // The version from then was itself a copy; a second copy of the same is kept: taken for it.
        var kept = Versions(now, ("current", -1, true), ("b", -3, false), ("newer", -5, false));
        Assert.Equal(new ChosenVersion(VersionChoice.Then, "b", now.AddDays(-3)), RestorePlanner.ChooseVersion(view, "f", "a", "current", kept, oldestIfGone: false));
    }

    /// <summary>
    /// Review of beta.3: which version an upload made is the server's answer. One that was there before the upload is
    /// not noted as holding what the version put back held: a later look would put its content back as that.
    /// </summary>
    [Fact]
    public void A_version_there_before_the_upload_is_not_noted_as_the_one_it_made()
    {
        var now = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        var kept = Versions(now, ("current", -1, true), ("newer", -3, false), ("oldest", -5, false));
        var view = View(now, [("seen once", now.AddDays(-30))], new Dictionary<string, string> { ["a copy"] = "gone" });
        Assert.True(RestorePlanner.MayBeNoted(view, "f", "made now", "oldest", "current", kept));
        Assert.True(RestorePlanner.MayBeNoted(view, "f", "made now", "oldest", null, null));

        // The version put back over, the one put back, another listed, one the history saw, one already noted as a copy.
        Assert.False(RestorePlanner.MayBeNoted(view, "f", "current", "oldest", "current", kept));
        Assert.False(RestorePlanner.MayBeNoted(view, "f", "oldest", "oldest", "current", kept));
        Assert.False(RestorePlanner.MayBeNoted(view, "f", "newer", "oldest", "current", kept));
        Assert.False(RestorePlanner.MayBeNoted(view, "f", "seen once", "oldest", "current", kept));
        Assert.False(RestorePlanner.MayBeNoted(view, "f", "a copy", "oldest", "current", kept));
        Assert.False(RestorePlanner.MayBeNoted(view, "f", string.Empty, "oldest", "current", kept));
    }

    /// <summary>
    /// Review of beta.3: the look says of a file whose version from then is likely gone that it is left as it is, where
    /// what it has now was put back before from a version that is gone by Proton's limits too.
    /// </summary>
    [Fact]
    public void A_file_that_has_a_copy_of_a_version_since_gone_is_foreseen_left_as_it_is()
    {
        var now = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        var seen = new List<(string, DateTime)> { ("then", now.AddDays(-10)), ("v1", now.AddDays(-9)), ("v2", now.AddDays(-8)), ("copy of v1", now.AddDays(-7)), ("copy of v2", now.AddDays(-6)) };
        var view = View(now, seen, new Dictionary<string, string> { ["copy of v1"] = "v1", ["copy of v2"] = "v2" });

        // With one old version kept, "v1" (three newer seen) and "v2" (two newer) are gone; with two kept, "v2" is not.
        Assert.True(RestorePlanner.LikelyHasOlder(view, "f", "copy of v1", new VersionLimits(null, 1), now));
        Assert.True(RestorePlanner.LikelyHasOlder(view, "f", "copy of v2", new VersionLimits(null, 1), now));
        Assert.False(RestorePlanner.LikelyHasOlder(view, "f", "copy of v2", new VersionLimits(null, 2), now));

        // Not a copy; no limits said; no version now.
        Assert.False(RestorePlanner.LikelyHasOlder(view, "f", "v2", new VersionLimits(null, 1), now));
        Assert.False(RestorePlanner.LikelyHasOlder(view, "f", "copy of v1", null, now));
        Assert.False(RestorePlanner.LikelyHasOlder(view, "f", null, new VersionLimits(null, 1), now));
    }

    private static List<DriveVersion> Versions(DateTime now, params (string Id, int Days, bool Current)[] versions) =>
        [.. versions.Select(v => new DriveVersion(v.Id, now.AddDays(v.Days), 1, v.Current))];

    private static JournalView View(DateTime now, List<(string, DateTime)> seen, IReadOnlyDictionary<string, string>? same = null) =>
        new(now, now.AddDays(-200), new Dictionary<string, JournalNode>(), new HashSet<string>(), new Dictionary<string, (DateTime, string?)>(), [], same,
            new Dictionary<string, IReadOnlyList<(string, DateTime)>> { ["f"] = seen });
}
