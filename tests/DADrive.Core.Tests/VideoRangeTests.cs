// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Core.OnDemand;
using DADrive.Ipc;
using Proton.Drive.Sdk;

namespace DADrive.Core.Tests;

public sealed class VideoRangeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly MountOpen Open = new("movie.mp4", 1, "player");
    private static readonly byte[] Header = "\0\0\0\u0018ftypisom"u8.ToArray();

    [Fact]
    public async Task Sequential_reads_look_one_block_ahead_and_cross_variable_block_boundaries()
    {
        byte[][] blocks = [Header, [1, 2, 3], [4], [5, 6, 7, 8, 9]];
        List<int> requested = [];
        var media = new ProtonDriveClient.VerifiedMedia([0, 12, 15, 16, 21], (index, _) =>
        {
            requested.Add(index);
            return Task.FromResult(blocks[index]);
        });
        var reader = new VideoReader(media, SHA1.HashData(blocks.SelectMany(b => b).ToArray()));
        using var stream = new MountedVideo(Open, reader, await reader.ReadAsync(0, Ct), () => true, () => { });
        Assert.Equal(Header[..4], (await stream.ReadAsync(0, 4, Ct)).ToArray());
        Assert.Equal([0], requested);
        Assert.Equal(Header[4..8], (await stream.ReadAsync(4, 4, Ct)).ToArray());
        Assert.Equal([0, 1], requested);
        byte[] expected = [.. Header[8..], 1, 2, 3, 4, 5, 6, 7, 8, 9];
        Assert.Equal(expected, (await stream.ReadAsync(8, 13, Ct)).ToArray());
        Assert.Equal([0, 1, 2, 3], requested);
    }

    [Fact]
    public async Task A_seek_beyond_four_GiB_skips_intermediate_ranges_and_rejects_bad_requests()
    {
        const int block = 4 * 1024 * 1024;
        var offsets = Enumerable.Range(0, 2049).Select(i => (long)i * block).ToArray();
        var media = new ProtonDriveClient.VerifiedMedia(offsets, (index, _) => index switch
        {
            0 => Task.FromResult(Header),
            2047 => Task.FromResult(new byte[] { 4, 3, 2, 1 }),
            _ => throw new InvalidOperationException("Read of a skipped block"),
        });
        var reader = new VideoReader(media, new byte[20]);
        using var stream = new MountedVideo(Open, reader, await reader.ReadAsync(0, Ct), () => true, () => { });
        Assert.Equal(new byte[] { 3, 2 }, (await stream.ReadAsync(offsets[^2] + 1, 2, Ct)).ToArray());
        await Assert.ThrowsAsync<IOException>(() => stream.ReadAsync(long.MaxValue, 1, Ct));
        await Assert.ThrowsAsync<IOException>(() => stream.ReadAsync(-1, 1, Ct));
        await Assert.ThrowsAsync<IOException>(() => stream.ReadAsync(0, 1024 * 1024 + 1, Ct));
    }

    [Fact]
    public async Task Seeking_past_a_slow_read_ahead_cancels_it_and_reuses_the_verified_reader()
    {
        var requests = new List<int>();
        var cancelled = false;
        var media = new ProtonDriveClient.VerifiedMedia([0, 12, 24, 36], async (index, token) =>
        {
            requests.Add(index);
            if (index == 1 && !cancelled)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(15), token); }
                catch (OperationCanceledException) { cancelled = true; throw; }
            }
            return Header;
        });
        var reader = new VideoReader(media, SHA1.HashData([.. Header, .. Header, .. Header]));
        using var stream = new MountedVideo(Open, reader, await reader.ReadAsync(0, Ct), () => true, () => { });
        await stream.ReadAsync(0, 4, Ct);
        await stream.ReadAsync(4, 4, Ct);
        Assert.Equal([0, 1], requests);
        Assert.Equal(Header[1..4], (await stream.ReadAsync(25, 3, Ct).WaitAsync(TimeSpan.FromSeconds(2), Ct)).ToArray());
        Assert.True(cancelled);
        Assert.Equal(Header, (await stream.ReadAsync(12, 12, Ct)).ToArray());
        Assert.Equal([0, 1, 2, 1], requests);
    }

    [Fact]
    public async Task A_paused_handle_can_drop_every_block_and_resume_on_the_same_manifest()
    {
        var requests = new List<int>();
        var media = new ProtonDriveClient.VerifiedMedia([0, 12, 24, 36], (index, _) =>
        {
            requests.Add(index);
            return Task.FromResult(Header);
        });
        var reader = new VideoReader(media, SHA1.HashData([.. Header, .. Header, .. Header]));
        using var stream = new MountedVideo(Open, reader, await reader.ReadAsync(0, Ct), () => true, () => { });
        await stream.ReadAsync(0, 4, Ct);
        await stream.ReadAsync(4, 4, Ct);
        Assert.Equal([0, 1], requests);
        Assert.False(stream.ReleaseIdleBlocks(TimeSpan.FromMinutes(1)));
        Assert.True(stream.ReleaseIdleBlocks(TimeSpan.Zero));
        Assert.False(stream.ReleaseIdleBlocks(TimeSpan.Zero));
        Assert.Equal(Header, (await stream.ReadAsync(12, 12, Ct)).ToArray());
        Assert.Equal(Header, (await stream.ReadAsync(24, 12, Ct)).ToArray());
        Assert.Equal([0, 1, 1, 2], requests);
    }

    [Fact]
    public async Task Closing_cancels_the_speculative_read_and_releases_the_slot_once()
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var media = new ProtonDriveClient.VerifiedMedia([0, 12, 24], async (index, token) =>
        {
            if (index == 0) return Header;
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), token);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }
            return Header;
        });
        var reader = new VideoReader(media, new byte[20]);
        var releases = 0;
        var stream = new MountedVideo(Open, reader, await reader.ReadAsync(0, Ct), () => true, () => releases++);
        await stream.ReadAsync(0, 4, Ct);
        await stream.ReadAsync(4, 4, Ct);
        stream.Dispose();
        stream.Dispose();
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2), Ct);
        Assert.Equal(1, releases);
        await Assert.ThrowsAsync<IOException>(() => stream.ReadAsync(0, 1, Ct));
    }

    [Fact]
    public async Task A_bad_whole_file_checksum_refuses_the_last_range()
    {
        var media = new ProtonDriveClient.VerifiedMedia([0, 12, 24], (_, _) => Task.FromResult(Header));
        var reader = new VideoReader(media, new byte[20]);
        using var stream = new MountedVideo(Open, reader, await reader.ReadAsync(0, Ct), () => true, () => { });
        await Assert.ThrowsAsync<ServiceException>(() => stream.ReadAsync(0, 24, Ct));
    }
}
