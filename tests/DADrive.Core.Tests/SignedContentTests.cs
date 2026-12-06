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

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task A_thumbnail_listed_as_the_files_first_block_is_never_taken_into_it()
    {
        await using var backend = await _drive.SignInAsync();
        var browser = backend.Browser;
        var folder = await browser.CreateFolderAsync(backend.RootFolderId, "Pictures", Ct);

        // Uploaded with a thumbnail, as Proton's own apps upload pictures: through Proton's SDK.
        var content = RandomNumberGenerator.GetBytes((5 * 1024 * 1024) + 7);
        var extras = new Extras(RandomNumberGenerator.GetBytes(3000));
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
        var copy = _drive.Folder.Combine("copy.jpg");
        await browser.DownloadAsync(item.Id, copy, null, Ct);
        Assert.Equal(content, await File.ReadAllBytesAsync(copy, Ct));

        // The thumbnail passed off as the first block: the manifest checks out as before, the content is not as signed.
        _drive.Proton.Drive.ThumbnailsAsBlocks = true;
        var tampered = _drive.Folder.Combine("tampered.jpg");
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => browser.DownloadAsync(item.Id, tampered, null, Ct));
        Assert.False(File.Exists(tampered), "a download refused leaves nothing: " + refused);

        // A version's download (also behind "Restore version") is checked the same way.
        var version = _drive.Folder.Combine("version.jpg");
        await Assert.ThrowsAnyAsync<Exception>(() => browser.DownloadVersionAsync(item.Id, stored.Id, version, null, Ct));
        Assert.False(File.Exists(version));
    }

    private sealed class Extras(byte[] thumbnail) : IThumbnailProvider, IFileMetadataProvider
    {
        public DateTime CreationTimeUtc { get; } = DateTime.UtcNow.AddMinutes(-1);

        public DateTime LastWriteTimeUtc => CreationTimeUtc;

        public Task<ReadOnlyMemory<byte>?> TryGetThumbnailAsync(int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(thumbnail);

        public Task<FileMetadata?> GetMetadataAsync() => Task.FromResult<FileMetadata?>(new FileMetadata());

        public Task<IReadOnlySet<PhotoTag>> GetPhotoTagsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlySet<PhotoTag>>(new HashSet<PhotoTag>());
    }
}
