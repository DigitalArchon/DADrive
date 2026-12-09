// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Core.Restore;
using DADrive.Ipc;
using DADrive.Sync.Journal;

namespace DADrive.Core.Tests;

/// <summary>
/// Putting a folder back to a moment whose versions Proton may no longer keep: the look says ahead which files' version
/// from then is likely gone, by the account's limits and the versions the Drive history saw since, and on the user's
/// word those files get the oldest version Proton still keeps. A moment that would empty most of the folder is said
/// plainly first.
/// </summary>
public sealed class RestoreVersionTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    private async Task<(DADriveService Service, string Local, string Remote, int FolderId)> SyncedWithHistoryAsync(params (string Name, string Content)[] files)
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

    [Fact]
    public async Task A_version_from_then_Proton_keeps_no_more_is_said_ahead_and_given_the_oldest_kept_only_on_the_users_word()
    {
        _drive.Proton.Drive.MaxRevisionCount = 1;
        var (service, local, remote, folderId) = await SyncedWithHistoryAsync(("a.txt", "first"));
        await using var _ = service;
        var moment = await RestoreSteps.MomentAllSeenAsync(_drive, service, folderId);
        var copy = Path.Combine(local, "a.txt");
        var file = _drive.Proton.Drive.Find((await service.ListDriveAsync(remote, Ct)).Single().Id)!;
        foreach (var content in (string[])["second", "third"])
        {
            var versions = file.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft);
            await ProtonDriveHarness.WriteOldAsync(copy, content);
            await _drive.WaitUntilAsync(() => file.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft) > versions && service.GetState().Status == OverallStatus.UpToDate, "the new version uploaded");
            await _drive.WaitUntilAsync(async () => await service.HistoryHasArrivedAsync(file.Id, Ct), "the history to know the file");
        }

        // Proton keeps one old version of a file besides its current one: the first, the one from then, is gone.
        file.Revisions.Remove(file.Revisions.First(r => r.State == FakeDrive.RevisionState.Obsolete));

        // Said ahead, from the history and the account's limits, without asking for each file's versions.
        var looked = await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.VersionsGone == 1);
        Assert.Contains("For 1 file, the version from then is likely no longer kept by Proton (for your account, it keeps old versions for 3,650 days, at most 1 old version of a file)", looked.Text, StringComparison.Ordinal);
        Assert.Contains("Version from then likely gone: a.txt", looked.Details);

        // Without the user's word, the file is left as it is.
        service.StartRestore(folderId);
        var failed = await RestoreSteps.RestoreReachesAsync(_drive, service, "failed");
        Assert.Contains("a.txt: the version it had then is no longer kept by the Drive", failed.Details);
        Assert.Equal("third", await File.ReadAllTextAsync(copy, Ct));

        // With it, the oldest version Proton keeps.
        await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.VersionsGone == 1);
        service.StartRestore(folderId, oldestIfGone: true);
        var done = await RestoreSteps.RestoreReachesAsync(_drive, service, "done");
        Assert.Contains("1 file given the oldest version Proton still keeps, as the one from then is gone", done.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("given back the version from then", done.Text, StringComparison.Ordinal);
        await _drive.WaitUntilAsync(async () => await File.ReadAllTextAsync(copy, Ct) == "second", "the oldest kept version here");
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

    private static JournalView View(DateTime now, List<(string, DateTime)> seen) =>
        new(now, now.AddDays(-200), new Dictionary<string, JournalNode>(), new HashSet<string>(), new Dictionary<string, (DateTime, string?)>(), [], null,
            new Dictionary<string, IReadOnlyList<(string, DateTime)>> { ["f"] = seen });
}
