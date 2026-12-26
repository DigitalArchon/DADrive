// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

public sealed class DirectFileChangeTests : HostileServerTestsBase
{
    public enum LocalFile { Unchanged, Edited, Flagged }

    [Theory]
    [InlineData(LocalFile.Flagged, false)]
    [InlineData(LocalFile.Flagged, true)]
    [InlineData(LocalFile.Unchanged, false)]
    [InlineData(LocalFile.Unchanged, true)]
    [InlineData(LocalFile.Edited, true)]
    [InlineData(LocalFile.Edited, false)]
    public async Task A_Drive_change_only_replaces_or_removes_an_unchanged_file(LocalFile localFile, bool replace)
    {
        Drive.Integrity = new Integrity.IntegrityCheckOptions();
        await using var a = await Drive.StartServiceAsync();
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        var sub = Directory.CreateDirectory(Path.Combine(local, "sub")).FullName;
        var path = Path.Combine(sub, "notes.txt");
        await ProtonDriveHarness.WriteOldAsync(path, "data");
        var remote = await a.CreateDriveFolderAsync(a.DriveRoot()!, "Sync", Ct);
        int folderId = (await a.AddFolderAsync(local, remote, "Sync", Ct)).Id;
        await Drive.WaitUntilAsync(async () => a.GetState().Status == OverallStatus.UpToDate &&
            a.ContentRecordsOf(folderId)?.Count == 1 && (await a.ListDriveAsync(remote, Ct)).Any(i => i.Name == "sub"), "synced");
        var remoteSub = Assert.Single(await a.ListDriveAsync(remote, Ct));
        var file = Assert.Single(await a.ListDriveAsync(remoteSub.Id, Ct));
        var plain = Drive.Folder.Combine("from-drive");
        await using var web = await Drive.SignInAsync();
        await web.Browser.DownloadAsync(file.Id, plain, null, Ct);
        Assert.Equal("data", File.ReadAllText(plain));
        if (localFile == LocalFile.Flagged) await a.SetFolderPausedAsync(folderId, true, Ct);
        var time = File.GetLastWriteTimeUtc(path);
        if (localFile != LocalFile.Unchanged)
        {
            using var f = File.OpenWrite(path);
            f.Write("edit"u8);
            f.Flush();
            File.SetLastWriteTimeUtc(f.SafeFileHandle, time);
        }
        if (localFile == LocalFile.Flagged)
        {
            await a.SetFolderPausedAsync(folderId, false, Ct);
            await Drive.WaitUntilAsync(() => a.GetState().DamagedFileCount == 1, "reported damage");
        }

        if (replace)
        {
            var next = Drive.Folder.Combine("other");
            await File.WriteAllTextAsync(next, "change elsewhere", Ct);
            await web.Browser.UploadNewVersionAsync(file.Id, next, null, Ct);
        }
        else
        {
            await web.Browser.TrashAsync(file.Id, Ct);
        }

        a.SyncNow();
        string Here()
        {
            try
            {
                return File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Looked for first, it could go between that and the reading, which failed the test.
                return "gone";
            }
        }

        string Expected() => replace ? "change elsewhere" : "gone";
        await Drive.WaitUntilAsync(() => Here() == Expected() || a.GetState().Folders.Single().NotSynced is { Length: > 0 }, "remote event applied or held");
        if (localFile == LocalFile.Unchanged)
        {
            Assert.Equal(Expected(), Here());
            return;
        }
        await Drive.WaitUntilAsync(() => a.GetState().Folders.Single().Status is FolderStatus.UpToDate or FolderStatus.Incomplete, "settled");
        var folder = Assert.Single(a.GetState().Folders);
        Assert.Equal("edit", File.ReadAllText(path));
        Assert.Equal(FolderStatus.Incomplete, folder.Status);
        Assert.Contains("local edits", folder.NotSynced, StringComparison.Ordinal);
    }
}
