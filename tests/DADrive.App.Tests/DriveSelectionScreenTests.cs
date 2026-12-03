// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.VisualTree;
using DADrive.App.ViewModels;
using DADrive.Ipc;

namespace DADrive.App.Tests;

/// <summary>Several items selected on the Drive page at once: moved, moved to the trash, downloaded, and in the trash restored or deleted for good.</summary>
public sealed class DriveSelectionScreenTests
{
    private static List<object?> Sent(FakeService service, string method) => [.. service.Calls.Where(c => c.Method == method).Select(c => c.Parameters)];

    [Fact]
    public Task Several_items_are_selected_in_the_list_and_what_is_for_one_item_only_is_not_offered_for_them() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        Headless.Settle();
        var list = window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "ItemList");
        Assert.Equal(SelectionMode.Multiple, list.SelectionMode);

        // Selected in the list (Ctrl or Shift with a click): the page has them all.
        var budget = drive.Items.Single(i => i.Name == "Budget 2026.ods");
        var notes = drive.Items.Single(i => i.Name == "notes.md");
        var music = drive.Items.Single(i => i.Name == "Music");
        list.SelectedItems!.Add(budget);
        Assert.Same(budget, drive.Selected);
        Assert.True(drive.SelectedIsOwnFile && !drive.HasSeveralSelected);
        list.SelectedItems.Add(notes);
        list.SelectedItems.Add(music);
        Assert.Equal([budget, notes, music], drive.Selection);
        Assert.Equal("3 items selected", drive.SelectionText);
        Headless.Settle();
        Headless.Screenshot(window, "10i-drive-several-selected");

        // What is for one item (a new name, its versions) is not offered for several; what is for any number is.
        Assert.Null(drive.Selected);
        Assert.False(drive.SelectedIsOwn || drive.SelectedIsOwnFile || drive.SelectedIsNotEncrypted);
        Assert.True(drive.HasSelection && drive.SelectedIsFile && drive.SelectedCanMove);
        var before = service.Calls.Count;
        drive.StartRenameCommand.Execute(null);
        await drive.StartVersionsCommand.ExecuteAsync(null);
        Assert.False(drive.IsPrompting);
        Assert.Equal(before, service.Calls.Count);

        // An item the page selects itself shows as the one selected in the list, and the others no longer.
        drive.Selected = notes;
        Assert.Equal([notes], list.SelectedItems.OfType<DriveItemViewModel>());
        Assert.Equal([notes], drive.Selection);
        drive.Selected = null;
        Assert.Empty(list.SelectedItems);
        Assert.False(drive.HasSelection);
    });

    [Fact]
    public Task Several_items_are_moved_to_the_trash_moved_and_downloaded_each_by_a_request_of_its_own() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        DriveItemViewModel Item(string name) => drive.Items.Single(i => i.Name == name);

        // To the trash: asked once, for all of them by their number; a yes sends one request for each.
        drive.SetSelection([Item("Budget 2026.ods"), Item("notes.md"), Item("Music")]);
        drive.StartTrashCommand.Execute(null);
        Assert.Equal("Move these 3 items to your Drive's trash? They can be restored from there. Those in a synced folder are also moved to this computer's Trash.", drive.TrashQuestion);
        Headless.Settle();
        Headless.Screenshot(window, "10j-drive-several-to-trash");
        Assert.Empty(Sent(service, Methods.TrashDriveItem));

        // The yes is for the items the question named, whatever is selected by then.
        drive.SetSelection([Item("Photos")]);
        await drive.ConfirmTrashCommand.ExecuteAsync(null);
        Assert.Equal([new RemoteIdRequest("f1"), new RemoteIdRequest("f3"), new RemoteIdRequest("music")], Sent(service, Methods.TrashDriveItem));
        Assert.Equal("3 items moved to the trash.", model.Message);
        Assert.False(drive.IsPrompting || drive.IsDeleting);

        // One of several that the service refuses: the others are done all the same, and it is said which was not, and why.
        service.Calls.Clear();
        service.Refusals[(Methods.TrashDriveItem, "docs")] = "That Drive folder is synced with /home/jamie/Documents on this computer. To throw it away, take the folder off the list of sync folders first (Folders page).";
        drive.SetSelection([Item("Documents"), Item("Photos"), Item("Passport scan.pdf")]);
        drive.StartTrashCommand.Execute(null);
        await drive.ConfirmTrashCommand.ExecuteAsync(null);
        Assert.Equal(3, Sent(service, Methods.TrashDriveItem).Count);
        Assert.Equal("1 of 3 items were not moved to the trash. The first, \"Documents\": That Drive folder is synced with /home/jamie/Documents on this computer. To throw it away, take the folder off the list of sync folders first (Folders page).", model.Message);

        // Moved: into the folder shown in the picker, each by its own request.
        service.Calls.Clear();
        drive.SetSelection([Item("Budget 2026.ods"), Item("notes.md")]);
        await drive.StartMoveCommand.ExecuteAsync(null);
        Assert.Equal("Move these 2 items to:", drive.MoveHeading);
        await drive.MovePicker.OpenCommand.ExecuteAsync(drive.MovePicker.Folders.First(f => f.Name == "Documents"));
        await drive.ConfirmMoveCommand.ExecuteAsync(null);
        Assert.Equal([new MoveRequest("f1", "docs"), new MoveRequest("f3", "docs")], Sent(service, Methods.MoveDriveItem));
        Assert.Equal("2 items moved.", model.Message);

        // Downloaded: the files among them, each under its own name into the folder chosen; a folder is left out, and said.
        service.Calls.Clear();
        await drive.DownloadManyAsync([Item("Budget 2026.ods"), Item("Photos"), Item("notes.md")], "/home/jamie/Downloads");
        Assert.Equal(
            [new DownloadRequest("f1", "Budget 2026.ods", "/home/jamie/Downloads"), new DownloadRequest("f3", "notes.md", "/home/jamie/Downloads")],
            Sent(service, Methods.Download));
        Assert.Equal("2 downloads started. 1 folder among what was selected was left out: a folder is synced, not downloaded.", model.Message);

        // One item goes as it always did: its own question, one request, nothing said when it worked.
        service.Calls.Clear();
        drive.Selected = Item("Photos");
        drive.StartTrashCommand.Execute(null);
        Assert.StartsWith("Move \"Photos\" to your Drive's trash?", drive.TrashQuestion, StringComparison.Ordinal);
        await drive.ConfirmTrashCommand.ExecuteAsync(null);
        Assert.Equal([new RemoteIdRequest("photos")], Sent(service, Methods.TrashDriveItem));
    });

    [Fact]
    public Task Several_items_in_the_trash_are_put_back_together_or_deleted_for_good_after_one_question() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var went = new DateTime(2026, 12, 1, 9, 30, 0, DateTimeKind.Utc);
        service.Trash.AddRange(Enumerable.Range(0, 5).Select(i => new DriveItemInfo($"t{i}", "docs", $"scan {i}.pdf", false, 1_000, went, TrashedUtc: went.AddMinutes(-i))));
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        await drive.ShowTrashCommand.ExecuteAsync(null);

        // Put back: one request for those selected, and where each was is not asked for several at once.
        drive.SetSelection([drive.Items[0], drive.Items[1]]);
        Assert.True(drive.CanActOnTrashed);
        Assert.False(drive.HasTrashedPlace);
        await drive.RestoreFromTrashCommand.ExecuteAsync(null);
        Assert.Equal(["t0", "t1"], ((RemoteIdsRequest)Assert.Single(Sent(service, Methods.RestoreFromTrash))!).Ids);
        Assert.Equal("2 items are back where they were.", model.Message);
        Assert.Equal(3, drive.Items.Count);

        // Deleted for good: one question that says how many, and a yes for those it named.
        drive.SetSelection([drive.Items[0], drive.Items[2]]);
        drive.StartDeleteCommand.Execute(null);
        Assert.StartsWith("Delete these 2 items for good, folders with everything in them? This cannot be undone", drive.DeleteQuestion, StringComparison.Ordinal);
        Headless.Settle();
        Headless.Screenshot(window, "10k-drive-trash-several-delete");
        Assert.Empty(Sent(service, Methods.DeleteFromTrash));
        await drive.ConfirmDeleteCommand.ExecuteAsync(null);
        Assert.Equal(["t2", "t4"], ((RemoteIdsRequest)Assert.Single(Sent(service, Methods.DeleteFromTrash))!).Ids);
        Assert.Equal("2 items deleted for good.", model.Message);
        Assert.Equal(["scan 3.pdf"], drive.Items.Select(i => i.Name));
    });
}
