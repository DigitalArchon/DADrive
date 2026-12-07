// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Core.Tests;

/// <summary>The service's account of itself, for finding what its memory is and what wakes it while idle.</summary>
public sealed class MemoryUseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_timers_listed_name_the_async_method_waiting_on_a_delay_and_a_timers_period()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var waiting = WaitsAnHourAsync(stop.Token);
        using var ticking = new Timer(_ => { }, null, TimeSpan.FromMinutes(7), TimeSpan.FromMilliseconds(4321));

        var timers = MemoryUse.Timers();

        Assert.Contains(timers, t => t.Contains(nameof(WaitsAnHourAsync), StringComparison.Ordinal));
        Assert.Contains(timers, t => t.Contains("4321 ms", StringComparison.Ordinal));
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    [Fact]
    public void The_report_says_the_private_memory_and_the_heap_and_a_compaction_gives_the_before()
    {
        var report = MemoryUse.Report(compact: true, trim: true);

        Assert.True(report.PrivateBytes > 0);
        Assert.True(report.HeapBytes > 0);
        Assert.NotNull(report.BeforeCompacting);
    }

    private static async Task WaitsAnHourAsync(CancellationToken cancellationToken) =>
        await Task.Delay(TimeSpan.FromHours(1), cancellationToken);
}
