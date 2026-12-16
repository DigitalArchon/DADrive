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
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task The_Drive_reporting_an_upload_back_before_answering_it_is_not_taken_for_an_edit_made_elsewhere()
    {
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "a.txt"), "first");
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        // The answer to the new version's upload is held until the Drive has reported the new version and the engine
        // has had its turn at the report: taken it in (as it did) or held it.
        var reported = Reported();
        var processed = Processed();
        var commits = Commits();
        var released = 0;
        _drive.Proton.HoldAnswer = request =>
            request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.Contains("/files/", StringComparison.Ordinal)
                && request.RequestUri.AbsolutePath.Contains("/revisions/", StringComparison.Ordinal)
                ? HoldAsync()
                : null;
        async Task HoldAsync()
        {
            if (Volatile.Read(ref released) == 0)
            {
                await _drive.WaitUntilAsync(() => Reported() > reported && (EchoTaken() || HeldForUpload()), "the engine's turn at the Drive's report of the upload");
                Volatile.Write(ref released, 1);
            }
        }

        // Up to date once the engine has taken in the Drive's report (it showed up to date for a moment before, even when
        // it took the report for an edit made elsewhere).
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "a.txt"), "second, longer");
        await _drive.WaitUntilAsync(
            async () => Volatile.Read(ref released) == 1 && Processed() > processed && service.GetState().Status == OverallStatus.UpToDate
                && (await service.ListDriveAsync(remote, Ct)).Single().Size == 14,
            () => $"the edit synced (diverged {Diverged()} times, echo taken: {EchoTaken()})");
        _drive.Proton.HoldAnswer = null;
        Assert.False(EchoTaken());
        Assert.Equal(0, Diverged());
        Assert.True(HeldForUpload());
        Assert.Equal(commits + 1, Commits());
        Assert.Equal("second, longer", await File.ReadAllTextAsync(Path.Combine(local, "a.txt"), Ct));

        // Nothing is left waiting that would keep the file's later edits here (as the "edit" taken from the report did).
        // A later edit is not tried here: Proton's engine makes a second version of a file within a minute wait out
        // the minute (its MaxFileRevisionCreationInterval, a setting of Proton's app, not of the service).
        Assert.Empty(_drive.Proton.Unexpected);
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

    private int Commits() => _drive.Proton.Requests.Count(r => r.Method == HttpMethod.Put && r.Uri.AbsolutePath.Contains("/files/", StringComparison.Ordinal)
        && r.Uri.AbsolutePath.Contains("/revisions/", StringComparison.Ordinal));
}
