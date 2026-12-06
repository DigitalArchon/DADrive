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
}
