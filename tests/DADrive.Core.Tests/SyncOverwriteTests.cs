// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

public sealed class SyncOverwriteTests : HostileServerTestsBase
{
    [Theory]
    [InlineData(true, "two", false)]
    [InlineData(true, "xyz", false)]
    [InlineData(true, "two", true)]
    [InlineData(false, "two", false)]
    [InlineData(true, "xyz", false, false)]
    public async Task A_renamed_file_keeps_its_new_bytes(bool wipe, string replacement, bool changeTime, bool overwrite = true)
    {
        Drive.Integrity = new Integrity.IntegrityCheckOptions();
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        var source = Path.Combine(local, "one.txt");
        var target = Path.Combine(local, "other.txt");
        await ProtonDriveHarness.WriteOldAsync(source, "old");
        var time = File.GetLastWriteTimeUtc(source);
        if (overwrite)
        {
            await ProtonDriveHarness.WriteOldAsync(target, "two");
            File.SetLastWriteTimeUtc(target, time);
        }

        var count = overwrite ? 2 : 1;
        string remote;
        int folderId;
        await using (var first = await Drive.StartServiceAsync())
        {
            remote = await first.CreateDriveFolderAsync(first.DriveRoot()!, "Sync", Ct);
            folderId = (await first.AddFolderAsync(local, remote, "Sync", Ct)).Id;
            await Drive.WaitUntilAsync(async () => first.GetState().Status == OverallStatus.UpToDate &&
                first.ContentRecordsOf(folderId)?.Count == count && (await first.ListDriveAsync(remote, Ct)).Count == count, "original files synced");
            if (wipe) await first.WipeDamageRecordsAsync(Ct);
        }
        File.Move(source, target, true);
        File.WriteAllText(target, replacement);
        File.SetLastWriteTimeUtc(target, changeTime ? time.AddMinutes(-2) : time);
        await using var a = await Drive.StartServiceAsync(signIn: false);
        await using var web = await Drive.SignInAsync();
        await Drive.WaitUntilAsync(async () => a.GetState().DamagedFileCount > 0 ||
            (a.GetState().Status == OverallStatus.UpToDate && await web.Browser.ListAsync(remote, Ct) is [{ Name: "other.txt" }]),
            "rename applied or damage reported");
        if (a.GetState().DamagedFileCount > 0)
        {
            Assert.Equal(replacement, File.ReadAllText(target));
            return;
        }

        var onDrive = Assert.Single(await web.Browser.ListAsync(remote, Ct));
        Assert.Equal("other.txt", onDrive.Name);
        var plain = Drive.Folder.Combine("copy");
        await web.Browser.DownloadAsync(onDrive.Id, plain, null, Ct);
        Assert.Equal(replacement, File.ReadAllText(plain));
        Assert.Equal(replacement, File.ReadAllText(target));
    }

    /// <summary>
    /// Review of 16484d0: after Delete checksums, a file edited here in place with its size and time put back while DA
    /// Drive was not running. The comparison at the next start found it not the same as the Drive's and said nothing: the
    /// Drive kept the old content while the folder said it was up to date, even after a check for damage, until the file
    /// next changed. Now it goes up, the Drive keeping the version it replaces. A file the Drive changed meanwhile is not
    /// sent up over that change.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_edit_with_its_time_put_back_after_deleting_checksums_goes_up_and_overwrites_no_change_on_the_Drive(bool changedOnDrive)
    {
        Drive.Integrity = new Integrity.IntegrityCheckOptions();
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        var path = Path.Combine(local, "notes.txt");
        await ProtonDriveHarness.WriteOldAsync(path, "old");
        var time = File.GetLastWriteTimeUtc(path);
        string remote;
        await using (var first = await Drive.StartServiceAsync())
        {
            remote = await first.CreateDriveFolderAsync(first.DriveRoot()!, "Sync", Ct);
            var folder = await first.AddFolderAsync(local, remote, "Sync", Ct);
            await Drive.WaitUntilAsync(async () => first.GetState().Status == OverallStatus.UpToDate &&
                first.ContentRecordsOf(folder.Id)?.Count == 1 && (await first.ListDriveAsync(remote, Ct)).Count == 1, "original file synced");
            await first.WipeDamageRecordsAsync(Ct);
        }

        await using var web = await Drive.SignInAsync();
        var file = Assert.Single(await web.Browser.ListAsync(remote, Ct));
        if (changedOnDrive)
        {
            var next = Drive.Folder.Combine("next");
            await File.WriteAllTextAsync(next, "new", Ct);
            await web.Browser.UploadNewVersionAsync(file.Id, next, null, Ct);
        }
        else
        {
            File.WriteAllText(path, "xyz");
            File.SetLastWriteTimeUtc(path, time);
        }

        async Task<string> OnDriveAsync()
        {
            var copy = Drive.Folder.Combine("copy-" + Guid.NewGuid().ToString("N"));
            await web.Browser.DownloadAsync(file.Id, copy, null, Ct);
            return File.ReadAllText(copy);
        }

        await using var a = await Drive.StartServiceAsync(signIn: false);
        if (changedOnDrive)
        {
            // Taken here, or kept back with a word for it (with no record of what the file held, nothing tells that it
            // has no edit of its own): never the old content sent up over the new.
            await Drive.WaitUntilAsync(() => File.ReadAllText(path) == "new" || a.GetState().Folders.Single().NotSynced is { Length: > 0 },
                "the Drive's change taken or held");
            Assert.Equal("new", await OnDriveAsync());
            return;
        }

        // Up, or held as damage (should the comparison after the deletion have recorded the file before the stop).
        await Drive.WaitUntilAsync(async () => a.GetState().DamagedFileCount > 0
            || (a.GetState().Status == OverallStatus.UpToDate && await OnDriveAsync() == "xyz"), "the edit uploaded or held");
        Assert.Equal("xyz", File.ReadAllText(path));
        if (a.GetState().DamagedFileCount == 0)
        {
            Assert.Equal(2, Drive.Proton.Drive.Find(file.Id)!.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft));
        }
    }

    [Fact]
    public async Task A_missing_Drive_file_after_deleting_checksums_is_not_recreated_as_a_local_move()
    {
        Drive.Integrity = new Integrity.IntegrityCheckOptions();
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        var path = Path.Combine(local, "one.txt");
        await ProtonDriveHarness.WriteOldAsync(path, "old");
        string remote;
        await using (var first = await Drive.StartServiceAsync())
        {
            remote = await first.CreateDriveFolderAsync(first.DriveRoot()!, "Sync", Ct);
            var folder = await first.AddFolderAsync(local, remote, "Sync", Ct);
            await Drive.WaitUntilAsync(() => first.GetState().Status == OverallStatus.UpToDate &&
                first.ContentRecordsOf(folder.Id)?.Count == 1, "original file synced");
            await first.WipeDamageRecordsAsync(Ct);
        }

        await using var web = await Drive.SignInAsync();
        var file = Assert.Single(await web.Browser.ListAsync(remote, Ct));
        await web.Browser.TrashAsync(file.Id, Ct);
        await using var resumed = await Drive.StartServiceAsync(signIn: false);
        await Drive.WaitUntilAsync(() => resumed.GetState().Folders.Single().NotSynced is { Length: > 0 }
            || resumed.GetState().Status == OverallStatus.UpToDate, "remote deletion considered");
        Assert.Equal("old", File.ReadAllText(path));
        Assert.Empty(await web.Browser.ListAsync(remote, Ct));
        Assert.Contains("local edits", resumed.GetState().Folders.Single().NotSynced, StringComparison.Ordinal);
    }
}
