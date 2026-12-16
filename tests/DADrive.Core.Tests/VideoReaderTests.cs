// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;
using System.Security.Cryptography;

namespace DADrive.Core.Tests;

public sealed class VideoReaderTests : HostileServerTestsBase
{
    private const int Block = 4 * 1024 * 1024;

    private async Task<(string Id, byte[] Content)> UploadMovieAsync(DADriveService service, bool photos = false)
    {
        var source = Drive.Folder.Combine("clip.mp4");
        var data = RandomNumberGenerator.GetBytes(2 * Block + 77);
        "\0\0\0\x18"u8.CopyTo(data);
        "ftypisom"u8.CopyTo(data.AsSpan(4));
        await ProtonDriveHarness.WriteOldAsync(source, data);
        var root = service.DriveRoot()!;
        var transfer = photos ? service.StartImportPhotos([source], null) : service.StartUpload(source, root);
        await Drive.WaitUntilAsync(() => service.GetState().Transfers.Single(t => t.Id == transfer).Status is ActivityStatus.Done or ActivityStatus.Failed, "the video upload");
        var item = Assert.Single(await service.ListDriveAsync(photos ? ProtonPhotos.TimelineId : root, Ct));
        return (item.Id, data);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Seek_reads_only_requested_blocks_of_one_verified_revision(bool photos)
    {
        await using var service = await Drive.StartServiceAsync();
        var (id, data) = await UploadMovieAsync(service, photos);
        int Blobs() => Drive.Proton.Requests.Count(r => r.Uri.AbsolutePath.StartsWith("/storage/blobs/", StringComparison.Ordinal));
        var before = Blobs();
        var first = await service.OpenVideoAsync(id, Ct);
        Assert.Equal(before + 1, Blobs());
        Assert.Equal("mov", first.Format);
        Assert.Equal(data.Length, first.Size);
        Assert.Equal(data[..Block], first.Bytes);
        Assert.True(Protocol.Fits(Protocol.Encode(new() { ["result"] = Protocol.ToNode(first) })));
        var tail = await service.ReadVideoAsync(new(first.Session, first.Size - 1), Ct);
        Assert.Equal(before + 2, Blobs());
        Assert.Equal(data[(2 * Block)..], tail.Bytes);
        Assert.Equal(data[Block..(2 * Block)], (await service.ReadVideoAsync(new(first.Session, Block + 10), Ct)).Bytes);
        service.CloseVideo(first.Session);
        await Assert.ThrowsAsync<ServiceException>(() => service.ReadVideoAsync(new(first.Session, 0), Ct));
    }

    [Fact]
    public async Task Later_ciphertext_substitution_stops_the_stream_even_when_it_decrypts()
    {
        await using var service = await Drive.StartServiceAsync();
        var (id, _) = await UploadMovieAsync(service);
        var first = await service.OpenVideoAsync(id, Ct);
        var blocks = Server.Find(id)!.Active!.Blocks;
        Server.ReplaceBlob(blocks[2].BlobId, Server.Blob(blocks[1].BlobId));
        await Assert.ThrowsAsync<ServiceException>(() => service.ReadVideoAsync(new(first.Session, Block), Ct));
        await Assert.ThrowsAsync<ServiceException>(() => service.ReadVideoAsync(new(first.Session, 0), Ct));
    }

    [Fact]
    public async Task A_reordered_manifest_is_refused_before_any_video_block_is_downloaded()
    {
        await using var service = await Drive.StartServiceAsync();
        var (id, _) = await UploadMovieAsync(service);
        SwapFirstTwoBlocks(Server.Find(id)!.Active!);
        var before = Drive.Proton.Requests.Count;
        await Assert.ThrowsAsync<ServiceException>(() => service.OpenVideoAsync(id, Ct));
        Assert.DoesNotContain(Drive.Proton.Requests.Skip(before), r => r.Uri.AbsolutePath.StartsWith("/storage/blobs/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Seek_beyond_four_GiB_and_close_during_a_read()
    {
        var offsets = Enumerable.Range(0, 2049).Select(i => (long)i * Block).ToArray();
        var last = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var media = new Proton.Drive.Sdk.ProtonDriveClient.VerifiedMedia(offsets, (index, _) => index switch
        {
            0 => Task.FromResult("\0\0\0\u0018ftypisom"u8.ToArray()),
            2047 => Task.FromResult(new byte[] { 1, 2 }),
            2046 => last.Task,
            _ => throw new InvalidOperationException("Read of a skipped block"),
        });
        var video = new VideoReader(media, new byte[20]);
        await video.ReadAsync(0, Ct);
        var block = await video.ReadAsync(offsets[^2] + 1, Ct);
        Assert.Equal(8L * 1024 * 1024 * 1024 - Block, block.Offset);
        var pending = video.ReadAsync(offsets[^3], Ct);
        video.Close();
        last.SetResult([3]);
        await Assert.ThrowsAsync<ServiceException>(() => pending);
    }

    [Fact]
    public void The_filename_cannot_make_a_playlist_playable()
    {
        Assert.Null(VideoReader.Identify("#EXTM3U\n"u8));
        Assert.Equal("matroska", VideoReader.Identify([0x1a,0x45,0xdf,0xa3,.. "webm"u8]));
    }

    [Fact]
    public void Transport_streams_need_consistent_packet_headers()
    {
        Assert.False(VideoReader.IsTransportStream("export const value = 42;"u8));
        Assert.False(VideoReader.IsTransportStream(Enumerable.Repeat((byte)'G', 188 * 5).ToArray()));
        var ts = TransportStream(188 * 5);
        Assert.Equal("mpegts", VideoReader.Identify(ts));
        ts[3] = 0x30;
        ts[4] = 183;
        Assert.False(VideoReader.IsTransportStream(ts));
        ts[3] = 0x20;
        Assert.True(VideoReader.IsTransportStream(ts));
        ts[188 * 4] = 0;
        Assert.False(VideoReader.IsTransportStream(ts));
    }

    internal static byte[] TransportStream(int length)
    {
        var bytes = new byte[length];
        for (var offset = 0; offset + 188 <= length; offset += 188)
        {
            // Null packets with a payload.
            ReadOnlySpan<byte> header = [0x47, 0x1f, 0xff, 0x10];
            header.CopyTo(bytes.AsSpan(offset));
        }
        return bytes;
    }
}
