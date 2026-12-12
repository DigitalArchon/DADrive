// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.Core.OnDemand;
using DADrive.Sync.Linux.Tests;

namespace DADrive.Sync.EngineTests;

/// <summary>
/// The mount holds a descriptor for every item the kernel knows through it, and the kernel forgets items only when it
/// needs the memory. A walk through more items than the mount may hold descriptors for (a large Drive under the
/// 524,288 systemd gives a session) had each lookup past the limit fail for the program with "too many open files":
/// the mount now has the kernel forget the items used longest ago before that. Measured on 12 December 2026: 500,000
/// files under a limit of 300,000 gave 16,405 failures before, none after. Skipped where FUSE cannot be mounted by a
/// user.
/// </summary>
public sealed class MountDescriptorsTests
{
    private static bool CanMount => File.Exists("/dev/fuse") && MountTable.FindFuse3() is not null && File.Exists(Path.Combine(AppContext.BaseDirectory, "dadrive-mount"));

    [Fact]
    public async Task A_walk_through_more_items_than_the_mount_may_hold_descriptors_for_reads_every_one()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        var ct = TestContext.Current.CancellationToken;
        using var folder = new TestFolder();

        // 3,000 files in 30 folders, under a limit of 1,024 descriptors: three times what the mount may hold.
        var store = Directory.CreateDirectory(folder.Combine("store")).FullName;
        for (var d = 0; d < 30; d++)
        {
            var inner = Directory.CreateDirectory(Path.Combine(store, $"folder {d:00}")).FullName;
            for (var f = 0; f < 100; f++)
            {
                File.WriteAllBytes(Path.Combine(inner, $"file {f:000}.txt"), [(byte)f]);
            }
        }

        var place = Directory.CreateDirectory(folder.Combine("place")).FullName;

        // The limit is set before the mount starts (it raises its own to the most it is allowed, which is this).
        var start = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("ulimit -n 1024 && exec \"$0\" \"$@\"");
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "dadrive-mount"));
        start.ArgumentList.Add(store);
        start.ArgumentList.Add(place);
        using var mount = Programs.Start(start);
        var errors = mount.StandardError.ReadToEndAsync(ct);
        try
        {
            var first = await mount.StandardOutput.ReadLineAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), ct);
            Assert.True(first?.Contains("\"mounted\":true", StringComparison.Ordinal), $"the mount said it is mounted: {first}");

            // Every file looked at, as `find -ls` or a backup would: each a lookup the kernel keeps.
            var seen = 0;
            var failed = new List<string>();
            foreach (var file in Directory.EnumerateFiles(place, "*", SearchOption.AllDirectories))
            {
                try
                {
                    Assert.Equal(1, new FileInfo(file).Length);
                    seen++;
                }
                catch (IOException ex)
                {
                    failed.Add(ex.Message);
                }
            }

            Assert.Empty(failed.Distinct());
            Assert.Equal(3000, seen);
        }
        finally
        {
            try
            {
                await mount.StandardInput.WriteLineAsync("{\"quit\":true}".AsMemory(), ct);
                await mount.StandardInput.FlushAsync(ct);
                await mount.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(15), ct);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException)
            {
                mount.Kill();
            }

            await MountTable.ClearLeftOverAsync(place, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
        }

        Assert.Equal(0, mount.ExitCode);
        Assert.DoesNotContain("not ended cleanly", await errors, StringComparison.Ordinal);
    }
}
