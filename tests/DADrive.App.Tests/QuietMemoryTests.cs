// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.App.Services;

namespace DADrive.App.Tests;

/// <summary>
/// The background app gives memory back once it has been quiet, as the sync service does: after a sync it kept what the
/// status messages left behind, 24 MiB, for as long as it ran (16 December 2026).
/// </summary>
/// <remarks>
/// On a clock the tests move on themselves, with the quiet as it ships. They first touched it every 20 ms against a quiet
/// of 100 ms, on the system's clock: on a busy machine one of those 20 ms took longer than 100, the quiet came in between,
/// as it should, and the test said it came too early (lab run of 16 December, three machines in five).
/// </remarks>
public sealed class QuietMemoryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Once_quiet_after_enough_was_allocated_it_collects_and_not_before()
    {
        var time = new ManualTime();
        using var memory = new QuietMemory(afterAllocating: 0, time: time);
        Assert.Equal((0, 0), (memory.Looked, memory.Trimmed));

        // Something kept happening: nothing is done until it stops.
        for (var i = 0; i < 10; i++)
        {
            memory.Touch();
            time.Advance(QuietMemory.QuietFor - TimeSpan.FromSeconds(1));
        }

        Assert.Equal(0, memory.Looked);
        var collections = GC.CollectionCount(GC.MaxGeneration);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal((1, 1), (memory.Looked, memory.Trimmed));
        Assert.True(GC.CollectionCount(GC.MaxGeneration) > collections, "no full collection was made");
    }

    [Fact]
    public void With_too_little_allocated_since_the_last_time_it_does_nothing()
    {
        var time = new ManualTime();
        using var memory = new QuietMemory(afterAllocating: long.MaxValue, time: time);
        memory.Touch();
        time.Advance(QuietMemory.QuietFor);
        Assert.Equal((1, 0), (memory.Looked, memory.Trimmed));

        // And nothing more happens by itself: no timer runs while nothing is touched.
        time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, memory.Looked);
    }

    /// <summary>On the system's clock, as in the tray: the quiet comes by itself.</summary>
    [Fact]
    public async Task On_the_systems_clock_the_quiet_comes_by_itself()
    {
        using var memory = new QuietMemory(TimeSpan.FromMilliseconds(50), afterAllocating: long.MaxValue);
        memory.Touch();
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        while (memory.Looked == 0)
        {
            Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(began) < TimeSpan.FromSeconds(10), "the quiet never came");
            await Task.Delay(10, Ct);
        }
    }

    [Fact]
    public void Touched_after_it_was_disposed_it_does_nothing()
    {
        var memory = new QuietMemory(TimeSpan.FromMilliseconds(10), afterAllocating: 0);
        memory.Dispose();
        memory.Touch();
        Assert.Equal(0, memory.Looked);
    }

    /// <summary>A clock moved on by hand. Its timers fire when it reaches them, on the thread that moves it.</summary>
    private sealed class ManualTime : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private TimeSpan _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            var until = _now + by;
            while (_timers.Where(t => t.Due <= until).MinBy(t => t.Due) is { } next)
            {
                _now = next.Due!.Value;
                next.Fire();
            }

            _now = until;
        }

        private sealed class ManualTimer(ManualTime time, TimerCallback callback, object? state) : ITimer
        {
            private TimeSpan _period = Timeout.InfiniteTimeSpan;

            public TimeSpan? Due { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : time._now + dueTime;
                _period = period;
                return true;
            }

            public void Fire()
            {
                Due = _period == Timeout.InfiniteTimeSpan ? null : Due + _period;
                callback(state);
            }

            public void Dispose()
            {
                Due = null;
                time._timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();

                return ValueTask.CompletedTask;
            }
        }
    }
}
