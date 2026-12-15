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
