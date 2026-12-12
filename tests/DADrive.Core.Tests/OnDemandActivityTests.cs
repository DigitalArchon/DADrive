// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.OnDemand;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// What the Overview says of a file a folder with files on demand shows from the Drive. Tried on CachyOS, it said
/// "Downloaded, new here · 20 MB" of every file of such a folder, none of which had been downloaded: the engine makes
/// each as a placeholder, and reports that as a download. Through the whole service and the real mount; skipped where
/// FUSE cannot be mounted by a user.
/// </summary>
public sealed class OnDemandActivityTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static bool CanMount => File.Exists("/dev/fuse") && MountTable.FindFuse3() is not null && File.Exists(Path.Combine(AppContext.BaseDirectory, "dadrive-mount"));

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task A_file_shown_from_the_Drive_is_said_to_be_shown_not_downloaded_and_one_synced_whole_is_downloaded()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        await using var service = await _drive.StartServiceAsync();
        var onDemand = await service.CreateDriveFolderAsync(service.DriveRoot()!, "On demand", Ct);
        var whole = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Whole", Ct);
        var sources = Directory.CreateDirectory(_drive.Folder.Combine("sources")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(sources, "shown.txt"), "shown, not downloaded");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(sources, "synced.txt"), "synced whole");
        service.StartUpload(Path.Combine(sources, "shown.txt"), onDemand);
        service.StartUpload(Path.Combine(sources, "synced.txt"), whole);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Count(t => t.Status == ActivityStatus.Done) == 2, "the uploads");

        var shownAt = _drive.Folder.Combine("Drive");
        var added = await service.AddOnDemandFolderAsync(shownAt, onDemand, "On demand", Ct);
        var plain = await service.AddFolderAsync(Directory.CreateDirectory(_drive.Folder.Combine("Whole here")).FullName, whole, "Whole", Ct);
        await _drive.WaitUntilAsync(
            () => service.GetState().Activity is var activity
                && activity.Any(a => a.FolderId == added.Id && a.Name == "shown.txt" && a.Status == ActivityStatus.Done)
                && activity.Any(a => a.FolderId == plain.Id && a.Name == "synced.txt" && a.Status == ActivityStatus.Done),
            "both files brought down");

        var shown = service.GetState().Activity.First(a => a.FolderId == added.Id && a.Name == "shown.txt" && a.Status == ActivityStatus.Done);
        Assert.Equal((TransferDirection.Download, true), (shown.Direction, shown.ShownOnly));
        var synced = service.GetState().Activity.First(a => a.FolderId == plain.Id && a.Name == "synced.txt" && a.Status == ActivityStatus.Done);
        Assert.Equal((TransferDirection.Download, false), (synced.Direction, synced.ShownOnly));

        // Opened on the mount: fetched, and whatever is said of that fetch is not "shown only".
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single(f => f.Id == added.Id).OnDemand?.Mount == MountState.Mounted, "mounted");
        Assert.Equal("shown, not downloaded", await File.ReadAllTextAsync(Path.Combine(shownAt, "shown.txt"), Ct));
        Assert.DoesNotContain(service.GetState().Activity, a => a.FolderId == added.Id && a.ShownOnly && a.Status != ActivityStatus.Done);
    }
}
