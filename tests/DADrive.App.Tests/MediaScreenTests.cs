// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using DADrive.App.ViewModels;
using DADrive.App.Views;
using DADrive.Ipc;

namespace DADrive.App.Tests;

public sealed class MediaScreenTests
{
    [Theory]
    [InlineData(760, 520)]
    [InlineData(1040, 700)]
    public Task Computers_navigation_and_photos_are_usable_while_transfers_are_listed(int width, int height) => Headless.RunAsync(async () =>
    {
        var transfers = Enumerable.Range(1, 8).Select(id =>
            new TransferInfo(id, $"photo-{id}.jpg", TransferDirection.Download, ActivityStatus.Done, 1, null)).ToArray();
        var service = new FakeService { State = FakeService.Busy() with { Transfers = transfers } };
        service.Drive[Methods.Computers] = [new("pc", Methods.Computers, "Desk", true, null, null)];
        service.Drive[PhotosIds.Timeline] = [new("photo:1", PhotosIds.Timeline, "trip.jpg", false, 1500, null)];
        service.Drive[PhotosIds.Albums] = [new("album:1", PhotosIds.Albums, "Holiday", true, null, null)];
        var (window, model) = Headless.Open(service);
        try
        {
            window.Width = width;
            window.Height = height;
            model.SelectedPage = model.Drive;
            await model.Drive.ShowComputersCommand.ExecuteAsync(null);
            Headless.Screenshot(window, $"computers-{width}");
            var trash = window.GetVisualDescendants().OfType<Button>().Single(b => b.Command == model.Drive.ShowTrashCommand);
            var right = trash.TranslatePoint(new Point(trash.Bounds.Width, 0), window)!.Value.X;
            model.SelectedPage = model.Photos;
            Headless.Screenshot(window, $"photos-transfers-{width}");
            var list = window.GetVisualDescendants().OfType<ListBox>().Single(b => b.Name == "ItemList");
            Assert.True(right <= window.Bounds.Width && list.Bounds.Height >= 60,
                $"Trash ends at {right} of {width} pixels. Photos list height is {list.Bounds.Height}.");

            model.Photos.Selected = Assert.Single(model.Photos.Items);
            await model.Photos.StartAddToAlbumCommand.ExecuteAsync(null);
            Headless.Screenshot(window, $"photos-choose-album-{width}");
            var add = window.GetVisualDescendants().OfType<Button>().Single(b => b.Command == model.Photos.ConfirmAddToAlbumCommand);
            var actions = window.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "Actions");
            Assert.InRange(add.TranslatePoint(default, actions)!.Value.Y, 0, actions.Bounds.Height - add.Bounds.Height);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task A_late_album_listing_cannot_offer_to_add_the_previous_selection() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        service.Drive[PhotosIds.Timeline] = [
            new("photo:1", PhotosIds.Timeline, "trip.jpg", false, 1500, null),
            new("photo:2", PhotosIds.Timeline, "work.jpg", false, 2500, null)];
        service.Drive[PhotosIds.Albums] = [new("album:1", PhotosIds.Albums, "Holiday", true, null, null)];
        var photos = new MainWindowViewModel(service, () => { }).Photos;
        await photos.ShownAsync();
        photos.Selected = photos.Items[0];
        var release = service.Held[Methods.ListDrive] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = photos.StartAddToAlbumCommand.ExecuteAsync(null);
        photos.Selected = photos.Items[1];
        release.TrySetResult();
        await pending;
        Assert.False(photos.IsChoosingAlbum);
        Assert.Empty(photos.AlbumChoices);
    });

    [Fact]
    public Task The_private_albums_window_closes_when_the_account_is_signed_out() => Headless.RunAsync(() =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var model = new MainWindowViewModel(service, () => { });
        var window = new MainWindow { DataContext = model };
        window.Show();
        try
        {
            Assert.True(model.ShowShell);
            var modal = new PrivateAlbums(model.Photos);
            modal.Show(window);
            Headless.Settle();
            Assert.True(modal.IsVisible);
            service.Set(FakeService.SignedOut());
            Headless.Settle();
            Assert.False(modal.IsVisible);
        }
        finally { window.Close(); }
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_late_My_files_lookup_cannot_replace_the_computer_folder_chosen_for_sync() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        service.Drive[Methods.Computers] = [new("pc", Methods.Computers, "Desk", true, null, null)];
        service.Drive["pc"] = [new("work", "pc", "Work", true, null, null)];
        var folders = new FoldersViewModel(service, _ => { });
        folders.StartAddingCommand.Execute(null);
        folders.LocalPath = "/home/jamie/Work";
        await folders.NextCommand.ExecuteAsync(null);

        var release = service.Held[Methods.DriveRoot] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = folders.Picker.MyFilesCommand.ExecuteAsync(null);
        Assert.False(folders.NextCommand.CanExecute(null));
        await folders.Picker.ComputersCommand.ExecuteAsync(null);
        Assert.Equal("Computers", folders.ChosenLabel);
        await folders.Picker.OpenCommand.ExecuteAsync(Assert.Single(folders.Picker.Folders));
        folders.Picker.Selected = Assert.Single(folders.Picker.Folders);
        release.TrySetResult();
        await pending;
        Assert.Equal("work", folders.Picker.ChosenId);
        Assert.Equal("Work", folders.ChosenLabel);
    });

    /// <summary>
    /// Live-readiness review of 16 December (first review, finding 4): the path chosen was sent trimmed, so a folder
    /// whose name ends in a space was added as its neighbour without the space, if there was one, which was then synced
    /// in its place. It is sent as it was chosen.
    /// </summary>
    [Fact]
    public Task A_folder_whose_name_ends_in_a_space_is_added_as_chosen_not_as_its_neighbour() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var folders = new FoldersViewModel(service, _ => { });
        folders.StartAddingCommand.Execute(null);
        folders.LocalPath = "/home/jamie/Work ";
        await folders.NextCommand.ExecuteAsync(null);
        folders.Picker.Selected = folders.Picker.Folders.First(f => f.Id == "docs");
        await folders.NextCommand.ExecuteAsync(null);
        Assert.Equal("/home/jamie/Work ", Assert.IsType<FolderRequest>(service.Calls.Last(c => c.Method == Methods.PreviewFolder).Parameters).LocalPath);
        await folders.AddCommand.ExecuteAsync(null);
        Assert.Equal("/home/jamie/Work ", Assert.IsType<FolderRequest>(service.Calls.Last(c => c.Method == Methods.AddFolder).Parameters).LocalPath);
    });

    [Fact]
    public Task A_folder_created_after_the_preview_cannot_redirect_the_sync() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var folders = new FoldersViewModel(service, _ => { });
        folders.StartAddingCommand.Execute(null);
        folders.LocalPath = "/home/jamie/Work";
        await folders.NextCommand.ExecuteAsync(null);
        var release = service.Held[Methods.CreateDriveFolder] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        folders.Picker.NewFolderName = "Other";
        var creating = folders.Picker.CreateFolderCommand.ExecuteAsync(null);
        folders.Picker.Selected = folders.Picker.Folders.First(f => f.Id == "docs");
        await folders.NextCommand.ExecuteAsync(null);
        var previewed = Assert.IsType<FolderRequest>(service.Calls.Last(c => c.Method == Methods.PreviewFolder).Parameters);
        Assert.Equal("docs", previewed.RemoteFolderId);

        release.TrySetResult();
        await creating;
        Assert.Equal("Documents", folders.RemoteSummary);
        await folders.AddCommand.ExecuteAsync(null);
        Assert.Equal(previewed, Assert.IsType<FolderRequest>(service.Calls.Last(c => c.Method == Methods.AddFolder).Parameters));
    });

    [Fact]
    public Task Computers_are_shown_read_only_and_my_files_comes_back_where_it_was() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var drive = new DriveViewModel(service, _ => { });
        var item = new DriveItemInfo("id", "place", "notes.txt", false, 4, null);
        service.Drive["root"] = [new("place", "root", "Here", true, null, null)];
        service.Drive["place"] = [item];
        service.Drive[Methods.Computers] = [new("pc", Methods.Computers, "Desk", true, null, null)];
        await drive.ShownAsync();
        await drive.OpenCommand.ExecuteAsync(drive.Items.Single(i => i.Info.Id == "place"));
        Assert.Equal("place", drive.CurrentId);
        await drive.ShowComputersCommand.ExecuteAsync(null);
        Assert.True(drive.AtComputers);
        Assert.False(drive.CanWriteHere);
        await drive.ShowMyFilesCommand.ExecuteAsync(null);
        Assert.Equal("place", drive.CurrentId);

        await drive.ShowComputersCommand.ExecuteAsync(null);
        await drive.ShowTrashCommand.ExecuteAsync(null);
        Assert.False(drive.AtComputers);
        await drive.LeaveTrashCommand.ExecuteAsync(null);
        Assert.Equal("place", drive.CurrentId);

        await drive.ShowComputersCommand.ExecuteAsync(null);
        await drive.ShowSharedCommand.ExecuteAsync(null);
        Assert.True(drive.InSharedTop);
        await drive.ShowTrashCommand.ExecuteAsync(null);
        Assert.False(drive.InShared);
        await drive.LeaveTrashCommand.ExecuteAsync(null);
        Assert.Equal("place", drive.CurrentId);

        await drive.ShowSharedByMeCommand.ExecuteAsync(null);
        await drive.ShowSharedCommand.ExecuteAsync(null);
        await drive.ShowMyFilesCommand.ExecuteAsync(null);
        Assert.Equal("place", drive.CurrentId);
    });

    [Fact]
    public Task Leaving_photos_releases_the_timeline_and_reopens_at_the_same_view() => Headless.RunAsync(() =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        service.Drive[PhotosIds.Timeline] = [.. Enumerable.Range(1, 21).Select(n =>
            new DriveItemInfo($"photo:{n}", PhotosIds.Timeline, $"{n}.jpg", false, 1500, null))];
        var model = new MainWindowViewModel(service, () => { });
        var photos = model.Photos;
        service.Drive["root"] = [new("doc", "root", "notes.txt", false, 1, null)];
        model.SelectedPage = model.Drive;
        Assert.NotEmpty(model.Drive.Items);
        model.SelectedPage = photos;
        Assert.Empty(model.Drive.Items);
        photos.TimelineCommand.Execute(null);
        Assert.Equal(6, photos.Rows.Count);
        Assert.Equal("Undated", photos.Rows[0].Heading);
        Assert.Null(photos.Rows[1].Heading);
        Assert.Contains(service.Calls, call => call.Method == Methods.StopListing);
        photos.SetSelection([photos.Items[0]]);
        model.SelectedPage = model.Overview;
        Assert.Empty(photos.Items);
        Assert.Empty(photos.Rows);
        Assert.Empty(photos.VisibleItems);
        Assert.Empty(photos.Selection);
        model.SelectedPage = photos;
        Assert.True(photos.ShowingTimeline);
        Assert.Equal(6, photos.Rows.Count);
        return Task.CompletedTask;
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
    public async Task Closing_the_dialog_stops_its_own_private_save_without_resending_the_passphrase()
    {
        var service = new FakeService { State = FakeService.Busy() };
        var drive = new DriveViewModel(service, _ => { });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var request = new PrivatePhotoRequest("save", "an album passphrase", "photo", "Album");
        double shown = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => drive.SavePrivateAsync(request, value =>
        {
            shown = value;
            cancel.Cancel();
        }, cancel.Token));
        Assert.Equal(0.4, shown);
        var checks = service.Calls.Where(c => c.Method == Methods.PrivateSaveStatus)
            .Select(c => Assert.IsType<PrivateSaveRequest>(c.Parameters)).ToArray();
        Assert.Equal(2, checks.Length);
        Assert.Equal(checks[0] with { Stop = true }, checks[1]);
    }

    [Fact]
    public Task All_queued_transfers_remain_reachable_even_when_the_oldest_is_paused() => Headless.RunAsync(() =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        var drive = new DriveViewModel(service, _ => { });
        var transfers = Enumerable.Range(1, 14).Select(id => new TransferInfo(id, $"file-{id}", TransferDirection.Download,
            ActivityStatus.InProgress, 0.1, null, Pause: id == 1 ? PauseState.Paused : PauseState.Running)).ToArray();
        drive.Update(service.State with { Transfers = transfers });
        Assert.Equal(8, drive.Transfers.Count);
        drive.ToggleTransfersCommand.Execute(null);
        Assert.Equal(14, drive.Transfers.Count);
        var paused = drive.Transfers.Single(t => t.Id == 1);
        Assert.Equal("Resume", paused.PauseButton);
        transfers[4] = transfers[4] with { Status = ActivityStatus.Done };
        drive.Update(service.State with { Transfers = transfers });
        Assert.Same(paused, drive.Transfers.Last());
        drive.ToggleTransfersCommand.Execute(null);
        Assert.Equal(8, drive.Transfers.Count);
        drive.Update(service.State with { Transfers = [] });
        Assert.Null(drive.MoreTransfers);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(760)]
    [InlineData(1040)]
    public Task Detailed_progress_leaves_room_to_cancel_and_confirm(int width) => Headless.RunAsync(() =>
    {
        var transfer = new TransferInfo(1, "archive.zip", TransferDirection.Download, ActivityStatus.InProgress,
            0.4, null, File: new FileProgress(52L << 30, false, 180000), Pause: PauseState.Running);
        var service = new FakeService { State = FakeService.Busy() with { Transfers = [transfer] } };
        var (window, model) = Headless.Open(service);
        try
        {
            window.Width = width;
            model.SelectedPage = model.Drive;
            var row = Assert.Single(model.Drive.Transfers);
            CheckButton("Cancel");
            row.CancelCommand.Execute(null);
            CheckButton("Stop");
            CheckButton("Keep");

            void CheckButton(string caption)
            {
                Headless.Settle();
                var button = window.GetVisualDescendants().OfType<Button>().Single(b =>
                    b.IsEffectivelyVisible && b.DataContext == row && Equals(b.Content, caption));
                var right = button.TranslatePoint(new Point(button.Bounds.Width, 0), window)!.Value.X;
                Assert.True(button.Bounds.Width > 0 && right <= window.Bounds.Width, $"{caption} at {right} in a {width} pixel window");
            }
        }
        finally { window.Close(); }
        return Task.CompletedTask;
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
    public void A_comparison_of_originals_reads_on_its_own_line_and_says_what_it_found()
    {
        var comparing = new TransferInfo(4, "Comparing 3 originals", TransferDirection.Other, ActivityStatus.Waiting, 0, null);
        var row = new TransferItemViewModel(comparing, () => Task.CompletedTask);
        Assert.Equal("Waiting", row.What);
        row.Update(comparing with { Status = ActivityStatus.InProgress, Progress = 0.4 });
        Assert.Equal(("Reading…", 40d, true), (row.What, row.Progress, row.CanCancel));
        row.Update(row.Info with { Status = ActivityStatus.Done, Progress = 1, Outcome = "The same, byte for byte (SHA-256)" });
        Assert.Equal(("The same, byte for byte (SHA-256)", false), (row.What, row.CanCancel));
        row.Update(row.Info with { Outcome = null });
        Assert.Equal("Done", row.What);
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
