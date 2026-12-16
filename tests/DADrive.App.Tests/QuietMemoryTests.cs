// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.App.Services;

namespace DADrive.App.Tests;

/// <summary>
/// The background app gives memory back once it has been quiet, as the sync service does: after a sync it kept what the
/// status messages left behind, 24 MiB, for as long as it ran (16 December 2026).
/// </summary>
public sealed class QuietMemoryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task WaitAsync(Func<bool> condition, string what)
    {
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        while (!condition())
        {
            Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(began) < TimeSpan.FromSeconds(10), "timed out waiting for " + what);
            await Task.Delay(10, Ct);
        }
    }

    [Fact]
    public async Task Once_quiet_after_enough_was_allocated_it_collects_and_not_before()
    {
        using var memory = new QuietMemory(TimeSpan.FromMilliseconds(100), afterAllocating: 0);
        Assert.Equal((0, 0), (memory.Looked, memory.Trimmed));

        // Something kept happening: nothing is done until it stops.
        for (var i = 0; i < 10; i++)
        {
            memory.Touch();
            await Task.Delay(20, Ct);
        }

        Assert.Equal(0, memory.Looked);
        var collections = GC.CollectionCount(GC.MaxGeneration);
        await WaitAsync(() => memory.Looked == 1, "the quiet");
        Assert.Equal(1, memory.Trimmed);
        Assert.True(GC.CollectionCount(GC.MaxGeneration) > collections, "no full collection was made");
    }

    [Fact]
    public async Task With_too_little_allocated_since_the_last_time_it_does_nothing()
    {
        using var memory = new QuietMemory(TimeSpan.FromMilliseconds(50), afterAllocating: long.MaxValue);
        memory.Touch();
        await WaitAsync(() => memory.Looked == 1, "the quiet");
        Assert.Equal(0, memory.Trimmed);

        // And nothing more happens by itself: no timer runs while nothing is touched.
        await Task.Delay(200, Ct);
        Assert.Equal(1, memory.Looked);
    }

    [Fact]
    public void Touched_after_it_was_disposed_it_does_nothing()
    {
        var memory = new QuietMemory(TimeSpan.FromMilliseconds(10), afterAllocating: 0);
        memory.Dispose();
        memory.Touch();
        Assert.Equal(0, memory.Looked);
    }
}
