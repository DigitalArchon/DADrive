// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Two sync folders whose Drive folders became one inside the other, by a move on the web or by another computer
/// (sync-failure review of 6 December, item 9). Both synced the same Drive items: a full second copy came down into the
/// outer one, and a removal of either copy removed the other. Now both stop and say why, and sync again once apart.
/// </summary>
public sealed class OverlappingSyncFoldersTests : IDisposable
{
    private const string Said = "would then sync the same files";

    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    private sealed record Pair(string Work, string Photos, string WorkHere, string PhotosHere);

    private async Task<Pair> TwoSyncFoldersAsync(DADriveService service)
    {
        var work = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Work", Ct);
        var photos = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Photos", Ct);
        var workHere = Directory.CreateDirectory(_drive.Folder.Combine("Work here")).FullName;
        var photosHere = Directory.CreateDirectory(_drive.Folder.Combine("Photos here")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(workHere, "w.txt"), "work");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(photosHere, "p1.jpg"), "photo");
        await service.AddFolderAsync(workHere, work, "Work", Ct);
        await service.AddFolderAsync(photosHere, photos, "Photos", Ct);
        await _drive.WaitUntilAsync(
            async () => service.GetState().Status == OverallStatus.UpToDate && (await service.ListDriveAsync(photos, Ct)).Any(i => i.Name == "p1.jpg"),
            "both synced");

        return new Pair(work, photos, workHere, photosHere);
    }

    private static FolderInfo FolderAt(DADriveService service, string localPath) => service.GetState().Folders.Single(f => f.LocalPath == localPath);

    private Task BothHeldAsync(DADriveService service, Pair pair) => _drive.WaitUntilAsync(
        () => service.GetState().Folders.All(f => f.Problem?.Contains(Said, StringComparison.Ordinal) == true),
        () => "both folders saying why: " + System.Text.Json.JsonSerializer.Serialize(service.GetState().Folders));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sync_folders_Drive_folder_moved_into_anothers_stops_both_until_it_is_moved_back(bool restartedMeanwhile)
    {
        var service = await _drive.StartServiceAsync();
        try
        {
            var pair = await TwoSyncFoldersAsync(service);
            await using var web = await _drive.SignInAsync();
            await web.Browser.MoveAsync(pair.Photos, pair.Work, Ct);

            // Both stop and say why, and nothing of the moved folder comes down into the other.
            await BothHeldAsync(service, pair);
            Assert.Contains("now holds the one that " + pair.PhotosHere, FolderAt(service, pair.WorkHere).Problem, StringComparison.Ordinal);
            Assert.Contains("was moved into the one that " + pair.WorkHere, FolderAt(service, pair.PhotosHere).Problem, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(pair.WorkHere, "Photos", "p1.jpg")));

            if (restartedMeanwhile)
            {
                // Found again at the next start, as it would be had the move been made while DA Drive was not running.
                await service.DisposeAsync();
                service = await _drive.StartServiceAsync(signIn: false);
                await BothHeldAsync(service, pair);
            }

            // Changed here meanwhile: nothing goes up while they are held.
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(pair.PhotosHere, "p2.jpg"), "photo 2");

            // Moved back on the web: both sync again by themselves.
            await web.Browser.MoveAsync(pair.Photos, service.DriveRoot()!, Ct);
            await _drive.WaitUntilAsync(
                async () => service.GetState() is { Status: OverallStatus.UpToDate } state && state.Folders.All(f => f.Problem is null)
                    && (await service.ListDriveAsync(pair.Photos, Ct)).Any(i => i.Name == "p2.jpg"),
                () => "both syncing again: " + System.Text.Json.JsonSerializer.Serialize(service.GetState().Folders));
            Assert.False(File.Exists(Path.Combine(pair.WorkHere, "Photos", "p1.jpg")));
            Assert.Equal(["p1.jpg", "p2.jpg"], Directory.GetFiles(pair.PhotosHere).Select(Path.GetFileName).Order());
            Assert.Empty(_drive.Proton.Unexpected);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Fact]
    public async Task Taking_one_of_the_two_off_the_list_lets_the_other_sync_what_is_in_its_Drive_folder_now()
    {
        await using var service = await _drive.StartServiceAsync();
        var pair = await TwoSyncFoldersAsync(service);
        await using var web = await _drive.SignInAsync();
        await web.Browser.MoveAsync(pair.Photos, pair.Work, Ct);
        await BothHeldAsync(service, pair);

        await service.RemoveFolderAsync(FolderAt(service, pair.PhotosHere).Id, Ct);
        await _drive.WaitUntilAsync(
            () => File.Exists(Path.Combine(pair.WorkHere, "Photos", "p1.jpg")) && service.GetState().Status == OverallStatus.UpToDate,
            () => "the other folder syncing what is in it now: " + System.Text.Json.JsonSerializer.Serialize(service.GetState().Folders));
        Assert.Null(FolderAt(service, pair.WorkHere).Problem);
        Assert.Equal(["p1.jpg"], Directory.GetFiles(pair.PhotosHere).Select(Path.GetFileName));
    }
}
