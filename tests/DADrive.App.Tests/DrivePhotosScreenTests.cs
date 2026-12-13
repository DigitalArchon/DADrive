// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.VisualTree;
using DADrive.App.ViewModels;
using DADrive.Ipc;

namespace DADrive.App.Tests;

/// <summary>Proton Photos, a page of its own: the timeline, favourites and albums, and what can be done with them.</summary>
public sealed class DrivePhotosScreenTests
{
    [Fact]
    public Task Photos_are_shown_marked_as_favourites_put_into_albums_and_imported() => Headless.RunAsync(async () =>
    {
        var service = new FakeService { State = FakeService.Busy() };
        service.Drive[PhotosIds.Timeline] =
        [
            new DriveItemInfo("photo:p2", PhotosIds.Timeline, "dinner.jpg", false, 2_000_000, new DateTime(2025, 7, 16, 1, 0, 0, DateTimeKind.Utc), Favourite: true),
            new DriveItemInfo("photo:p1", PhotosIds.Timeline, "beach.jpg", false, 3_000_000, new DateTime(2025, 7, 14, 7, 30, 0, DateTimeKind.Utc)),
        ];
        service.Drive[PhotosIds.Albums] = [new DriveItemInfo("album:a1", PhotosIds.Albums, "Summer", true, null, null)];
        service.Drive["album:a1"] = [new DriveItemInfo("photo:p1", "album:a1", "beach.jpg", false, 3_000_000, null)];
        var (window, model) = Headless.Open(service);
        Button? Named(string text) => window.GetVisualDescendants().OfType<Button>().SingleOrDefault(b => b.IsEffectivelyVisible
            && (Equals(b.Content, text) || b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text)));

        // In the sidebar, after the Drive; the Drive page itself no longer leads to Photos.
        Assert.Equal(["Overview", "Folders", "Drive", "Photos", "Archive", "Settings", "Account", "About"], model.Pages.Select(p => p.Title));
        model.SelectedPage = model.Drive;
        await model.Drive.ShownAsync();
        Headless.Settle();
        Assert.Null(Named("Photos"));
        Assert.NotNull(Named("Shared with me"));

        var drive = model.Photos;
        model.SelectedPage = drive;
        await drive.ShownAsync();
        DriveItemViewModel Item(string name) => drive.Items.Single(i => i.Name == name);

        // Opened at the timeline, newest first, a favourite marked; nothing of a folder's own (New folder, Move…) is
        // offered, nor what leads elsewhere on the Drive.
        Headless.Settle();
        Assert.True(drive.InPhotos);
        Assert.Equal(["dinner.jpg", "beach.jpg"], drive.Items.Select(i => i.Name));
        Assert.Null(Named("New folder"));
        Assert.Null(Named("Move…"));
        Assert.Null(Named("Shared with me"));
        Assert.Null(Named("Trash"));
        Assert.Null(Named("My files"));
        Assert.NotNull(Named("Import photos…"));

        drive.Selected = Item("beach.jpg");
        Headless.Settle();
        Assert.True(drive.CanFavourite);
        Assert.False(drive.CanUnfavourite);
        Headless.Screenshot(window, "10n-drive-photos");
        await drive.FavouriteCommand.ExecuteAsync(null);
        Assert.Contains(service.Calls, call => call.Method == Methods.SetPhotosFavourite && call.Parameters is PhotosFavouriteRequest { Favourite: true, Ids: ["photo:p1"] });

        // Into an album, chosen from the user's albums.
        drive.Selected = Item("beach.jpg");
        await drive.StartAddToAlbumCommand.ExecuteAsync(null);
        Assert.True(drive.IsChoosingAlbum);
        drive.ChosenAlbum = drive.AlbumChoices.Single();
        await drive.ConfirmAddToAlbumCommand.ExecuteAsync(null);
        Assert.Contains(service.Calls, call => call.Method == Methods.AddToAlbum && call.Parameters is AlbumPhotosRequest { AlbumId: "album:a1", PhotoIds: ["photo:p1"] });
        Assert.Equal("1 photo in \"Summer\" now.", model.Message);

        // The albums: a new one, and one opened, imported into, and a photo taken out of it.
        await drive.ShowAlbumsCommand.ExecuteAsync(null);
        Headless.Settle();
        Assert.True(drive.InAlbums);
        drive.StartNewAlbumCommand.Execute(null);
        drive.NameInput = "Winter";
        await drive.ConfirmNameCommand.ExecuteAsync(null);
        Assert.Contains(service.Calls, call => call.Method == Methods.CreateAlbum && call.Parameters is AlbumNameRequest { Id: null, Name: "Winter" });

        await drive.OpenCommand.ExecuteAsync(Item("Summer"));
        Headless.Settle();
        Assert.True(drive.InAlbum);
        await drive.ImportPhotosAsync(["/home/jamie/Pictures/trip"]);
        Assert.Contains(service.Calls, call => call.Method == Methods.ImportPhotos && call.Parameters is PhotosImportRequest { AlbumId: "album:a1", Paths: ["/home/jamie/Pictures/trip"] });
        drive.Selected = Item("beach.jpg");
        Headless.Settle();
        service.FailedAlbumRemovals = ["photo:p1"];
        await drive.RemoveFromAlbumCommand.ExecuteAsync(null);
        Assert.Contains(service.Calls, call => call.Method == Methods.RemoveFromAlbum && call.Parameters is AlbumPhotosRequest { AlbumId: "album:a1", PhotoIds: ["photo:p1"] });
        Assert.Contains("1 of 1 could not be removed from the album", model.Message, StringComparison.Ordinal);

        // Back to all photos; the Drive page meanwhile is where it was, in the user's own files.
        await drive.ShowPhotosCommand.ExecuteAsync(null);
        Assert.Equal(PhotosIds.Timeline, drive.CurrentId);
        Assert.True(model.Drive.InOwnFolder);
        Assert.False(model.Drive.InPhotos);
    });
}
