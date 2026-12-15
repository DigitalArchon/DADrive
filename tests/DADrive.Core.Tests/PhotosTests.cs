// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DADrive.Core.Backend;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Proton Photos on the Drive page, against the stand-in through Proton's own SDK: the timeline, favourites and albums
/// listed as folders are, imports that skip what is there already, and photos and albums downloaded.
/// </summary>
public sealed class PhotosTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    private FakeDrive Server => _drive.Proton.Drive;

    private string Folder(string name) => Directory.CreateDirectory(_drive.Folder.Combine(name)).FullName;

    /// <summary>A JPEG of the smallest kind, saying when it was taken (and in what offset, if given), and holding bytes of its own.</summary>
    internal static byte[] Jpeg(string taken, string? offset = null, byte[]? own = null, bool bigEndian = false)
    {
        var tiff = Tiff(taken, offset, bigEndian);
        var app1 = (byte[])[.. "Exif\0\0"u8, .. tiff];
        own ??= RandomNumberGenerator.GetBytes(64);
        var jpeg = new List<byte> { 0xFF, 0xD8, 0xFF, 0xE1 };
        jpeg.AddRange(BigEndian16(app1.Length + 2));
        jpeg.AddRange(app1);
        jpeg.AddRange([0xFF, 0xFE]);
        jpeg.AddRange(BigEndian16(own.Length + 2));
        jpeg.AddRange(own);
        jpeg.AddRange([0xFF, 0xD9]);

        return [.. jpeg];
    }

    /// <summary>A TIFF block holding IFD0 with a pointer to an EXIF IFD that holds DateTimeOriginal and OffsetTimeOriginal.</summary>
    internal static byte[] Tiff(string taken, string? offset, bool bigEndian)
    {
        var date = Encoding.ASCII.GetBytes(taken + "\0");
        var zone = offset is null ? null : Encoding.ASCII.GetBytes(offset + "\0");
        var exifEntries = zone is null ? 1 : 2;
        const int ifd0 = 8;
        const int exifIfd = ifd0 + 2 + 12 + 4;
        var data = exifIfd + 2 + (exifEntries * 12) + 4;
        var buffer = new byte[data + date.Length + (zone?.Length ?? 0)];
        void U16(int at, int value)
        {
            if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(at), (ushort)value);
            else BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(at), (ushort)value);
        }

        void U32(int at, int value)
        {
            if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(at), (uint)value);
            else BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(at), (uint)value);
        }

        (bigEndian ? "MM\0*"u8 : "II*\0"u8).CopyTo(buffer);
        U32(4, ifd0);
        U16(ifd0, 1);
        U16(ifd0 + 2, 0x8769);
        U16(ifd0 + 4, 4);
        U32(ifd0 + 6, 1);
        U32(ifd0 + 10, exifIfd);
        U16(exifIfd, exifEntries);
        U16(exifIfd + 2, 0x9003);
        U16(exifIfd + 4, 2);
        U32(exifIfd + 6, date.Length);
        U32(exifIfd + 10, data);
        date.CopyTo(buffer, data);
        if (zone is not null)
        {
            U16(exifIfd + 14, 0x9011);
            U16(exifIfd + 16, 2);
            U32(exifIfd + 18, zone.Length);
            U32(exifIfd + 22, data + date.Length);
            zone.CopyTo(buffer, data + date.Length);
        }

        return buffer;
    }

    private static byte[] BigEndian16(int value) => [(byte)(value >> 8), (byte)value];

    private async Task<int> ImportAsync(DADriveService service, IReadOnlyList<string> paths, string? album = null)
    {
        var transfer = service.StartImportPhotos(paths, album);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Single(t => t.Id == transfer).Status is ActivityStatus.Done or ActivityStatus.Failed, "the import");

        return transfer;
    }

    private static TransferInfo Line(DADriveService service, int transfer) => service.GetState().Transfers.Single(t => t.Id == transfer);

    [Fact]
    public async Task Duplicate_review_uses_verified_metadata_without_downloading_originals()
    {
        await using var service = await _drive.StartServiceAsync();
        var source = Folder("copies");
        var same = Jpeg("2025:07:14 09:30:00");
        await File.WriteAllBytesAsync(Path.Combine(source, "original.jpg"), same, Ct);
        await File.WriteAllBytesAsync(Path.Combine(source, "another name.jpg"), same, Ct);
        await File.WriteAllBytesAsync(Path.Combine(source, "different.jpg"), Jpeg("2025:07:14 09:30:00"), Ct);
        var transfer = await ImportAsync(service, [source]);
        Assert.Equal(ActivityStatus.Done, Line(service, transfer).Status);
        var before = _drive.Proton.Requests.Count;
        var photos = (await service.ListDriveAsync(ProtonPhotos.TimelineId, Ct)).ToDictionary(i => i.Name);
        var match = photos["original.jpg"].PhotoMatch;
        Assert.NotNull(match);
        Assert.Equal(match, photos["another name.jpg"].PhotoMatch);
        Assert.NotEqual(match, photos["different.jpg"].PhotoMatch);
        Assert.DoesNotContain(_drive.Proton.Requests.Skip(before), r => r.Uri.Host == FakeDrive.StorageHost);
    }

    [Fact]
    public async Task An_account_without_Photos_lists_none_and_reading_makes_none()
    {
        await using var service = await _drive.StartServiceAsync();

        Assert.Empty(await service.ListDriveAsync(ProtonPhotos.TimelineId, Ct));
        Assert.Empty(await service.ListDriveAsync(ProtonPhotos.AlbumsId, Ct));
        Assert.Null(Server.PhotosRootId);
        Assert.DoesNotContain(_drive.Proton.Requests, r => r.Uri.AbsolutePath == "/drive/photos/volumes");
    }

    [Fact]
    public async Task Photos_are_imported_by_when_they_were_taken_and_an_import_again_uploads_nothing_twice()
    {
        await using var service = await _drive.StartServiceAsync();
        var source = Folder("camera");
        var inner = Directory.CreateDirectory(Path.Combine(source, "day 2")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(source, "beach.jpg"), Jpeg("2025:07:14 09:30:00", "+02:00"), Ct);
        await File.WriteAllBytesAsync(Path.Combine(inner, "dinner.jpg"), Jpeg("2025:07:15 20:00:00", "-05:00"), Ct);
        await File.WriteAllTextAsync(Path.Combine(source, "notes.txt"), "not a photo", Ct);

        var transfer = await ImportAsync(service, [source]);

        Assert.True(Line(service, transfer).Status == ActivityStatus.Done, Line(service, transfer).Error + " UNEXPECTED: " + string.Join(" | ", _drive.Proton.Unexpected) + " LAST: " + string.Join(" | ", _drive.Proton.Requests.TakeLast(6).Select(r => r.Method + " " + r.Uri.AbsolutePath + " " + (r.Body?.Length > 300 ? r.Body[..300] : r.Body))));
        Assert.Equal("Importing into Photos: 2 uploaded, 0 there already", Line(service, transfer).Name);
        var timeline = await service.ListDriveAsync(ProtonPhotos.TimelineId, Ct);
        Assert.Equal(["dinner.jpg", "beach.jpg"], timeline.Select(p => p.Name));
        Assert.Equal(new DateTime(2025, 7, 16, 1, 0, 0, DateTimeKind.Utc), timeline[0].ModifiedUtc);
        Assert.Equal(new DateTime(2025, 7, 14, 7, 30, 0, DateTimeKind.Utc), timeline[1].ModifiedUtc);
        Assert.All(timeline, p => Assert.StartsWith(ProtonPhotos.PhotoPrefix, p.Id, StringComparison.Ordinal));

        // Again: the same names with the same content are there already; nothing goes up.
        var uploads = _drive.Proton.Requests.Count(r => r.Uri.Host == FakeDrive.StorageHost && r.Method == HttpMethod.Post);
        var again = await ImportAsync(service, [source]);
        Assert.Equal("Importing into Photos: 0 uploaded, 2 there already", Line(service, again).Name);
        Assert.Equal(uploads, _drive.Proton.Requests.Count(r => r.Uri.Host == FakeDrive.StorageHost && r.Method == HttpMethod.Post));
        Assert.Equal(2, Server.PhotosItems.Count(n => n.Photo is not null));

        // The same name with other content is another photo.
        await File.WriteAllBytesAsync(Path.Combine(source, "beach.jpg"), Jpeg("2025:07:14 09:31:00", "+02:00"), Ct);
        var other = await ImportAsync(service, [Path.Combine(source, "beach.jpg")]);
        Assert.Equal("Importing into Photos: 1 uploaded, 0 there already", Line(service, other).Name);
        Assert.Equal(3, Server.PhotosItems.Count(n => n.Photo is not null));
    }

    /// <summary>
    /// An import opens its files well after it found them. A photo whose name leads to another file by then (a link
    /// put in its place, or its folder swapped for another) is not imported: what goes up is the file that was found,
    /// or nothing. (The name was opened again as it was: a private file elsewhere went up as the photo. Review of
    /// 12 December, finding 5.)
    /// </summary>
    [Fact]
    public async Task A_photo_swapped_for_another_file_after_it_was_found_is_not_imported_in_its_place()
    {
        await using var service = await _drive.StartServiceAsync();
        var source = Folder("camera");
        var inner = Directory.CreateDirectory(Path.Combine(source, "day 2")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(source, "beach.jpg"), Jpeg("2025:07:14 09:30:00", "+02:00"), Ct);
        await File.WriteAllBytesAsync(Path.Combine(source, "kept.jpg"), Jpeg("2025:07:14 10:30:00", "+02:00"), Ct);
        await File.WriteAllBytesAsync(Path.Combine(inner, "dinner.jpg"), Jpeg("2025:07:15 20:00:00", "-05:00"), Ct);
        var elsewhere = Folder("private");
        await File.WriteAllBytesAsync(Path.Combine(elsewhere, "passport.jpg"), Jpeg("2024:01:01 12:00:00", "+00:00"), Ct);
        await File.WriteAllBytesAsync(Path.Combine(elsewhere, "dinner.jpg"), Jpeg("2024:02:02 12:00:00", "+00:00"), Ct);
        service.AfterPhotosFound = () =>
        {
            // A link in a photo's place, and a folder's place taken by a link to another folder.
            File.Delete(Path.Combine(source, "beach.jpg"));
            File.CreateSymbolicLink(Path.Combine(source, "beach.jpg"), Path.Combine(elsewhere, "passport.jpg"));
            Directory.Move(inner, inner + " moved");
            Directory.CreateSymbolicLink(inner, elsewhere);
        };

        var transfer = await ImportAsync(service, [source]);

        Assert.Equal(ActivityStatus.Failed, Line(service, transfer).Status);
        Assert.Contains("2 of 3 could not be imported", Line(service, transfer).Error, StringComparison.Ordinal);
        Assert.Equal(["kept.jpg"], (await service.ListDriveAsync(ProtonPhotos.TimelineId, Ct)).Select(p => p.Name));
        Assert.Equal(1, Server.PhotosItems.Count(n => n.Photo is not null));
    }

    [Fact]
    public async Task A_photo_that_could_not_be_identified_is_not_imported_if_it_appears_later()
    {
        await using var service = await _drive.StartServiceAsync();
        var source = Folder("camera");
        var missing = Path.Combine(source, "absent.jpg");
        var present = Path.Combine(source, "present.jpg");
        await File.WriteAllBytesAsync(present, Jpeg("2025:07:14 09:30:00"), Ct);
        service.AfterPhotosFound = () => File.WriteAllBytes(missing, Jpeg("2025:07:15 09:30:00"));

        var transfer = await ImportAsync(service, [missing, present]);
        Assert.Equal(ActivityStatus.Failed, Line(service, transfer).Status);
        Assert.Contains("1 file could not be checked", Line(service, transfer).Error, StringComparison.Ordinal);
        Assert.Equal(["present.jpg"], (await service.ListDriveAsync(ProtonPhotos.TimelineId, Ct)).Select(p => p.Name));
    }

    /// <summary>A photo the user names is imported through a link to it: the link is their own word for the file.</summary>
    [Fact]
    public async Task A_photo_named_by_a_link_to_it_is_imported()
    {
        await using var service = await _drive.StartServiceAsync();
        var source = Folder("camera");
        await File.WriteAllBytesAsync(Path.Combine(source, "beach.jpg"), Jpeg("2025:07:14 09:30:00", "+02:00"), Ct);
        var link = Path.Combine(Folder("links"), "by link.jpg");
        File.CreateSymbolicLink(link, Path.Combine(source, "beach.jpg"));

        var transfer = await ImportAsync(service, [link]);

        Assert.True(Line(service, transfer).Status == ActivityStatus.Done, Line(service, transfer).Error);
        Assert.Equal(["by link.jpg"], (await service.ListDriveAsync(ProtonPhotos.TimelineId, Ct)).Select(p => p.Name));
    }

    [Fact]
    public async Task A_photo_is_a_favourite_and_then_not()
    {
        await using var service = await _drive.StartServiceAsync();
        var source = Folder("camera");
        await File.WriteAllBytesAsync(Path.Combine(source, "a.jpg"), Jpeg("2024:01:01 10:00:00"), Ct);
        await File.WriteAllBytesAsync(Path.Combine(source, "b.jpg"), Jpeg("2024:01:02 10:00:00"), Ct);
        await ImportAsync(service, [source]);
        var a = (await service.ListDriveAsync(ProtonPhotos.TimelineId, Ct)).Single(p => p.Name == "a.jpg");
        Assert.False(a.Favourite);

        Assert.Empty(await service.SetPhotosFavouriteAsync([a.Id], true, Ct));
        Assert.Equal(["a.jpg"], (await service.ListDriveAsync(ProtonPhotos.FavouritesId, Ct)).Select(p => p.Name));
        Assert.True((await service.ListDriveAsync(ProtonPhotos.TimelineId, Ct)).Single(p => p.Name == "a.jpg").Favourite);

        Assert.Empty(await service.SetPhotosFavouriteAsync([a.Id], false, Ct));
        Assert.Empty(await service.ListDriveAsync(ProtonPhotos.FavouritesId, Ct));
        Assert.Empty(_drive.Proton.Unexpected);
    }

    [Fact]
    public async Task An_album_is_made_filled_renamed_emptied_and_deleted_and_its_photos_stay()
    {
        await using var service = await _drive.StartServiceAsync();
        var source = Folder("camera");
        await File.WriteAllBytesAsync(Path.Combine(source, "a.jpg"), Jpeg("2024:01:01 10:00:00"), Ct);
        await File.WriteAllBytesAsync(Path.Combine(source, "b.jpg"), Jpeg("2024:01:02 10:00:00"), Ct);
        await ImportAsync(service, [source]);
        var photos = await service.ListDriveAsync(ProtonPhotos.TimelineId, Ct);

        var album = await service.CreateAlbumAsync("Trip", Ct);
        Assert.StartsWith(ProtonPhotos.AlbumPrefix, album, StringComparison.Ordinal);
        var albums = await service.ListDriveAsync(ProtonPhotos.AlbumsId, Ct);
        Assert.Equal([("Trip", true)], albums.Select(a => (a.Name, a.IsFolder)));

        Assert.Empty(await service.AddToAlbumAsync(album, [.. photos.Select(p => p.Id)], Ct));
        Assert.Equal(["b.jpg", "a.jpg"], (await service.ListDriveAsync(album, Ct)).Select(p => p.Name));

        await service.RenameAlbumAsync(album, "Summer trip", Ct);
        Assert.Equal(["Summer trip"], (await service.ListDriveAsync(ProtonPhotos.AlbumsId, Ct)).Select(a => a.Name));

        Assert.Empty(await service.RemoveFromAlbumAsync(album, [photos.Single(p => p.Name == "a.jpg").Id], Ct));
        Assert.Equal(["b.jpg"], (await service.ListDriveAsync(album, Ct)).Select(p => p.Name));

        await service.DeleteAlbumAsync(album, Ct);
        Assert.Empty(await service.ListDriveAsync(ProtonPhotos.AlbumsId, Ct));
        Assert.Equal(2, (await service.ListDriveAsync(ProtonPhotos.TimelineId, Ct)).Count);
    }

    [Fact]
    public async Task An_import_into_an_album_puts_there_the_photos_it_skips_too()
    {
        await using var service = await _drive.StartServiceAsync();
        var source = Folder("camera");
        await File.WriteAllBytesAsync(Path.Combine(source, "a.jpg"), Jpeg("2024:01:01 10:00:00"), Ct);
        await ImportAsync(service, [source]);
        await File.WriteAllBytesAsync(Path.Combine(source, "b.jpg"), Jpeg("2024:01:02 10:00:00"), Ct);
        var album = await service.CreateAlbumAsync("Both", Ct);

        var transfer = await ImportAsync(service, [source], album);

        Assert.Equal("Importing into Photos: 1 uploaded, 1 there already", Line(service, transfer).Name);
        Assert.Equal(["b.jpg", "a.jpg"], (await service.ListDriveAsync(album, Ct)).Select(p => p.Name));

        // Again into the same album: both are in it already, which Proton would refuse to add them to again; done.
        var again = await ImportAsync(service, [source], album);
        Assert.Equal(ActivityStatus.Done, Line(service, again).Status);
        Assert.Equal("Importing into Photos: 0 uploaded, 2 there already", Line(service, again).Name);
        Assert.Equal(["b.jpg", "a.jpg"], (await service.ListDriveAsync(album, Ct)).Select(p => p.Name));
    }

    [Fact]
    public async Task A_photo_and_a_whole_album_are_downloaded_as_files_and_folders_of_the_Drive_are()
    {
        await using var service = await _drive.StartServiceAsync();
        var source = Folder("camera");
        var a = Jpeg("2024:01:01 10:00:00", own: RandomNumberGenerator.GetBytes(5 * 1024 * 1024));
        var b = Jpeg("2024:01:02 10:00:00");
        await File.WriteAllBytesAsync(Path.Combine(source, "a.jpg"), a, Ct);
        await File.WriteAllBytesAsync(Path.Combine(source, "b.jpg"), b, Ct);
        await ImportAsync(service, [source]);
        var photos = await service.ListDriveAsync(ProtonPhotos.TimelineId, Ct);
        var album = await service.CreateAlbumAsync("Holiday", Ct);
        await service.AddToAlbumAsync(album, [.. photos.Select(p => p.Id)], Ct);
        var downloads = Folder("downloads");

        var one = service.StartDownload(photos.Single(p => p.Name == "a.jpg").Id, "a.jpg", downloads);
        await _drive.WaitUntilAsync(() => Line(service, one).Status is ActivityStatus.Done or ActivityStatus.Failed, "the photo's download");
        Assert.Equal(ActivityStatus.Done, Line(service, one).Status);
        Assert.Equal(a, await File.ReadAllBytesAsync(Path.Combine(downloads, "a.jpg"), Ct));

        var whole = service.StartDownloadFolder(album, "Holiday", downloads);
        await _drive.WaitUntilAsync(() => Line(service, whole).Status is ActivityStatus.Done or ActivityStatus.Failed, "the album's download");
        Assert.Equal(ActivityStatus.Done, Line(service, whole).Status);
        Assert.Equal(a, await File.ReadAllBytesAsync(Path.Combine(downloads, "Holiday", "a.jpg"), Ct));
        Assert.Equal(b, await File.ReadAllBytesAsync(Path.Combine(downloads, "Holiday", "b.jpg"), Ct));
    }

    [Fact]
    public async Task Photos_and_public_links_report_the_downloaded_file_before_writing_its_directory_through()
    {
        Assert.SkipWhen(Environment.UserName == "root", "root reads every folder");
        await using var service = await _drive.StartServiceAsync();
        var source = Path.Combine(Folder("camera"), "file.jpg");
        var content = Jpeg("2024:01:01 10:00:00");
        await File.WriteAllBytesAsync(source, content, Ct);
        await ImportAsync(service, [source]);
        var photo = Assert.Single(await service.ListDriveAsync(ProtonPhotos.TimelineId, Ct));
        var upload = service.StartUpload(source, service.DriveRoot()!);
        await _drive.WaitUntilAsync(() => Line(service, upload).Status == ActivityStatus.Done, "the ordinary upload");
        var file = (await service.ListDriveAsync(service.DriveRoot()!, Ct)).Single(f => f.Name == "file.jpg");
        var link = await service.CreateDriveLinkAsync(file.Id, null, null, Ct);
        await using var account = await _drive.SignInAsync();
        using var visitor = await account.OpenPublicLinkAsync(PublicLinkAddress.Parse(link.Url), null, Ct);
        var shared = await visitor.RootAsync(Ct);

        var directory = Folder("write-only");
        File.SetUnixFileMode(directory, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            await CheckAsync(account.Browser, photo.Id, "photo.jpg");
            await CheckAsync(visitor, shared.Id, "shared.jpg");
        }
        finally
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        async Task CheckAsync(IDriveBrowser browser, string id, string name)
        {
            var target = Path.Combine(directory, name);
            var arrivals = new List<string>();
            await Assert.ThrowsAsync<NamedNotWrittenThroughException>(() => browser.DownloadAsync(id, target, null, Ct, arrivals.Add));
            Assert.NotEmpty(Assert.Single(arrivals));
            Assert.Equal(content, await File.ReadAllBytesAsync(target, Ct));
        }
    }

    [Fact]
    public async Task An_album_listing_that_promises_another_page_but_cannot_continue_is_incomplete()
    {
        await using var service = await _drive.StartServiceAsync();
        var album = await service.CreateAlbumAsync("Trip", Ct);
        _drive.Proton.AnswerWith = request => request.RequestUri!.AbsolutePath.EndsWith("/children", StringComparison.Ordinal)
            ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("""{"Code":1000,"Photos":[],"More":true}""") } : null;
        var transfer = service.StartDownloadFolder(album, "Trip", Folder("downloads"));
        await _drive.WaitUntilAsync(() => Line(service, transfer).Status is ActivityStatus.Done or ActivityStatus.Failed, "the incomplete album");
        Assert.Equal(ActivityStatus.Failed, Line(service, transfer).Status);
        Assert.False(Directory.Exists(Path.Combine(Folder("downloads"), "Trip")));
    }

    [Fact]
    public async Task The_timeline_is_read_to_its_end_whatever_its_pages_hold()
    {
        await using var service = await _drive.StartServiceAsync();
        var source = Folder("camera");
        for (var i = 1; i <= 5; i++)
        {
            await File.WriteAllBytesAsync(Path.Combine(source, $"{i}.jpg"), Jpeg($"2024:01:0{i} 10:00:00"), Ct);
        }

        await ImportAsync(service, [source]);
        Server.TimelinePage = 2;
        Server.AlbumPage = 2;

        Assert.Equal(["5.jpg", "4.jpg", "3.jpg", "2.jpg", "1.jpg"], (await service.ListDriveAsync(ProtonPhotos.TimelineId, Ct)).Select(p => p.Name));
        var album = await service.CreateAlbumAsync("All", Ct);
        await service.AddToAlbumAsync(album, [.. (await service.ListDriveAsync(ProtonPhotos.TimelineId, Ct)).Select(p => p.Id)], Ct);
        Assert.Equal(5, (await service.ListDriveAsync(album, Ct)).Count);
    }

    /// <summary>
    /// Review of 12 December: the favourites were picked out of the whole timeline here, and none was read until fifty
    /// had been found or the timeline had ended. Proton is asked for them as such; where it sends everything all the
    /// same, or refuses to be asked so, the list is the same, and what one page holds is shown before the next is read.
    /// </summary>
    [Theory]
    [InlineData("as asked")]
    [InlineData("everything")]
    [InlineData("refused")]
    public async Task Favourites_are_asked_for_as_such_and_shown_page_by_page_whatever_the_server_does_with_that(string server)
    {
        await using var service = await _drive.StartServiceAsync();
        var source = Folder("camera");
        for (var i = 1; i <= 6; i++)
        {
            await File.WriteAllBytesAsync(Path.Combine(source, $"{i}.jpg"), Jpeg($"2024:01:0{i} 10:00:00"), Ct);
        }

        await ImportAsync(service, [source]);
        var timeline = await service.ListDriveAsync(ProtonPhotos.TimelineId, Ct);
        Assert.Empty(await service.SetPhotosFavouriteAsync([timeline.Single(p => p.Name == "6.jpg").Id, timeline.Single(p => p.Name == "1.jpg").Id], true, Ct));
        Server.TimelinePage = 2;
        Server.TimelineIgnoresTag = server == "everything";
        Server.TimelineRefusesTag = server == "refused";

        // The timeline's last page does not come until the test lets it: the newest favourite is on its first.
        var requests = _drive.Proton.Requests.Count;
        var last = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastPage = timeline.OrderByDescending(p => p.ModifiedUtc).ElementAt(server == "as asked" ? 5 : 3).Id[ProtonPhotos.PhotoPrefix.Length..];
        _drive.Proton.HoldAnswer = request =>
            request.RequestUri!.AbsolutePath.EndsWith("/photos", StringComparison.Ordinal) && request.RequestUri.Query.Contains("PreviousPageLastLinkID=" + lastPage, StringComparison.Ordinal) ? last.Task : null;
        try
        {
            var listing = service.StartListing(ProtonPhotos.FavouritesId);
            await _drive.WaitUntilAsync(() => service.ListingPage(listing, 0).Items.Count > 0, "the first favourite shown while the rest of the timeline is still to come");
            var first = service.ListingPage(listing, 0);
            Assert.False(first.Done);
            Assert.Equal("6.jpg", first.Items[0].Name);

            last.SetResult();
            await _drive.WaitUntilAsync(() => service.ListingPage(listing, 0).Done, "the favourites read to their end");
            var whole = service.ListingPage(listing, 0);
            Assert.Null(whole.Problem);
            Assert.Equal(["6.jpg", "1.jpg"], whole.Items.Select(p => p.Name));
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
            last.TrySetResult();
        }

        var asked = _drive.Proton.Requests.Skip(requests).Where(r => r.Uri.AbsolutePath.EndsWith("/photos", StringComparison.Ordinal)).Select(r => r.Uri.Query).ToList();
        Assert.Contains("Tag=0", asked[0], StringComparison.Ordinal);
        Assert.Equal(server != "refused", asked.Skip(1).All(query => query.Contains("Tag=0", StringComparison.Ordinal)));
        Assert.Empty(_drive.Proton.Unexpected);

        // The log says which it was, in numbers: what came of a real server is read there.
        var said = Assert.Single(_drive.Log.Lines, l => l.Contains("Favourites: the first page held", StringComparison.Ordinal));
        Assert.Contains(server switch
        {
            "as asked" => "2 photos, 2 of them favourites (asked for alone)",
            "everything" => "2 photos, 1 of them favourites (asked for alone)",
            _ => "2 photos, 1 of them favourites (the whole timeline)",
        }, said, StringComparison.Ordinal);
        Assert.Equal(server == "refused", _drive.Log.Lines.Any(l => l.Contains("Favourites: Proton refused to be asked for them alone", StringComparison.Ordinal)));
    }

    /// <summary>
    /// Review of 12 December: an import passed over what it could not read, what lay deeper than it looks and what
    /// came after its limit, and ended as done with a count of only what it had found.
    /// </summary>
    [Fact]
    public async Task An_import_that_could_not_read_a_folder_takes_the_photo_beside_it_and_says_what_it_left_out()
    {
        await using var service = await _drive.StartServiceAsync();
        var source = Folder("camera");
        await File.WriteAllBytesAsync(Path.Combine(source, "beach.jpg"), Jpeg("2025:07:14 09:30:00"), Ct);
        var closed = Directory.CreateDirectory(Path.Combine(source, "closed")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(closed, "hidden.jpg"), Jpeg("2025:07:15 09:30:00"), Ct);
        File.SetUnixFileMode(closed, UnixFileMode.None);
        try
        {
            var transfer = await ImportAsync(service, [source]);

            var line = Line(service, transfer);
            Assert.Equal(ActivityStatus.Failed, line.Status);
            Assert.Equal("Importing into Photos: 1 uploaded, 0 there already", line.Name);
            Assert.Contains("Not everything there was looked at: 1 folder could not be read.", line.Error, StringComparison.Ordinal);
            Assert.Equal(["beach.jpg"], (await service.ListDriveAsync(ProtonPhotos.TimelineId, Ct)).Select(p => p.Name));
        }
        finally
        {
            File.SetUnixFileMode(closed, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private sealed class ByEnding : Proton.Drive.Sdk.Sync.Client.MediaTypes.IFileContentTypeProvider
    {
        public string GetContentType(string filename) => filename.EndsWith(".jpg", StringComparison.Ordinal) ? "image/jpeg" : "application/octet-stream";
    }

    [Fact]
    public void Looking_for_photos_counts_folders_too_deep_and_files_beyond_its_limit_and_stops_there()
    {
        var source = Folder("camera");
        var deep = Directory.CreateDirectory(Path.Combine(source, "1", "2", "3")).FullName;
        File.WriteAllBytes(Path.Combine(source, "a.jpg"), [1]);
        File.WriteAllBytes(Path.Combine(source, "1", "b.jpg"), [1]);
        File.WriteAllBytes(Path.Combine(source, "1", "2", "c.jpg"), [1]);
        File.WriteAllBytes(Path.Combine(deep, "d.jpg"), [1]);
        File.WriteAllText(Path.Combine(source, "notes.txt"), "not a photo");

        // Everything, when nothing is in the way: a folder's own files, then its folders.
        var all = DADriveService.FindPhotos([source], new ByEnding(), Ct);
        Assert.Equal(["a.jpg", "b.jpg", "c.jpg", "d.jpg"], all.Files.Select(f => f.Name));
        Assert.Null(all.LeftOut);

        // Two levels down at most: the third folder is counted, not passed over.
        var shallow = DADriveService.FindPhotos([source], new ByEnding(), Ct, deepest: 2);
        Assert.Equal(["a.jpg", "b.jpg", "c.jpg"], shallow.Files.Select(f => f.Name));
        Assert.Equal("1 folder more than 2 levels down was not looked into", shallow.LeftOut);

        // Two files at most: said only because there is a third.
        var few = DADriveService.FindPhotos([source], new ByEnding(), Ct, most: 2);
        Assert.Equal(["a.jpg", "b.jpg"], few.Files.Select(f => f.Name));
        Assert.Equal("only the first 2 photos and videos were taken", few.LeftOut);
        var exactly = DADriveService.FindPhotos([source], new ByEnding(), Ct, most: 4);
        Assert.Equal(4, exactly.Files.Count);
        Assert.Null(exactly.LeftOut);

        // Given up: at the next entry, not at the next folder.
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        Assert.Throws<OperationCanceledException>(() => DADriveService.FindPhotos([source], new ByEnding(), stopped.Token));
    }

    [Fact]
    public void A_photos_capture_time_is_read_from_its_EXIF_with_its_offset_and_anything_else_says_none()
    {
        Assert.Equal(new DateTime(2025, 7, 14, 7, 30, 0, DateTimeKind.Utc), PhotoCaptureTime.Parse(Jpeg("2025:07:14 09:30:00", "+02:00")));
        Assert.Equal(new DateTime(2025, 7, 14, 14, 30, 0, DateTimeKind.Utc), PhotoCaptureTime.Parse(Jpeg("2025:07:14 09:30:00", "-05:00", bigEndian: true)));
        Assert.Equal(new DateTime(2025, 7, 14, 7, 30, 0, DateTimeKind.Utc), PhotoCaptureTime.Parse(Tiff("2025:07:14 09:30:00", "+02:00", bigEndian: false)));
        Assert.Equal(DateTime.SpecifyKind(new DateTime(2025, 7, 14, 9, 30, 0), DateTimeKind.Local).ToUniversalTime(), PhotoCaptureTime.Parse(Jpeg("2025:07:14 09:30:00")));

        // PNG, with an eXIf chunk.
        var exif = Tiff("2020:02:29 23:59:59", "+00:00", bigEndian: true);
        byte[] png = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, .. BigEndian32(exif.Length), .. "eXIf"u8, .. exif, 0, 0, 0, 0];
        Assert.Equal(new DateTime(2020, 2, 29, 23, 59, 59, DateTimeKind.Utc), PhotoCaptureTime.Parse(png));

        // Not a date, not a photo, or pointing past its end: none.
        Assert.Null(PhotoCaptureTime.Parse(Jpeg("0000:00:00 00:00:00")));
        Assert.Null(PhotoCaptureTime.Parse("not a photo at all"u8));
        var truncated = Jpeg("2025:07:14 09:30:00", "+02:00");
        Assert.Null(PhotoCaptureTime.Parse(truncated.AsSpan(0, 40)));
        var pointing = Tiff("2025:07:14 09:30:00", null, bigEndian: false);
        BinaryPrimitives.WriteUInt32LittleEndian(pointing.AsSpan(8 + 2 + 8), 0x7FFFFFF0);
        Assert.Null(PhotoCaptureTime.Parse(pointing));

        // Offsets and lengths in the file are unsigned. The end of the field can wrap a 32-bit sum.
        foreach (var field in (int[])[4, 18, 36])
        {
            var broken = Tiff("2025:07:14 09:30:00", null, bigEndian: false);
            BinaryPrimitives.WriteUInt32LittleEndian(broken.AsSpan(field), uint.MaxValue);
            Assert.Null(PhotoCaptureTime.Parse(broken));
        }

        Assert.Null(PhotoCaptureTime.Parse(Jpeg("9999:12:31 23:59:59", "-01:00")));

        static byte[] BigEndian32(int value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
    }
}
