// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Diagnostics;
using DADrive.Core.Backend;
using DADrive.Ipc;
using DADrive.Sync.Linux.FileSystem;

namespace DADrive.Core.Tests;

/// <summary>
/// Folder uploads that wait their turn, and several at once: what goes up is the folder that was there as the user chose
/// it, whatever has its path when its turn comes; nothing waits for a share that does not answer; and folders made at
/// the top of the Drive at the same moment are each known to be plain (second review of 26 December).
/// </summary>
public sealed class FolderUploadQueueTests : FolderUploadTestBase
{
    /// <summary>Three uploads that hold every place there is until they are let go.</summary>
    private async Task<(int[] Transfers, Action LetGo)> AllPlacesTakenAsync(DADriveService service)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.Proton.HoldAnswer = request => MakesAFile(request) ? release.Task : null;
        var busy = Enumerable.Range(0, 3).Select(i =>
        {
            var path = A.Folder.Combine($"busy {i}.txt");
            File.WriteAllText(path, "busy");

            return service.StartUpload(path, service.DriveRoot());
        }).ToArray();
        await A.WaitUntilAsync(() => service.GetState().Transfers.Count(t => t.Status == ActivityStatus.InProgress) == 3, "every place taken");

        return (busy, () =>
        {
            A.Proton.HoldAnswer = null;
            release.TrySetResult();
        });
    }

    /// <summary>Every folder the service opens for an upload, as it opens it.</summary>
    private static ConcurrentQueue<SafeFd> Opened(DADriveService service)
    {
        var opened = new ConcurrentQueue<SafeFd>();
        service.OpensUploadFolder = path =>
        {
            var folder = FolderUpload.OpenFolder(path);
            opened.Enqueue(folder);

            return folder;
        };

        return opened;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_goes_up_is_the_folder_chosen_not_what_is_at_its_path_when_its_turn_comes(bool link)
    {
        await using var a = await A.StartServiceAsync();
        var opened = Opened(a);
        var chosen = Source("Chosen", ("picked.txt", "picked"), ("Sub/too.txt", "too"));
        var other = Source("Other", ("other.txt", "not picked"));
        var (busy, letGo) = await AllPlacesTakenAsync(a);
        int upload;
        try
        {
            upload = a.StartUploadFolder(chosen, a.DriveRoot());
            Assert.Equal(ActivityStatus.Waiting, a.GetState().Transfers.Single(t => t.Id == upload).Status);
            Directory.Move(chosen, A.Folder.Combine("moved away"));
            if (link)
            {
                Directory.CreateSymbolicLink(chosen, other);
            }
            else
            {
                Directory.Move(other, chosen);
            }
        }
        finally
        {
            letGo();
        }

        var done = await EndedAsync(A, a, upload);
        Assert.Equal((ActivityStatus.Done, "Uploaded 2 files"), (done.Status, done.Outcome ?? done.Error));
        Assert.Equal(FolderContent.Of(A.Folder.Combine("moved away")), await OnDriveAsync(a, (await NamedAsync(a, a.DriveRoot(), "Chosen")).Id));
        foreach (var transfer in busy)
        {
            Assert.Equal(ActivityStatus.Done, (await EndedAsync(A, a, transfer)).Status);
        }

        await A.WaitUntilAsync(() => Assert.Single(opened).IsClosed, "the folder let go of");
    }

    [Fact]
    public async Task Resume_is_of_the_folder_there_as_it_was_pressed_and_one_stopped_while_it_waits_lets_go_of_its_folder()
    {
        await using var a = await A.StartServiceAsync();
        var opened = Opened(a);
        var source = Source("Trip", ("one.txt", "one"));
        A.Proton.AnswerWith = request => MakesAFile(request) ? Refusal() : null;
        var failed = await EndedAsync(A, a, a.StartUploadFolder(source, a.DriveRoot()));
        A.Proton.AnswerWith = null;
        Assert.True(failed.CanResume, failed.Error);

        var (_, letGo) = await AllPlacesTakenAsync(a);
        try
        {
            // Stopped while it waits: the folder is no longer held open, and Resume is still there.
            var waiting = a.ResumeTransfer(failed.Id);
            Assert.False(opened.Last().IsClosed);
            a.CancelTransfer(waiting);
            await A.WaitUntilAsync(() => opened.All(o => o.IsClosed), "the folder let go of");
            await A.WaitUntilAsync(() => a.GetState().Transfers.Single(t => t.Id == waiting) is { Status: ActivityStatus.Cancelled, CanResume: true }, "the stopped upload offering to go on");

            // Pressed twice, it goes on once. Not the folder it began with, as it is pressed: put back later or not, nothing goes up.
            var kept = A.Folder.Combine("kept");
            Directory.Move(source, kept);
            Source("Trip", ("one.txt", "another"));
            var again = a.ResumeTransfer(waiting);
            Assert.Throws<ServiceException>(() => a.ResumeTransfer(waiting));
            Directory.Delete(source, recursive: true);
            Directory.Move(kept, source);
            letGo();
            var refused = await EndedAsync(A, a, again);
            Assert.Equal((ActivityStatus.Failed, true), (refused.Status, refused.CanResume));
            Assert.StartsWith("The folder at that place on this computer is not the one this upload was started with.", refused.Error, StringComparison.Ordinal);

            var done = await EndedAsync(A, a, a.ResumeTransfer(refused.Id));
            Assert.Equal((ActivityStatus.Done, "Uploaded 1 file"), (done.Status, done.Outcome));
            Assert.Equal("one", (await OnDriveAsync(a, (await NamedAsync(a, a.DriveRoot(), "Trip")).Id))["one.txt"]);
        }
        finally
        {
            letGo();
        }
    }

    [Fact]
    public async Task A_folder_on_a_share_that_does_not_answer_holds_up_neither_the_request_nor_Stop()
    {
        await using var a = await A.StartServiceAsync();
        using var answers = new ManualResetEventSlim();
        var opened = new ConcurrentQueue<SafeFd>();
        a.OpensUploadFolder = path =>
        {
            answers.Wait(TimeSpan.FromSeconds(60));
            var folder = FolderUpload.OpenFolder(path);
            opened.Enqueue(folder);

            return folder;
        };
        var source = Source("Slow", ("one.txt", "one"));
        try
        {
            var began = Stopwatch.StartNew();
            var stopped = a.StartUploadFolder(Source("Stopped", ("one.txt", "one")), a.DriveRoot());
            Assert.InRange(began.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(8));
            var slow = a.StartUploadFolder(source, a.DriveRoot());
            a.CancelTransfer(stopped);
            await A.WaitUntilAsync(() => a.GetState().Transfers.Single(t => t.Id == stopped).Status == ActivityStatus.Cancelled, "the upload stopped");
            Assert.Empty(opened);

            // It answers after all, in time for the one that was not stopped. What was opened for the other is closed,
            // also where that one has only now taken notice of the stop, and got as far as looking through its folder.
            answers.Set();
            var done = await EndedAsync(A, a, slow);
            Assert.True(done.Status == ActivityStatus.Done, done.Error);
            await A.WaitUntilAsync(() => opened.Count == 2 && opened.All(o => o.IsClosed), "both let go of");
        }
        finally
        {
            answers.Set();
        }
    }

    /// <summary>
    /// Stopped while the folder is looked through, the look is let go of, not waited for: the folder is closed all the
    /// same. It stayed open until the garbage collector came by, and a USB stick could not be ejected until then.
    /// </summary>
    [Fact]
    public async Task One_stopped_while_its_folder_is_looked_through_lets_go_of_the_folder_too()
    {
        using var looks = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        SafeFd? opened = null;
        var minute = TimeSpan.FromMinutes(1);
        var upload = new FolderUpload(
            new FolderUpload.Asked(Source("Trip", ("one.txt", "one")), "Trip", "the top"),
            null!,
            (_, _, _) => throw new InvalidOperationException("Nothing is made on the Drive."),
            (_, _, _, _, _) => throw new InvalidOperationException("Nothing goes up."),
            _ => { },
            () => 0,
            () => { },
            new FolderUpload.Limits(minute, minute, minute),
            path => opened = FolderUpload.OpenFolder(path));
        upload.Open(minute);
        using var stop = new CancellationTokenSource();
        var running = upload.RunAsync(
            _ =>
            {
                looks.Set();
                goOn.Wait(minute);
            },
            _ => { },
            new Progress<double>(),
            stop.Token);
        try
        {
            Assert.True(await Task.Run(() => looks.Wait(minute), Ct));
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(minute, Ct));
        }
        finally
        {
            goOn.Set();
        }

        await A.WaitUntilAsync(() => opened!.IsClosed, "the folder let go of");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task Folders_made_at_the_top_at_the_same_moment_are_each_known_to_be_plain_and_get_their_files(int round)
    {
        // As the first thing a service does: what it knows of the folders at the top is first asked for by all of them.
        await using var a = await A.StartServiceAsync();
        var root = a.DriveRoot();
        var together = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var made = 0;
        A.Proton.HoldAnswer = request =>
        {
            if (request.Method != HttpMethod.Post || !request.RequestUri!.AbsolutePath.EndsWith("/folders", StringComparison.Ordinal))
            {
                return null;
            }

            if (Interlocked.Increment(ref made) == 3)
            {
                together.TrySetResult();
            }

            return together.Task;
        };
        var uploads = Enumerable.Range(0, 3).Select(i => a.StartUploadFolder(Source($"Round {round}, {i}", ("a.txt", "a")), root)).ToArray();
        foreach (var upload in uploads)
        {
            var ended = await EndedAsync(A, a, upload);
            Assert.True(ended.Status == ActivityStatus.Done, ended.Error);
            Assert.Null(await a.TopFolderQuestionAsync((await NamedAsync(a, root, ended.Name)).Id, Ct));
        }

        Assert.Equal(3, made);
    }
}
