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
    /// <summary>
    /// B2 of the review of 16 December: a file held while a program keeps it open for writing is named on its folder's
    /// card, which offers "Upload now"; it asks first (what the program has not saved is not in it), and only then
    /// asks the service.
    /// </summary>
    [Fact]
    public Task A_folders_card_offers_to_upload_a_file_kept_open_and_asks_first() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (window, model) = Headless.Open(service);
        var folder = service.State!.Folders[0] with
        {
            Status = FolderStatus.Incomplete,
            NotSynced = "A file here is not synced yet: logs/app.log is open for writing in a program, and goes up once the program closes it, or now with Upload now.",
            WaitingForWriters = 1,
        };
        service.Set(service.State! with { Folders = [folder, .. service.State!.Folders.Skip(1)] });
        model.SelectedPage = model.Folders;
        Headless.Settle();

        var card = model.Folders.Folders[0];
        Assert.True(card.CanUploadWhileOpen);
        Assert.All(model.Folders.Folders.Skip(1), other => Assert.False(other.CanUploadWhileOpen));
        card.AskUploadNowCommand.Execute(null);
        Assert.True(card.IsConfirmingUploadNow);
        Assert.StartsWith("Upload it as it is now, while the program still has it open?", card.UploadNowQuestion, StringComparison.Ordinal);
        Assert.DoesNotContain(service.Calls, c => c.Method == Methods.UploadWhileOpen);

        // The state comes again meanwhile (it does, several times a second): the question stays open.
        service.Set(service.State! with { Folders = [folder with { ItemsLeft = 1 }, .. service.State!.Folders.Skip(1)] });
        Headless.Settle();
        card = model.Folders.Folders[0];
        Assert.True(card.IsConfirmingUploadNow);
        Headless.Screenshot(window, "08f-folders-upload-now");

        await card.UploadNowCommand.ExecuteAsync(null);
        Assert.Equal((Methods.UploadWhileOpen, (object?)new FolderIdRequest(folder.Id)), service.Calls[^1]);
        Assert.False(card.IsConfirmingUploadNow);
    });

    /// <summary>
    /// Review of 16 December, B4: the copies the sync engine kept under new names (a name clash, a delete conflict, an
    /// edit conflict) were said nowhere: they are listed on their folder's card, with why and when, and nothing else
    /// is done with them.
    /// </summary>
    [Fact]
    public Task A_folders_card_lists_the_copies_kept_under_new_names() => Headless.RunAsync(async () =>
    {
        var at = new DateTime(2026, 12, 16, 9, 30, 0, DateTimeKind.Utc);
        var service = new FakeService
        {
            State = FakeService.Busy() with
            {
                KeptCopies =
                [
                    new KeptCopyInfo(1, "Taxes/2026 (# Edit conflict 2026-12-16 ABC1C #).ods", "edit conflict", at.AddMinutes(5)),
                    new KeptCopyInfo(1, "notes (# Name clash 2026-12-16 XYZ9C #).md", "name clash", at),
                    new KeptCopyInfo(9, "elsewhere.txt", "delete conflict", at),
                ],
            },
        };
        var (window, model) = Headless.Open(service);
        model.SelectedPage = model.Folders;
        Headless.Settle();

        var card = model.Folders.Folders.Single(f => f.Info.Id == 1);
        Assert.True(card.HasKeptCopies);
        Assert.Equal("2 copies kept under new names", card.KeptCopiesHeader);
        Assert.Equal(
            [
                $"Taxes/2026 (# Edit conflict 2026-12-16 ABC1C #).ods: it changed here while the Drive had a newer version; this is this computer's ({at.AddMinutes(5).ToLocalTime():g})",
                $"notes (# Name clash 2026-12-16 XYZ9C #).md: two items of this name met, one here and one on the Drive ({at.ToLocalTime():g})",
            ],
            card.KeptCopiesText!.Split('\n'));
        Assert.All(model.Folders.Folders.Where(f => f.Info.Id != 1), f => Assert.False(f.HasKeptCopies));
        Headless.Screenshot(window, "08e-folders-kept-copies");
        await Task.CompletedTask;
    });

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

