// SPDX-License-Identifier: GPL-3.0-or-later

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
            new DriveItemInfo("t1", "docs", "Budget 2025.ods", false, 48_000, went.AddDays(-30), TrashedUtc: went, Location: "My files/Documents"),
            new DriveItemInfo("t2", "root", "Old projects", true, null, null, TrashedUtc: went.AddDays(1), Location: "My files"),
            new DriveItemInfo("t3", "gone", "notes.txt", false, 312, went.AddDays(-3), TrashedUtc: went.AddDays(-2), Location: null),
            new DriveItemInfo("t4", string.Empty, "Unreadable item", false, null, null, Held: true, TrashedUtc: went.AddDays(-5)),
        ]);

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

        // What went there last comes first; each says when it went and where it was, as far as that is known.
        Assert.Equal(["Old projects", "Budget 2025.ods", "notes.txt", "Unreadable item"], drive.Items.Select(i => i.Name));
        Assert.Equal(
            ["Was in My files", "Was in My files/Documents", "Was in a folder that is gone, or in the trash itself", null],
            drive.Items.Select(i => i.LocationText));
        Assert.All(drive.Items.Take(3), i => Assert.StartsWith("In the trash since ", i.ModifiedText, StringComparison.Ordinal));
        Assert.Equal("Cannot be read here", drive.Items[3].ModifiedText);
        Assert.True(drive.CanEmptyTrash);
        Assert.False(drive.CanActOnTrashed);
        Headless.Settle();
        Headless.Screenshot(window, "10e-drive-trash");

        // Nothing that is for a folder's items is done to one in the trash; and a folder there is not opened.
        drive.Selected = drive.Items[0];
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

    [Fact]
    public Task Emptying_the_trash_asks_for_what_was_shown_a_hundred_at_a_time_and_says_what_stayed() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var went = new DateTime(2026, 12, 1, 9, 30, 0, DateTimeKind.Utc);
        service.Trash.AddRange(Enumerable.Range(0, 250).Select(i => new DriveItemInfo($"t{i}", "docs", $"scan {i:000}.pdf", false, 1_000, went, TrashedUtc: went.AddMinutes(-i), Location: "My files/Scans")));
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
        service.Trash.Add(new DriveItemInfo("late", "docs", "removed just now.txt", false, 5, went, TrashedUtc: went.AddMinutes(5), Location: "My files"));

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
}
