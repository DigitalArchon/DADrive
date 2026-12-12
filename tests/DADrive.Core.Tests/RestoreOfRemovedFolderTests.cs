// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// What becomes of a restore or a copy when its sync folder is taken off the list. Its panel, with the only Stop, was
/// on the folder's card: a copy went on unseen, and no new look was allowed until it ended (review of the changes
/// since 1.0.0-beta.3, finding 6). A copy goes on, and is still said (the app shows it by the folder's name); putting
/// the folder back in place is stopped first; a look is taken away.
/// </summary>
public sealed class RestoreOfRemovedFolderTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    /// <summary>A copy under way with the Drive holding back all but the first two files' content.</summary>
    private async Task<(DADriveService Service, int FolderId, DateTime Moment, string Copies, SortedDictionary<string, string?> Tree, TaskCompletionSource Release)> CopyUnderWayAsync()
    {
        var tree = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        for (var i = 0; i < 4; i++)
        {
            tree[$"film {i}.mkv"] = $"film {i}";
        }

        var (service, _, remote, folderId, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, tree);
        try
        {
            var films = await service.ListDriveAsync(remote, Ct);
            var filmBlobs = films.SelectMany(item => _drive.Proton.Drive.Find(item.Id)!.Active!.Blocks.Values).Select(block => $"/storage/blobs/{block.BlobId}").ToHashSet(StringComparer.Ordinal);
            var copies = Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName;
            await RestoreCopySteps.LookUntilAsync(_drive, service, folderId, moment, copies, r => r.Text.Contains("4 files", StringComparison.Ordinal));

            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sent = 0;
            _drive.Proton.HoldAnswer = request => request.Method == HttpMethod.Get && filmBlobs.Contains(request.RequestUri!.AbsolutePath) && Interlocked.Increment(ref sent) > 2 ? release.Task : null;
            service.StartCopy(folderId, moment, copies);
            await _drive.WaitUntilAsync(
                () => Directory.EnumerateDirectories(copies).SingleOrDefault() is { } part && Directory.GetFiles(part, "film *").Length == 2 && Volatile.Read(ref sent) > 2,
                "two files arrived, and a third asked for");

            return (service, folderId, moment, copies, tree, release);
        }
        catch
        {
            await service.DisposeAsync();
            throw;
        }
    }

    [Fact]
    public async Task A_copy_goes_on_when_its_folder_is_taken_off_the_list_and_is_still_said()
    {
        var (service, folderId, _, _, tree, release) = await CopyUnderWayAsync();
        await using var _ = service;
        try
        {
            await service.RemoveFolderAsync(folderId, Ct);

            // No folder, and the copy under way, by the folder's name: the app shows it by itself, with Stop.
            var state = service.GetState();
            Assert.Empty(state.Folders);
            Assert.True(state.Restore is { Stage: "running", FolderName: "Sync here", CopyTo: not null } && state.Restore.FolderId == folderId, state.Restore?.Stage + ": " + state.Restore?.Text);
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
            release.SetResult();
        }

        // It ends as it would have: the whole copy, where it was to be.
        var done = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed", "stopped");
        Assert.True(done.Stage == "done", done.Text + " | " + string.Join("; ", done.Details));
        Assert.Equal("Sync here", done.FolderName);
        Assert.Equal(tree, RestoreCopySteps.Snapshot(done.CopyPath!));
    }

    [Fact]
    public async Task A_copy_whose_folder_was_taken_off_the_list_can_be_stopped_and_is_not_offered_to_be_resumed()
    {
        var (service, folderId, moment, copies, _, release) = await CopyUnderWayAsync();
        await using var _ = service;
        try
        {
            await service.RemoveFolderAsync(folderId, Ct);
            var stopping = System.Diagnostics.Stopwatch.StartNew();
            service.StopRestore();
            var stopped = await RestoreSteps.RestoreReachesAsync(_drive, service, "stopped", "failed", "done");
            Assert.True(stopping.Elapsed < TimeSpan.FromSeconds(5), $"Stop took {stopping.Elapsed}");

            // What arrived is kept and said; there is no folder to go on with it for, and that is said too.
            Assert.True((stopped.Stage, stopped.CanResume) == ("stopped", false), stopped.Stage + ": " + stopped.Text);
            Assert.Contains(".part", stopped.Text, StringComparison.Ordinal);
            Assert.EndsWith("The folder it is a copy of is no longer on the sync list, so it cannot be resumed.", stopped.Text, StringComparison.Ordinal);
            Assert.Equal(2, Directory.GetFiles(Directory.EnumerateDirectories(copies).Single(), "film *").Length);
            Assert.Throws<ServiceException>(() => service.StartCopy(folderId, moment, copies));

            // Taken away as any other.
            service.DismissRestore();
            Assert.Null(service.GetState().Restore);
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_look_is_taken_away_with_its_folder(bool copy)
    {
        var (service, _, _, folderId, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, new() { ["a.txt"] = "a" });
        await using var _ = service;
        var copies = copy ? Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName : null;
        service.LookForRestore(folderId, moment, copies);
        await RestoreSteps.RestoreReachesAsync(_drive, service, "ready");

        await service.RemoveFolderAsync(folderId, Ct);

        // Nothing is left that could be started for a folder that is not on the list.
        Assert.Null(service.GetState().Restore);
        Assert.Empty(service.GetState().Folders);
    }

    /// <summary>
    /// Putting the folder back in place changes the folder on the Drive that is being taken off the list (and an
    /// encrypted folder's key goes with the folder): it is stopped first, and what it had done by then is still said.
    /// </summary>
    [Fact]
    public async Task Putting_a_folder_back_is_stopped_before_the_folder_is_taken_off_the_list()
    {
        var (service, local, remote, folderId, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, new() { ["doc.txt"] = "original" });
        await using var _ = service;
        var doc = (await service.ListDriveAsync(remote, Ct)).Single().Id;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "doc.txt"), "damaged");
        await _drive.WaitUntilAsync(async () => (await service.ListDriveVersionsAsync(doc, Ct)).Versions.Count == 2, "the damaged version on the Drive");
        await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.Text.Contains("1 file given back", StringComparison.Ordinal));

        // Under way: the Drive does not answer when the file's versions are asked for.
        var never = new TaskCompletionSource();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.Proton.HoldAnswer = request =>
        {
            if (request.Method != HttpMethod.Get || !request.RequestUri!.AbsolutePath.EndsWith($"/files/{doc}/revisions", StringComparison.Ordinal))
            {
                return null;
            }

            asked.TrySetResult();

            return never.Task;
        };
        try
        {
            service.StartRestore(folderId);
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
            Assert.Equal("running", service.GetState().Restore?.Stage);

            var removing = System.Diagnostics.Stopwatch.StartNew();
            await service.RemoveFolderAsync(folderId, Ct);
            Assert.True(removing.Elapsed < TimeSpan.FromSeconds(10), $"Removing took {removing.Elapsed}");
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
        }

        // Stopped by the time the folder is off the list, and said: nothing was given back, and the file is as it was.
        var state = service.GetState();
        Assert.Empty(state.Folders);
        Assert.True(state.Restore is { Stage: "stopped", FolderName: "Sync here", CopyTo: null }, state.Restore?.Stage + ": " + state.Restore?.Text);
        Assert.Equal(2, _drive.Proton.Drive.Find(doc)!.Revisions.Count);
    }
}
