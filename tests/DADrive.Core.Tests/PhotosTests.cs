// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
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

        static byte[] BigEndian32(int value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
    }
}
