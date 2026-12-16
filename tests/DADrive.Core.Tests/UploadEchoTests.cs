// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// The Drive reports a file's new version back as soon as it has it, which can be before its answer to the upload has
/// come back. Proton's engine (3.1.0) took such a report for an edit made elsewhere: the SDK's uploader commits the new
/// version inside the content copy, and the engine postponed reading the Drive's reports only after that. The file was
/// then never synced again: bringing that "edit" here failed every minute (ContentVersionDiverged), the folder said
/// Syncing for good with no reason, and later edits to the file stayed here. Neither a restart, a further edit nor a
/// rename cleared it; removing the folder and adding it again did (found on 16 December 2026, by this same hold).
/// Engine patch 0040 holds such a report until the upload's result is in the tree.
/// </summary>
public sealed class UploadEchoTests : IDisposable
{
    private const string FirstEdit = "second, longer";
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task The_Drive_reporting_an_upload_back_before_answering_it_is_not_taken_for_an_edit_made_elsewhere()
    {
        string remote;
        string path;
        await using (var service = await _drive.StartServiceAsync())
        {
            (remote, path) = await SyncFileAsync(service);
            var commits = Commits();
            await EditWithEarlyReportAsync(path);

            await _drive.WaitUntilAsync(
                async () => service.GetState().Status == OverallStatus.UpToDate
                    && (await service.ListDriveAsync(remote, Ct)).Single().Size == FirstEdit.Length,
                () => $"the edit synced (diverged {Diverged()} times, echo taken: {EchoTaken()})");
            Assert.False(EchoTaken());
            Assert.Equal(0, Diverged());
            Assert.Equal(commits + 1, Commits());
            Assert.Equal(FirstEdit, await File.ReadAllTextAsync(path, Ct));
        }

        // The stuck state survived a restart. Reopen the same sync folder so the next save exercises its
        // persisted state without waiting out the engine's one-minute limit between revisions in one session.
        await using var resumed = await _drive.StartServiceAsync(signIn: false);
        await _drive.WaitUntilAsync(() => resumed.GetState().Status == OverallStatus.UpToDate, "up to date after restart");
        const string later = "third, after restarting";
        var original = Assert.Single(await resumed.ListDriveAsync(remote, Ct));
        await ProtonDriveHarness.WriteOldAsync(path, later);
        await _drive.WaitUntilAsync(
            async () => resumed.GetState().Status == OverallStatus.UpToDate
                && (await resumed.ListDriveAsync(remote, Ct)).Single().Size == later.Length,
            "the later save uploaded");

        await using var other = await _drive.SignInAsync();
        var file = Assert.Single(await other.Browser.ListAsync(remote, Ct));
        Assert.Equal(original.Id, file.Id);
        var copy = _drive.Folder.Combine("read-back.txt");
        await other.Browser.DownloadAsync(file.Id, copy, null, Ct);
        Assert.Equal(later, await File.ReadAllTextAsync(copy, Ct));
        Assert.Equal(0, Diverged());
        Assert.Empty(_drive.Proton.Unexpected);
    }

    [Fact]
    public async Task An_edit_made_elsewhere_while_the_upload_is_being_answered_is_still_synced_here()
    {
        await using var service = await _drive.StartServiceAsync();
        var (remote, path) = await SyncFileAsync(service);
        await using var other = await _drive.SignInAsync();
        var file = Assert.Single(await other.Browser.ListAsync(remote, Ct));
        const string elsewhere = "third, from another computer";
        var source = _drive.Folder.Combine("elsewhere.txt");
        await File.WriteAllTextAsync(source, elsewhere, Ct);
        var commits = Commits();

        await EditWithEarlyReportAsync(path, async () =>
        {
            var revision = await other.Browser.UploadNewVersionAsync(file.Id, source, null, Ct);
            Assert.NotNull(revision);
            await _drive.WaitUntilAsync(
                () => _drive.Log.Lines.Any(l => l.Contains("Event received", StringComparison.Ordinal)
                    && l.Contains($"Revision={revision}", StringComparison.Ordinal)),
                "the Drive also reporting the other computer's edit");
        });

        await _drive.WaitUntilAsync(
            async () => service.GetState().Status == OverallStatus.UpToDate && File.Exists(path)
                && await File.ReadAllTextAsync(path, Ct) == elsewhere,
            "the later revision downloaded");
        Assert.Equal(path, Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!)));
        Assert.Equal(commits + 2, Commits());
        Assert.Equal(0, Diverged());
        Assert.Empty(_drive.Proton.Unexpected);
    }

    private async Task<(string Remote, string Path)> SyncFileAsync(DADriveService service)
    {
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        var path = Path.Combine(local, "a.txt");
        await ProtonDriveHarness.WriteOldAsync(path, "first");
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        return (remote, path);
    }

    private async Task EditWithEarlyReportAsync(string path, Func<Task>? whileHeld = null)
    {
        var reported = Reported();
        var processed = Processed();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.Proton.HoldAnswer = request => IsCommit(request.Method, request.RequestUri!) ? release.Task : null;
        try
        {
            await ProtonDriveHarness.WriteOldAsync(path, FirstEdit);
            await _drive.WaitUntilAsync(
                () => Reported() > reported && (EchoTaken() || HeldForUpload()),
                "the engine's turn at the Drive's report of the upload");
            Assert.False(EchoTaken());
            Assert.True(HeldForUpload());

            if (whileHeld is not null)
            {
                // Allow the other client to finish its upload while the first answer is still held.
                _drive.Proton.HoldAnswer = null;
                await whileHeld();
            }
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
            release.TrySetResult();
        }

        // The engine can briefly show up to date before processing the report.
        await _drive.WaitUntilAsync(() => Processed() > processed, "the held report processed");
    }

    // The Drive's reports of a.txt at a revision (those of this computer's own changes have none).
    private int Reported() =>
        _drive.Log.Lines.Count(l => l.Contains("Event received", StringComparison.Ordinal) && l.Contains("Changed File \"a.txt\"", StringComparison.Ordinal)
            && l.Contains("Revision=revision-", StringComparison.Ordinal));

    // The Drive's reports of a.txt the engine has taken in (whatever it made of them).
    private int Processed() =>
        _drive.Log.Lines.Count(l => l.Contains("Finished processing event on 1/\"Volume_1\": Changed \"a.txt\"", StringComparison.Ordinal));

    private bool EchoTaken() =>
        _drive.Log.Lines.Any(l => l.Contains("Detected Edit File", StringComparison.Ordinal) && l.Contains("\"a.txt\"", StringComparison.Ordinal) && l.Contains("(1/link-", StringComparison.Ordinal));

    private bool HeldForUpload() => _drive.Log.Lines.Any(l => l.Contains("holds a new version of", StringComparison.Ordinal));

    private int Diverged() => _drive.Log.Lines.Count(l => l.Contains("ContentVersionDiverged", StringComparison.Ordinal));

    private static bool IsCommit(HttpMethod method, Uri uri) => method == HttpMethod.Put
        && uri.AbsolutePath.Contains("/files/", StringComparison.Ordinal)
        && uri.AbsolutePath.Contains("/revisions/", StringComparison.Ordinal);

    private int Commits() => _drive.Proton.Requests.Count(r => IsCommit(r.Method, r.Uri));
}
