// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// The upload of a version put back (review of beta.3): its limit without progress runs from its first progress, not
/// while it waits its turn behind sync's own uploads in Proton's upload queue; and a version the Drive made while the
/// run was stopped is still noted.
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
    /// from its last progress. Until some of it has gone up, another upload is said to move, as sync's would: on a
    /// loaded machine the first block took longer than the test's two seconds, the upload was given up as one whose
    /// turn never came, and the test, which is about the other case, failed (lab run of 12 December).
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
            var others = 0L;
            await _drive.WaitUntilAsync(
                () =>
                {
                    if (service.UploadsMoved - moved - others > 0)
                    {
                        return true;
                    }

                    service.UploadMoved();
                    others++;

                    return false;
                },
                "some of the file gone up");

            var failed = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed");
            Assert.True(failed.Stage == "failed", failed.Text + " | " + string.Join("; ", failed.Details));
            Assert.Contains("a.bin: putting the version up to the Drive made no progress for some minutes, so it was given up. Try again", failed.Details);
            Assert.Equal(active, a.ActiveRevisionId);

            // Some of it had gone up: the first block. (The next may not have been asked for yet: on a loaded machine
            // making it ready took longer than the test's two seconds, and the upload was given up from the first
            // block's progress, as it should be; the test counted on the second request (CachyOS, 18 December).)
            Assert.True(Volatile.Read(ref blocks) >= 1);
            Assert.True(service.UploadsMoved - moved - others > 0);
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
            never.SetResult();
        }
    }

    /// <summary>
    /// Review of beta.3: Stop that lands while the request that makes the version is on its way. The Drive has made the
    /// version by then; the request was broken off and its answer thrown away, so nothing noted that the version is a
    /// copy of the one from then, and the next run put another copy up (or, with "give the oldest" at Proton's count
    /// limit, moved the file one version on). The request is now left to end, the answer noted when it comes, and Stop
    /// is not kept waiting for either.
    /// </summary>
    [Fact]
    public async Task Stopped_while_the_Drive_makes_the_version_it_is_noted_when_the_answer_comes()
    {
        var (service, local, remote, folderId) = await SyncedWithHistoryAsync(("a.txt", "a then"));
        await using var _ = service;
        var moment = await RestoreSteps.MomentAllSeenAsync(_drive, service, folderId);
        var a = await SaveVersionsAsync(service, remote, local, "a.txt", "a since");
        await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.Text.Contains("1 file given back", StringComparison.Ordinal));

        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var making = 0;
        string? request = null;
        _drive.Proton.HoldAnswer = asked =>
        {
            var path = asked.RequestUri!.AbsolutePath;
            if (asked.Method != HttpMethod.Put || !path.Contains($"/files/{a.Id}/revisions/", StringComparison.Ordinal) || Interlocked.Exchange(ref making, 1) != 0)
            {
                return null;
            }

            // The stand-in has made the version by now; its answer is on its way.
            request = path;
            service.StopRestore();

            return answer.Task;
        };
        var before = a.ActiveRevisionId;
        try
        {
            service.StartRestore(folderId);
            var stopped = await RestoreSteps.RestoreReachesAsync(_drive, service, "stopped", "done", "failed");

            // Stopped at once, with the answer still out: as far as the run knows, nothing was put back.
            Assert.True(stopped.Stage == "stopped", stopped.Text + " | " + string.Join("; ", stopped.Details));
            Assert.False(answer.Task.IsCompleted);
            Assert.Contains("nothing changed", stopped.Text, StringComparison.Ordinal);
            Assert.Contains("a.txt: its version was being made on the Drive when this stopped waiting for it; the file may have it after all", stopped.Details);
            Assert.NotEqual(before, a.ActiveRevisionId);

            // The request was not broken off.
            Assert.NotNull(request);
            Assert.DoesNotContain(request, _drive.Proton.StoppedWhileHeld);
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
            answer.TrySetResult();
        }

        // The answer comes, and the version is noted as holding what the one from then held: nothing to put back.
        var made = a.ActiveRevisionId!;
        await _drive.WaitUntilAsync(async () => await service.HistoryHasSeenVersionAsync(a.Id, made, Ct) && await File.ReadAllTextAsync(Path.Combine(local, "a.txt"), Ct) == "a then", "the version from then here, and known to the history");
        var looked = await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.NothingToPutBack);
        Assert.Contains("there is nothing to put back", looked.Text, StringComparison.Ordinal);
        Assert.Equal(made, a.ActiveRevisionId);
    }
}
