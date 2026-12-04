// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Text.Json.Nodes;
using DADrive.Ipc;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.Core.Tests;

/// <summary>
/// Nothing the service waits for may hold the rest of it up without a limit: a sync folder whose disk does not answer,
/// a transfer stuck on a file that does not, a request the app has stopped waiting for.
/// </summary>
public sealed class ServiceWaitsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_sync_folder_whose_disk_does_not_answer_holds_nothing_else_up_and_syncs_once_it_does()
    {
        // The engine of one folder does not get past its disk until the test says so.
        var answers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? slow = null;
        using var drive = new ProtonDriveHarness
        {
            Options = options => options with
            {
                StartLimit = TimeSpan.FromMilliseconds(500),
                BeforeEngineStart = path => path == slow ? answers.Task : Task.CompletedTask,
            },
        };
        await using var service = await drive.StartServiceAsync();
        var onSlow = await service.CreateDriveFolderAsync(service.DriveRoot(), "On the slow disk", Ct);
        var onFine = await service.CreateDriveFolderAsync(service.DriveRoot(), "On a good disk", Ct);
        slow = Directory.CreateDirectory(drive.Folder.Combine("slow")).FullName;
        var fine = Directory.CreateDirectory(drive.Folder.Combine("fine")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(slow, "late.txt"), "from the slow disk");

        // Adding it comes back within the limit, with the folder on the list and its card saying why it is not syncing.
        var asked = Stopwatch.GetTimestamp();
        var added = await service.AddFolderAsync(slow, onSlow, "On the slow disk", Ct);
        Assert.True(Stopwatch.GetElapsedTime(asked) < TimeSpan.FromSeconds(10), $"adding took {Stopwatch.GetElapsedTime(asked)}");
        Assert.Contains("did not answer in time", service.GetState().Folders.Single(f => f.Id == added.Id).Problem, StringComparison.Ordinal);

        // Everything else goes on: another folder is added and syncs, and this one can be paused and resumed.
        await service.AddFolderAsync(fine, onFine, "On a good disk", Ct);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(fine, "now.txt"), "from the good disk");
        await drive.WaitUntilAsync(async () => (await service.ListDriveAsync(onFine, Ct)).Any(i => i.Name == "now.txt"), "the other folder syncing");
        Assert.Empty(await service.ListDriveAsync(onSlow, Ct));

        // The disk answers: the folder syncs, and its card no longer says otherwise.
        answers.SetResult();
        await drive.WaitUntilAsync(async () => (await service.ListDriveAsync(onSlow, Ct)).Any(i => i.Name == "late.txt"), "the slow folder syncing once it answered");
        await drive.WaitUntilAsync(() => service.GetState().Folders.Single(f => f.Id == added.Id).Problem is null, "its card cleared");
    }

    [Fact]
    public async Task A_sync_folder_whose_disk_never_answers_can_be_removed_and_what_comes_back_later_is_not_used()
    {
        var answers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var drive = new ProtonDriveHarness
        {
            Options = options => options with { StartLimit = TimeSpan.FromMilliseconds(500), BeforeEngineStart = _ => answers.Task },
        };
        await using var service = await drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot(), "Sync", Ct);
        var local = Directory.CreateDirectory(drive.Folder.Combine("gone quiet")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "kept here.txt"), "never synced");
        var added = await service.AddFolderAsync(local, remote, "Sync", Ct);

        // The user gives up on it. Removing does not wait for the disk either.
        var asked = Stopwatch.GetTimestamp();
        await service.RemoveFolderAsync(added.Id, Ct);
        Assert.True(Stopwatch.GetElapsedTime(asked) < TimeSpan.FromSeconds(10), $"removing took {Stopwatch.GetElapsedTime(asked)}");
        Assert.Empty(service.GetState().Folders);

        // The disk answers after all: the engine that was starting is not taken up, and nothing is synced.
        answers.SetResult();
        await Task.Delay(TimeSpan.FromSeconds(4), Ct);
        Assert.Empty(service.GetState().Folders);
        Assert.Empty(await service.ListDriveAsync(remote, Ct));
        Assert.True(File.Exists(Path.Combine(local, "kept here.txt")));
    }

    [Fact]
    public async Task Transfers_stuck_on_a_file_that_does_not_answer_give_up_their_places_when_cancelled()
    {
        using var drive = new ProtonDriveHarness();
        await using var service = await drive.StartServiceAsync();
        var root = service.DriveRoot()!;
        var folder = Directory.CreateDirectory(drive.Folder.Combine("sources")).FullName;

        // A named pipe nobody writes to: opening it to read waits for good and cannot be interrupted, like a file on a
        // share that is gone. Three of them take every place transfers have. (A pipe is not uploaded, as the test
        // after this one shows: that check is set aside here, the pipe standing in for a file.)
        service.UploadsOnlyFiles = _ => true;
        var pipes = Enumerable.Range(0, 3).Select(i => Path.Combine(folder, $"stuck {i}")).ToList();
        try
        {
            var stuck = new List<int>();
            foreach (var pipe in pipes)
            {
                using var made = Process.Start("mkfifo", [pipe]);
                Assert.True(made.WaitForExit(5_000) && made.ExitCode == 0);
                stuck.Add(service.StartUpload(pipe, root));
            }

            // Once all three have their places, a real upload has to wait.
            await drive.WaitUntilAsync(() => service.GetState().Transfers.Count(t => t.Status == ActivityStatus.InProgress) == 3, "the three stuck");
            var real = Path.Combine(folder, "real.bin");
            await ProtonDriveHarness.WriteOldAsync(real, "a real file");
            var waiting = service.StartUpload(real, root);
            await Task.Delay(TimeSpan.FromSeconds(1), Ct);
            Assert.Equal(ActivityStatus.Waiting, service.GetState().Transfers.Single(t => t.Id == waiting).Status);

            // Cancelled: shown as stopped at once, and within seconds their places go to the transfer that was waiting.
            stuck.ForEach(service.CancelTransfer);
            Assert.All(stuck, id => Assert.Equal(ActivityStatus.Cancelled, service.GetState().Transfers.Single(t => t.Id == id).Status));
            var asked = Stopwatch.GetTimestamp();
            await drive.WaitUntilAsync(() => service.GetState().Transfers.Single(t => t.Id == waiting).Status == ActivityStatus.Done, "the waiting transfer done");
            Assert.True(Stopwatch.GetElapsedTime(asked) < TimeSpan.FromSeconds(30), $"it waited {Stopwatch.GetElapsedTime(asked)}");
            Assert.Contains(await service.ListDriveAsync(root, Ct), i => i.Name == "real.bin");
        }
        finally
        {
            // Lets the stuck opens go: a writer turns up, and leaves.
            foreach (var pipe in pipes.Where(File.Exists))
            {
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await Task.Run(() => new FileStream(pipe, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose(), CancellationToken.None).WaitAsync(release.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException)
                {
                    // Nothing was reading it, or its reader has it now: either way no open is left waiting.
                }
            }
        }
    }

    [Fact]
    public async Task Only_a_file_is_uploaded_not_a_device_or_a_pipe_which_a_file_dialog_offers_too()
    {
        using var drive = new ProtonDriveHarness();
        await using var service = await drive.StartServiceAsync();
        var root = service.DriveRoot()!;
        var folder = Directory.CreateDirectory(drive.Folder.Combine("sources")).FullName;
        var pipe = Path.Combine(folder, "a pipe");
        using (var made = Process.Start("mkfifo", [pipe]))
        {
            Assert.True(made.WaitForExit(5_000) && made.ExitCode == 0);
        }

        // Seen on a real account: /dev/zero went up without end until it was stopped, and a pipe waited for good.
        foreach (var special in new[] { "/dev/zero", "/dev/null", "/dev/urandom", pipe })
        {
            var refused = service.StartUpload(special, root);
            await drive.WaitUntilAsync(() => service.GetState().Transfers.Single(t => t.Id == refused).Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting), $"{special} refused");
            var transfer = service.GetState().Transfers.Single(t => t.Id == refused);
            Assert.Equal((ActivityStatus.Failed, "Only a file can be uploaded: this is a device, a pipe or another special file."), (transfer.Status, transfer.Error));
        }

        // A link to a file is the file.
        var real = Path.Combine(folder, "real.txt");
        await ProtonDriveHarness.WriteOldAsync(real, "a real file");
        var link = Path.Combine(folder, "a link to it.txt");
        File.CreateSymbolicLink(link, real);
        var linked = service.StartUpload(link, root);
        await drive.WaitUntilAsync(() => service.GetState().Transfers.Single(t => t.Id == linked).Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting), "the link's file uploaded");
        Assert.Equal((ActivityStatus.Done, null), (service.GetState().Transfers.Single(t => t.Id == linked).Status, service.GetState().Transfers.Single(t => t.Id == linked).Error));
        Assert.Equal(["a link to it.txt"], (await service.ListDriveAsync(root, Ct)).Select(i => i.Name));
        Assert.Empty(drive.Proton.Unexpected);
    }

    [Fact]
    public async Task A_file_that_is_not_there_shows_as_a_transfer_that_failed()
    {
        using var drive = new ProtonDriveHarness();
        await using var service = await drive.StartServiceAsync();

        // Starting a transfer looks at nothing on the disk (the disk may not answer): the transfer does, and says.
        var upload = service.StartUpload(drive.Folder.Combine("no such file"), service.DriveRoot()!);
        await drive.WaitUntilAsync(() => service.GetState().Transfers.Single(t => t.Id == upload).Status == ActivityStatus.Failed, "the upload failed");
        Assert.Equal("The file to upload is not there", service.GetState().Transfers.Single(t => t.Id == upload).Error);

        var download = service.StartDownload("any", "x.bin", drive.Folder.Combine("no such folder"));
        await drive.WaitUntilAsync(() => service.GetState().Transfers.Single(t => t.Id == download).Status == ActivityStatus.Failed, "the download failed");
        Assert.Equal("The folder to download into is not there", service.GetState().Transfers.Single(t => t.Id == download).Error);
    }

    [Fact]
    public async Task A_request_the_app_gives_up_on_is_given_up_by_the_service_too()
    {
        var socket = Path.Combine(Path.GetTempPath(), "dad-" + Guid.NewGuid().ToString("N")[..10] + ".sock");
        // Each request that waits by its own name, so that one that begins late is not taken for the next.
        var started = new System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource>(StringComparer.Ordinal);
        var givenUp = new System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource>(StringComparer.Ordinal);
        TaskCompletionSource Of(System.Collections.Concurrent.ConcurrentDictionary<string, TaskCompletionSource> which, string method) =>
            which.GetOrAdd(method, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var carriedOut = 0;
        await using var server = new IpcServer(
            socket,
            async (method, _, cancellationToken) =>
            {
                if (!method.StartsWith("waits", StringComparison.Ordinal))
                {
                    return JsonValue.Create(method);
                }

                // Held up, as a change is that waits for another to finish.
                Of(started, method).TrySetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(20), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    Of(givenUp, method).TrySetResult();
                    throw;
                }

                Interlocked.Increment(ref carriedOut);

                return null;
            },
            NullLogger.Instance);
        server.Start();
        try
        {
            await using var client = await IpcClient.ConnectAsync(socket, TimeSpan.FromSeconds(5), Ct);

            // The app's limit passes, and the user is told it did not work...
            await Assert.ThrowsAsync<ServiceUnavailableException>(() => client.CallAsync("waits", timeout: TimeSpan.FromMilliseconds(300), cancellationToken: Ct));

            // ...so the service must not carry it out later after all. On a busy machine the request may not have begun
            // within the app's limit: given up before it began, it never begins in earnest. A request made after it on
            // the same connection is answered only once the service has read both, and the giving up between them.
            Assert.Equal("quick", (await client.CallAsync<string>("quick", cancellationToken: Ct))!);
            if (Of(started, "waits").Task.IsCompleted)
            {
                await Of(givenUp, "waits").Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            }

            Assert.Equal(0, Volatile.Read(ref carriedOut));

            // The same when the user cancels, here once it has begun (shown by the service, not assumed after a time),
            // and the connection is as good as before.
            using var cancel = new CancellationTokenSource();
            var call = client.CallAsync("waits, then cancelled", timeout: TimeSpan.FromSeconds(30), cancellationToken: cancel.Token);
            await Of(started, "waits, then cancelled").Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
            await Of(givenUp, "waits, then cancelled").Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            Assert.Equal(0, Volatile.Read(ref carriedOut));
            Assert.Equal("quick", (await client.CallAsync<string>("quick", cancellationToken: Ct))!);
        }
        finally
        {
            File.Delete(socket);
        }
    }
}
