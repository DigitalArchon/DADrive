// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Proton's servers take only so many items in one folder (they say nowhere how many) and refuse one more. What does
/// not go up for that is said: the folder is not called up to date, its card says how many items are
/// not synced and why, and the Drive page says why it could not put something there. Nothing is lost by it (what is
/// not synced stays on this computer), and nothing is silent.
/// </summary>
public sealed class FullFolderTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task What_Proton_will_not_take_into_a_full_folder_is_said_on_the_folders_card_and_the_folder_is_not_called_up_to_date()
    {
        // Six items to a folder, for the test: the first six of the folder "full" go up, and no more.
        _drive.Proton.Drive.MostChildren = 6;
        // A failing item the engine says nothing of is looked for on this computer after three minutes: after a
        // moment, here. (How long it is told of while it is still there is not shortened: that is as it ships.)
        var service = await _drive.StartServiceAsync(before: made =>
        {
            made.FailingLookEvery = TimeSpan.FromSeconds(1);
            made.FailingQuietAfter = TimeSpan.FromSeconds(3);
        });
        await using var _ = service;
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        Directory.CreateDirectory(Path.Combine(local, "full"));
        for (var i = 1; i <= 9; i++)
        {
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "full", $"paper {i}.txt"), $"paper {i}");
        }

        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Papers", Ct);
        await service.AddFolderAsync(local, remote, "Papers", Ct);
        FolderInfo Card() => service.GetState().Folders.Single();
        await _drive.WaitUntilAsync(
            () => Card() is { Status: FolderStatus.Incomplete, NotSynced: { } said } && said.Contains("3 items here are not synced", StringComparison.Ordinal),
            () => $"the card saying what is not synced; it says: {Card().Status}: {Card().NotSynced}");

        // Still said after the look for quiet items has come round several times: the files are there, so they stay told of.
        await Task.Delay(TimeSpan.FromSeconds(6), Ct);
        Assert.Contains("3 items here are not synced", Card().NotSynced, StringComparison.Ordinal);
        Assert.Equal(FolderStatus.Incomplete, Card().Status);

        // Said, with why and what to do; six are on the Drive, and every file is still here.
        var notSynced = Card().NotSynced!;
        Assert.Contains("Proton takes no more items in the folder it is in", notSynced, StringComparison.Ordinal);
        Assert.Contains("Move some of what is in that folder into another folder", notSynced, StringComparison.Ordinal);
        Assert.NotEqual(OverallStatus.UpToDate, service.GetState().Status);
        var full = (await service.ListDriveAsync(remote, Ct)).Single(i => i.Name == "full");
        Assert.Equal(6, (await service.ListDriveAsync(full.Id, Ct)).Count);
        Assert.Equal(9, Directory.GetFiles(Path.Combine(local, "full")).Length);
        Assert.Contains(service.GetState().Activity, a => a.Status == ActivityStatus.Failed && a.Error?.Contains("Proton takes no more items in this folder", StringComparison.Ordinal) == true);

        // From the Drive page too: a new folder, an upload and a move into it each say why they were not done.
        var refused = await Assert.ThrowsAsync<ServiceException>(() => service.CreateDriveFolderAsync(full.Id, "One more", Ct));
        Assert.Contains("Proton takes no more items in this folder", refused.Message, StringComparison.Ordinal);
        var source = _drive.Folder.Combine("extra.txt");
        await File.WriteAllTextAsync(source, "extra", Ct);
        var upload = service.StartUpload(source, full.Id);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == upload && t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting)), "the upload over");
        var transfer = service.GetState().Transfers.Single(t => t.Id == upload);
        Assert.Equal(ActivityStatus.Failed, transfer.Status);
        Assert.Contains("Proton takes no more items in this folder", transfer.Error, StringComparison.Ordinal);
        var elsewhere = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Elsewhere", Ct);
        var loose = await service.CreateDriveFolderAsync(elsewhere, "Loose", Ct);
        Assert.Contains("Proton takes no more items in this folder", (await Assert.ThrowsAsync<ServiceException>(() => service.MoveDriveItemAsync(loose, full.Id, Ct, isFolder: true))).Message, StringComparison.Ordinal);

        // What the card says to do works: the files that did not go up are moved into another folder, and all is synced.
        var left = Directory.GetFiles(Path.Combine(local, "full")).Select(Path.GetFileName).Except((await service.ListDriveAsync(full.Id, Ct)).Select(i => i.Name)).ToList();
        Assert.True(left.Count == 3, "three of the nine are not on the Drive: " + string.Join(", ", left));
        Directory.CreateDirectory(Path.Combine(local, "more"));
        foreach (var name in left)
        {
            File.Move(Path.Combine(local, "full", name!), Path.Combine(local, "more", name!));
        }

        await _drive.WaitUntilAsync(
            async () => (await service.ListDriveAsync(remote, Ct)).SingleOrDefault(i => i.Name == "more") is { } more
                && (await service.ListDriveAsync(more.Id, Ct)).Select(i => i.Name).Order().SequenceEqual(left.Order()),
            () => $"the three files on the Drive in the other folder; the card says: {Card().Status}: {Card().NotSynced}");
        Assert.Equal(6, (await service.ListDriveAsync(full.Id, Ct)).Count);

        // And the card stops naming them where they were: they are not there any more, which the engine never says.
        await _drive.WaitUntilAsync(
            () => Card() is { Status: FolderStatus.UpToDate, NotSynced: null },
            () => $"up to date with nothing left to say; it says: {Card().Status}: {Card().NotSynced}");
        Assert.Empty(_drive.Proton.Unexpected);
    }
}
