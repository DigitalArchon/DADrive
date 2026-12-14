// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.App.Tests;

/// <summary>
/// A folder's card has "Compare with the Drive": the whole folder is listed on the Drive again, and what never reached
/// this computer is synced. The card says so while it runs.
/// </summary>
public sealed class CompareWithDriveScreenTests
{
    [Fact]
    public Task A_folders_card_compares_it_with_the_Drive_and_says_so_while_it_runs() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (window, model) = Headless.Open(service);
        var folder = service.State!.Folders[0] with { Status = FolderStatus.UpToDate, Paused = false };
        service.Set(service.State! with { Folders = [folder, .. service.State!.Folders.Skip(1)] });
        model.SelectedPage = model.Folders;
        Headless.Settle();

        var card = model.Folders.Folders[0];
        Assert.True(card.CanCompareWithDrive);
        await card.CompareWithDriveCommand.ExecuteAsync(null);
        Assert.Equal((Methods.CompareWithDrive, new FolderIdRequest(folder.Id)), (service.Calls[^1].Method, (FolderIdRequest)service.Calls[^1].Parameters!));

        // Under way: said on the card, and not asked for twice.
        service.Set(service.State! with { Folders = [folder with { Status = FolderStatus.Syncing, ComparingWithDrive = true }, .. service.State!.Folders.Skip(1)] });
        Headless.Settle();
        card = model.Folders.Folders[0];
        Assert.Equal("Comparing with the Drive…", card.StatusText);
        Assert.False(card.CanCompareWithDrive);
        Headless.Screenshot(window, "08d-folders-comparing-with-the-drive");

        // Paused: nothing to compare with.
        service.Set(service.State! with { Folders = [folder with { Status = FolderStatus.Paused, Paused = true }, .. service.State!.Folders.Skip(1)] });
        Headless.Settle();
        Assert.False(model.Folders.Folders[0].CanCompareWithDrive);
    });
}
