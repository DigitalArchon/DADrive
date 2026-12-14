// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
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

    /// <summary>
    /// Every button of a folder's card stays on the card, at the window's usual width and at its least, with the Drive
    /// history on (one button more): in one row, "Stop syncing…" was off the card at 1040 pixels, and three were at 760
    /// (review of 1.2.0-beta.1). They wrap onto a second line instead.
    /// </summary>
    [Theory]
    [InlineData(1040)]
    [InlineData(760)]
    public Task Every_button_of_a_folders_card_stays_on_the_card_at_the_usual_and_the_least_window_width(int width) => Headless.RunAsync(() =>
    {
        var service = new FakeService();
        var busy = FakeService.Busy();
        var folder = busy.Folders[0] with { Status = FolderStatus.UpToDate, Paused = false };
        service.Set(busy with { Folders = [folder, .. busy.Folders.Skip(1)], Settings = busy.Settings with { JournalEnabled = true } });
        var (window, model) = Headless.Open(service);
        window.Width = width;
        model.SelectedPage = model.Folders;
        Headless.Settle();

        var card = model.Folders.Folders[0];
        Assert.True(card.CanPutBack);
        string[] names = ["Open folder", "Check for damage now", "Compare with the Drive", card.PauseLabel, "Put back as it was…", "Stop syncing…"];
        var buttons = window.GetVisualDescendants().OfType<Button>()
            .Where(b => ReferenceEquals(b.DataContext, card) && b.Content is string text && names.Contains(text))
            .ToList();
        Assert.Equal(names.Length, buttons.Count);
        foreach (var button in buttons)
        {
            var row = (Control)button.GetVisualParent()!;
            var right = button.TranslatePoint(new Point(button.Bounds.Width, 0), row)!.Value.X;
            Assert.True(button.IsEffectivelyVisible, $"{button.Content} is not shown");
            Assert.True(right <= row.Bounds.Width + 0.5, $"{button.Content} reaches {right:0} of a row {row.Bounds.Width:0} wide, at a window {width} wide");
        }

        Headless.Screenshot(window, $"08e-folders-card-buttons-{width}");

        return Task.CompletedTask;
    });
}

