// SPDX-License-Identifier: GPL-3.0-or-later
// From the review of 8daf93c (docs/review-2026-12-18-8daf93c.md): its diagnostic tests, kept as regression tests.

using DADrive.Core.Backend;
using DADrive.Ipc;
using DADrive.Sync.Linux.Tests;

namespace DADrive.Core.Tests;

public sealed class ReadAccessRestoredTests : HostileServerTestsBase
{
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, true, false)]
    public async Task Read_access_restored_after_restart(bool wipe, bool noDigest, bool unreadable, bool rename = true)
    {
        if (Environment.UserName == "root") Assert.Skip("root reads every file");
        Drive.Integrity = new Integrity.IntegrityCheckOptions();
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        var path = Path.Combine(local, "notes.txt");
        string remote, link;
        using (var other = new ProtonDriveHarness(Drive.Proton))
        {
            await using var maker = await other.StartServiceAsync();
            remote = await maker.CreateDriveFolderAsync(maker.DriveRoot()!, "Sync", Ct);
            var source = other.Folder.Combine("notes.txt");
            await ProtonDriveHarness.WriteOldAsync(source, "old");
            maker.StartUpload(source, remote);
            await other.WaitUntilAsync(() => maker.GetState().Transfers.Any(t => t.Status == ActivityStatus.Done), "old upload");
            link = Assert.Single(await maker.ListDriveAsync(remote, Ct)).Id;
            if (noDigest) Server.Find(link)!.Active!.XAttr = null;
        }
        int folderId;
        await using (var first = await Drive.StartServiceAsync())
        {
            folderId = (await first.AddFolderAsync(local, remote, "Sync", Ct)).Id;
            await Drive.WaitUntilAsync(() => first.GetState().Status == OverallStatus.UpToDate &&
                first.ContentRecordsOf(folderId)?.Count == 1, "original sync");
            await first.SetFolderPausedAsync(folderId, true, Ct);
            if (wipe) await first.WipeDamageRecordsAsync(Ct);
        }
        var originalId = TestFolder.IdOf(path);
        var originalTime = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, "xyz");
        File.SetLastWriteTimeUtc(path, originalTime);
        await using var web = await Drive.SignInAsync();
        if (rename) await web.Browser.RenameAsync(link, "renamed.txt", Ct);
        var finalPath = rename ? Path.Combine(local, "renamed.txt") : path;
        await Drive.WaitUntilAsync(() => DateTime.UtcNow - originalTime > TimeSpan.FromSeconds(1), "past the upload delay");
        if (unreadable) File.SetUnixFileMode(path, UnixFileMode.None);
        string before;
        bool calledCurrent;
        try
        {
            await using var resumed = await Drive.StartServiceAsync(signIn: false);
            await resumed.SetFolderPausedAsync(folderId, false, Ct);
            await Drive.WaitUntilAsync(() => File.Exists(finalPath) &&
                (resumed.GetState().Status == OverallStatus.UpToDate || resumed.GetState().Folders.Single().NotSynced is not null ||
                resumed.GetState().DamagedFileCount > 0), "move and initial verdict");
            if (!wipe || (!rename && noDigest))
            {
                // Check the outcome after a full pass and an explicit comparison as well.
                var records = resumed.ContentRecordsOf(folderId)!;
                var previous = records.LastPassFinishedUtc;
                resumed.CheckForDamageNow(folderId);
                await Drive.WaitUntilAsync(() => records.LastPassFinishedUtc != previous, "damage check finished");
                var earlier = Drive.Log.Lines.Count(l => l.Contains("compared with the Drive in", StringComparison.Ordinal));
                resumed.CompareWithDrive(folderId);
                await Drive.WaitUntilAsync(() => Drive.Log.Lines.Count(l => l.Contains("compared with the Drive in", StringComparison.Ordinal)) > earlier
                    && !resumed.GetState().Folders.Single().ComparingWithDrive, "comparison finished");
                Assert.Contains(Drive.Log.Lines, l => l.Contains("A file could not be checked", StringComparison.Ordinal));
            }

            var state = resumed.GetState();
            calledCurrent = state.Status == OverallStatus.UpToDate && state.DamagedFileCount == 0;
            before = $"before restart={state.Status} notice={state.Folders.Single().NotSynced} damaged={state.DamagedFileCount} Drive={await DownloadAsync(web, link)}";
        }
        finally
        {
            foreach (var each in Directory.GetFiles(local))
                File.SetUnixFileMode(each, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        Assert.Equal(originalId, TestFolder.IdOf(finalPath));
        Assert.Equal("xyz", File.ReadAllText(finalPath));
        await using var again = await Drive.StartServiceAsync(signIn: false);
        await Drive.WaitUntilAsync(() => again.GetState().Status == OverallStatus.UpToDate || again.GetState().DamagedFileCount > 0, "restart");
        var restarted = await DownloadAsync(web, link);
        var versions = Server.Find(link)!.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft);
        Assert.True((!unreadable || !calledCurrent) && (again.GetState().DamagedFileCount > 0 || restarted == "xyz"),
            $"{before} restart={restarted} versions={versions} status={again.GetState().Status} damaged={again.GetState().DamagedFileCount} local={File.ReadAllText(finalPath)}");
    }

    private async Task<string> DownloadAsync(IDriveBackend web, string id)
    {
        var copy = Drive.Folder.Combine("copy-" + Guid.NewGuid().ToString("N"));
        await web.Browser.DownloadAsync(id, copy, null, Ct);
        return File.ReadAllText(copy);
    }
}
