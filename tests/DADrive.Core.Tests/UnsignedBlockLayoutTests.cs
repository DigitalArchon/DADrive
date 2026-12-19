// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core.Tests;

/// <summary>
/// A version whose signed details (with the lengths of its blocks) are left out, seen by a computer that has never
/// seen them (security reviews of 18 December). The manifest's signature covers the thumbnails' digests and the
/// blocks' as one run of bytes, so the server could move the line between them: a thumbnail served as the file's
/// first block, or a block served as a thumbnail and so left out of the file. Each came through every check, and the
/// file was not what was signed. Such a version must now be laid out as Proton's apps write it (patch sdk-0016).
/// </summary>
public sealed class UnsignedBlockLayoutTests : IDisposable
{
    private const int BlockSize = 4 * 1024 * 1024;

    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FakeDrive Server => _drive.Proton.Drive;

    public void Dispose() => _drive.Dispose();

    /// <summary>
    /// Uploaded by another computer of the account, with a thumbnail and a preview when <paramref name="withThumbnails"/>:
    /// this one has never seen the file's signed details. Then the server leaves them out.
    /// </summary>
    private async Task<(string FolderId, string ItemId, FakeDrive.Revision Stored)> UploadedElsewhereAsync(byte[] content, bool withThumbnails)
    {
        string itemId, folderId;
        using (var other = new ProtonDriveHarness(_drive.Proton))
        {
            await using var maker = await other.SignInAsync();
            folderId = await maker.Browser.CreateFolderAsync(maker.RootFolderId, "Pictures", Ct);
            if (withThumbnails)
            {
                var extras = new SignedContentTests.Extras(RandomNumberGenerator.GetBytes(3000), RandomNumberGenerator.GetBytes(30_000));
                var client = maker.FileSystemClients.CreateClient(new FileSystemClientParameters(maker.VolumeId, maker.ShareId));
                var info = NodeInfo<string>.File().WithParentId(folderId).WithName("photo.jpg").WithSize(content.Length).WithLastWriteTimeUtc(extras.LastWriteTimeUtc);
                await using var upload = await client.CreateFileAsync(info, null, extras, extras, null, Ct);
                await upload.WriteContentAsync(new MemoryStream(content), FileContentChecksum.Empty, Ct);
                await upload.FinishAsync(FileContentChecksum.Empty, Ct);
            }
            else
            {
                var source = other.Folder.Combine("note.txt");
                await File.WriteAllBytesAsync(source, content, Ct);
                await maker.Browser.UploadAsync(source, folderId, null, Ct);
            }

            itemId = Assert.Single(await maker.Browser.ListAsync(folderId, Ct)).Id;
        }

        var stored = Server.Find(itemId)!.Active!;
        Assert.NotNull(stored.XAttr);
        stored.XAttr = null;
        return (folderId, itemId, stored);
    }

    /// <summary>The revision's first block listed as a thumbnail of <paramref name="type"/>, the rest moved up.</summary>
    private static void FirstBlockAsThumbnail(FakeDrive.Revision stored, int type)
    {
        var blocks = stored.Blocks.Values.OrderBy(b => b.Index).ToList();
        stored.Blocks.Clear();
        foreach (var block in blocks.Skip(1))
        {
            block.Index--;
            stored.Blocks[block.Index] = block;
        }

        stored.Thumbnails[type] = new FakeDrive.Thumbnail { Id = "moved-block", Type = type, BlobId = blocks[0].BlobId, EncryptedSize = 1 };
    }

    /// <summary>Downloads the file (its current version, or the same by version) on this computer: what came, if anything.</summary>
    private async Task<(byte[]? Got, Exception? Refused)> DownloadedHereAsync(string folderId, bool byVersion)
    {
        await using var backend = await _drive.SignInAsync();
        var item = Assert.Single(await backend.Browser.ListAsync(folderId, Ct));
        var path = _drive.Folder.Combine("downloaded");
        Exception? refused = null;
        try
        {
            if (byVersion)
            {
                await backend.Browser.DownloadVersionAsync(item.Id, Server.Find(item.Id)!.Active!.Id, path, null, Ct);
            }
            else
            {
                await backend.Browser.DownloadAsync(item.Id, path, null, Ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            refused = ex;
        }

        return (File.Exists(path) ? await File.ReadAllBytesAsync(path, Ct) : null, refused);
    }

    private static void AssertRefused((byte[]? Got, Exception? Refused) result, byte[] content) => Assert.True(
        result.Refused is not null && result.Got is null,
        $"accepted: {result.Got?.Length} bytes (signed content {content.Length}); refused: {result.Refused?.GetType().Name}");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_thumbnail_served_as_the_first_block_is_refused(bool byVersion)
    {
        var content = RandomNumberGenerator.GetBytes((5 * 1024 * 1024) + 7);
        var (folderId, _, _) = await UploadedElsewhereAsync(content, withThumbnails: true);
        Server.ThumbnailsAsBlocks = true;

        AssertRefused(await DownloadedHereAsync(folderId, byVersion), content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_small_files_only_block_served_as_a_thumbnail_is_refused_not_taken_for_an_empty_file(bool byVersion)
    {
        var content = RandomNumberGenerator.GetBytes(20_000);
        var (folderId, _, stored) = await UploadedElsewhereAsync(content, withThumbnails: false);
        Assert.Empty(stored.Thumbnails);
        FirstBlockAsThumbnail(stored, type: 1);

        AssertRefused(await DownloadedHereAsync(folderId, byVersion), content);
    }

    /// <summary>
    /// Review of 01a6a8d, finding 2: the layout was looked at in the first answer for the version, which lists the block;
    /// the blocks are fetched from a second answer, which lists none. The only block, listed as a thumbnail too, made the
    /// signed manifest by itself, and the file came as empty.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_small_files_only_block_served_as_a_thumbnail_and_then_not_listed_is_refused(bool byVersion)
    {
        var content = RandomNumberGenerator.GetBytes(20_000);
        var (folderId, _, stored) = await UploadedElsewhereAsync(content, withThumbnails: false);
        var only = Assert.Single(stored.Blocks.Values);
        stored.Thumbnails[1] = new FakeDrive.Thumbnail { Id = "listed-block", Type = 1, BlobId = only.BlobId, EncryptedSize = 1 };
        Server.BlocksOnlyInFirstAnswer = true;

        AssertRefused(await DownloadedHereAsync(folderId, byVersion), content);
    }

    [Fact]
    public async Task A_full_first_block_served_as_a_preview_is_refused()
    {
        var content = RandomNumberGenerator.GetBytes(BlockSize + 20_000);
        var (folderId, _, stored) = await UploadedElsewhereAsync(content, withThumbnails: false);
        FirstBlockAsThumbnail(stored, type: 2);

        AssertRefused(await DownloadedHereAsync(folderId, byVersion: false), content);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_version_laid_out_as_the_apps_write_it_comes_whole_without_its_signed_details(bool withThumbnails, bool byVersion)
    {
        var content = RandomNumberGenerator.GetBytes((2 * BlockSize) + 9);
        var (folderId, _, _) = await UploadedElsewhereAsync(content, withThumbnails);

        var (got, refused) = await DownloadedHereAsync(folderId, byVersion);

        Assert.Null(refused);
        Assert.True(got.AsSpan().SequenceEqual(content), $"{got?.Length} bytes, not the {content.Length} uploaded");
    }
}
