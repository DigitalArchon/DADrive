// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A copy of a sync folder as it was at a moment, from the Drive history, made in a folder on this computer the user
/// chooses, on a stand-in Proton: it holds what was in the folder then, each file at its version from then, and nothing
/// on the Drive or in the sync folder is changed.
/// </summary>
public sealed class RestoreCopyTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task A_copy_of_a_damaged_folder_as_it_was_is_made_elsewhere_and_nothing_on_the_Drive_or_in_the_folder_changes()
    {
        var before = new SortedDictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Album"] = null,
            ["Album/1.jpg"] = "photo one",
            ["Sub"] = null,
            ["Sub/s.txt"] = "in sub",
            ["edit.txt"] = "the good version",
            ["gone.txt"] = "deleted for good later",
            ["keep.txt"] = "untouched",
            ["move.txt"] = "moved later",
            ["rename.txt"] = "renamed later",
            ["trash.txt"] = "trashed later",
        };
        var (service, local, remote, folderId, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, before);
        await using var _ = service;
        var timesThen = before.Where(p => p.Value is not null).ToDictionary(p => p.Key, p => File.GetLastWriteTimeUtc(Path.Combine(local, p.Key)));

        // Damaged here, as ransomware or a mistake would, and all of it synced up; one file deleted from the Drive for good.
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "edit.txt"), "ENCRYPTED");
        File.Move(Path.Combine(local, "rename.txt"), Path.Combine(local, "rename.txt.locked"));
        File.Move(Path.Combine(local, "move.txt"), Path.Combine(local, "Sub", "move.txt"));
        File.Delete(Path.Combine(local, "trash.txt"));
        File.Delete(Path.Combine(local, "gone.txt"));
        Directory.Delete(Path.Combine(local, "Album"), recursive: true);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "README_DECRYPT.txt"), "pay up");
        await _drive.WaitUntilAsync(
            async () => (await service.ListDriveAsync(remote, Ct)).Select(i => i.Name).Order(StringComparer.Ordinal).SequenceEqual(["README_DECRYPT.txt", "Sub", "edit.txt", "keep.txt", "rename.txt.locked"])
                && service.GetState().Status == OverallStatus.UpToDate,
            "the damage synced up");
        var gone = (await TrashListing.ReadAsync(service, Ct)).Single(i => i.Name == "gone.txt");
        Assert.Empty((await service.DeleteFromTrashAsync([gone.Id], Ct)).Failed);
        var here = RestoreCopySteps.Snapshot(local);
        var onDrive = await RestoreCopySteps.DriveTreeAsync(service, remote);

        // Looked at first: what the copy would hold, and where.
        var copies = Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName;
        var looked = await RestoreCopySteps.LookUntilAsync(_drive, service, folderId, moment, copies, r => r.Text.Contains("8 files in 2 folders", StringComparison.Ordinal));
        Assert.True(looked.Text.Contains("Nothing on the Drive or in the sync folder is changed", StringComparison.Ordinal), looked.Text);
        Assert.Equal(copies, looked.CopyTo);
        Assert.Empty(Directory.EnumerateFileSystemEntries(copies));

        // Only a confirmation of this copy may start it.
        Assert.Throws<ServiceException>(() => service.StartRestore(folderId));
        Assert.Throws<ServiceException>(() => service.StartCopy(folderId, moment.AddMinutes(1), copies));
        Assert.Throws<ServiceException>(() => service.StartCopy(folderId, moment, local));
        service.StartCopy(folderId, moment, copies);
        var done = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed", "stopped");
        var said = done.Text + " | " + string.Join("; ", done.Details);
        Assert.True(done.Stage == "done", said);
        Assert.True(done.Text.Contains("7 files in 2 folders", StringComparison.Ordinal), said);
        Assert.Contains("gone.txt: it is no longer on the Drive (deleted for good), so no version of it is left", done.Details);
        Assert.NotNull(done.CopyPath);
        Assert.Equal(copies, Path.GetDirectoryName(done.CopyPath));
        Assert.Equal([Path.GetFileName(done.CopyPath)!], Directory.EnumerateFileSystemEntries(copies).Select(Path.GetFileName));

        // The folder as it was, but for what is gone for good; each file with the time it had then.
        var expected = new SortedDictionary<string, string?>(before, StringComparer.Ordinal);
        expected.Remove("gone.txt");
        Assert.Equal(expected, RestoreCopySteps.Snapshot(done.CopyPath!));
        foreach (var (path, time) in timesThen.Where(p => p.Key != "gone.txt"))
        {
            Assert.InRange(File.GetLastWriteTimeUtc(Path.Combine(done.CopyPath!, path)), time.AddSeconds(-1), time.AddSeconds(1));
        }

        // Nothing changed here or on the Drive.
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        Assert.Equal(here, RestoreCopySteps.Snapshot(local));
        Assert.Equal(onDrive, await RestoreCopySteps.DriveTreeAsync(service, remote));

        // The same copy again into the same place: refused, as it would write over the first.
        service.DismissRestore();
        service.LookForRestore(folderId, moment, copies);
        Assert.Contains("already something called", (await RestoreSteps.RestoreReachesAsync(_drive, service, "failed")).Text, StringComparison.Ordinal);
    }

    /// <summary>
    /// Proton lists no versions of a file in its trash, and gives out the one asked for. One whose version from then it
    /// no longer keeps cannot be had: the oldest kept cannot be told.
    /// </summary>
    /// <summary>
    /// Review of 01a6a8d, finding 11: a version is asked for by its ID, and its signed details and blocks come with the
    /// answer, of whatever version the server sends: a copy as it was took the newest version's content (the damaged
    /// one, say) for the one from then, under the time the history recorded. The size the history recorded for the
    /// version from then binds what comes: another is refused, and said.
    /// </summary>
    [Fact]
    public async Task Another_versions_content_sent_for_the_version_from_then_is_refused()
    {
        var (service, _, remote, folderId, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, new() { ["kept.txt"] = "kept", ["note.txt"] = "the version from then" });
        await using var _ = service;
        var note = (await service.ListDriveAsync(remote, Ct)).Single(i => i.Name == "note.txt");

        // Saved anew on the web, with other content of another length.
        var web = await _drive.SignInAsync();
        await using var _web = web;
        var later = _drive.Folder.Combine("later.txt");
        await File.WriteAllTextAsync(later, "ENCRYPTED BY SOMEONE, a later version", Ct);
        await web.Browser.UploadNewVersionAsync(note.Id, later, null, Ct);
        var file = _drive.Proton.Drive.Find(note.Id)!;
        var then = file.Revisions.Single(r => r.Id != file.ActiveRevisionId);

        // Asked for the version from then, the server sends the newest.
        _drive.Proton.Drive.RevisionsAnsweredAs[then.Id] = file.ActiveRevisionId!;

        var copies = Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName;
        await RestoreCopySteps.LookUntilAsync(_drive, service, folderId, moment, copies, r => r.Text.Contains("2 files", StringComparison.Ordinal));
        service.StartCopy(folderId, moment, copies, oldestIfGone: false);
        var done = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed", "stopped");
        Assert.Contains(done.Details, d => d.StartsWith("note.txt: ", StringComparison.Ordinal) && d.Contains("another version's content", StringComparison.Ordinal));
        Assert.Equal(new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["kept.txt"] = "kept" }, RestoreCopySteps.Snapshot(done.CopyPath!));
    }

    [Fact]
    public async Task A_file_in_the_trash_whose_version_from_then_is_gone_is_said_to_be_not_in_the_copy()
    {
        var (service, _, remote, folderId, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, new() { ["kept.txt"] = "kept", ["note.txt"] = "the version from then" });
        await using var _ = service;
        var note = (await service.ListDriveAsync(remote, Ct)).Single(i => i.Name == "note.txt");

        // Saved anew and trashed on the web. The copy is made from the history and the Drive alone: the sync folder's
        // following it is not waited for (Proton's sync engine takes a minute over a file just changed).
        var web = await _drive.SignInAsync();
        await using var _web = web;
        var later = _drive.Folder.Combine("later.txt");
        await File.WriteAllTextAsync(later, "a later version", Ct);
        await web.Browser.UploadNewVersionAsync(note.Id, later, null, Ct);
        await web.Browser.TrashAsync(note.Id, Ct);
        var file = _drive.Proton.Drive.Find(note.Id)!;
        file.Revisions.Remove(file.Revisions.First(r => r.Id != file.ActiveRevisionId));

        var copies = Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName;
        await RestoreCopySteps.LookUntilAsync(_drive, service, folderId, moment, copies, r => r.Text.Contains("2 files", StringComparison.Ordinal));
        // A temporary refusal to list versions is not confirmation that the requested version was deleted.
        _drive.Proton.AnswerWith = r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.EndsWith($"/files/{note.Id}/revisions", StringComparison.Ordinal)
            ? new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
            : null;
        service.StartCopy(folderId, moment, copies, oldestIfGone: true);
        var interrupted = await RestoreSteps.RestoreReachesAsync(_drive, service, "failed", "done");
        Assert.Equal("failed", interrupted.Stage);
        Assert.True(interrupted.CanResume);
        _drive.Proton.AnswerWith = null;
        service.StartCopy(folderId, moment, copies, oldestIfGone: true);
        var done = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed", "stopped");
        Assert.True(done.Stage == "done", done.Text + " | " + string.Join("; ", done.Details));
        Assert.Contains("note.txt: it is in the Drive's trash, and its version from then is no longer kept (of a file in the trash, Proton lists no other versions)", done.Details);
        Assert.Equal(new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["kept.txt"] = "kept" }, RestoreCopySteps.Snapshot(done.CopyPath!));
    }

    /// <summary>
    /// A file's version from then does not come at first (the Drive fails for a moment), and the Drive's list of its
    /// versions is short of it (an entry DA Drive cannot read, or more versions than are taken): whether it is kept
    /// is not known. It is not left out as gone, and the oldest of what the list happens to hold is not given in its
    /// place, also on the user's word for the oldest; it is not fetched, and comes when the copy is taken up again
    /// (review of the changes since 1.0.0-beta.3, finding 4).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_version_that_did_not_come_is_not_taken_for_gone_on_a_list_of_versions_that_is_not_whole(bool cutShort)
    {
        var (service, _, remote, folderId, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, new() { ["kept.txt"] = "kept", ["note.txt"] = "the version from then" });
        await using var _ = service;
        var note = (await service.ListDriveAsync(remote, Ct)).Single(i => i.Name == "note.txt");

        // Saved anew on the web: the version from then is an old one, and kept.
        var web = await _drive.SignInAsync();
        await using var _web = web;
        var later = _drive.Folder.Combine("later.txt");
        await File.WriteAllTextAsync(later, "a later version", Ct);
        await web.Browser.UploadNewVersionAsync(note.Id, later, null, Ct);
        var file = _drive.Proton.Drive.Find(note.Id)!;
        var then = file.Revisions.Single(r => r.Id != file.ActiveRevisionId);
        var thenBlobs = then.Blocks.Values.Select(block => $"/storage/blobs/{block.BlobId}").ToHashSet(StringComparer.Ordinal);

        var copies = Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName;
        await RestoreCopySteps.LookUntilAsync(_drive, service, folderId, moment, copies, r => r.Text.Contains("2 files", StringComparison.Ordinal));

        // Its content is refused, and the list of its versions comes without it: cut short after more than are taken
        // (the one it has now first, as Proton lists them), or with its entry unreadable.
        var entries = cutShort
            ? string.Join(",", Enumerable.Range(0, 500).Select(i => i == 0 ? file.ActiveRevisionId : $"filler-{i}").Append(then.Id).Select(id => $"{{\"ID\":\"{id}\",\"CreateTime\":1700000000,\"Size\":10,\"State\":1}}"))
            : $"{{\"ID\":\"{file.ActiveRevisionId}\",\"CreateTime\":1700000000,\"Size\":10,\"State\":1}},{{\"ID\":12345,\"CreateTime\":1600000000,\"Size\":10,\"State\":1}}";
        _drive.Proton.AnswerWith = r => r.Method != HttpMethod.Get ? null
            : thenBlobs.Contains(r.RequestUri!.AbsolutePath) ? new HttpResponseMessage(System.Net.HttpStatusCode.UnprocessableEntity)
            : r.RequestUri.AbsolutePath.EndsWith($"/files/{note.Id}/revisions", StringComparison.Ordinal)
                ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent($"{{\"Code\":1000,\"Revisions\":[{entries}]}}", System.Text.Encoding.UTF8, "application/json") }
            : null;
        RestoreInfo ended;
        try
        {
            service.StartCopy(folderId, moment, copies, oldestIfGone: true);
            ended = await RestoreSteps.RestoreReachesAsync(_drive, service, "failed", "done", "stopped");
        }
        finally
        {
            _drive.Proton.AnswerWith = null;
        }

        // Not made with another version in its place, and not said to be gone: not fetched, to be taken up again.
        Assert.True((ended.Stage, ended.CanResume) == ("failed", true), ended.Stage + ": " + ended.Text + " | " + string.Join("; ", ended.Details));
        var line = Assert.Single(ended.Details);
        Assert.StartsWith("note.txt: ", line, StringComparison.Ordinal);
        Assert.Contains("the Drive's list of its versions was not whole", line, StringComparison.Ordinal);
        Assert.DoesNotContain("no longer kept", line, StringComparison.Ordinal);
        Assert.DoesNotContain(Directory.EnumerateFiles(copies, "*", SearchOption.AllDirectories), f => Path.GetFileName(f) == "note.txt");

        // Taken up again with the Drive answering: the version from then.
        service.StartCopy(folderId, moment, copies, oldestIfGone: true);
        var done = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed", "stopped");
        Assert.True(done.Stage == "done", done.Text + " | " + string.Join("; ", done.Details));
        Assert.Equal(new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["kept.txt"] = "kept", ["note.txt"] = "the version from then" }, RestoreCopySteps.Snapshot(done.CopyPath!));
    }

    /// <summary>
    /// A file the folder of the copy does not take (not allowed, no room) is this computer's failure: the Drive is not
    /// asked which versions of it it keeps, nor looked through for it in the trash (review of the changes since
    /// 1.0.0-beta.3, performance). A connection that broke is not taken for that.
    /// </summary>
    [Fact]
    public async Task A_file_this_computer_did_not_take_is_not_asked_about_on_the_Drive()
    {
        Assert.True(DADriveService.IsOfThisComputer(new UnauthorizedAccessException()));
        Assert.True(DADriveService.IsOfThisComputer(new DirectoryNotFoundException()));
        Assert.True(DADriveService.IsOfThisComputer(new IOException("No space left on device", 28)));
        Assert.True(DADriveService.IsOfThisComputer(DADrive.Core.Backend.DiskRoom.NoRoom()));
        Assert.False(DADriveService.IsOfThisComputer(new IOException("The response ended prematurely")));
        Assert.False(DADriveService.IsOfThisComputer(new IOException("Unable to read data from the transport connection", new System.Net.Sockets.SocketException(104))));
        Assert.False(DADriveService.IsOfThisComputer(new HttpIOException(HttpRequestError.ResponseEnded)));
        Assert.False(DADriveService.IsOfThisComputer(new HttpRequestException("no route to host")));
        Assert.False(DADriveService.IsOfThisComputer(new TimeoutException()));

        var (service, _, remote, folderId, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, new() { ["Sub"] = null, ["Sub/inner.txt"] = "inner" });
        await using var _ = service;
        var sub = (await service.ListDriveAsync(remote, Ct)).Single();
        var inner = (await service.ListDriveAsync(sub.Id, Ct)).Single();
        var blobs = _drive.Proton.Drive.Find(inner.Id)!.Active!.Blocks.Values.Select(block => $"/storage/blobs/{block.BlobId}").ToHashSet(StringComparer.Ordinal);
        var copies = Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName;
        await RestoreCopySteps.LookUntilAsync(_drive, service, folderId, moment, copies, r => r.Text.Contains("1 file in 1 folder", StringComparison.Ordinal));

        // Its folder in the copy is made, then closed to writing, before its content comes.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = 0;
        _drive.Proton.HoldAnswer = request => request.Method == HttpMethod.Get && blobs.Contains(request.RequestUri!.AbsolutePath) && Interlocked.Increment(ref asked) > 0 ? release.Task : null;
        string? madeSub = null;
        RestoreInfo ended;
        try
        {
            service.StartCopy(folderId, moment, copies);
            await _drive.WaitUntilAsync(
                () => Directory.EnumerateDirectories(copies).SingleOrDefault() is { } part && Directory.Exists(madeSub = Path.Combine(part, "Sub")) && Volatile.Read(ref asked) > 0,
                "its folder made and its content asked for");
            File.SetUnixFileMode(madeSub!, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            _drive.Proton.HoldAnswer = null;
            release.SetResult();
            ended = await RestoreSteps.RestoreReachesAsync(_drive, service, "failed", "done", "stopped");
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
            release.TrySetResult();
            if (madeSub is not null && Directory.Exists(madeSub))
            {
                File.SetUnixFileMode(madeSub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        Assert.True(ended.Stage == "failed", ended.Stage + ": " + ended.Text + " | " + string.Join("; ", ended.Details));
        Assert.Contains(ended.Details, d => d.StartsWith("Sub/inner.txt: ", StringComparison.Ordinal));
        Assert.False(_drive.Proton.Requests.Any(r => r.Method == HttpMethod.Get && r.Uri.AbsolutePath.EndsWith($"/files/{inner.Id}/revisions", StringComparison.Ordinal)), string.Join("; ", ended.Details));
    }

    [Fact]
    public async Task A_copy_is_not_made_inside_a_sync_folder_nor_where_the_folder_chosen_is_not()
    {
        var (service, local, _, folderId, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, new() { ["a.txt"] = "a", ["Sub"] = null });
        await using var _ = service;

        service.LookForRestore(folderId, moment, Path.Combine(local, "Sub"));
        var inside = await RestoreSteps.RestoreReachesAsync(_drive, service, "failed");
        Assert.Contains("inside a sync folder", inside.Text, StringComparison.Ordinal);
        Assert.Throws<ServiceException>(() => service.StartRestore(folderId));

        service.DismissRestore();
        service.LookForRestore(folderId, moment, local);
        Assert.Contains("inside a sync folder", (await RestoreSteps.RestoreReachesAsync(_drive, service, "failed")).Text, StringComparison.Ordinal);

        service.DismissRestore();
        service.LookForRestore(folderId, moment, _drive.Folder.Combine("not there"));
        Assert.Contains("is not there", (await RestoreSteps.RestoreReachesAsync(_drive, service, "failed")).Text, StringComparison.Ordinal);

        service.DismissRestore();
        service.LookForRestore(folderId, moment, _drive.Paths.RuntimeDirectory);
        Assert.Contains("DA Drive's own folders", (await RestoreSteps.RestoreReachesAsync(_drive, service, "failed")).Text, StringComparison.Ordinal);
        service.DismissRestore();
        Assert.Throws<ServiceException>(() => service.LookForRestore(folderId, moment, "relative/place"));
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        Assert.Equal(["Sub", "a.txt"], Directory.EnumerateFileSystemEntries(local).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(local, "Sub")));
    }

    [Fact]
    public async Task A_known_empty_folder_can_be_copied()
    {
        var (service, _, _, folderId, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, new());
        await using var lifetime = service;
        var copies = Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName;
        var ready = await RestoreCopySteps.LookUntilAsync(_drive, service, folderId, moment, copies, r => !r.NothingToPutBack);
        Assert.Contains("empty folder", ready.Text, StringComparison.Ordinal);
        service.StartCopy(folderId, moment, copies);
        var done = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed");
        Assert.Equal("done", done.Stage);
        Assert.Empty(Directory.GetFileSystemEntries(done.CopyPath!));
    }

    [Fact]
    public async Task A_preview_refuses_an_unrelated_partial_copy()
    {
        var (service, local, remote, id, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, new() { ["note"] = "note" });
        await using var lifetime = service;
        var copies = Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName;
        var name = DADriveService.CopyName(new Configuration.SyncFolder(id, local, 0, remote, "Sync"), moment);
        var partial = Directory.CreateDirectory(Path.Combine(copies, Backend.FolderDownload.WorkingName(name)));
        var existing = Path.Combine(partial.FullName, "mine");
        await File.WriteAllTextAsync(existing, "keep", Ct);

        service.LookForRestore(id, moment, copies);
        var result = await RestoreSteps.RestoreReachesAsync(_drive, service, "ready", "failed");
        Assert.Equal("failed", result.Stage);
        Assert.Contains("cannot resume", result.Text, StringComparison.Ordinal);
        Assert.Equal("keep", await File.ReadAllTextAsync(existing, Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_destination_replaced_after_preview_is_left_alone(bool insideSync)
    {
        var (service, local, _, folderId, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, new() { ["a.txt"] = "a" });
        await using var lifetime = service;
        var copies = Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName;
        await RestoreCopySteps.LookUntilAsync(_drive, service, folderId, moment, copies, r => r.Text.Contains("1 file", StringComparison.Ordinal));
        Directory.Move(copies, copies + "-original");
        if (insideSync)
        {
            Directory.CreateSymbolicLink(copies, local);
        }
        else
        {
            Directory.CreateDirectory(copies);
        }

        service.StartCopy(folderId, moment, copies);
        var result = await RestoreSteps.RestoreReachesAsync(_drive, service, "failed", "done");
        Assert.Contains(insideSync ? "inside a sync folder" : "destination folder has changed", result.Text, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateDirectories(copies));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Resuming_a_copy_accounts_for_substituted_versions(bool keepOldest)
    {
        var (service, _, remote, folderId, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, new() { ["saved.txt"] = "first", ["wait.txt"] = "wait" });
        await using var lifetime = service;
        var files = await service.ListDriveAsync(remote, Ct);
        var saved = _drive.Proton.Drive.Find(files.Single(f => f.Name == "saved.txt").Id)!;
        var wait = _drive.Proton.Drive.Find(files.Single(f => f.Name == "wait.txt").Id)!;
        var waitBlob = "/storage/blobs/" + wait.Active!.Blocks.Values.Single().BlobId;
        var copies = Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName;
        var preview = await RestoreCopySteps.LookUntilAsync(_drive, service, folderId, moment, copies, r => r.Text.Contains("2 files", StringComparison.Ordinal));
        Assert.True(preview.VersionsUnforeseen > 0);

        await using var web = await _drive.SignInAsync();
        var later = _drive.Folder.Combine("later.txt");
        await File.WriteAllTextAsync(later, "different length", Ct);
        await web.Browser.UploadNewVersionAsync(saved.Id, later, null, Ct);
        saved.Revisions.Remove(saved.Revisions.First(r => r.Id != saved.ActiveRevisionId));
        var substituteBlob = "/storage/blobs/" + saved.Active!.Blocks.Values.Single().BlobId;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.Proton.HoldAnswer = r => r.RequestUri!.AbsolutePath == waitBlob ? release.Task : null;
        try
        {
            service.StartCopy(folderId, moment, copies, oldestIfGone: true);
            await _drive.WaitUntilAsync(() => Directory.EnumerateFiles(copies, "saved.txt", SearchOption.AllDirectories).Any(), "the substitute was written");
            service.StopRestore();
            var stopped = await RestoreSteps.RestoreReachesAsync(_drive, service, "stopped", "failed");
            Assert.True(stopped.CanResume, stopped.Text);
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
            release.TrySetResult();
        }

        var requests = _drive.Proton.Requests.Count(r => r.Uri.AbsolutePath == substituteBlob);
        if (!keepOldest)
        {
            service.DismissRestore();
            await RestoreCopySteps.LookUntilAsync(_drive, service, folderId, moment, copies, r => r.Text.Contains("2 files", StringComparison.Ordinal));
        }

        service.StartCopy(folderId, moment, copies);
        var done = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed");
        Assert.Equal("done", done.Stage);
        var copy = Path.Combine(done.CopyPath!, "saved.txt");
        Assert.Equal(keepOldest, File.Exists(copy));
        Assert.Contains(done.Details, d => d.StartsWith("saved.txt:", StringComparison.Ordinal) && d.Contains("given the oldest", StringComparison.Ordinal) == keepOldest);
        Assert.Equal(requests, _drive.Proton.Requests.Count(r => r.Uri.AbsolutePath == substituteBlob));
    }

    [Fact]
    public async Task A_copy_cannot_share_its_working_folder_with_a_new_sync()
    {
        var (service, _, remote, id, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, new() { ["note"] = "note", ["wait"] = "wait" });
        await using var lifetime = service;
        var wait = (await service.ListDriveAsync(remote, Ct)).Single(f => f.Name == "wait");
        var blob = "/storage/blobs/" + _drive.Proton.Drive.Find(wait.Id)!.Active!.Blocks.Values.Single().BlobId;
        var other = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Other", Ct);
        var copies = Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName;
        await RestoreCopySteps.LookUntilAsync(_drive, service, id, moment, copies, r => r.Text.Contains("2 files", StringComparison.Ordinal));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.Proton.HoldAnswer = r => r.RequestUri!.AbsolutePath == blob ? release.Task : null;
        string part;
        try
        {
            service.StartCopy(id, moment, copies);
            await _drive.WaitUntilAsync(() => Directory.EnumerateFiles(copies, "note", SearchOption.AllDirectories).Any(), "the first file in the working folder");
            part = Directory.GetDirectories(copies).Single();
            var preview = await service.PreviewFolderAsync(part, other, Ct);
            Assert.Contains("copy", preview.Problem, StringComparison.Ordinal);
            service.StopRestore();
            await RestoreSteps.RestoreReachesAsync(_drive, service, "stopped");
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
            release.TrySetResult();
        }

        // Once stopped, the user can choose to sync what arrived. Resuming must then refuse to write or rename it.
        await service.AddFolderAsync(part, other, "Other", Ct);
        service.StartCopy(id, moment, copies);
        var result = await RestoreSteps.RestoreReachesAsync(_drive, service, "failed", "done");
        Assert.Equal("failed", result.Stage);
        Assert.Contains("sync folder", result.Text, StringComparison.Ordinal);
        Assert.Equal(["note"], Directory.GetFiles(part).Select(Path.GetFileName));
    }

    /// <summary>
    /// Review of the changes since 1.0.0-beta.3, finding 1, as it was reproduced: three files being fetched, the copy's
    /// working folder moved aside and another made at its path. All six files then went into the other folder (for an
    /// encrypted folder, in plain). Each file is written through its own folder, held open: into the copy, or nowhere.
    /// </summary>
    [Fact]
    public async Task A_copy_whose_working_folder_is_moved_aside_writes_nothing_into_a_folder_put_at_its_path()
    {
        var tree = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        for (var i = 0; i < 6; i++)
        {
            tree[$"film {i}.mkv"] = $"film {i}";
        }

        var (service, _, remote, folderId, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, tree);
        await using var _ = service;
        var films = await service.ListDriveAsync(remote, Ct);
        var filmBlobs = films.SelectMany(item => _drive.Proton.Drive.Find(item.Id)!.Active!.Blocks.Values).Select(block => $"/storage/blobs/{block.BlobId}").ToHashSet(StringComparer.Ordinal);
        var copies = Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName;
        await RestoreCopySteps.LookUntilAsync(_drive, service, folderId, moment, copies, r => r.Text.Contains("6 files", StringComparison.Ordinal));

        // The Drive holds back the first three files' content: each has its temporary file open in the working folder.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = 0;
        _drive.Proton.HoldAnswer = request => request.Method == HttpMethod.Get && filmBlobs.Contains(request.RequestUri!.AbsolutePath) && Interlocked.Increment(ref sent) <= 3 ? release.Task : null;
        string? part = null;
        try
        {
            service.StartCopy(folderId, moment, copies);
            await _drive.WaitUntilAsync(
                () => (part = Directory.EnumerateDirectories(copies).SingleOrDefault()) is not null && Directory.GetFiles(part, ".~*").Length == 3 && Volatile.Read(ref sent) >= 3,
                "three files being fetched");
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
        }

        var moved = Path.Combine(copies, "moved aside");
        Directory.Move(part!, moved);
        Directory.CreateDirectory(part!);
        release.SetResult();

        var ended = await RestoreSteps.RestoreReachesAsync(_drive, service, "failed", "done", "stopped");
        Assert.True(ended.Stage == "failed" && ended.Text.Contains("has moved", StringComparison.Ordinal), ended.Stage + ": " + ended.Text);
        Assert.Empty(Directory.EnumerateFileSystemEntries(part!));
        Assert.Equal(tree, RestoreCopySteps.Snapshot(moved));
    }

    /// <summary>
    /// The copy's folder has its own name, and the folder it is in cannot be opened to be written through (one that may
    /// be written to and not read): the copy is made, and is said to be, with what is not known of it. It was said to
    /// have failed and offered to be resumed, which failed on the name the copy had (review of the changes since
    /// 1.0.0-beta.3, finding 3).
    /// </summary>
    [Fact]
    public async Task A_copy_that_has_its_name_is_made_and_not_one_to_resume_when_the_disk_does_not_say_it_was_written_through()
    {
        var tree = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        for (var i = 0; i < 4; i++)
        {
            tree[$"film {i}.mkv"] = $"film {i}";
        }

        var (service, _, remote, folderId, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, tree);
        await using var _ = service;
        var films = await service.ListDriveAsync(remote, Ct);
        var filmBlobs = films.SelectMany(item => _drive.Proton.Drive.Find(item.Id)!.Active!.Blocks.Values).Select(block => $"/storage/blobs/{block.BlobId}").ToHashSet(StringComparer.Ordinal);
        var copies = Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName;
        var looked = await RestoreCopySteps.LookUntilAsync(_drive, service, folderId, moment, copies, r => r.Text.Contains("4 files", StringComparison.Ordinal));

        // Two files arrive; the Drive holds the others back while the folder the copy is made in loses its read permission.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = 0;
        _drive.Proton.HoldAnswer = request => request.Method == HttpMethod.Get && filmBlobs.Contains(request.RequestUri!.AbsolutePath) && Interlocked.Increment(ref sent) > 2 ? release.Task : null;
        RestoreInfo ended;
        try
        {
            service.StartCopy(folderId, moment, copies);
            string? part = null;
            await _drive.WaitUntilAsync(
                () => (part = Directory.EnumerateDirectories(copies).SingleOrDefault()) is not null && Directory.GetFiles(part, "film *").Length == 2 && Volatile.Read(ref sent) > 2,
                "two files arrived, and a third asked for");
            File.SetUnixFileMode(copies, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            _drive.Proton.HoldAnswer = null;
            release.SetResult();
            ended = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed", "stopped");
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
            release.TrySetResult();
            File.SetUnixFileMode(copies, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // Made: where it is, what is not known of it, and nothing to go on with.
        var made = Assert.Single(Directory.GetDirectories(copies));
        Assert.True((ended.Stage, ended.CanResume, ended.CopyPath) == ("done", false, made), ended.Stage + ": " + ended.Text);
        Assert.DoesNotContain(".part", made, StringComparison.Ordinal);
        Assert.Contains("4 files", ended.Text, StringComparison.Ordinal);
        Assert.EndsWith("The disk did not say that all of it was written through: after a power cut some of it could be missing.", ended.Text, StringComparison.Ordinal);
        Assert.Equal(tree, RestoreCopySteps.Snapshot(made));
        Assert.Throws<ServiceException>(() => service.StartCopy(folderId, looked.MomentUtc, copies));
    }

    [Fact]
    public async Task A_copy_stopped_part_way_keeps_what_arrived_and_goes_on_from_there()
    {
        var tree = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        for (var i = 0; i < 6; i++)
        {
            tree[$"film {i}.mkv"] = $"film {i}";
        }

        var (service, _, remote, folderId, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, tree);
        await using var _ = service;
        var films = await service.ListDriveAsync(remote, Ct);
        var filmBlobs = films.SelectMany(item => _drive.Proton.Drive.Find(item.Id)!.Active!.Blocks.Values).Select(block => $"/storage/blobs/{block.BlobId}").ToHashSet(StringComparer.Ordinal);
        Assert.Equal(6, filmBlobs.Count);

        var copies = Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName;
        await RestoreCopySteps.LookUntilAsync(_drive, service, folderId, moment, copies, r => r.Text.Contains("6 files", StringComparison.Ordinal));

        // Two files arrive, and the copy is stopped while the Drive holds the rest back.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = 0;
        _drive.Proton.HoldAnswer = request => request.Method == HttpMethod.Get && filmBlobs.Contains(request.RequestUri!.AbsolutePath) && Interlocked.Increment(ref sent) > 2 ? release.Task : null;
        service.StartCopy(folderId, moment, copies);
        string? part = null;
        await _drive.WaitUntilAsync(
            () => (part = Directory.EnumerateDirectories(copies).SingleOrDefault()) is not null && Directory.GetFiles(part, "film *").Length == 2 && Volatile.Read(ref sent) > 2,
            "two files arrived, and a third asked for");
        Assert.EndsWith(".part", part, StringComparison.Ordinal);
        var stopping = System.Diagnostics.Stopwatch.StartNew();
        service.StopRestore();
        var stopped = await RestoreSteps.RestoreReachesAsync(_drive, service, "stopped", "failed", "done");
        Assert.True(stopping.Elapsed < TimeSpan.FromSeconds(5), $"Stop took {stopping.Elapsed}");
        Assert.True((stopped.Stage, stopped.CanResume) == ("stopped", true), stopped.Stage + ": " + stopped.Text);
        Assert.Contains(Path.GetFileName(part!), stopped.Text, StringComparison.Ordinal);
        _drive.Proton.HoldAnswer = null;
        release.SetResult();
        await _drive.WaitUntilAsync(() => Directory.GetFiles(part!, ".~*").Length == 0, "no half file left");
        Assert.Equal(2, Directory.GetFiles(part!).Length);

        // Started again: only the other four are fetched, and the copy gets its name.
        var blobsBefore = _drive.Proton.Requests.Count(r => filmBlobs.Contains(r.Uri.AbsolutePath));
        service.StartCopy(folderId, moment, copies);
        var done = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed", "stopped");
        Assert.True(done.Stage == "done", done.Text + " | " + string.Join("; ", done.Details));
        Assert.Equal(4, _drive.Proton.Requests.Count(r => filmBlobs.Contains(r.Uri.AbsolutePath)) - blobsBefore);
        Assert.Equal(tree, RestoreCopySteps.Snapshot(done.CopyPath!));
        Assert.False(Directory.Exists(part));
        Assert.Throws<ServiceException>(() => service.StartCopy(folderId, moment, copies));
    }
}

/// <summary>A copy of an encrypted folder as it was: in plain, as the user's own files, and without what marks the folder on the Drive.</summary>
public sealed class EncryptedRestoreCopyTests : EncryptedFolderSyncBase
{
    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task An_encrypted_folder_is_copied_as_it_was_in_plain()
    {
        var (a, local, folder, _) = await FirstComputerAsync(("Plans/plan.txt", Secret + "plan"), ("Plans/kept.txt", Secret + "kept"), ("Old/old.txt", Secret + "old"), ("notes.txt", Secret + "notes"));
        await using var _ = a;
        await a.UpdateSettingsAsync(a.GetState().Settings with { JournalEnabled = true }, Ct);
        await a.HistoryStartingPoint.WaitAsync(Ct);
        var before = RestoreCopySteps.Snapshot(local);
        var moment = await RestoreSteps.MomentAllSeenAsync(A, a, folder.Id);

        // Damaged, a file deleted and a folder deleted: in the Drive's trash now, the file where Proton's sync client
        // does not look.
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "notes.txt"), Secret + "ENCRYPTED BY RANSOMWARE");
        File.Delete(Path.Combine(local, "Plans", "plan.txt"));
        Directory.Delete(Path.Combine(local, "Old"), recursive: true);
        var plans = (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Single(i => i.Name == "Plans");
        await A.WaitUntilAsync(
            async () => (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).All(i => i.Name != "Old") && (await a.ListDriveAsync(plans.Id, Ct)).Count == 1 && a.GetState().Status == OverallStatus.UpToDate,
            "the damage synced up");

        var copies = Directory.CreateDirectory(A.Folder.Combine("Copies")).FullName;
        await RestoreCopySteps.LookUntilAsync(A, a, folder.Id, moment, copies, r => r.Text.Contains("4 files in 2 folders", StringComparison.Ordinal));
        a.StartCopy(folder.Id, moment, copies);
        var done = await RestoreSteps.RestoreReachesAsync(A, a, "done", "failed", "stopped");
        Assert.True(done.Stage == "done", done.Text + " | " + string.Join("; ", done.Details));
        Assert.Equal(before, RestoreCopySteps.Snapshot(done.CopyPath!));
        Assert.DoesNotContain(Directory.EnumerateFiles(done.CopyPath!, "*", SearchOption.AllDirectories), f => Path.GetFileName(f) == DADrive.Encryption.FolderHeader.FileName);

        // Its full list names its files in plain, as the copy does: not saved into a sync folder that is not encrypted,
        // from where it would go up to the Drive as it is; saved beside the copy.
        var plainHere = Directory.CreateDirectory(A.Folder.Combine("Plain here")).FullName;
        await a.AddFolderAsync(plainHere, await a.CreateDriveFolderAsync(a.DriveRoot()!, "Plain", Ct), "Plain", Ct);
        var refused = await Assert.ThrowsAsync<ServiceException>(() => a.SaveListAsync(Path.Combine(plainHere, "list.csv"), Ct));
        Assert.Contains("names the files of an encrypted folder in plain", refused.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(plainHere, "list.csv")));
        await a.SaveListAsync(Path.Combine(copies, "list.csv"), Ct);
        Assert.Equal(2, RestoreReportTests.ReadCsv(Path.Combine(copies, "list.csv")).Count);

        // The list still contains plaintext after the source has been removed from the sync list.
        await a.RemoveFolderAsync(folder.Id, Ct);
        await Assert.ThrowsAsync<ServiceException>(() => a.SaveListAsync(Path.Combine(plainHere, "later.csv"), Ct));
        Assert.False(File.Exists(Path.Combine(plainHere, "later.csv")));
    }
}

/// <summary>Setting up and looking at a copy of a folder as it was, as the tests of it do.</summary>
internal static class RestoreCopySteps
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A service with the history on and a sync folder holding <paramref name="tree"/>, synced; and a moment by which the history has seen it all.</summary>
    public static async Task<(DADriveService Service, string Local, string Remote, int FolderId, DateTime Moment)> SyncedFolderAsync(ProtonDriveHarness drive, SortedDictionary<string, string?> tree)
    {
        var service = await drive.StartServiceAsync();
        try
        {
            await service.UpdateSettingsAsync(service.GetState().Settings with { JournalEnabled = true }, Ct);
            var local = Directory.CreateDirectory(drive.Folder.Combine("Sync here")).FullName;
            foreach (var (path, content) in tree)
            {
                if (content is null)
                {
                    Directory.CreateDirectory(Path.Combine(local, path));
                }
                else
                {
                    await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, path), content);
                }
            }

            var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
            await service.AddFolderAsync(local, remote, "Sync", Ct);
            var folderId = service.GetState().Folders.Single().Id;
            await drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == tree.Keys.Count(k => !k.Contains('/', StringComparison.Ordinal)) && service.GetState().Status == OverallStatus.UpToDate, "the folder synced");

            return (service, local, remote, folderId, await RestoreSteps.MomentAllSeenAsync(drive, service, folderId));
        }
        catch
        {
            await service.DisposeAsync();
            throw;
        }
    }

    /// <summary>Looks for a copy again until what the history has seen lets the look be what is wanted.</summary>
    public static async Task<RestoreInfo> LookUntilAsync(ProtonDriveHarness drive, DADriveService service, int folderId, DateTime moment, string copyTo, Func<RestoreInfo, bool> wanted)
    {
        RestoreInfo? looked = null;
        await drive.WaitUntilAsync(
            async () =>
            {
                service.DismissRestore();
                service.LookForRestore(folderId, moment, copyTo);
                looked = await RestoreSteps.RestoreReachesAsync(drive, service, "ready", "failed");

                return looked.Stage == "ready" && wanted(looked);
            },
            () => $"the look to be as wanted; it is: {looked?.Stage}: {looked?.Text} | {string.Join("; ", looked?.Details ?? [])}");

        return looked!;
    }

    /// <summary>What is in a folder on the Drive, all the way down, by path, with each file's size and time.</summary>
    public static async Task<SortedDictionary<string, string?>> DriveTreeAsync(DADriveService service, string folderId, string prefix = "")
    {
        var all = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var item in await service.ListDriveAsync(folderId, Ct))
        {
            all[prefix + item.Name] = item.IsFolder ? null : $"{item.Size}@{item.ModifiedUtc:O}";
            if (item.IsFolder)
            {
                foreach (var (path, version) in await DriveTreeAsync(service, item.Id, prefix + item.Name + "/"))
                {
                    all[path] = version;
                }
            }
        }

        return all;
    }

    public static SortedDictionary<string, string?> Snapshot(string folder)
    {
        var all = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(folder, path);
            if (Path.GetFileName(path).StartsWith(".~", StringComparison.Ordinal) || Path.GetFileName(path) == DADrive.Encryption.FolderHeader.FileName)
            {
                continue;
            }

            try
            {
                all[relative] = Directory.Exists(path) ? null : File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Moved or removed by the sync between listing it and reading it: the snapshot is taken again by a wait.
            }
        }

        return all;
    }
}
