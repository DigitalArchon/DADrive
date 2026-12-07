// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>What a syncing folder says it has left: a number that falls as the items are synced, and is gone when all are.</summary>
public sealed class SyncProgressTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new() { Options = options => options with { ProgressEvery = TimeSpan.FromMilliseconds(40) } };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task Repeated_progress_timeouts_leave_only_one_query_on_a_busy_engine()
    {
        _drive.Options = options => options with { ProgressEvery = TimeSpan.FromHours(1) };
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync")).FullName;
        var folder = await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "initial scan finished");
        var engine = service.EngineOf(folder.Id)!;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        engine.DuringQuery = () =>
        {
            Interlocked.Increment(ref entered);
            return release.Task;
        };
        try
        {
            for (var i = 0; i < 5; i++)
            {
                Assert.Null(await engine.CountLeftAsync(100, TimeSpan.FromMilliseconds(20)));
            }

            Assert.Equal(1, Volatile.Read(ref entered));
        }
        finally
        {
            engine.DuringQuery = null;
            release.TrySetResult();
        }

        await _drive.WaitUntilAsync(async () => await engine.CountLeftAsync(100, TimeSpan.FromSeconds(2)) == 0, "progress available again");
    }

    [Fact]
    public async Task A_folder_with_much_to_sync_says_how_many_items_are_left_and_the_number_falls_to_nothing()
    {
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        const int Files = 120;
        for (var i = 0; i < Files; i++)
        {
            Directory.CreateDirectory(Path.Combine(local, $"box {i % 4}"));
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, $"box {i % 4}", $"paper {i}.txt"), $"paper {i}");
        }

        await service.AddFolderAsync(local, remote, "Sync", Ct);
        var said = new List<(int Left, int Of)>();
        // As long as it takes while what is left keeps falling: 120 files on a busy machine take more than 90 seconds.
        await _drive.WaitWhileProgressingAsync(
            () =>
            {
                var state = service.GetState();
                var folder = state.Folders.Single();
                if (folder is { ItemsLeft: { } left, ItemsToSync: { } of } && (said.Count == 0 || said[^1] != (left, of)))
                {
                    said.Add((left, of));
                }

                return state.Status == OverallStatus.UpToDate && folder.ItemsLeft is null;
            },
            () => (service.GetState().Folders.Single().ItemsLeft, service.GetState().Folders.Single().Status),
            "up to date with nothing left");

        // It was said while it synced, and from one saying to the next what is left only fell: from about everything
        // (the files, and the folders they are in) to a few. The whole it is a part of never shrank under it.
        Assert.True(said.Count >= 3, "said: " + string.Join(" ", said));
        Assert.InRange(said.Max(s => s.Left), Files, Files + 10);
        Assert.True(said[^1].Left < Files / 2, "said: " + string.Join(" ", said));
        Assert.All(said, s => Assert.InRange(s.Left, 1, s.Of));
        var after = said.SkipWhile(s => s.Left < said.Max(m => m.Left)).ToList();
        Assert.Equal(after.Select(s => s.Left).OrderDescending(), after.Select(s => s.Left));
        Assert.Equal(said.Select(s => s.Of).Order(), said.Select(s => s.Of));

        // And with everything synced nothing more is said of it, while the files are all on the Drive.
        Assert.Null(service.GetState().Folders.Single().ItemsToSync);
        var boxes = await service.ListDriveAsync(remote, Ct);
        Assert.Equal(4, boxes.Count);
        var onDrive = 0;
        foreach (var box in boxes)
        {
            onDrive += (await service.ListDriveAsync(box.Id, Ct)).Count;
        }

        Assert.Equal(Files, onDrive);
        Assert.Empty(_drive.Proton.Unexpected);
    }
}
