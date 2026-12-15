// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using DADrive.App.ViewModels;
using DADrive.Ipc;

namespace DADrive.App.Tests;

/// <summary>
/// A copy of a Drive folder as it was at an earlier moment, from Proton's versions and trash: asked for on the Drive
/// page (the moment, and where the copy goes), and shown from then on where every put-back and copy is, on the Folders
/// page, with no sync folder of its own.
/// </summary>
public sealed class DriveCopyScreenTests
{
    [Theory]
    [InlineData(1040)]
    [InlineData(760)]
    public Task A_copy_as_it_was_is_asked_for_on_the_Drive_page_and_shown_and_started_on_the_Folders_page(int width) => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() with { Folders = [] }, VersionLimits = new VersionLimitsInfo(7, 10) };
        var (window, model) = Headless.Open(service);
        window.Width = width;
        var drive = model.Drive;
        var now = new DateTime(2026, 12, 15, 10, 30, 0, DateTimeKind.Utc);
        drive.UtcNow = () => now;
        model.SelectedPage = drive;
        await drive.ShownAsync();

        // Of the folder selected; of a file, or of several items, it is not offered.
        Assert.True(drive.CanCopyAsItWas);
        drive.Selected = drive.Items.Single(i => i.Name == "notes.md");
        Assert.False(drive.CanCopyAsItWas);
        drive.SetSelection([drive.Items[0], drive.Items[1]]);
        Assert.False(drive.CanCopyAsItWas);
        drive.Selected = drive.Items.Single(i => i.Name == "Documents");
        Assert.True(drive.CanCopyAsItWas);
        await drive.StartAsItWasCommand.ExecuteAsync(null);
        Assert.True(drive.IsPickingAsItWas && drive.IsPrompting);
        Assert.StartsWith("A copy of \"Documents\" as it was at an earlier moment, in a folder on this computer.", drive.AsItWasHeading, StringComparison.Ordinal);
        Assert.Contains("Nothing on your Drive is changed", drive.AsItWasHeading, StringComparison.Ordinal);
        Assert.StartsWith("Proton keeps old versions for 7 days, at most 10 old versions of a file for your account.", drive.AsItWasLimitsText, StringComparison.Ordinal);
        Assert.Equal((now.ToLocalTime().Date, new TimeSpan(now.ToLocalTime().Hour, now.ToLocalTime().Minute, 0)), (drive.AsItWasDate, drive.AsItWasTime));
        Assert.Null(drive.AsItWasWarning);
        Assert.Equal("Choose the folder to make the copy in.", drive.AsItWasToText);

        // Nothing is asked of the service until both are chosen.
        await drive.LookAsItWasCommand.ExecuteAsync(null);
        Assert.Equal("Choose the folder to make the copy in.", model.Message);
        Assert.DoesNotContain(service.Calls, c => c.Method == Methods.LookForDriveCopy);
        model.DismissMessageCommand.Execute(null);

        // A moment longer ago than Proton keeps old versions is said at once.
        drive.AsItWasDate = now.ToLocalTime().Date.AddDays(-9);
        drive.AsItWasTime = new TimeSpan(9, 0, 0);
        Assert.StartsWith("That is longer ago than Proton keeps old versions (7 days)", drive.AsItWasWarning, StringComparison.Ordinal);
        drive.AsItWasTo = "/media/jamie/Backup";
        Assert.Equal("Into a new folder in /media/jamie/Backup", drive.AsItWasToText);
        Headless.Settle();
        Headless.Screenshot(window, $"10p-drive-copy-as-it-was-{width}");
        var look = window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Look" && b.IsEffectivelyVisible);
        Assert.True(look.TranslatePoint(new Point(look.Bounds.Width, 0), window)!.Value.X <= window.Bounds.Width + 0.5, $"Look runs off a window {width} wide");

        // Looked at: the request names the Drive folder, the moment and the place; and the page where it shows is opened.
        await drive.LookAsItWasCommand.ExecuteAsync(null);
        var asked = Assert.IsType<DriveCopyRequest>(service.Calls.Last(c => c.Method == Methods.LookForDriveCopy).Parameters);
        var moment = DateTime.SpecifyKind(now.ToLocalTime().Date.AddDays(-9) + new TimeSpan(9, 0, 0), DateTimeKind.Local).ToUniversalTime();
        Assert.Equal(new DriveCopyRequest("docs", moment, "/media/jamie/Backup"), asked);
        Assert.False(drive.IsPrompting);
        Assert.Same(model.Folders, model.SelectedPage);

        // What the look found, by itself above the folders: it is of no sync folder.
        var ready = new RestoreInfo(RestoreInfo.DriveFolder, moment, "ready",
            "A copy of \"Documents\" as it was on 6 Dec 2026, 09:00, worked out from the versions and the trash Proton keeps: 6 files in 1 folder, about 1.2 MB by their sizes now, goes into a new folder \"Documents as it was on 6 Dec 2026 at 09.00\" in /media/jamie/Backup. Nothing on your Drive is changed. 2 files were changed after then: for each, its newest version from before is looked for as the copy is made.",
            ["Not in the copy: Album: this folder went to the Drive's trash after then, and what is in a folder cannot be listed while it is there. Restore it from the trash (Drive page, Open the trash), then make the copy again", "Made after then, so not in the copy: README_DECRYPT.txt"],
            null, VersionsUnforeseen: 2, CopyTo: "/media/jamie/Backup", FolderName: "Documents", FromDrive: true);
        service.Set(service.State! with { Restore = ready });
        var shown = Assert.IsType<FolderItemViewModel>(model.Folders.DetachedRestore);
        Assert.Equal("Documents, on your Drive: a copy as it was, from Proton's versions and trash", model.Folders.DetachedRestoreTitle);
        Assert.True(shown.IsRestoreReady && shown.CanStartRestore && shown.OffersOldest);
        Assert.Equal("Make the copy", shown.StartRestoreLabel);
        Headless.Settle();
        Headless.Screenshot(window, $"10q-drive-copy-looked-at-{width}");
        var start = window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Make the copy" && b.IsEffectivelyVisible);
        Assert.True(start.TranslatePoint(new Point(start.Bounds.Width, 0), window)!.Value.X <= window.Bounds.Width + 0.5, $"Make the copy runs off a window {width} wide");

        // Started as any copy is, under the number that is no sync folder's; then stopped, resumed and taken away alike.
        await shown.StartRestoreCommand.ExecuteAsync(null);
        Assert.Equal(new CopyStartRequest(RestoreInfo.DriveFolder, moment, "/media/jamie/Backup", false), Assert.IsType<CopyStartRequest>(service.Calls.Last(c => c.Method == Methods.StartCopy).Parameters));
        var stopped = ready with { Stage = "stopped", Text = "Stopped. 2 of 6 files had arrived.", Details = [], CanResume = true };
        service.Set(service.State! with { Restore = stopped });
        Assert.True(model.Folders.DetachedRestore!.CanResumeCopy);
        await model.Folders.DetachedRestore.ResumeCopyCommand.ExecuteAsync(null);
        Assert.Equal(2, service.Calls.Count(c => c.Method == Methods.StartCopy));
        service.Set(service.State! with { Restore = null });
        Assert.Null(model.Folders.DetachedRestore);
    });
}
