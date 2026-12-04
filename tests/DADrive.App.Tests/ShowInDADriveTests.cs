// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.VisualTree;
using DADrive.Ipc;

namespace DADrive.App.Tests;

/// <summary>
/// "Show in DA Drive" from a file manager: <c>dadrive show &lt;path&gt;</c> opens the window on the Drive page, at the
/// item. Settings offers Nemo's extension only where Nemo can run it, and Dolphin's menu only where Dolphin is.
/// </summary>
public sealed class ShowInDADriveTests
{
    [Fact]
    public void The_command_takes_one_path_as_it_is_or_as_a_file_address()
    {
        Assert.Equal([ShowCommand.Option, "/home/jamie/My Sync/50% done.txt"], ShowCommand.WindowArguments(["show", "file:///home/jamie/My%20Sync/50%25%20done.txt"])!);
        Assert.Equal([ShowCommand.Option, "/home/jamie/50%20done.txt"], ShowCommand.WindowArguments(["show", "/home/jamie/50%20done.txt"])!);
        Assert.Equal([ShowCommand.Option, Path.GetFullPath("Sync/notes.txt")], ShowCommand.WindowArguments(["show", "Sync/notes.txt"])!);
        Assert.Null(ShowCommand.WindowArguments(["show"]));
        Assert.Null(ShowCommand.WindowArguments(["show", "a", "b"]));
        Assert.Null(ShowCommand.WindowArguments(["show", string.Empty]));
    }

    [Fact]
    public Task A_path_opens_the_Drive_page_at_its_item_and_a_sync_folder_opens_its_own_folder() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var changed = new DateTime(2026, 12, 1, 9, 30, 0, DateTimeKind.Utc);
        service.Drive["papers"] = [new DriveItemInfo("t1", "papers", "tax.txt", false, 312, changed), new DriveItemInfo("w1", "papers", "will.odt", false, 48_000, changed)];
        service.Drive["sync"] = [new DriveItemInfo("papers", "sync", "Papers", true, null, changed)];
        service.Paths["papers"] = new DrivePathInfo([new DrivePlaceInfo("root", "My files"), new DrivePlaceInfo("sync", "Sync"), new DrivePlaceInfo("papers", "Papers")]);
        service.Paths["sync"] = new DrivePathInfo([new DrivePlaceInfo("root", "My files"), new DrivePlaceInfo("sync", "Sync")]);
        service.DriveItems["/home/jamie/Sync/Papers/will.odt"] = new DriveItemOfPathInfo("papers", "w1");
        service.DriveItems["/home/jamie/Sync"] = new DriveItemOfPathInfo("sync", null);
        var (window, model) = Headless.Open(service);
        model.SelectedPage = model.Folders;

        await model.ShowLocalPathAsync("/home/jamie/Sync/Papers/will.odt");
        Assert.Same(model.Drive, model.SelectedPage);
        Assert.Equal(["My files", "Sync", "Papers"], model.Drive.Path.Select(c => c.Name));
        Assert.Equal("will.odt", model.Drive.Selected?.Name);
        Headless.Settle();
        Headless.Screenshot(window, "10f-drive-shown-from-the-file-manager");

        await model.ShowLocalPathAsync("/home/jamie/Sync");
        Assert.Equal(["My files", "Sync"], model.Drive.Path.Select(c => c.Name));
        Assert.Null(model.Drive.Selected);
        Assert.Null(model.Message);

        // Not in a sync folder: said, and the page stays where it was.
        await model.ShowLocalPathAsync("/home/jamie/Elsewhere/a.txt");
        Assert.Equal("That is not in one of DA Drive's sync folders.", model.Message);
        Assert.Equal(["My files", "Sync"], model.Drive.Path.Select(c => c.Name));
    });

    [Fact]
    public Task Settings_offers_Nemo_s_marks_only_where_Nemo_can_run_them_and_writes_them_when_turned_on() => Headless.RunAsync(async () =>
    {
        var dataHome = Path.Combine(Path.GetTempPath(), "dad-nemo-settings-" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            var (window, model) = Headless.Open(new FakeService { State = FakeService.Busy() });
            var settings = model.Settings;
            settings.Nemo = new Services.NemoExtension(dataHome);
            settings.NemoAvailable = true;
            model.SelectedPage = settings;
            Headless.Settle();
            Assert.False(settings.NemoMarks);
            Headless.Screenshot(window, "11c-settings-nemo");

            settings.NemoMarks = true;
            await settings.NemoSettled;
            Headless.Settle();
            Assert.True(settings.Nemo.IsOn);
            Assert.Null(model.Message);
            settings.NemoMarks = false;
            await settings.NemoSettled;
            Headless.Settle();
            Assert.False(settings.Nemo.IsOn);
        }
        finally
        {
            if (Directory.Exists(dataHome))
            {
                Directory.Delete(dataHome, recursive: true);
            }
        }
    });

    [Fact]
    public Task Settings_offers_a_Dolphin_menu_only_where_Dolphin_is_and_writes_it_when_turned_on() => Headless.RunAsync(async () =>
    {
        var dataHome = Path.Combine(Path.GetTempPath(), "dad-dolphin-settings-" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            var (window, model) = Headless.Open(new FakeService { State = FakeService.Busy() });
            var settings = model.Settings;
            settings.Dolphin = new Services.DolphinMenu(dataHome);
            settings.DolphinAvailable = true;
            model.SelectedPage = settings;
            Headless.Settle();
            Assert.False(settings.DolphinMenuOn);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.IsEffectivelyVisible && text.Text == "A DA Drive menu in Dolphin");
            Headless.Screenshot(window, "11d-settings-dolphin");

            settings.DolphinMenuOn = true;
            await settings.DolphinSettled;
            Headless.Settle();
            Assert.True(settings.Dolphin.IsOn);
            Assert.Null(model.Message);
            settings.DolphinMenuOn = false;
            await settings.DolphinSettled;
            Headless.Settle();
            Assert.False(settings.Dolphin.IsOn);

            // Where there is no Dolphin, nothing is offered for it.
            settings.DolphinAvailable = false;
            Headless.Settle();
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), text => text.IsEffectivelyVisible && text.Text == "A DA Drive menu in Dolphin");
        }
        finally
        {
            if (Directory.Exists(dataHome))
            {
                Directory.Delete(dataHome, recursive: true);
            }
        }
    });
}
