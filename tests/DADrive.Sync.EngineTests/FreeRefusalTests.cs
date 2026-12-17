// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Drive.Sdk.Sync.Shared.SyncActivity;

namespace DADrive.Sync.EngineTests;

/// <summary>
/// A file whose space is not freed, because it does not hold what was recorded as synced, is tried again at every pass of
/// the engine's upkeep (Proton's ten seconds): it is read whole again only once it has changed, or its record has.
/// Read at every try, a large edited file was read without end, ten seconds apart.
/// </summary>
public sealed class FreeRefusalTests
{
    private static readonly DateTime SomeTime = new(2025, 6, 1, 8, 15, 30, DateTimeKind.Utc);

    [Fact]
    public async Task A_file_not_freed_is_not_read_again_until_it_changes()
    {
        const int size = 32 * 1024 * 1024;
        var synced = new byte[size];
        Random.Shared.NextBytes(synced);
        await using var h = await EngineHarness.StartAsync(prepare: harness => harness.Drive.PutFile("big.bin", synced, SomeTime), onDemand: true);
        await h.WaitUntilAsync(() => OnDemandTests.IsPlaceholder(h, "big.bin"), "the placeholder");
        await h.OnDemand!.FetchAsync("big.bin", OnDemandTests.IdOf(h, "big.bin"), null, TestContext.Current.CancellationToken);
        await h.WaitUntilAsync(() => h.Status == SyncStatus.Idle, "the engine idle");

        // Edited while nothing watched, its size and time put back: not the synced content, and not freed.
        await h.StopAgentAsync();
        var time = File.GetLastWriteTimeUtc(h.Local("big.bin"));
        var edited = (byte[])synced.Clone();
        edited[size / 2] ^= 1;
        File.WriteAllBytes(h.Local("big.bin"), edited);
        File.SetLastWriteTimeUtc(h.Local("big.bin"), time);
        await h.StartAgentAsync();
        await h.WaitUntilAsync(() => h.Status == SyncStatus.Idle, "the engine idle again");

        var tries = 0;
        var readAt = new long[4];
        h.OnDemand.BeforeLettingGo = _ =>
        {
            var at = Interlocked.Increment(ref tries);
            if (at < readAt.Length)
            {
                readAt[at] = BytesRead();
            }
        };
        OnDemandTests.SetState(h, "big.bin", OnDemandTests.State(h, "big.bin") with { Free = true });
        await h.WaitUntilAsync(() => Volatile.Read(ref tries) >= 3, "three tries to free its space", timeoutSeconds: 60);

        Assert.False(OnDemandTests.IsPlaceholder(h, "big.bin"));
        Assert.True(readAt[3] - readAt[2] < size / 2, $"read {readAt[3] - readAt[2]} bytes between two tries, the file being {size}");
        Assert.Equal(edited, File.ReadAllBytes(h.Local("big.bin")));
    }

    /// <summary>What this process has read, through any call: a file read whole adds its size.</summary>
    private static long BytesRead() =>
        long.Parse(File.ReadLines("/proc/self/io").First(l => l.StartsWith("rchar:", StringComparison.Ordinal))["rchar:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
}
