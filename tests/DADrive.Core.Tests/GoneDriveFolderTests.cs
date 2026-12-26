// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// The Drive page while the Drive folder of a sync folder (or archive) is gone from the Drive. Where every one of them is
/// was asked before anything was thrown away, deleted for good or added to be synced, and the question had no answer for
/// one that is gone: all three were refused for as long as that folder was on the list, with "Try again in a moment"
/// (seen on a real account, 26 December). One that is gone for good holds nothing and is in nothing; one in the trash is
/// where it was; and one that cannot be told still stops them.
/// </summary>
public sealed class GoneDriveFolderTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    /// <summary>A sync folder whose Drive folder is in "Outer", at the top of the Drive.</summary>
    private async Task<(DADriveService Service, string Outer, string Remote)> SyncedInOuterAsync()
    {
        var service = await _drive.StartServiceAsync();
        var outer = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Outer", Ct);
        var remote = await service.CreateDriveFolderAsync(outer, "Sync", Ct);
        await service.AddFolderAsync(Local("Sync here"), remote, "Sync", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        return (service, outer, remote);
    }

    private string Local(string name) => Directory.CreateDirectory(_drive.Folder.Combine(name)).FullName;

    private Task SaidGoneAsync(DADriveService service) => _drive.WaitUntilAsync(
        () => service.GetState().Folders[0].Problem?.Contains("is no longer there", StringComparison.Ordinal) == true, "the folder saying its Drive folder is gone");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Everything_else_can_still_be_thrown_away_deleted_for_good_and_synced(bool forGood)
    {
        var (service, _, remote) = await SyncedInOuterAsync();
        await using var _s = service;
        var root = service.DriveRoot()!;
        var old = await service.CreateDriveFolderAsync(root, "Old things", Ct);
        var next = await service.CreateDriveFolderAsync(root, "Next", Ct);

        // In Proton's web app.
        await using var web = await _drive.SignInAsync();
        await web.Browser.TrashAsync(remote, Ct);
        if (forGood)
        {
            Assert.Empty(await web.Browser.DeleteFromTrashAsync([remote], Ct));
        }

        await SaidGoneAsync(service);

        await service.TrashDriveItemAsync(old, Ct);
        Assert.Contains(await TrashListing.ReadAsync(service, Ct), i => i.Id == old);
        var deleted = await service.DeleteFromTrashAsync([old], Ct);
        Assert.Equal((1, 0), (deleted.Done, deleted.Failed.Count));
        Assert.Contains(old, _drive.Proton.Drive.DeletedForGood);

        Assert.Null((await service.PreviewFolderAsync(Local("Next here"), next, Ct)).Problem);
        await service.AddFolderAsync(Local("Next here"), next, "Next", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single(f => f.RemoteFolderId == next) is { Problem: null, Status: FolderStatus.UpToDate }, "the new folder syncing");
        Assert.Empty(_drive.Proton.Unexpected);
    }

    [Fact]
    public async Task One_in_the_trash_is_still_in_the_folder_it_was_in()
    {
        var (service, outer, remote) = await SyncedInOuterAsync();
        await using var _s = service;
        await using var web = await _drive.SignInAsync();
        await web.Browser.TrashAsync(remote, Ct);
        await SaidGoneAsync(service);

        // Put back, it is in that folder again, and syncs again.
        Assert.Contains("holds the folder synced with", (await Assert.ThrowsAsync<ServiceException>(() => service.TrashDriveItemAsync(outer, Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("holds one that is already synced", (await service.PreviewFolderAsync(Local("Outer here"), outer, Ct)).Problem, StringComparison.Ordinal);
        await web.Browser.TrashAsync(outer, Ct);
        Assert.Contains(await TrashListing.ReadAsync(service, Ct), i => i.Id == outer);
        var kept = await service.DeleteFromTrashAsync([outer], Ct);
        Assert.Contains("holds the Drive folder synced with", Assert.Single(kept.Failed).Problem, StringComparison.Ordinal);
        Assert.Empty(_drive.Proton.Drive.DeletedForGood);
    }

    [Fact]
    public async Task One_that_is_only_said_not_to_be_there_still_stops_them()
    {
        var (service, outer, remote) = await SyncedInOuterAsync();
        await using var _s = service;
        var old = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Old things", Ct);
        await service.TrashDriveItemAsync(old, Ct);
        await TrashListing.ReadAsync(service, Ct);

        // Not found when it is read, and there when it is asked for in the whole of the Drive.
        _drive.Proton.Drive.SaidGone.Add(remote);
        Assert.Contains("could not check that this folder holds none", (await Assert.ThrowsAsync<ServiceException>(() => service.TrashDriveItemAsync(outer, Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("could not be checked", (await service.PreviewFolderAsync(Local("Outer here"), outer, Ct)).Problem, StringComparison.Ordinal);
        var kept = await service.DeleteFromTrashAsync([old], Ct);
        Assert.Contains("could not be told whether this folder holds one", Assert.Single(kept.Failed).Problem, StringComparison.Ordinal);

        // Nor is a question that fails an answer.
        _drive.Proton.AnswerWith = request => request.RequestUri!.AbsolutePath.EndsWith("/links", StringComparison.Ordinal)
            ? new HttpResponseMessage(System.Net.HttpStatusCode.UnprocessableEntity) { Content = new StringContent("{\"Code\":2000,\"Error\":\"Not now\"}", System.Text.Encoding.UTF8, "application/json") }
            : null;
        Assert.Contains("could not check that this folder holds none", (await Assert.ThrowsAsync<ServiceException>(() => service.TrashDriveItemAsync(outer, Ct))).Message, StringComparison.Ordinal);
        _drive.Proton.AnswerWith = null;
        Assert.Empty(_drive.Proton.Drive.DeletedForGood);
        Assert.Equal(FakeDrive.LinkState.Active, _drive.Proton.Drive.Find(outer)!.State);
    }
}
