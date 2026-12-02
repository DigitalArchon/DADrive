// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A folder's removal that was seen as it happened is not asked about. In a class of its own: the engine comes to the
/// removal only on its next pass, a minute on, so this waits on it beside the other classes.
/// </summary>
public sealed class SeenRemovalTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task A_folder_removed_while_it_is_still_on_its_way_up_is_removed_from_the_Drive_too_and_nothing_is_asked()
    {
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "syncing");

        // Seen on a real account, with a git repository flipped between branches: a folder is made, and is removed
        // again while the Drive is still making its folder. The removal is seen as it happens, but there is no Drive
        // folder yet to say it of; when there is one, a moment later, its removal was held as "not seen being removed".
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.Proton.HoldAnswer = request =>
        {
            if (request.Method != HttpMethod.Post || !request.RequestUri!.AbsolutePath.EndsWith("/folders", StringComparison.Ordinal))
            {
                return null;
            }

            taken.TrySetResult();

            return answer.Task;
        };
        Directory.CreateDirectory(Path.Combine(local, "only on this branch"));
        await taken.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        Directory.Delete(Path.Combine(local, "only on this branch"));
        _drive.Proton.HoldAnswer = null;
        answer.SetResult();

        await _drive.WaitUntilAsync(
            async () => (await service.ListDriveAsync(remote, Ct)).Count == 0 && service.GetState().Status == OverallStatus.UpToDate,
            "the folder gone from the Drive too");
        Assert.Empty(service.GetState().HeldFolderRemovals);
        Assert.Empty(_drive.Proton.Unexpected);
    }
}
