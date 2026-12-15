// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;

namespace DADrive.Core.Tests;

/// <summary>
/// A download is checked against what its uploader signed of the content (patch sdk-0005). The manifest's signature
/// covers the thumbnails' digests followed by the blocks', so a hostile server listing a thumbnail as the first block,
/// and no thumbnails, passed that check with the thumbnail put in front of the file's content (sync-failure review of
/// 6 December, item 106). The Drive page's downloads, and those of a version, never compared the SHA-1 either.
/// </summary>
public sealed class SignedContentTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal static byte[] Picture() => Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAEElEQVR4nGOYYuQKRAwQCgAefgQtzq+MZgAAAABJRU5ErkJggg==");

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task A_plain_picture_upload_keeps_a_verified_preview()
    {
        Assert.SkipUnless(DesktopThumbnailerTests.CanMakePictures(), "Needs a desktop image thumbnailer and bubblewrap");
        var png = Picture();
        var path = _drive.Folder.Combine("sample.png");
        await File.WriteAllBytesAsync(path, png, Ct);
        var generated = await DADrive.Sync.Linux.FileSystem.Client.DesktopThumbnailer.Instance.TryGenerateThumbnailAsync(path, 512, 16_384, Ct);
        Assert.True(generated is { Length: > 0 }, "The desktop did not produce the small thumbnail.");
        await using var backend = await _drive.SignInAsync();
        var folder = await backend.Browser.CreateFolderAsync(backend.RootFolderId, "Pictures", Ct);
        await backend.Browser.UploadAsync(path, folder, null, Ct);
        var item = Assert.Single(await backend.Browser.ListAsync(folder, Ct));
        Assert.NotEmpty(_drive.Proton.Drive.Find(item.Id)!.Active!.Thumbnails);

        // Without the signed manifest: none.
        var stored = _drive.Proton.Drive.Find(item.Id)!.Active!;
        var manifest = stored.ManifestSignature;
        stored.ManifestSignature = null;
        Assert.Null(await backend.Browser.ThumbnailAsync(item.Id, Ct));
        stored.ManifestSignature = manifest;

        var preview = await backend.Browser.ThumbnailAsync(item.Id, Ct);
        Assert.NotNull(preview);
        Assert.Equal(png[..8], preview[..8]);
        Assert.DoesNotContain("Thumb::URI", System.Text.Encoding.Latin1.GetString(preview), StringComparison.Ordinal);

        // Found by the review of rc.10: each row shown read the revision's whole list of blocks again. A verified
        // preview of a revision is kept: asked again, the revision and its thumbnail are not read again.
        var before = _drive.Proton.Requests.Count;
        Assert.Equal(preview, await backend.Browser.ThumbnailAsync(item.Id, Ct));
        Assert.DoesNotContain(_drive.Proton.Requests.Skip(before), r => r.Uri.AbsolutePath.Contains("/revisions/", StringComparison.Ordinal) || r.Uri.AbsolutePath.Contains("thumbnails", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unavailable_or_stalled_decoder_leaves_an_upload_without_a_thumbnail(bool stalled)
    {
        var path = _drive.Folder.Combine("sample.png");
        await File.WriteAllBytesAsync(path, [1, 2, 3], Ct);
        var thumbnailer = new DADrive.Sync.Linux.FileSystem.Client.DesktopThumbnailer
        {
            Limit = TimeSpan.FromMilliseconds(350),
            Installed = _ => true,
            Start = run =>
            {
                run.FileName = stalled ? "/usr/bin/sleep" : "/usr/bin/false";
                run.ArgumentList.Clear();
                if (stalled) run.ArgumentList.Add("60");
                return System.Diagnostics.Process.Start(run);
            },
        };
        Assert.Null(await thumbnailer.TryGenerateThumbnailAsync(path, 512, 16_384, Ct).WaitAsync(TimeSpan.FromSeconds(8), Ct));
    }

    [Fact]
    public async Task A_thumbnail_listed_as_the_files_first_block_is_never_taken_into_it()
    {
        await using var backend = await _drive.SignInAsync();
        var browser = backend.Browser;
        var folder = await browser.CreateFolderAsync(backend.RootFolderId, "Pictures", Ct);

        // Uploaded with a thumbnail, as Proton's own apps upload pictures: through Proton's SDK.
        var content = RandomNumberGenerator.GetBytes((5 * 1024 * 1024) + 7);
        var expected = RandomNumberGenerator.GetBytes(3000);
        var large = RandomNumberGenerator.GetBytes(30_000);
        var extras = new Extras(expected, large);
        var client = backend.FileSystemClients.CreateClient(new FileSystemClientParameters(backend.VolumeId, backend.ShareId));
        var info = NodeInfo<string>.File().WithParentId(folder).WithName("photo.jpg").WithSize(content.Length).WithLastWriteTimeUtc(extras.LastWriteTimeUtc);
        await using (var upload = await client.CreateFileAsync(info, null, extras, extras, null, Ct))
        {
            await upload.WriteContentAsync(new MemoryStream(content), FileContentChecksum.Empty, Ct);
            await upload.FinishAsync(FileContentChecksum.Empty, Ct);
        }

        var item = Assert.Single(await browser.ListAsync(folder, Ct));
        var stored = _drive.Proton.Drive.Find(item.Id)!.Active!;
        Assert.NotEmpty(stored.Thumbnails);
        var media = Assert.IsType<Backend.ProtonAccount.ProtonDriveBrowser>(browser);
        Assert.Equal(large, await media.PreviewAsync(item.Id, Ct));
        var copy = _drive.Folder.Combine("copy.jpg");
        await browser.DownloadAsync(item.Id, copy, null, Ct);
        Assert.Equal(content, await File.ReadAllBytesAsync(copy, Ct));

        // The thumbnail passed off as the first block: the manifest checks out as before, the content is not as signed.
        // As a thumbnail, the 4 MiB block is refused once more than a thumbnail can be is decrypted.
        _drive.Proton.Drive.ThumbnailsAsBlocks = true;
        Assert.Null(await browser.ThumbnailAsync(item.Id, Ct));
        Assert.Null(await media.PreviewAsync(item.Id, Ct));
        var tampered = _drive.Folder.Combine("tampered.jpg");
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => browser.DownloadAsync(item.Id, tampered, null, Ct));
        Assert.False(File.Exists(tampered), "a download refused leaves nothing: " + refused);

        // A version's download (also behind "Restore version") is checked the same way.
        var version = _drive.Folder.Combine("version.jpg");
        await Assert.ThrowsAnyAsync<Exception>(() => browser.DownloadVersionAsync(item.Id, stored.Id, version, null, Ct));
        Assert.False(File.Exists(version));

        // Served as it was uploaded, the thumbnail checks out.
        _drive.Proton.Drive.ThumbnailsAsBlocks = false;
        Assert.Equal(expected, await browser.ThumbnailAsync(item.Id, Ct));
    }

    internal sealed class Extras(byte[] thumbnail, byte[]? preview = null) : IThumbnailProvider, IFileMetadataProvider
    {
        public DateTime CreationTimeUtc { get; } = DateTime.UtcNow.AddMinutes(-1);

        public DateTime LastWriteTimeUtc => CreationTimeUtc;

        public Task<ReadOnlyMemory<byte>?> TryGetThumbnailAsync(int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(numberOfPixelsOnLargestSide == IThumbnailProvider.MaxHdPreviewNumberOfPixelsOnLargestSide ? preview ?? thumbnail : thumbnail);

        public Task<FileMetadata?> GetMetadataAsync() => Task.FromResult<FileMetadata?>(new FileMetadata());

        public Task<IReadOnlySet<PhotoTag>> GetPhotoTagsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlySet<PhotoTag>>(new HashSet<PhotoTag>());
    }
}
