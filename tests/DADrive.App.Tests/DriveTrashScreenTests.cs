// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using DADrive.App.ViewModels;
using DADrive.Ipc;

namespace DADrive.App.Tests;

/// <summary>The Drive's trash on the Drive page, drawn as it would be on screen, with checks of what it shows and asks.</summary>
public sealed class DriveTrashScreenTests
{
    private static FakeService WithTrash()
    {
        var service = new FakeService { State = FakeService.Busy() };
        var went = new DateTime(2026, 12, 1, 9, 30, 0, DateTimeKind.Utc);
        service.Trash.AddRange(
        [
            new DriveItemInfo("t1", "docs", "Budget 2025.ods", false, 48_000, went.AddDays(-30), TrashedUtc: went),
            new DriveItemInfo("t2", "root", "Old projects", true, null, null, TrashedUtc: went.AddDays(1)),
            new DriveItemInfo("t3", "gone", "notes.txt", false, 312, went.AddDays(-3), TrashedUtc: went.AddDays(-2)),
            new DriveItemInfo("t4", string.Empty, "Unreadable item", false, null, null, Held: true, TrashedUtc: went.AddDays(-5)),
        ]);

        // Where the folders the items were in are; the folder "gone" is itself no longer there.
        service.Paths["docs"] = new DrivePathInfo([new DrivePlaceInfo("root", "My files"), new DrivePlaceInfo("docs", "Documents")]);
        service.Paths["root"] = new DrivePathInfo([new DrivePlaceInfo("root", "My files")]);

        return service;
    }

    private static List<IReadOnlyList<string>> Asked(FakeService service, string method) =>
        [.. service.Calls.Where(c => c.Method == method).Select(c => ((RemoteIdsRequest)c.Parameters!).Ids)];

    [Fact]
    public Task The_trash_is_shown_in_place_of_the_folder_with_where_each_item_was_and_nothing_else_is_offered_there() => Headless.RunAsync(async () =>
    {
        var service = WithTrash();
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        Assert.True(drive.InFolder);
        var inFolder = drive.Items.Count;

        await drive.ShowTrashCommand.ExecuteAsync(null);
        Assert.True(drive.InTrash && !drive.InFolder);
        Assert.Equal(Methods.StartTrashListing, service.Calls.Last(c => c.Method is Methods.StartListing or Methods.StartTrashListing).Method);

        // What went there last comes first; each says when it went. Nothing is asked of the Drive for where they were
        // until one is selected: a trash of thousands shows in the time its names take.
        Assert.Equal(["Old projects", "Budget 2025.ods", "notes.txt", "Unreadable item"], drive.Items.Select(i => i.Name));
        Assert.DoesNotContain(service.Calls, c => c.Method == Methods.DrivePath);
        Assert.False(drive.HasTrashedPlace);
        Assert.All(drive.Items.Take(3), i => Assert.StartsWith("In the trash since ", i.ModifiedText, StringComparison.Ordinal));
        Assert.Equal("Cannot be read here", drive.Items[3].ModifiedText);
        Assert.True(drive.CanEmptyTrash);
        Assert.False(drive.CanActOnTrashed);
        Headless.Settle();
        Headless.Screenshot(window, "10e-drive-trash");

        // Selected, an item says where it was, which is where Restore puts it; one whose folder is gone says that.
        drive.Selected = drive.Items[1];
        Assert.Equal("\"Budget 2025.ods\" was in My files/Documents. Restore puts it back there.", drive.TrashedPlaceText);
        Assert.Equal((Methods.DrivePath, (object?)new RemoteIdRequest("docs")), service.Calls[^1]);
        Headless.Settle();
        Headless.Screenshot(window, "10e2-drive-trash-selected");
        drive.Selected = drive.Items[2];
        Assert.Equal("The folder \"notes.txt\" was in is gone, or in the trash itself. Restore that folder first: this item then goes back into it.", drive.TrashedPlaceText);
        drive.Selected = drive.Items[3];
        Assert.False(drive.HasTrashedPlace);

        // Asked once for a folder, however often its items are selected.
        drive.Selected = drive.Items[1];
        drive.Selected = drive.Items[2];
        Assert.Equal(2, service.Calls.Count(c => c.Method == Methods.DrivePath));

        // Nothing that is for a folder's items is done to one in the trash; and a folder there is not opened.
        drive.Selected = drive.Items[0];
        Assert.Equal("\"Old projects\" was in My files. Restore puts it back there.", drive.TrashedPlaceText);
        Assert.True(drive.CanActOnTrashed);
        Assert.False(drive.HasSelection || drive.SelectedIsFile);
        var before = service.Calls.Count;
        await drive.OpenCommand.ExecuteAsync(drive.Selected);
        drive.StartNewFolderCommand.Execute(null);
        drive.StartRenameCommand.Execute(null);
        drive.StartTrashCommand.Execute(null);
        await drive.StartMoveCommand.ExecuteAsync(null);
        await drive.StartVersionsCommand.ExecuteAsync(null);
        Assert.False(drive.IsPrompting);
        Assert.Equal(before, service.Calls.Count);
        Assert.True(drive.InTrash);

        // Back: the folder that was shown before, read again.
        await drive.LeaveTrashCommand.ExecuteAsync(null);
        Assert.True(drive.InFolder);
        Assert.Equal(inFolder, drive.Items.Count);
        Assert.DoesNotContain(drive.Items, i => i.InTrash);
        Assert.False(drive.HasTrashedPlace);
        Assert.Equal("This folder is empty.", drive.EmptyText);
    });

    [Fact]
    public Task An_item_is_put_back_at_once_and_deleted_for_good_only_after_a_yes_that_says_it_cannot_be_undone() => Headless.RunAsync(async () =>
    {
        var service = WithTrash();
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        await drive.ShowTrashCommand.ExecuteAsync(null);

        // Put back: nothing is lost by it, so nothing is asked. It is said where it went, and the trash is read again.
        drive.Selected = drive.Items.Single(i => i.Name == "Budget 2025.ods");
        await drive.RestoreFromTrashCommand.ExecuteAsync(null);
        Assert.Equal([["t1"]], Asked(service, Methods.RestoreFromTrash));
        Assert.Equal("\"Budget 2025.ods\" is back in My files/Documents.", model.Message);
        Assert.Equal(3, drive.Items.Count);

        // One that cannot go back says why, and stays.
        service.StaysInTrash["t3"] = "Something of the same name is now in the folder it was in. Rename or move that one first, then restore this.";
        drive.Selected = drive.Items.Single(i => i.Name == "notes.txt");
        await drive.RestoreFromTrashCommand.ExecuteAsync(null);
        Assert.Equal("\"notes.txt\" was not put back. Something of the same name is now in the folder it was in. Rename or move that one first, then restore this.", model.Message);
        Assert.Equal(3, drive.Items.Count);
        service.StaysInTrash.Clear();

        // Deleted for good: asked first, in words that say what it means; "Cancel" asks the service for nothing.
        drive.Selected = drive.Items.Single(i => i.Name == "Old projects");
        drive.StartDeleteCommand.Execute(null);
        Assert.True(drive.IsConfirmingDelete && drive.IsPrompting);
        Assert.Equal(
            "Delete the folder \"Old projects\" for good, with everything in it? This cannot be undone: it is gone from your Drive, with every earlier version of its files, and Proton cannot bring it back.",
            drive.DeleteQuestion);
        Headless.Settle();
        Headless.Screenshot(window, "10f-drive-trash-delete-for-good");
        drive.CancelModeCommand.Execute(null);
        Assert.Empty(Asked(service, Methods.DeleteFromTrash));
        Assert.Equal(3, drive.Items.Count);

        // A yes is for the item the question named, whatever is selected by then.
        drive.Selected = drive.Items.Single(i => i.Name == "Old projects");
        drive.StartDeleteCommand.Execute(null);
        var named = drive.Target;
        await drive.ConfirmDeleteCommand.ExecuteAsync(null);
        Assert.Equal("Old projects", named!.Name);
        Assert.Equal([["t2"]], Asked(service, Methods.DeleteFromTrash));
        Assert.Equal("Deleted for good.", model.Message);
        Assert.Equal(["notes.txt", "Unreadable item"], drive.Items.Select(i => i.Name));

        // One that cannot be read here is asked about as what it is.
        drive.Selected = drive.Items.Single(i => i.IsHeld);
        drive.StartDeleteCommand.Execute(null);
        Assert.StartsWith("Delete this item for good? It cannot be read on this computer", drive.DeleteQuestion, StringComparison.Ordinal);
        drive.CancelModeCommand.Execute(null);

        // A confirm that comes with no question open does nothing.
        await drive.ConfirmDeleteCommand.ExecuteAsync(null);
        await drive.ConfirmEmptyCommand.ExecuteAsync(null);
        Assert.Single(Asked(service, Methods.DeleteFromTrash));
    });

    /// <summary>
    /// DA Drive deletes for good only what has been in the trash for three days (the service refuses the rest, whoever
    /// asks). The page says so, asks only about what a yes deletes, and asks nothing where nothing can be deleted yet.
    /// </summary>
    [Theory]
    [InlineData(1040)]
    [InlineData(760)]
    public Task What_went_to_the_trash_less_than_three_days_ago_is_left_out_of_the_question_and_said_to_stay(int width) => Headless.RunAsync(async () =>
    {
        var service = WithTrash();
        var (window, model) = Headless.Open(service);
        window.Width = width;
        var drive = model.Drive;

        // Two days after "Budget 2025.ods" went to the trash, and one after "Old projects": the other two went earlier.
        var now = new DateTime(2026, 12, 3, 9, 30, 0, DateTimeKind.Utc);
        drive.UtcNow = () => now;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        await drive.ShowTrashCommand.ExecuteAsync(null);
        Assert.Contains("only what has been here for three days", DriveViewModel.TrashIntro, StringComparison.Ordinal);
        Headless.Settle();
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == DriveViewModel.TrashIntro && text.IsEffectivelyVisible);

        // One that went there two days ago: no question, since a yes would delete nothing. It says from when.
        drive.Selected = drive.Items.Single(i => i.Name == "Budget 2025.ods");
        drive.StartDeleteCommand.Execute(null);
        Assert.False(drive.IsPrompting);
        Assert.StartsWith("\"Budget 2025.ods\" went to the trash less than three days ago, and stays there for now: DA Drive deletes for good only what has been in the trash that long", model.Message, StringComparison.Ordinal);
        Assert.Contains($"It can be deleted here from {new DateTime(2026, 12, 4, 9, 30, 0, DateTimeKind.Utc).ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)}.", model.Message, StringComparison.Ordinal);
        Assert.Contains("restore it", model.Message, StringComparison.Ordinal);
        Assert.Contains("Proton's web app", model.Message, StringComparison.Ordinal);
        Headless.Settle();
        Headless.Screenshot(window, $"10m-drive-trash-stays-for-now-{width}");

        // Several, of which one can go: the question is about that one, and says the other stays.
        drive.SetSelection([drive.Items.Single(i => i.Name == "Old projects"), drive.Items.Single(i => i.Name == "notes.txt")]);
        drive.StartDeleteCommand.Execute(null);
        Assert.True(drive.IsConfirmingDelete);
        Assert.Equal(
            "Delete \"notes.txt\" for good? This cannot be undone: it is gone from your Drive, with every earlier version of it, and Proton cannot bring it back."
            + " (1 other item you selected went to the trash less than three days ago and stays there.)",
            drive.DeleteQuestion);
        drive.CancelModeCommand.Execute(null);
        Assert.Empty(Asked(service, Methods.DeleteFromTrash));

        // The whole trash: asked about the two that have been there long enough, and only they are asked of the service.
        model.DismissMessageCommand.Execute(null);
        drive.StartEmptyCommand.Execute(null);
        Assert.True(drive.IsConfirmingEmpty);
        Assert.Equal(
            "Delete for good the 2 items that have been in the trash for three days or more, folders with everything in them? This cannot be undone: they are gone from your Drive, and Proton cannot bring them back. "
            + "The 2 items that went to the trash more recently stay there.",
            drive.EmptyQuestion);
        Headless.Settle();
        Headless.Screenshot(window, $"10n-drive-trash-empty-some-stay-{width}");
        var buttons = window.GetVisualDescendants().OfType<Button>().Where(b => b.Content is "Cancel" or "Delete them all for good" && b.IsEffectivelyVisible).ToList();
        Assert.Equal(2, buttons.Count);
        Assert.All(buttons, button => Assert.True(
            button.TranslatePoint(new Point(button.Bounds.Width, 0), window)!.Value.X <= window.Bounds.Width + 0.5,
            $"{button.Content} runs off a window {width} wide"));
        await drive.ConfirmEmptyCommand.ExecuteAsync(null);
        Assert.Equal([["t3", "t4"]], Asked(service, Methods.DeleteFromTrash));
        Assert.Equal("2 items deleted for good. 2 items that went to the trash less than three days ago are still there.", model.Message);
        Assert.Equal(["Old projects", "Budget 2025.ods"], drive.Items.Select(i => i.Name));

        // What is left cannot go yet: said, with when the first can, and nothing is asked of the service.
        Assert.True(drive.CanEmptyTrash);
        drive.StartEmptyCommand.Execute(null);
        Assert.False(drive.IsPrompting);
        Assert.StartsWith("Nothing in the trash has been there for three days yet, so all of it stays for now", model.Message, StringComparison.Ordinal);
        Assert.Contains($"The first can be deleted here from {new DateTime(2026, 12, 4, 9, 30, 0, DateTimeKind.Utc).ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)}.", model.Message, StringComparison.Ordinal);
        drive.SetSelection([.. drive.Items]);
        drive.StartDeleteCommand.Execute(null);
        Assert.False(drive.IsPrompting);
        Assert.StartsWith("None of these 2 items has been in the trash for three days yet", model.Message, StringComparison.Ordinal);
        Assert.Single(Asked(service, Methods.DeleteFromTrash));

        // One for which Proton gave no time (an item that cannot be read, its details not to be had): said as that.
        service.Trash.Add(new DriveItemInfo("t9", string.Empty, "Unreadable item", false, null, null, Held: true));
        await drive.RefreshCommand.ExecuteAsync(null);
        drive.Selected = drive.Items.Single(i => i.IsHeld);
        drive.StartDeleteCommand.Execute(null);
        Assert.False(drive.IsPrompting);
        Assert.StartsWith("When this item went to the trash could not be read", model.Message, StringComparison.Ordinal);
        Assert.Single(Asked(service, Methods.DeleteFromTrash));
        service.Trash.RemoveAll(i => i.Id == "t9");
        await drive.RefreshCommand.ExecuteAsync(null);

        // A day and a bit on, the first of them can: asked about like anything else.
        now = now.AddDays(1).AddMinutes(1);
        drive.Selected = drive.Items.Single(i => i.Name == "Budget 2025.ods");
        drive.StartDeleteCommand.Execute(null);
        Assert.StartsWith("Delete \"Budget 2025.ods\" for good?", drive.DeleteQuestion, StringComparison.Ordinal);
        Assert.DoesNotContain("stays", drive.DeleteQuestion, StringComparison.Ordinal);
        await drive.ConfirmDeleteCommand.ExecuteAsync(null);
        Assert.Equal("Deleted for good.", model.Message);
        Assert.Equal(["Old projects"], drive.Items.Select(i => i.Name));
    });

    [Fact]
    public Task Emptying_the_trash_asks_for_what_was_shown_a_hundred_at_a_time_and_says_what_stayed() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var went = new DateTime(2026, 12, 1, 9, 30, 0, DateTimeKind.Utc);
        service.Trash.AddRange(Enumerable.Range(0, 250).Select(i => new DriveItemInfo($"t{i}", "docs", $"scan {i:000}.pdf", false, 1_000, went, TrashedUtc: went.AddMinutes(-i))));
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        await drive.ShowTrashCommand.ExecuteAsync(null);
        Assert.Equal(250, drive.Items.Count);

        drive.StartEmptyCommand.Execute(null);
        Assert.True(drive.IsConfirmingEmpty);
        Assert.Equal(
            "Delete all 250 items in the trash for good, folders with everything in them? This cannot be undone: they are gone from your Drive, and Proton cannot bring them back.",
            drive.EmptyQuestion);
        Headless.Settle();
        Headless.Screenshot(window, "10g-drive-trash-empty");
        Assert.Empty(Asked(service, Methods.DeleteFromTrash));

        // Something that turned up in the trash after the question was asked is not part of the yes.
        service.Trash.Add(new DriveItemInfo("late", "docs", "removed just now.txt", false, 5, went, TrashedUtc: went.AddMinutes(5)));

        // Two stay (the service says why): said, with the first reason, and the trash shows what is left.
        service.StaysInTrash["t7"] = "That Drive folder is synced with /home/jamie/Scans on this computer. Restore it to sync again, or take the folder off the list of sync folders first (Folders page).";
        service.StaysInTrash["t190"] = "Proton did not delete it (its answer: 2011).";
        await drive.ConfirmEmptyCommand.ExecuteAsync(null);
        var asked = Asked(service, Methods.DeleteFromTrash);
        Assert.Equal([100, 100, 50], asked.Select(ids => ids.Count));
        Assert.Equal(250, asked.SelectMany(ids => ids).Distinct().Count());
        Assert.DoesNotContain("late", asked.SelectMany(ids => ids));
        Assert.Equal("2 items were not deleted. The first: That Drive folder is synced with /home/jamie/Scans on this computer. Restore it to sync again, or take the folder off the list of sync folders first (Folders page).", model.Message);
        Assert.False(drive.IsDeleting);
        Assert.Equal(["removed just now.txt", "scan 007.pdf", "scan 190.pdf"], drive.Items.Select(i => i.Name));

        // All of it gone: the trash says it is empty, and there is nothing to empty.
        service.StaysInTrash.Clear();
        drive.StartEmptyCommand.Execute(null);
        Assert.StartsWith("Delete all 3 items in the trash for good", drive.EmptyQuestion, StringComparison.Ordinal);
        await drive.ConfirmEmptyCommand.ExecuteAsync(null);
        Assert.Equal("3 items deleted for good.", model.Message);
        Assert.Empty(drive.Items);
        Assert.True(drive.IsEmpty);
        Assert.Equal("The trash is empty.", drive.EmptyText);
        Assert.False(drive.CanEmptyTrash);
        drive.StartEmptyCommand.Execute(null);
        Assert.False(drive.IsPrompting);
    });

    /// <summary>
    /// Waits for something that takes real time (a listing that is asked about again after a pause), with the app's own
    /// thread kept going meanwhile: a test body runs on it, and nothing else would run what the pause hands back.
    /// </summary>
    private static void Until(Func<bool> condition)
    {
        for (var waited = 0; !condition(); waited += 20)
        {
            Assert.True(waited < 20_000, "waited twenty seconds");
            Thread.Sleep(20);
            Headless.Settle();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Emptying_a_trash_that_is_not_all_listed_yet_reads_all_of_it_first_and_then_deletes_all_of_it(bool readingStopped) => Headless.RunAsync(async () =>
    {
        // Seen on a real account: "Empty the trash" pressed before the list had all come deleted only what had come.
        var service = new FakeService { State = FakeService.Busy() };
        var went = new DateTime(2026, 12, 1, 9, 30, 0, DateTimeKind.Utc);
        service.Trash.AddRange(Enumerable.Range(0, 250).Select(i => new DriveItemInfo($"t{i}", "docs", $"scan {i:000}.pdf", false, 1_000, went, TrashedUtc: went.AddMinutes(-i))));
        service.TrashReadSoFar = 40;
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        var showing = drive.ShowTrashCommand.ExecuteAsync(null);
        Until(() => drive.Items.Count == 40);
        Assert.True(drive.IsLoading);
        if (readingStopped)
        {
            drive.StopLoadingCommand.Execute(null);
            Assert.False(drive.IsLoading);
        }

        // The trash can be emptied all the same, and the question says what that will mean: all of it, read first.
        Assert.True(drive.CanEmptyTrash);
        drive.StartEmptyCommand.Execute(null);
        Assert.True(drive.IsConfirmingEmpty);
        Assert.StartsWith("Delete everything in the trash for good, folders with everything in them? The trash has not been read to the end yet (40 items so far): DA Drive reads all of it first, then deletes all of it", drive.EmptyQuestion, StringComparison.Ordinal);
        Headless.Settle();
        Headless.Screenshot(window, readingStopped ? "10h-drive-trash-empty-after-stop" : "10h-drive-trash-empty-while-reading");
        Assert.Empty(Asked(service, Methods.DeleteFromTrash));

        // Yes: nothing is deleted while the trash is still being read; once it is all there, all of it is.
        var emptying = drive.ConfirmEmptyCommand.ExecuteAsync(null);
        Until(() => drive.IsReadingToEmpty && drive.Items.Count == 40);
        Assert.Equal("Reading the whole trash before it is emptied… 40 items so far", drive.LoadingText);
        Assert.False(drive.CanEmptyTrash || drive.CanActOnTrashed);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        Until(() => waited.ElapsedMilliseconds > 700);
        Assert.Empty(Asked(service, Methods.DeleteFromTrash));
        service.TrashReadSoFar = null;
        Until(() => emptying.IsCompleted && showing.IsCompleted);
        await emptying;
        await showing;
        var asked = Asked(service, Methods.DeleteFromTrash);
        Assert.Equal([100, 100, 50], asked.Select(ids => ids.Count));
        Assert.Equal(250, asked.SelectMany(ids => ids).Distinct().Count());
        Assert.Equal("250 items deleted for good.", model.Message);
        Assert.Empty(drive.Items);
        Assert.True(drive.IsEmpty);
        Assert.False(drive.CanEmptyTrash || drive.IsReadingToEmpty);
    });

    [Fact]
    public Task Stop_gives_up_the_request_that_is_out_and_what_is_gone_for_good_is_said_however_it_ends() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var went = new DateTime(2026, 12, 1, 9, 30, 0, DateTimeKind.Utc);
        service.Trash.AddRange(Enumerable.Range(0, 250).Select(i => new DriveItemInfo($"t{i}", "docs", $"scan {i}.pdf", false, 1_000, went, TrashedUtc: went.AddMinutes(-i))));
        var (_, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        await drive.ShowTrashCommand.ExecuteAsync(null);

        // The request for the first hundred is out (the Drive is slow) when Stop is pressed. It is given up at once,
        // not waited for to its end with "Deleting…" on the page and a Stop that does nothing.
        service.Held[Methods.DeleteFromTrash] = new TaskCompletionSource();
        drive.StartEmptyCommand.Execute(null);
        var emptying = drive.ConfirmEmptyCommand.ExecuteAsync(null);
        Headless.Settle();
        Assert.True(drive.IsDeleting && !emptying.IsCompleted);
        Assert.Empty(service.GivenUp);
        drive.StopDeletingCommand.Execute(null);
        Headless.Settle();
        Assert.True(emptying.IsCompleted);
        Assert.False(drive.IsDeleting);
        Assert.Equal([Methods.DeleteFromTrash], service.GivenUp);
        Assert.Single(Asked(service, Methods.DeleteFromTrash));

        // What it says does not pretend to know more than it does: the request given up may have deleted some.
        Assert.Equal("Stopped: 0 of 250 items were deleted for good. Of those being deleted when you pressed Stop, some may be gone as well; what is still in the trash is listed below.", model.Message);

        // A request the service does not answer in time: what was deleted before it is said with it.
        service.Held.Clear();
        service.Calls.Clear();
        service.FailsAfter[Methods.DeleteFromTrash] = (1, "The sync service did not answer in time");
        drive.StartEmptyCommand.Execute(null);
        await drive.ConfirmEmptyCommand.ExecuteAsync(null);
        Assert.Equal("The sync service did not answer in time 100 of 250 items had been deleted for good before that; what is still in the trash is listed below.", model.Message);
    });

    [Fact]
    public Task A_trash_that_cannot_be_read_to_the_end_is_not_emptied_in_part() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var went = new DateTime(2026, 12, 1, 9, 30, 0, DateTimeKind.Utc);
        service.Trash.AddRange(Enumerable.Range(0, 90).Select(i => new DriveItemInfo($"t{i}", "docs", $"scan {i:000}.pdf", false, 1_000, went, TrashedUtc: went.AddMinutes(-i))));
        service.TrashReadSoFar = 25;
        var (_, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        var showing = drive.ShowTrashCommand.ExecuteAsync(null);
        Until(() => drive.Items.Count == 25);
        drive.StartEmptyCommand.Execute(null);
        var emptying = drive.ConfirmEmptyCommand.ExecuteAsync(null);
        Until(() => drive.IsReadingToEmpty && drive.Items.Count == 25);

        // The reading is stopped before the end: nothing at all is deleted, and it is said why.
        drive.StopLoadingCommand.Execute(null);
        Until(() => emptying.IsCompleted && showing.IsCompleted);
        await emptying;
        await showing;
        Assert.Empty(Asked(service, Methods.DeleteFromTrash));
        Assert.Equal("The trash was not emptied: it was not read to the end, and DA Drive empties it only when it has all of it. Nothing was deleted.", model.Message);
        Assert.Equal(25, drive.Items.Count);
        Assert.False(drive.IsReadingToEmpty);
        Assert.True(drive.CanEmptyTrash);
    });
}
