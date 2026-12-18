// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A folder above a sync folder's Drive folder moved to the Drive's trash (security review of 18 December). Only the
/// Drive folder itself was refused on the Drive page and told apart when trashed elsewhere: with one above it in the
/// trash, sync went on saying "Up to date" while what it sent up went into the trash, where it could later be deleted
/// for good with the folder, however new. Now the Drive page refuses it, and a folder whose Drive folder is in the
/// trash, by itself or below another, stops and says so, at a start or while it runs, until it is restored.
/// </summary>
public sealed class TrashedAboveTests : IDisposable
{
    // Asked as often as the test can wait for: this harness's own setting, the product asks every ten minutes.
    private readonly ProtonDriveHarness _drive = new() { Options = options => options with { DriveFolderAboveLookEvery = TimeSpan.FromMilliseconds(500) } };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_folder_above_a_sync_folders_Drive_folder_trashed_stops_it_until_restored(bool whileStopped)
    {
        var service = await _drive.StartServiceAsync();
        var outer = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Outer", Ct);
        var remote = await service.CreateDriveFolderAsync(outer, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "paper.txt"), "paper");
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == 1 && service.GetState().Status == OverallStatus.UpToDate, "the file up");

        // Not from the Drive page here: the folder above holds what is synced on this computer.
        var refused = await Assert.ThrowsAsync<ServiceException>(() => service.TrashDriveItemAsync(outer, Ct));
        Assert.Contains("holds the folder synced with", refused.Message, StringComparison.Ordinal);
        Assert.Equal(FakeDrive.LinkState.Active, _drive.Proton.Drive.Find(outer)!.State);

        // From Proton's web app, then; with DA Drive running, or while it is not.
        await using var web = await _drive.SignInAsync();
        if (whileStopped)
        {
            await service.DisposeAsync();
        }

        await web.Browser.TrashAsync(outer, Ct);
        if (whileStopped)
        {
            service = await _drive.StartServiceAsync(signIn: false);
        }

        await using var _ = service;
        await _drive.WaitUntilAsync(
            () => service.GetState().Folders.Single().Problem?.Contains("a folder above it was moved to the Drive's trash", StringComparison.Ordinal) == true,
            () => "the folder saying its Drive folder is gone: " + service.GetState().Folders.Single().Problem);
        Assert.Equal(FolderStatus.Missing, service.GetState().Folders.Single().Status);

        // A file made meanwhile stays here, and does not go up into the trash.
        await File.WriteAllTextAsync(Path.Combine(local, "made meanwhile.txt"), "made meanwhile", Ct);
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        Assert.Single(_drive.Proton.Drive.ChildrenOf(remote));
        Assert.Equal(2, Directory.GetFiles(local).Length);

        // Restored: it syncs again by itself, with what was made meanwhile.
        _drive.Proton.Drive.Find(outer)!.State = FakeDrive.LinkState.Active;
        await _drive.WaitUntilAsync(
            async () => service.GetState().Folders.Single() is { Problem: null } && (await service.ListDriveAsync(remote, Ct)).Count == 2,
            "the folder syncing again once the folder above is back");
        Assert.Empty(_drive.Proton.Unexpected);
    }
}
