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

        // "Share…" in a file manager: the same, with the item's share box opened.
        Assert.Equal([ShowCommand.ShareOption, "/home/jamie/My Sync/a.txt"], ShowCommand.WindowArguments(["share", "file:///home/jamie/My%20Sync/a.txt"])!);
        Assert.Null(ShowCommand.WindowArguments(["share"]));
        Assert.Equal([ShowCommand.CopyLinkOption, "/home/jamie/a.txt"], ShowCommand.WindowArguments(["copy-link", "/home/jamie/a.txt"])!);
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

        // "Share…": the item, with its share box open; nothing shared until the user chooses to.
        await model.ShowLocalPathAsync("/home/jamie/Sync/Papers/will.odt", share: true);
        Assert.Equal("will.odt", model.Drive.Selected?.Name);
        Assert.True(model.Drive.IsSharing);
        Assert.Equal("Share \"will.odt\"", model.Drive.ShareHeading);
        Assert.DoesNotContain(service.Calls, c => c.Method is Methods.CreateDriveLink or Methods.ShareWith);
        model.Drive.CancelModeCommand.Execute(null);

        // "Copy link": a link made (the item had none), copied, and shown in its share box.
        string? copied = null;
        model.Drive.CopyText = text =>
        {
            copied = text;

            return Task.CompletedTask;
        };
        await model.ShowLocalPathAsync("/home/jamie/Sync/Papers/will.odt", copyLink: true);
        var made = Assert.Single(service.Calls, c => c.Method == Methods.CreateDriveLink);
        Assert.Equal(new DriveLinkRequest("w1", null, null), made.Parameters);
        Assert.Equal(service.Links["w1"].Url, copied);
        Assert.True(model.Drive.HasLink);

        // Again: the link it has is copied; no other is made.
        copied = null;
        model.Drive.CancelModeCommand.Execute(null);
        await model.ShowLocalPathAsync("/home/jamie/Sync/Papers/will.odt", copyLink: true);
        Assert.Single(service.Calls, c => c.Method == Methods.CreateDriveLink);
        Assert.Equal(service.Links["w1"].Url, copied);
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
    public Task Settings_offers_Dolphin_s_marks_and_menu_only_where_Dolphin_is_and_says_when_the_marks_show() => Headless.RunAsync(async () =>
    {
        var home = Path.Combine(Path.GetTempPath(), "dad-dolphin-settings-" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            // Plasma 6 with a new enough Qt, and a build that carries the plugin.
            var libraries = Path.Combine(home, "usr-lib");
            Directory.CreateDirectory(libraries);
            File.WriteAllText(Path.Combine(libraries, "libQt6Core.so.6.10.1"), string.Empty);
            File.WriteAllText(Path.Combine(libraries, "libKF6KIOCore.so.6"), string.Empty);
            var plugin = Path.Combine(home, "dadrive_overlay.so");
            File.WriteAllText(plugin, "the plugin");

            var (window, model) = Headless.Open(new FakeService { State = FakeService.Busy() });
            var settings = model.Settings;
            settings.Dolphin = new Services.DolphinExtension(home, Path.Combine(home, "data"), Path.Combine(home, "config"), plugin, [libraries], name => name == "XDG_CURRENT_DESKTOP" ? "KDE" : null);
            settings.DolphinAvailable = true;
            model.SelectedPage = settings;
            Headless.Settle();
            Assert.False(settings.DolphinOn);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.IsEffectivelyVisible && text.Text == "Marks and a DA Drive menu in Dolphin");

            settings.DolphinOn = true;
            await settings.DolphinSettled;
            Headless.Settle();
            Assert.True(settings.Dolphin.IsOn);
            Assert.True(File.Exists(settings.Dolphin.PluginFile));
            Assert.Null(model.Message);

            // This session was not told of the plugin folder at login: the marks come with the next one, and it says so.
            Assert.Equal("The marks show in Dolphin from your next login.", settings.DolphinNote);
            Headless.Screenshot(window, "11d-settings-dolphin");

            settings.DolphinOn = false;
            await settings.DolphinSettled;
            Headless.Settle();
            Assert.False(settings.Dolphin.IsOn);
            Assert.False(File.Exists(settings.Dolphin.PluginFile));
            Assert.Null(settings.DolphinNote);

            // A Qt older than the plugin's: the menu only, and why.
            File.Delete(Path.Combine(libraries, "libQt6Core.so.6.10.1"));
            File.WriteAllText(Path.Combine(libraries, "libQt6Core.so.6.7.3"), string.Empty);
            settings.Dolphin = new Services.DolphinExtension(home, Path.Combine(home, "data"), Path.Combine(home, "config"), plugin, [libraries], name => name == "XDG_CURRENT_DESKTOP" ? "KDE" : null);
            Assert.Equal("Here, only the menu: the marks need Qt 6.8 or later, and this system has Qt 6.7.3.", settings.DolphinNote);

            // Where there is no Dolphin, nothing is offered for it.
            settings.DolphinAvailable = false;
            Headless.Settle();
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), text => text.IsEffectivelyVisible && text.Text == "Marks and a DA Drive menu in Dolphin");
        }
        finally
        {
            if (Directory.Exists(home))
            {
                Directory.Delete(home, recursive: true);
            }
        }
    });
}
