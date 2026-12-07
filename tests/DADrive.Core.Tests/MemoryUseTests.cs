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

    /// <summary>
    /// Once everything has been quiet for a while after work, the service gives back what the work left behind (the heap
    /// compacted, the C library's free memory handed back), and says so. Not while a folder syncs.
    /// </summary>
    [Fact]
    public async Task Quiet_after_work_the_service_gives_back_memory_and_says_so()
    {
        using var drive = new ProtonDriveHarness { Options = options => options with { TrimAfterQuiet = TimeSpan.FromMilliseconds(400) } };
        await using var service = await drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Work", Ct);
        var local = Directory.CreateDirectory(drive.Folder.Combine("Work")).FullName;
        await service.AddFolderAsync(local, remote, "Work", Ct);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "report.txt"), "the work");
        await drive.WaitUntilAsync(() => service.GetState().Status == Ipc.OverallStatus.UpToDate && service.GetState().Activity.Any(a => a.Name == "report.txt"), "the work done");

        // Work enough to be worth giving back (counted for the whole process, as the service counts it).
        for (var i = 0; i < 48; i++)
        {
            GC.KeepAlive(new byte[1 << 20]);
        }

        await drive.WaitUntilAsync(() => drive.Log.Lines.Any(l => l.Contains("memory given back", StringComparison.Ordinal)), "memory given back");
    }

    private static async Task WaitsAnHourAsync(CancellationToken cancellationToken) =>
        await Task.Delay(TimeSpan.FromHours(1), cancellationToken);
}
