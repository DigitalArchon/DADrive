// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;

namespace DADrive.Core.Tests;

/// <summary>
/// The upkeep of encrypted folders (a look at the header, a look at where the folder is) is asked for by the Drive's
/// change feed, which a server writes: however often it is asked for, one look is taken at a time.
/// </summary>
public sealed class FolderUpkeepTests : IDisposable
{
    private readonly CancellationTokenSource _stopping = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _stopping.Cancel();
        _stopping.Dispose();
    }

    [Fact]
    public async Task Asked_for_many_times_it_runs_once_and_never_twice_at_once_for_a_folder()
    {
        var runs = new ConcurrentQueue<int>();
        var atOnce = 0;
        var most = 0;
        var release = new SemaphoreSlim(0);
        var upkeep = new FolderUpkeep(
            async folder =>
            {
                most = Math.Max(most, Interlocked.Increment(ref atOnce));
                runs.Enqueue(folder);
                await release.WaitAsync(Ct);
                Interlocked.Decrement(ref atOnce);

                return null;
            },
            _stopping.Token);

        // A burst for one folder, and one request for another: one run each, the two side by side.
        for (var i = 0; i < 1000; i++)
        {
            upkeep.Ask(1, TimeSpan.FromMilliseconds(20));
        }

        upkeep.Ask(2, TimeSpan.Zero);
        await UntilAsync(() => runs.Count == 2);
        Assert.Equal([1, 2], runs.Order());

        // Asked for again while it runs: not started beside the run going on, and run once more after it.
        for (var i = 0; i < 1000; i++)
        {
            upkeep.Ask(1, TimeSpan.Zero);
        }

        await Task.Delay(100, Ct);
        Assert.Equal(2, runs.Count);
        release.Release(2);
        await UntilAsync(() => runs.Count == 3);
        release.Release(1);
        await UntilAsync(() => !upkeep.IsDue(1) && !upkeep.IsDue(2));
        Assert.Equal(3, runs.Count);
        Assert.Equal(2, most);
    }

    [Fact]
    public async Task Asked_for_sooner_it_runs_sooner_and_it_runs_again_by_itself_when_it_says_so()
    {
        var runs = 0;
        var upkeep = new FolderUpkeep(
            _ => Task.FromResult<TimeSpan?>(Interlocked.Increment(ref runs) < 3 ? TimeSpan.FromMilliseconds(10) : null),
            _stopping.Token);

        // Due in an hour; asked for at once: run at once, then twice more as it says, and then no more.
        upkeep.Ask(7, TimeSpan.FromHours(1));
        await Task.Delay(100, Ct);
        Assert.Equal(0, runs);
        upkeep.Ask(7, TimeSpan.Zero);
        await UntilAsync(() => runs == 3 && !upkeep.IsDue(7));

        // A later request does not put off one that is due sooner.
        upkeep.Ask(7, TimeSpan.FromMilliseconds(20));
        upkeep.Ask(7, TimeSpan.FromHours(1));
        await UntilAsync(() => runs == 4);
    }

    [Fact]
    public async Task A_run_that_fails_does_not_end_the_upkeep_and_stopping_does()
    {
        var runs = 0;
        var upkeep = new FolderUpkeep(
            _ => Interlocked.Increment(ref runs) == 1 ? throw new IOException("The Drive did not answer") : Task.FromResult<TimeSpan?>(null),
            _stopping.Token);
        upkeep.Ask(1, TimeSpan.Zero);
        await UntilAsync(() => runs == 1 && !upkeep.IsDue(1));
        upkeep.Ask(1, TimeSpan.Zero);
        await UntilAsync(() => runs == 2 && !upkeep.IsDue(1));

        await _stopping.CancelAsync();
        upkeep.Ask(1, TimeSpan.Zero);
        await Task.Delay(100, Ct);
        Assert.Equal(2, runs);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 20_000;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < deadline, "Not in time");
            await Task.Delay(10, Ct);
        }
    }
}
