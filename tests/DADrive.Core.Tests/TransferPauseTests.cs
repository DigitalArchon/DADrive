// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using DADrive.Core.Backend;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

public sealed class TransferPauseTests : HostileServerTestsBase
{
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task A_paused_transfer_continues_the_same_file_and_checks_all_bytes(bool upload, bool reordered, bool photos)
    {
        await using var service = await Drive.StartServiceAsync();
        var path = Drive.Folder.Combine(photos ? "large.mp4" : "large.bin");
        var data = RandomNumberGenerator.GetBytes(4 * 1024 * 1024 * 4 + 73);
        await ProtonDriveHarness.WriteOldAsync(path, data);
        var root = service.DriveRoot()!;
        var saved = Drive.Folder.Combine("copy.bin");
        TransferInfo Line(int id) => service.GetState().Transfers.Single(t => t.Id == id);
        async Task Finished(int id)
        {
            await Drive.WaitUntilAsync(() => Line(id).Status is ActivityStatus.Done or ActivityStatus.Failed, "the transfer finished");
            Assert.True(Line(id).Status == ActivityStatus.Done, Line(id).Error);
        }

        if (photos) await Finished(service.StartImportPhotos([path], null));
        else if (!upload) await Finished(service.StartUpload(path, root));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = 0;
        var item = upload ? null : Assert.Single(await service.ListDriveAsync(photos ? PhotosIds.Timeline : root, Ct));
        var revision = photos ? Server.PhotosItems.Single().Active : upload ? null : Server.Find(item!.Id)!.Active;
        var first = revision is null ? null : "/storage/blobs/" + revision.Blocks[1].BlobId;
        if (reordered)
        {
            var blocks = revision!.Blocks;
            (blocks[3].BlobId, blocks[4].BlobId) = (blocks[4].BlobId, blocks[3].BlobId);
        }

        Drive.Proton.HoldAnswer = request =>
        {
            var url = request.RequestUri!;
            if (url.Host != FakeDrive.StorageHost || url.AbsolutePath == first) return null;
            if (upload && Interlocked.Increment(ref sent) == 1) return null;
            return release.Task;
        };
        try
        {
            var id = upload ? service.StartUpload(path, root) : service.StartDownload(item!.Id, Path.GetFileName(saved), Drive.Folder.Path);
            await Drive.WaitUntilAsync(() => Line(id).Pause == PauseState.Running || Line(id).Status == ActivityStatus.Failed,
                () => $"the first block ({Line(id)})");
            Assert.Equal(PauseState.Running, Line(id).Pause);
            service.PauseTransfer(id, true);
            await Drive.WaitUntilAsync(() => Line(id).Pause == PauseState.Paused || Line(id).Status == ActivityStatus.Failed,
                () => $"the SDK acknowledged Pause ({Line(id)})");
            Assert.Equal(PauseState.Paused, Line(id).Pause);
            Assert.False(File.Exists(saved));
            release.TrySetResult();
            Drive.Proton.HoldAnswer = null;
            service.PauseTransfer(id, false);
            if (reordered)
            {
                await Drive.WaitUntilAsync(() => Line(id).Status is ActivityStatus.Done or ActivityStatus.Failed, "the altered download checked");
                Assert.Equal(ActivityStatus.Failed, Line(id).Status);
                Assert.False(File.Exists(saved));
                Assert.Equal(PauseState.Unavailable, Line(id).Pause);
                return;
            }

            await Finished(id);
            if (upload)
            {
                var file = Assert.Single(await service.ListDriveAsync(root, Ct));
                await Finished(service.StartDownload(file.Id, Path.GetFileName(saved), Drive.Folder.Path));
            }
            else Assert.Single(Drive.Proton.Requests, r => r.Uri.AbsolutePath == first);
            Assert.Equal(data, await File.ReadAllBytesAsync(saved, Ct));
        }
        finally
        {
            release.TrySetResult();
            Drive.Proton.HoldAnswer = null;
        }
    }

    /// <summary>
    /// Review of 15 December: a paused transfer kept its place among the three that run at once, for up to an hour.
    /// With three paused, every other transfer waited with no reason given. Paused, a transfer gives its place up; and
    /// resumed, it is the first to get one, ahead of what was started since.
    /// </summary>
    [Fact]
    public async Task Paused_transfers_hold_no_place_and_a_resumed_one_goes_on_before_those_that_wait()
    {
        await using var service = await Drive.StartServiceAsync();
        var root = service.DriveRoot()!;
        TransferInfo Line(int id) => service.GetState().Transfers.Single(t => t.Id == id);
        async Task Finished(int id)
        {
            await Drive.WaitUntilAsync(() => Line(id).Status is ActivityStatus.Done or ActivityStatus.Failed, "the transfer finished");
            Assert.True(Line(id).Status == ActivityStatus.Done, Line(id).Error);
        }

        // Three large files on the Drive, and a fourth; each download is held after its first block.
        var items = new List<DriveItemInfo>();
        for (var i = 0; i < 4; i++)
        {
            var path = Drive.Folder.Combine($"large {i}.bin");
            await ProtonDriveHarness.WriteOldAsync(path, RandomNumberGenerator.GetBytes(4 * 1024 * 1024 * 2 + 73));
            await Finished(service.StartUpload(path, root));
        }

        items.AddRange((await service.ListDriveAsync(root, Ct)).OrderBy(i => i.Name, StringComparer.Ordinal));
        var firstBlocks = items.Select(i => "/storage/blobs/" + Server.Find(i.Id)!.Active!.Blocks[1].BlobId).ToHashSet(StringComparer.Ordinal);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Drive.Proton.HoldAnswer = request => request.RequestUri!.Host != FakeDrive.StorageHost || firstBlocks.Contains(request.RequestUri.AbsolutePath) ? null : release.Task;
        var into = Directory.CreateDirectory(Drive.Folder.Combine("down")).FullName;
        try
        {
            var running = items.Take(3).Select(i => service.StartDownload(i.Id, i.Name, into)).ToList();
            foreach (var id in running)
            {
                await Drive.WaitUntilAsync(() => Line(id).Pause == PauseState.Running || Line(id).Status == ActivityStatus.Failed, () => $"the first block ({Line(id)})");
            }

            // A fourth waits its turn: all three places are taken.
            var fourth = service.StartDownload(items[3].Id, items[3].Name, into);
            Assert.Equal(ActivityStatus.Waiting, Line(fourth).Status);

            // The three paused: the fourth runs, though none of them has ended.
            foreach (var id in running)
            {
                service.PauseTransfer(id, true);
            }

            foreach (var id in running)
            {
                await Drive.WaitUntilAsync(() => Line(id).Pause == PauseState.Paused || Line(id).Status == ActivityStatus.Failed, () => $"paused ({Line(id)})");
            }

            await Drive.WaitUntilAsync(() => Line(fourth).Status == ActivityStatus.InProgress, "the fourth running while the three are paused");

            // All resumed and nothing held any longer: each goes on from where it was, and all four arrive whole.
            release.TrySetResult();
            Drive.Proton.HoldAnswer = null;
            foreach (var id in running)
            {
                service.PauseTransfer(id, false);
            }

            foreach (var id in running.Append(fourth))
            {
                await Finished(id);
            }

            for (var i = 0; i < 4; i++)
            {
                Assert.Equal(await File.ReadAllBytesAsync(Drive.Folder.Combine($"large {i}.bin"), Ct), await File.ReadAllBytesAsync(Path.Combine(into, $"large {i}.bin"), Ct));
            }
        }
        finally
        {
            release.TrySetResult();
            Drive.Proton.HoldAnswer = null;
        }
    }

    [Fact]
    public async Task The_places_go_in_the_order_asked_for_but_first_to_one_that_is_resumed_and_not_to_one_given_up()
    {
        var slots = new TransferSlots(1);
        await slots.WaitAsync(Ct);
        using var givenUp = new CancellationTokenSource();
        var second = slots.WaitAsync(Ct);
        var third = slots.WaitAsync(givenUp.Token);
        var fourth = slots.WaitAsync(Ct);
        var resumed = slots.WaitAsync(Ct, first: true);
        Assert.False(second.IsCompleted || third.IsCompleted || fourth.IsCompleted || resumed.IsCompleted);

        // The resumed one first; then in the order they came, without the one that gave up.
        slots.Release();
        await resumed.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.False(second.IsCompleted);
        await givenUp.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => third.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        slots.Release();
        await second.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.False(fourth.IsCompleted);
        slots.Release();
        await fourth.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        // Given back with nobody waiting, the place is free again, once.
        slots.Release();
        await slots.WaitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.False(slots.WaitAsync(Ct).IsCompleted);
    }

    [Fact]
    public async Task A_pause_gives_the_place_up_once_it_has_stopped_and_takes_one_again_before_it_goes_on()
    {
        var states = new List<PauseState>();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var place = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = new List<TaskCompletionSource> { new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var events = new List<string>();
        var gate = new TransferPause(s => { lock (states) states.Add(s); if (s == PauseState.Paused) paused.TrySetResult(); }, TimeProvider.System)
        {
            Parked = () => { lock (events) events.Add("gave up its place"); },
            Unparked = async _ => { lock (events) events.Add("asked for a place"); await place.Task; lock (events) events.Add("has a place"); },
        };
        var running = gate.WaitForCompletionAsync(
            () => attempts[^1].Task,
            () => attempts[^1].Task.IsCanceled,
            () => attempts[^1].TrySetCanceled(),
            () => { lock (events) events.Add("resumed"); attempts.Add(new(TaskCreationOptions.RunContinuationsAsynchronously)); },
            Ct);
        gate.Progress();
        gate.Request(true);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        gate.Request(false);

        // (The state says "resuming" a moment before the place is asked for: waited for both, not the first alone.)
        await WaitAsync(() => { lock (states) lock (events) return states.Contains(PauseState.Resuming) && events.Count == 2; });
        lock (events) Assert.Equal(["gave up its place", "asked for a place"], events);

        // Not resumed until it has a place; then it runs again, and ends.
        place.SetResult();
        await WaitAsync(() => { lock (states) return states[^1] == PauseState.Running && attempts.Count == 2; });
        lock (events) Assert.Equal(["gave up its place", "asked for a place", "has a place", "resumed"], events);
        attempts[^1].SetResult();
        await running.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        lock (states) Assert.Equal([PauseState.Running, PauseState.Pausing, PauseState.Paused, PauseState.Resuming, PauseState.Running, PauseState.Unavailable], states);

        static async Task WaitAsync(Func<bool> condition)
        {
            var began = System.Diagnostics.Stopwatch.GetTimestamp();
            while (!condition())
            {
                Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(began) < TimeSpan.FromSeconds(5), "timed out");
                await Task.Delay(10, Ct);
            }
        }
    }

    [Fact]
    public async Task Cancellation_while_paused_never_restarts_the_controller()
    {
        using var cancel = new CancellationTokenSource();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TransferPause(s => { if (s == PauseState.Paused) paused.TrySetResult(); }, TimeProvider.System);
        var resumes = 0;
        var running = gate.WaitForCompletionAsync(() => attempt.Task, () => attempt.Task.IsCanceled, () => attempt.TrySetCanceled(),
            () => resumes++, cancel.Token);
        gate.Progress();
        gate.Request(true);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(3), Ct);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(3), Ct));
        gate.Request(false);
        Assert.Equal(0, resumes);
    }
}
