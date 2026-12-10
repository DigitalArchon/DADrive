// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// The upload of a version put back, and its limit without progress (review of beta.3): the limit runs from the
/// upload's first progress, not while it waits its turn behind sync's own uploads in Proton's upload queue.
/// </summary>
public sealed class RestoreUploadTests : RestoreVersionBase
{
    /// <summary>Proton's library sends a file up in blocks of this size, and lets six of them go up at once.</summary>
    private const int Block = 1 << 22;

    /// <summary>
    /// While sync uploads a large file, a version put back waits its turn in the upload queue of Proton's library, and
    /// sends nothing until then. It waited longer than the stall limit here, and was given up as having "made no
    /// progress", at every try. It is not given up while the upload ahead of it is moving.
    /// </summary>
    [Fact]
    public async Task A_version_waiting_its_turn_behind_a_large_upload_of_syncs_is_not_given_up()
    {
        var (service, local, remote, folderId) = await SyncedWithHistoryAsync(("a.txt", "a then"));
        await using var _ = service;
        var moment = await RestoreSteps.MomentAllSeenAsync(_drive, service, folderId);
        var a = await SaveVersionsAsync(service, remote, local, "a.txt", "a since");
        await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.Text.Contains("1 file given back", StringComparison.Ordinal));

        // A file of nine blocks, made after the look (the history has not seen it yet when the folder is put back, so it
        // is left as it is): its blocks are held in the stand-in, and let through one at a time.
        var held = new ConcurrentQueue<TaskCompletionSource>();
        var holding = 1;
        var draftOfA = 0;
        _drive.Proton.HoldAnswer = request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path.EndsWith($"/files/{a.Id}/revisions", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref draftOfA);
            }

            if (Volatile.Read(ref holding) == 0 || path != "/storage/blocks")
            {
                return null;
            }

            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            held.Enqueue(hold);

            return hold.Task;
        };
        var limit = TimeSpan.FromSeconds(3);
        service.UploadStallLimit = limit;
        try
        {
            var large = new byte[(9 * Block) - 1000];
            new Random(1).NextBytes(large);
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "large.bin"), large);
            await _drive.WaitUntilAsync(() => held.Count >= 6, () => $"six blocks of the large file on their way; there are {held.Count}");

            // The version from then comes down, and is then to go up: behind the large file.
            var started = DateTime.UtcNow;
            service.StartRestore(folderId);

            // Three of the large file's blocks, one every half limit: each is a sign that uploads are moving, and none
            // makes room for the version yet (Proton's queue lets a file in once there is room for a block of it: after
            // the fourth of nine, with six at a time).
            for (var block = 1; block <= 3; block++)
            {
                await Task.Delay(limit / 2, Ct);
                var before = service.UploadsMoved;
                Assert.True(held.TryDequeue(out var hold));
                hold.SetResult();
                await _drive.WaitUntilAsync(() => service.UploadsMoved > before, "sync to say its upload moved");
                Assert.True(service.GetState().Restore is { Stage: "running" }, $"After {block} blocks: {service.GetState().Restore?.Stage}: {service.GetState().Restore?.Text} {string.Join("; ", service.GetState().Restore?.Details ?? [])}");
            }

            // Longer than the limit by now, with nothing of the version sent: it was waiting its turn.
            Assert.True(DateTime.UtcNow - started > limit);
            Assert.Equal(0, Volatile.Read(ref draftOfA));

            // The rest of the large file: the version's turn comes.
            Volatile.Write(ref holding, 0);
            while (held.TryDequeue(out var hold))
            {
                hold.SetResult();
            }

            var done = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed");
            Assert.True(done.Stage == "done", done.Text + " | " + string.Join("; ", done.Details));
            Assert.Contains("1 file given back the version from then", done.Text, StringComparison.Ordinal);
            await _drive.WaitUntilAsync(async () => await File.ReadAllTextAsync(Path.Combine(local, "a.txt"), Ct) == "a then", "the version from then here");
        }
        finally
        {
            Volatile.Write(ref holding, 0);
            _drive.Proton.HoldAnswer = null;
            while (held.TryDequeue(out var hold))
            {
                hold.TrySetResult();
            }
        }
    }

    /// <summary>
    /// An upload whose first block went up and whose next does not is given up at the limit, as before: the limit runs
    /// from its last progress.
    /// </summary>
    [Fact]
    public async Task A_version_that_stalls_after_some_of_it_went_up_is_given_up()
    {
        // Two blocks.
        var (service, local, remote, folderId) = await SyncedWithHistoryAsync(("a.bin", new string('a', Block + 1000)));
        await using var _ = service;
        var moment = await RestoreSteps.MomentAllSeenAsync(_drive, service, folderId);
        var a = await SaveVersionsAsync(service, remote, local, "a.bin", "a since");
        await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.Text.Contains("1 file given back", StringComparison.Ordinal));

        var never = new TaskCompletionSource();
        var blocks = 0;
        _drive.Proton.HoldAnswer = request => request.RequestUri!.AbsolutePath == "/storage/blocks" && Interlocked.Increment(ref blocks) >= 2 ? never.Task : null;
        service.UploadStallLimit = TimeSpan.FromSeconds(2);
        try
        {
            var active = a.ActiveRevisionId;
            var moved = service.UploadsMoved;
            service.StartRestore(folderId);
            var failed = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed");
            Assert.True(failed.Stage == "failed", failed.Text + " | " + string.Join("; ", failed.Details));
            Assert.Contains("a.bin: putting the version up to the Drive made no progress for some minutes, so it was given up. Try again", failed.Details);
            Assert.Equal(active, a.ActiveRevisionId);

            // Some of it had gone up: the first block.
            Assert.True(Volatile.Read(ref blocks) >= 2);
            Assert.True(service.UploadsMoved > moved);
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
            never.SetResult();
        }
    }
}
