// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.Linux.Tests;

public sealed class WatcherHarnessTests
{
    /// <summary>
    /// Other test classes start programs (ln, bash, mkfifo, btrfs) while the watcher's tests run. Without the gate in
    /// <see cref="Programs"/>, about one start in seven here saw a file it had prepared reported as changed.
    /// </summary>
    [Fact]
    public async Task What_a_test_prepares_before_watching_is_not_reported_as_changed_when_programs_are_started_beside_it()
    {
        using var stop = new CancellationTokenSource();
        var starting = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var program = Programs.Start("true", []);
                program.WaitForExit(TimeSpan.FromSeconds(10));
            }
        })).ToArray();

        try
        {
            for (var round = 0; round < 40; round++)
            {
                // Its own check fails the test if anything but the start is reported.
                using var h = await WatcherHarness.StartAsync(x =>
                {
                    File.WriteAllText(x.InRoot("notes.md"), "v1");
                    File.WriteAllText(x.InRoot("plan.txt"), "plan");
                });
            }
        }
        finally
        {
            stop.Cancel();
            await Task.WhenAll(starting).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
    }
}
