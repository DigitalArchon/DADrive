// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.VisualTree;
using DADrive.Ipc;

namespace DADrive.App.Tests;

/// <summary>Downloading from a public link someone gave, on the Drive page.</summary>
public sealed class DrivePublicLinkScreenTests
{
    private const string Address = "https://drive.proton.me/urls/ABCDEF1234#Abc123def456";

    [Fact]
    public Task Changing_a_link_forgets_its_password_and_ignores_a_late_answer() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        service.PublicLinks[Address] = (new PublicLinkInfo(false, "Holiday", true, null), "first");
        var (_, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        drive.StartVisitCommand.Execute(null);
        drive.VisitAddress = Address;
        await drive.OpenVisitCommand.ExecuteAsync(null);
        drive.VisitPassword = "first";
        var answer = service.Held[Methods.OpenPublicLink] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = drive.OpenVisitCommand.ExecuteAsync(null);
        drive.VisitAddress = "https://drive.proton.me/urls/OTHER#second";
        Assert.Empty(drive.VisitPassword);
        Assert.False(drive.VisitNeedsPassword);
        answer.SetResult();
        await opening;
        Assert.Null(drive.Visit);
        Assert.False(drive.CanDownloadVisit);
        await drive.DownloadVisitAsync("/home/jamie/Downloads");
        Assert.Empty(service.LinkDownloads);
    });

    [Fact]
    public Task A_link_is_opened_its_password_asked_for_only_when_it_needs_one_and_what_it_gives_downloaded() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        service.PublicLinks[Address] = (new PublicLinkInfo(false, "Holiday", true, null), "correct horse");
        var (window, model) = Headless.Open(service);
        var drive = model.Drive;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        Button? Named(string text) => window.GetVisualDescendants().OfType<Button>().SingleOrDefault(b => b.IsEffectivelyVisible
            && (Equals(b.Content, text) || b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text)));

        drive.StartVisitCommand.Execute(null);
        Headless.Settle();
        Assert.True(drive.IsVisiting);
        Assert.False(drive.VisitNeedsPassword);
        Assert.False(Named("Download it…")!.IsEffectivelyEnabled);

        // Opened: it needs its owner's password, which is then asked for.
        drive.VisitAddress = Address;
        await drive.OpenVisitCommand.ExecuteAsync(null);
        Headless.Settle();
        Assert.True(drive.VisitNeedsPassword);
        Assert.Contains("needs the password", drive.VisitText, StringComparison.Ordinal);
        Assert.False(drive.CanDownloadVisit);

        // A wrong one is said; the right one says what the link gives.
        drive.VisitPassword = "wrong horse";
        await drive.OpenVisitCommand.ExecuteAsync(null);
        Assert.Equal("That password does not open the link.", model.Message);
        drive.VisitPassword = "correct horse";
        await drive.OpenVisitCommand.ExecuteAsync(null);
        Headless.Settle();
        Assert.True(drive.CanDownloadVisit);
        Assert.Contains("the folder \"Holiday\"", drive.VisitText, StringComparison.Ordinal);
        Headless.Screenshot(window, "10m-drive-public-link");

        await drive.DownloadVisitAsync("/home/jamie/Downloads");
        Assert.Equal([new PublicLinkDownloadRequest(Address, "correct horse", "/home/jamie/Downloads")], service.LinkDownloads);
        Assert.False(drive.IsVisiting);
        Assert.Contains("\"Holiday\" is being downloaded from the link", model.Message, StringComparison.Ordinal);

        // Opened again with another address: nothing of the earlier one is kept.
        drive.StartVisitCommand.Execute(null);
        Assert.Equal(string.Empty, drive.VisitAddress);
        Assert.Null(drive.Visit);
    });
}
