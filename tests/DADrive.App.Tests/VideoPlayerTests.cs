// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App.Tests;

public sealed class VideoPlayerTests
{
    [Fact]
    public async Task Stop_returns_while_the_next_block_is_still_outstanding()
    {
        var path = Environment.GetEnvironmentVariable("DADRIVE_TEST_VIDEO");
        Assert.SkipUnless(path is { Length: > 0 }, "Set DADRIVE_TEST_VIDEO to a multi-block MP4 to exercise the installed libmpv.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(15));
        await using var stream = File.OpenRead(path);
        var bytes = new byte[4 * 1024 * 1024];
        await stream.ReadExactlyAsync(bytes, stop.Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource<VideoBlock?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new VideoBlock(Guid.NewGuid(), stream.Length, "mov", 0, bytes);
        var playing = VideoPlayer.RunAsync(first, (_, _) =>
        {
            started.TrySetResult();
            return waiting.Task;
        }, stop.Token, headless: true);

        await started.Task.WaitAsync(stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => playing.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        waiting.SetResult(null);
    }

    // Optional integration test with system libmpv. Generate a short MP4 with its index at the end, for example
    // ffmpeg -f lavfi -i testsrc2=duration=4:size=1920x1080:rate=30 -c:v mpeg4 -q:v 1 seek.mp4
    [Fact]
    public async Task The_player_can_read_the_end_index_then_play_from_the_start()
    {
        var path = Environment.GetEnvironmentVariable("DADRIVE_TEST_VIDEO");
        Assert.SkipUnless(path is { Length: > 0 }, "Set DADRIVE_TEST_VIDEO to a multi-block MP4 to exercise the installed libmpv.");
        const int block = 4 * 1024 * 1024;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(25));
        await using var stream = File.OpenRead(path);
        Assert.True(stream.Length > 2 * block);
        var session = Guid.NewGuid();
        var reads = new List<long>();
        async Task<VideoBlock?> Read(long offset, CancellationToken token)
        {
            var start = offset - offset % block;
            reads.Add(start);
            var contents = new byte[Math.Min(block, stream.Length - start)];
            stream.Position = start;
            await stream.ReadExactlyAsync(contents, token);
            return new VideoBlock(session, stream.Length, "mov", start, contents);
        }

        await VideoPlayer.RunAsync((await Read(0, limit.Token))!, Read, limit.Token, headless: true);
        Assert.Equal((stream.Length - 1) / block * block, reads[1]);
        Assert.Contains((long)block, reads);
    }
}
