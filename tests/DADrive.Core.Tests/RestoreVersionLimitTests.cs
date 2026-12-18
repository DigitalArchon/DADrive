// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Restoring a version on the Drive page makes a new one, and Proton keeps only so many: at its limit the oldest goes
/// for good. Restored again and again, by any program running as you, versions emptied a file's history, with nothing
/// to wait out where deleting for good waits three days (security review of 18 December). The version the file has now
/// is not restored (only another copy of it), and a file at its limit has its versions restored three times an hour
/// at most.
/// </summary>
public sealed class RestoreVersionLimitTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    /// <summary>A file on the Drive with three versions, made one after another; its ID.</summary>
    private async Task<string> FileWithVersionsAsync(DADriveService service)
    {
        var folder = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Papers", Ct);
        await using var web = await _drive.SignInAsync();
        var source = Path.Combine(Directory.CreateDirectory(_drive.Folder.Combine("sources")).FullName, "report.txt");
        await File.WriteAllTextAsync(source, "first", Ct);
        await web.Browser.UploadAsync(source, folder, null, Ct);
        var id = Assert.Single(await web.Browser.ListAsync(folder, Ct)).Id;
        foreach (var text in new[] { "second", "third" })
        {
            await File.WriteAllTextAsync(source, text, Ct);
            await web.Browser.UploadNewVersionAsync(id, source, null, Ct);
        }

        return id;
    }

    private async Task<TransferInfo> RestoredAsync(DADriveService service, string id, string versionId)
    {
        var transfer = service.StartRestoreVersion(id, versionId, "report.txt");
        await _drive.WaitUntilAsync(
            () => service.GetState().Transfers.Any(t => t.Id == transfer && t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting)),
            "the restore done or refused");

        return service.GetState().Transfers.Single(t => t.Id == transfer);
    }

    private async Task<string> OldestAsync(DADriveService service, string id) => (await service.ListDriveVersionsAsync(id, Ct)).Versions[^1].Id;

    [Fact]
    public async Task The_current_version_is_not_restored_and_a_file_at_its_limit_three_times_an_hour_at_most()
    {
        _drive.Proton.Drive.MaxRevisionCount = 2;
        await using var service = await _drive.StartServiceAsync();
        var id = await FileWithVersionsAsync(service);
        var revisions = _drive.Proton.Drive.Find(id)!.Revisions;

        // The version the file has now: only another copy of it, pushing the oldest out.
        var current = (await service.ListDriveVersionsAsync(id, Ct)).Versions[0];
        Assert.True(current.Current);
        var refused = await RestoredAsync(service, id, current.Id);
        Assert.Equal(ActivityStatus.Failed, refused.Status);
        Assert.Contains("That is the file's version now", refused.Error, StringComparison.Ordinal);
        Assert.Equal(3, revisions.Count(r => r.State != FakeDrive.RevisionState.Draft));

        // At its limit (two old versions kept), each restore pushes the oldest out: three go.
        for (var i = 0; i < 3; i++)
        {
            var done = await RestoredAsync(service, id, await OldestAsync(service, id));
            Assert.True(done.Status == ActivityStatus.Done, done.Error);
        }

        // The fourth within the hour is refused, and nothing changes on the Drive.
        var made = revisions.Count;
        var fourth = await RestoredAsync(service, id, await OldestAsync(service, id));
        Assert.Equal(ActivityStatus.Failed, fourth.Status);
        Assert.Contains("restored 3 times in the last hour", fourth.Error, StringComparison.Ordinal);
        Assert.Equal(made, revisions.Count);
    }

    [Fact]
    public async Task A_file_below_its_limit_has_its_versions_restored_as_often_as_wanted()
    {
        await using var service = await _drive.StartServiceAsync();
        var id = await FileWithVersionsAsync(service);

        for (var i = 0; i < 4; i++)
        {
            var done = await RestoredAsync(service, id, await OldestAsync(service, id));
            Assert.True(done.Status == ActivityStatus.Done, done.Error);
        }

        Assert.Equal(7, (await service.ListDriveVersionsAsync(id, Ct)).Versions.Count);
    }
}
