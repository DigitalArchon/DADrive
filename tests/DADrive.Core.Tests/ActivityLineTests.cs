// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// What the activity list is told of a file sent up: whether it is new on the Drive or a new version of one there (the
/// owner, 2026-12-06: "Uploaded" alone was not useful).
/// </summary>
public sealed class ActivityLineTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task A_file_sent_up_is_said_to_be_new_and_its_edit_a_new_version()
    {
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Work", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Work")).FullName;
        await service.AddFolderAsync(local, remote, "Work", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        var report = Path.Combine(local, "report.txt");
        await ProtonDriveHarness.WriteOldAsync(report, "the first version");
        await _drive.WaitUntilAsync(
            () => service.GetState().Activity.Any(a => a.Name == "report.txt" && a is { Direction: TransferDirection.Upload, Status: ActivityStatus.Done }),
            "the new file up");
        Assert.False(service.GetState().Activity.Single(a => a.Name == "report.txt" && a.Direction == TransferDirection.Upload).NewVersion);

        await ProtonDriveHarness.WriteOldAsync(report, "the second version, longer");
        await _drive.WaitUntilAsync(
            () => service.GetState().Activity.Any(a => a.Name == "report.txt" && a is { Direction: TransferDirection.Upload, Status: ActivityStatus.Done, NewVersion: true }),
            "the edit up, as a new version");
    }

    /// <summary>
    /// Live, 2026-12-07: in a first sync of hundreds of files, the lines of downloads waiting their turn pushed every line of
    /// work done out of the list, and were themselves taken away once the folder was up to date: nothing was left to show.
    /// Lines of work on its way are kept apart, under a limit of their own, and push out none of work done.
    /// </summary>
    [Fact]
    public void Lines_of_work_waiting_its_turn_push_out_no_line_of_work_done()
    {
        var activity = new LinkedList<ActivityInfo>();
        ActivityInfo Line(string name, ActivityStatus status) =>
            new(1, name, "Camera Uploads", TransferDirection.Download, status, status == ActivityStatus.Done ? 1 : 0, 1000, null, DateTime.UtcNow);

        for (var i = 0; i < 250; i++)
        {
            activity.AddFirst(Line($"done {i}", ActivityStatus.Done));
            DADriveService.TrimActivity(activity, 300, 100);
        }

        for (var i = 0; i < 1000; i++)
        {
            activity.AddFirst(Line($"queued {i}", i % 2 == 0 ? ActivityStatus.Waiting : ActivityStatus.InProgress));
            DADriveService.TrimActivity(activity, 300, 100);
        }

        Assert.Equal(250, activity.Count(a => a.Status == ActivityStatus.Done));
        Assert.Equal(100, activity.Count(a => a.Status is ActivityStatus.Waiting or ActivityStatus.InProgress));

        // The newest of those on their way are the ones kept.
        Assert.Contains(activity, a => a.Name == "queued 999");
        Assert.DoesNotContain(activity, a => a.Name == "queued 899");

        // And finished work is kept to its own limit, the oldest going first.
        for (var i = 0; i < 100; i++)
        {
            activity.AddFirst(Line($"later {i}", ActivityStatus.Done));
            DADriveService.TrimActivity(activity, 300, 100);
        }

        Assert.Equal(300, activity.Count(a => a.Status == ActivityStatus.Done));
        Assert.DoesNotContain(activity, a => a.Name == "done 49");
        Assert.Contains(activity, a => a.Name == "done 50");
    }
}
