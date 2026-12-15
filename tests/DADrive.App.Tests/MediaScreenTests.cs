// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Interactivity;
using DADrive.App.ViewModels;
using DADrive.App.Views;
using DADrive.Ipc;

namespace DADrive.App.Tests;

public sealed class MediaScreenTests
{
    [Fact]
    public Task Photos_support_navigation_and_slides_and_close_on_sign_out() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var drive = new DriveViewModel(service, _ => { }, photos: true);
        DriveItemInfo Photo(string name) => new("photo:" + name, PhotosIds.Timeline, name, false, 1500, DateTime.UtcNow);
        service.Drive[PhotosIds.Timeline] = [Photo("trip.nef"), Photo("family.jpg"), Photo("film.MP4")];
        await drive.ShownAsync();
        drive.Selected = drive.Items.Single(i => i.IsVideo);
        Assert.True(drive.CanPlay);
        Assert.False(drive.CanViewPicture);
        var photos = drive.Items.Where(i => i.IsPicture).ToList();
        Assert.Equal(2, photos.Count);
        service.Thumbnails[photos[0].Info.Id] = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAEElEQVR4nGOYYuQKRAwQCgAefgQtzq+MZgAAAABJRU5ErkJggg==");
        drive.Selected = photos[1];
        Assert.True(drive.CanViewPicture);
        Assert.False(drive.CanPlay);
        var viewer = new PhotoViewer(drive, photos, photos[1]);
        viewer.Show();
        Headless.Settle();
        var strip = viewer.FindControl<ListBox>("Strip")!;
        Assert.Equal(1, strip.SelectedIndex);
        Assert.Contains(service.Calls, c => c.Method == Methods.DrivePreview);
        viewer.FindControl<Button>("Next")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(0, strip.SelectedIndex);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (viewer.FindControl<Image>("Picture")!.Source is null) await Task.Delay(10, limit.Token);
        var slide = viewer.FindControl<Button>("Slide")!;
        slide.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal("Pause slideshow", slide.Content);
        Headless.Screenshot(viewer, "photos-preview");
        drive.Update(service.State with { Account = service.State.Account with { SignedIn = false } });
        Assert.False(viewer.IsVisible);
    });

    [Fact]
    public void A_large_transfer_says_which_pass_it_is_on()
    {
        var checking = new TransferInfo(1, "movie", TransferDirection.Upload, ActivityStatus.InProgress,
            0.5, null, File: new FileProgress(16_000_000_000, true, 100_000_000));
        var row = new TransferItemViewModel(checking, () => Task.CompletedTask);
        Assert.Contains("Checking 8 GB of 16 GB", row.What);
        Assert.Contains("100 MB/s", row.What);
        row.Update(checking with { Direction = TransferDirection.Download, File = checking.File! with { Checking = false } });
        Assert.Contains("Downloading", row.What);
        row.Update(row.Info with { Progress = 1 });
        Assert.Equal("Saving to disk…", row.What);
        row.Update(row.Info with { Status = ActivityStatus.Done });
        Assert.Equal("Downloaded", row.What);
    }

    [Fact]
    public void Held_encrypted_or_trashed_items_are_never_media_candidates()
    {
        var item = new DriveItemInfo("id", "root", "video.mp4", false, 99, null);
        Assert.True(new DriveItemViewModel(item).IsVideo);
        Assert.False(new DriveItemViewModel(item with { Held = true }).IsVideo);
        Assert.False(new DriveItemViewModel(item with { InsideEncrypted = true }).IsVideo);
        Assert.False(new DriveItemViewModel(item, inTrash: true).IsVideo);
        Assert.False(new DriveItemViewModel(item with { Name = "video.mp4.desktop" }).IsVideo);
    }
}
