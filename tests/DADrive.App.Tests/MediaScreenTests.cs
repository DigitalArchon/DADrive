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
    public Task Lock_covers_the_account_and_clears_search_and_secret_fields() => Headless.RunAsync(() =>
    {
        var service = new FakeService { State = FakeService.Busy() with { HasAppLock = true } };
        var model = new MainWindowViewModel(service, () => { });
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            model.Drive.SearchName = "sensitive";
            model.Settings.LockPassword = "secret";
            service.Set(FakeService.SignedOut() with { HasAppLock = true, AppLocked = true });
            Headless.Settle();
            Assert.True(model.AppLocked);
            Assert.False(model.ShowShell);
            Assert.False(model.ShowWelcome);
            Assert.Empty(model.Drive.SearchName);
            Assert.Empty(model.Settings.LockPassword);
            Headless.Screenshot(window, "locked");
            service.Set(FakeService.Busy() with { HasAppLock = true });
            Assert.True(model.ShowShell);
            var modal = new PrivateAlbums(model.Photos);
            modal.Show(window);
            Headless.Settle();
            service.Set(FakeService.SignedOut() with { HasAppLock = true, AppLocked = true });
            Headless.Settle();
            Assert.False(modal.IsVisible);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task Search_opens_the_containing_folder_and_computers_go_back_to_my_files() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var drive = new DriveViewModel(service, _ => { });
        var item = new DriveItemInfo("id", "place", "notes.txt", false, 4, null);
        service.Drive["root"] = [];
        service.Drive["place"] = [item];
        service.Drive["search"] = [item with { SearchPath = [new("root", "My files"), new("place", "Here")] }];
        service.Drive[Methods.Computers] = [new("pc", Methods.Computers, "Desk", true, null, null)];
        await drive.ShownAsync();
        drive.SearchName = "notes";
        await drive.SearchCommand.ExecuteAsync(null);
        await drive.LocateCommand.ExecuteAsync(Assert.Single(drive.Results));
        Assert.Equal("notes.txt", drive.Selected?.Name);
        await drive.ShowComputersCommand.ExecuteAsync(null);
        Assert.True(drive.AtComputers);
        Assert.False(drive.CanWriteHere);
        await drive.ShowMyFilesCommand.ExecuteAsync(null);
        Assert.Equal("place", drive.CurrentId);
    });

    [Fact]
    public Task Gallery_pages_and_filters_never_leave_hidden_targets_selected() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var drive = new DriveViewModel(service, _ => { }, photos: true);
        var date = new DateTime(2026, 2, 10, 12, 0, 0, DateTimeKind.Local);
        DriveItemInfo Item(string name, string? match = null) =>
            new("photo:" + name, PhotosIds.Timeline, name, false, 1500, date, PhotoMatch: match);
        service.Drive[PhotosIds.Timeline] = [Item("bay.jpg", "a"), Item("BAY.NEF"), Item("other name.jpg", "a"),
            Item("clip.MP4"), Item("held.jpg", "a") with { Held = true }, Item("bay.cr2") with { ModifiedUtc = date.AddDays(-1) },
            .. Enumerable.Range(1, 25).Select(n => Item($"island-{n}.png"))];
        await drive.ShownAsync();
        var view = new DriveView { DataContext = drive };
        var window = new Window { Width = 990, Height = 750, Content = view };
        window.Show();
        try
        {
            drive.ToggleGalleryCommand.Execute(null);
            Headless.Settle();
            var grid = view.FindControl<ListBox>("PhotoGrid")!;
            Assert.True(grid.IsVisible);
            Assert.Equal(24, grid.ItemCount);
            grid.SelectedIndex = 0;
            Assert.True(drive.HasSelection);
            Headless.Screenshot(window, "photos-gallery");
            drive.NextPhotoPageCommand.Execute(null);
            Assert.Equal(7, grid.ItemCount);
            Assert.False(drive.HasSelection);
            drive.TimelineCommand.Execute(null);
            Headless.Settle();
            Assert.Equal(31, drive.Rows.Sum(row => row.Photos.Length));
            Assert.True(view.FindControl<ListBox>("TimelineList")!.IsVisible);
            Headless.Screenshot(window, "continuous");
            drive.ToggleGalleryCommand.Execute(null);
            drive.PhotoView = 4;
            await Refresh();
            Assert.Equal(["bay.jpg", "BAY.NEF"], drive.VisibleItems.Select(i => i.Name));
            grid.SelectedIndex = 0;
            drive.SelectGroupCommand.Execute(null);
            Assert.Equal(2, drive.Selection.Count);
            drive.PhotoView = 5;
            drive.PhotoSearch = "other name";
            await Refresh();
            Assert.Equal(["bay.jpg", "other name.jpg"], drive.VisibleItems.Select(i => i.Name));
            Assert.False(drive.HasSelection);
            Assert.All(drive.VisibleItems, i => Assert.Equal("Group 1", i.ReviewGroup));
            await drive.RefreshCommand.ExecuteAsync(null);
            await Refresh();
            Assert.True(drive.ShowingGallery);
            Assert.Equal(2, grid.ItemCount);
            Assert.Equal("other name", drive.PhotoSearch);
            drive.PhotoView = 2;
            drive.PhotoSearch = "2026-02";
            await Refresh();
            Assert.Equal("clip.MP4", Assert.Single(drive.VisibleItems).Name);
            drive.PhotoSearch = "island";
            drive.Update(service.State with { Account = service.State.Account with { SignedIn = false } });
            Assert.Empty(drive.VisibleItems);
            Assert.False(drive.ShowingGallery);
            Assert.Null(drive.PhotoSearch);
        }
        finally { window.Close(); }

        async Task Refresh()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            while (drive.FindingPhotos) await Task.Delay(10, timeout.Token);
            Headless.Settle();
        }
    });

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
        var picture = viewer.FindControl<Image>("Picture")!;
        var requests = service.Calls.Count(c => c.Method == Methods.DrivePreview);
        viewer.FindControl<Button>("Larger")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.NotNull(picture.RenderTransform);
        viewer.FindControl<Button>("Fit")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Null(picture.RenderTransform);
        Assert.Equal(requests, service.Calls.Count(c => c.Method == Methods.DrivePreview));
        var slide = viewer.FindControl<Button>("Slide")!;
        slide.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal("Pause slideshow", slide.Content);
        Headless.Screenshot(viewer, "photos-preview");
        drive.Update(service.State with { Account = service.State.Account with { SignedIn = false } });
        Assert.False(viewer.IsVisible);
    });

    [Fact]
    public async Task Single_file_pause_and_resume_use_the_live_transfer()
    {
        var requests = new List<bool>();
        var transfer = new TransferInfo(1, "movie", TransferDirection.Download, ActivityStatus.InProgress,
            0.6, null, Pause: PauseState.Running);
        var row = new TransferItemViewModel(transfer, () => Task.CompletedTask,
            pause: paused => { requests.Add(paused); return Task.CompletedTask; });
        Assert.Equal("Pause", row.PauseButton);
        await row.PauseOrContinueCommand.ExecuteAsync(null);
        row.Update(transfer with { Pause = PauseState.Pausing });
        Assert.Null(row.PauseButton);
        row.Update(transfer with { Pause = PauseState.Paused });
        Assert.Equal("Resume", row.PauseButton);
        Assert.True(row.CanCancel);
        Assert.False(row.CanResume);
        await row.PauseOrContinueCommand.ExecuteAsync(null);
        Assert.Equal([true, false], requests);
        row.Update(transfer with { Status = ActivityStatus.Done });
        Assert.Null(row.PauseButton);
    }

    [Fact]
    public Task Checking_space_is_read_only_until_trim_is_chosen() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var owner = new FoldersViewModel(service, text => Assert.Fail(text));
        var info = new FolderInfo(3, "/drive", "folder", "Drive", false, FolderStatus.UpToDate, null,
            OnDemand: new OnDemandInfo(MountState.Mounted));
        var card = new FolderItemViewModel(info, owner);
        Assert.False(new FolderItemViewModel(info with { OnDemand = null }, owner).CanCheckSpace);
        Assert.False(new FolderItemViewModel(info with { Status = FolderStatus.Syncing }, owner).CanCheckSpace);
        Assert.True(card.CanCheckSpace);
        Assert.False(card.CanTrim);
        await card.CheckSpaceCommand.ExecuteAsync(null);
        Assert.Equal(new CacheRequest(3, false), service.Calls.Last().Parameters);
        Assert.True(card.CanTrim);
        Assert.Contains("10 bytes kept offline", card.SpaceText);
        await card.TrimCacheCommand.ExecuteAsync(null);
        Assert.Equal(new CacheRequest(3, true), service.Calls.Last().Parameters);
        Assert.False(card.CanTrim);
        Assert.Contains("20 bytes freed", card.SpaceText);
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
