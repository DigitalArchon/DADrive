// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// The Drive's reports of changes are asked for in batches, and a batch can be answered from before a change this
/// computer is making (an upload, a rename) and taken in only after that change is in the engine's tree: a batch that
/// comes while a change is being made waits until it is done, an upload runs beside the reading of reports, and the
/// Drive's answer can come after the change's own. Proton's engine (3.1.0) took such a report in all the same, and it
/// undid the change in the tree: the file was back at its revision before the upload, or its name before the rename,
/// and the change's own report, coming later, was then taken for one made elsewhere. An archive refused to bring that
/// "change" here for good, and said the archive's copy on the Drive had been changed (seen in the archive overwrite
/// tests on loaded machines, 18 December 2026); a sync folder brought the older state back here for a while. Engine
/// patch 0048 takes a report asked for before such a change was recorded, which shows the item as that change found
/// it, as the change left it; what else it says is kept, as no later report may say it again (a report of new content
/// says nothing of the name).
/// </summary>
public sealed class StaleReportTests : IDisposable
{
    private const string Edited = "second, longer than the first";
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task A_report_from_before_an_upload_taken_in_after_it_does_not_put_the_file_back()
    {
        await using var service = await _drive.StartServiceAsync();
        var (remote, local, fileId) = await SyncFileAsync(service);
        await using var other = await _drive.SignInAsync();
        var path = Path.Combine(local, "a.txt");

        // The upload's commit waits until the Drive has answered a request for its reports from before the commit:
        // another computer's rename of the file is reported in it, with the file at its revision before the upload.
        var (waiting, release) = Arm(fileId, request => request.Method == HttpMethod.Put
            && request.RequestUri!.AbsolutePath.Contains($"/files/{fileId}/revisions/", StringComparison.Ordinal));
        var transfers = Lines("Finished execution of file transfer of \"a.txt\"");
        await ProtonDriveHarness.WriteOldAsync(path, Edited);
        await waiting.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        await other.Browser.RenameAsync(fileId, "b.txt", Ct);

        // Taken in only once the upload is in the tree.
        await _drive.WaitUntilAsync(() => Lines("Finished execution of file transfer of \"a.txt\"") > transfers, "the upload recorded");
        release.TrySetResult();

        await _drive.WaitUntilAsync(
            async () => service.GetState().Status == OverallStatus.UpToDate && File.Exists(Path.Combine(local, "b.txt"))
                && (await service.ListDriveAsync(remote, Ct)).Single() is { Name: "b.txt" } file && file.Size == Edited.Length,
            () => $"the rename brought here and the edit on the Drive ({string.Join(", ", Directory.GetFiles(local).Select(Path.GetFileName))})");
        Assert.False(RemoteEditTaken(), "the upload's own report was taken for an edit made elsewhere");
        Assert.Equal(Edited, await File.ReadAllTextAsync(Path.Combine(local, "b.txt"), Ct));
        Assert.Equal(["b.txt"], Directory.GetFiles(local).Select(Path.GetFileName));
        Assert.Equal(0, Lines("ContentVersionDiverged"));
        Assert.Empty(_drive.Proton.Unexpected);
        Assert.True(Passed(), "the report from before the upload was not taken as the upload left the file");

        var copy = _drive.Folder.Combine("read-back.txt");
        await other.Browser.DownloadAsync(fileId, copy, null, Ct);
        Assert.Equal(Edited, await File.ReadAllTextAsync(copy, Ct));
    }

    [Fact]
    public async Task A_report_from_before_a_rename_taken_in_after_it_does_not_rename_the_file_back()
    {
        // A report of the file's name from before the rename (as the Drive's report of an earlier rename would be):
        // here, another computer giving it the name it has.
        var (service, remote, local) = await RenameWithReportFromBeforeAsync(
            (other, fileId) => other.Browser.RenameAsync(fileId, "a.txt", Ct));
        await using var _ = service;

        await _drive.WaitUntilAsync(
            async () => service.GetState().Status == OverallStatus.UpToDate && (await service.ListDriveAsync(remote, Ct)).Single().Name == "b.txt",
            "up to date");
        Assert.False(RenamedBack(), "the file was renamed back on the Drive's word");
        Assert.Equal(["b.txt"], Directory.GetFiles(local).Select(Path.GetFileName));
        Assert.Equal("first", await File.ReadAllTextAsync(Path.Combine(local, "b.txt"), Ct));
        Assert.Equal(0, Lines("ContentVersionDiverged"));
        Assert.Empty(_drive.Proton.Unexpected);
        Assert.True(Passed(), "the report from before the rename was not taken as the rename left the file");
    }

    [Fact]
    public async Task A_new_version_reported_from_before_a_rename_and_taken_in_after_it_still_comes()
    {
        const string elsewhere = "a new version from another computer";
        var source = _drive.Folder.Combine("elsewhere.txt");
        await File.WriteAllTextAsync(source, elsewhere, Ct);
        var (service, remote, local) = await RenameWithReportFromBeforeAsync(
            async (other, fileId) => Assert.NotNull(await other.Browser.UploadNewVersionAsync(fileId, source, null, Ct)));
        await using var _ = service;

        // Taken as the rename left the file, the report still says there is a new version, and it is brought here.
        await _drive.WaitUntilAsync(
            async () => service.GetState().Status == OverallStatus.UpToDate && File.Exists(Path.Combine(local, "b.txt"))
                && await File.ReadAllTextAsync(Path.Combine(local, "b.txt"), Ct) == elsewhere,
            () => $"the other computer's version brought here ({string.Join(", ", Directory.GetFiles(local).Select(Path.GetFileName))})");
        Assert.False(RenamedBack(), "the file was renamed back on the Drive's word");
        Assert.Equal(["b.txt"], Directory.GetFiles(local).Select(Path.GetFileName));
        Assert.Equal("b.txt", (await service.ListDriveAsync(remote, Ct)).Single().Name);
        Assert.Equal(0, Lines("ContentVersionDiverged"));
        Assert.Empty(_drive.Proton.Unexpected);
    }

    /// <summary>
    /// Syncs a.txt, renames it to b.txt here, and holds the rename on the Drive until the Drive has answered a request
    /// for its reports, from before the rename, that tells of what <paramref name="elsewhere"/> did to the file; that
    /// answer is taken in only once the rename is in the tree.
    /// </summary>
    private async Task<(DADriveService Service, string Remote, string Local)> RenameWithReportFromBeforeAsync(Func<IDriveBackend, string, Task> elsewhere)
    {
        var service = await _drive.StartServiceAsync();
        var (remote, local, fileId) = await SyncFileAsync(service);
        await using (var other = await _drive.SignInAsync())
        {
            var (waiting, release) = Arm(fileId, request => request.Method == HttpMethod.Put
                && request.RequestUri!.AbsolutePath.EndsWith($"/links/{fileId}/rename", StringComparison.Ordinal));
            File.Move(Path.Combine(local, "a.txt"), Path.Combine(local, "b.txt"));
            await waiting.WaitAsync(TimeSpan.FromSeconds(60), Ct);
            await elsewhere(other, fileId);
            await _drive.WaitUntilAsync(() => Lines("Finished executing operation: Move \"b.txt\" Id=1/") > 0, "the rename recorded");
            release.TrySetResult();
        }

        return (service, remote, local);
    }

    private bool RenamedBack() =>
        _drive.Log.Lines.Any(l => l.Contains("Detected Rename File", StringComparison.Ordinal) && l.Contains("(1/link-", StringComparison.Ordinal) && l.Contains("to \"a.txt\"", StringComparison.Ordinal));

    /// <summary>
    /// Holds back the first request <paramref name="held"/> picks until the Drive has answered a request for its reports
    /// that tells of the file; that answer is held in turn until the test lets it go. Says when the request is waiting.
    /// </summary>
    private (Task Waiting, TaskCompletionSource Release) Arm(string fileId, Func<HttpRequestMessage, bool> held)
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answered = new ManualResetEventSlim();
        var first = 0;
        _drive.Proton.AnswerWith = request =>
        {
            // This computer's request only: the first that is picked (another computer's own is not held).
            if (!answered.IsSet && held(request) && Interlocked.Exchange(ref first, 1) == 0)
            {
                waiting.TrySetResult();

                // Before the stand-in does what it asks: the Drive's answer to the reports is made from before it.
                answered.Wait(TimeSpan.FromSeconds(60));
            }

            return null;
        };
        _drive.Proton.HoldMadeAnswer = (request, response) =>
        {
            if (answered.IsSet || !waiting.Task.IsCompleted || request.Method != HttpMethod.Get
                || !request.RequestUri!.AbsolutePath.StartsWith("/drive/volumes/volume-1/events/event-", StringComparison.Ordinal)
                || !response.Content.ReadAsStringAsync().GetAwaiter().GetResult().Contains($"\"LinkID\":\"{fileId}\"", StringComparison.Ordinal))
            {
                return null;
            }

            answered.Set();

            return release.Task;
        };
        TestContext.Current.CancellationToken.Register(() => release.TrySetResult());

        return (waiting.Task, release);
    }

    private async Task<(string Remote, string Local, string FileId)> SyncFileAsync(DADriveService service)
    {
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "a.txt"), "first");
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(
            async () => service.GetState().Status == OverallStatus.UpToDate && (await service.ListDriveAsync(remote, Ct)).Count == 1,
            "up to date");

        return (remote, local, (await service.ListDriveAsync(remote, Ct)).Single().Id);
    }

    private int Lines(string text) => _drive.Log.Lines.Count(l => l.Contains(text, StringComparison.Ordinal));

    private bool Passed() => Lines("from before its own change to it as that change left it") > 0;

    private bool RemoteEditTaken() =>
        _drive.Log.Lines.Any(l => l.Contains("Detected Edit File", StringComparison.Ordinal) && l.Contains("(1/link-", StringComparison.Ordinal));
}
