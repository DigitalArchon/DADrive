// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;
using DADrive.Sync.Linux.Tests;

namespace DADrive.Core.Tests;

public sealed class SyncParentMoveTests : HostileServerTestsBase
{
    public enum Move { LocalFolder, ReplaceFolder, DriveFolder, DriveFile }

    [Theory]
    [InlineData(Move.LocalFolder, "xyz")]
    [InlineData(Move.DriveFolder, "xyz")]
    [InlineData(Move.DriveFile, "xyz")]
    [InlineData(Move.ReplaceFolder, "xyz")]
    [InlineData(Move.ReplaceFolder, "two")]
    [InlineData(Move.LocalFolder, "xyz", false)]
    [InlineData(Move.ReplaceFolder, "two", false)]
    [InlineData(Move.LocalFolder, "xyz", true, true)]
    [InlineData(Move.ReplaceFolder, "two", true, true)]
    [InlineData(Move.LocalFolder, "old")]
    [InlineData(Move.DriveFolder, "old")]
    [InlineData(Move.DriveFile, "old")]
    public async Task The_same_Drive_link_keeps_the_local_bytes_after_a_move(Move move, string contents, bool wipe = true, bool changeTime = false)
    {
        Drive.Integrity = new Integrity.IntegrityCheckOptions();
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        var before = Directory.CreateDirectory(Path.Combine(local, "Before")).FullName;
        var after = Path.Combine(local, "After");
        var path = Path.Combine(before, "notes.txt");
        await ProtonDriveHarness.WriteOldAsync(path, "old");
        var time = File.GetLastWriteTimeUtc(path);
        var replace = move == Move.ReplaceFolder;
        if (replace)
        {
            Directory.CreateDirectory(after);
            var displaced = Path.Combine(after, "notes.txt");
            await ProtonDriveHarness.WriteOldAsync(displaced, "two");
            File.SetLastWriteTimeUtc(displaced, time);
        }

        string remote;
        await using (var first = await Drive.StartServiceAsync())
        {
            remote = await first.CreateDriveFolderAsync(first.DriveRoot()!, "Sync", Ct);
            var folder = await first.AddFolderAsync(local, remote, "Sync", Ct);
            await Drive.WaitUntilAsync(() => first.GetState().Status == OverallStatus.UpToDate &&
                first.ContentRecordsOf(folder.Id)?.Count == (replace ? 2 : 1), "original files synced");
            if (wipe) await first.WipeDamageRecordsAsync(Ct);
        }

        await using var web = await Drive.SignInAsync();
        var parent = (await web.Browser.ListAsync(remote, Ct)).Single(f => f.Name == "Before");
        var file = Assert.Single(await web.Browser.ListAsync(parent.Id, Ct));
        var id = TestFolder.IdOf(path);
        if (contents != "old")
        {
            File.WriteAllText(path, contents);
            File.SetLastWriteTimeUtc(path, changeTime ? time.AddMinutes(-2) : time);
        }

        if (replace) Directory.Move(after, Drive.Folder.Combine("outside"));
        if (move is Move.LocalFolder or Move.ReplaceFolder) Directory.Move(before, after);
        if (move == Move.DriveFolder) await web.Browser.RenameAsync(parent.Id, "After", Ct);
        if (move == Move.DriveFile) await web.Browser.RenameAsync(file.Id, "renamed.txt", Ct);

        var directoryName = move == Move.DriveFile ? "Before" : "After";
        var fileName = move == Move.DriveFile ? "renamed.txt" : "notes.txt";
        var finalPath = Path.Combine(local, directoryName, fileName);
        await using var resumed = await Drive.StartServiceAsync(signIn: false);
        if (replace)
        {
            await Drive.WaitUntilAsync(() => resumed.GetState().HeldFolderRemovals.Count > 0 || resumed.GetState().DamagedFileCount > 0, "missing folder decision");
            if (resumed.GetState().HeldFolderRemovals is [var held]) resumed.ConfirmFolderRemoval(held.RemoteFolderId);
        }

        // A current checksum can flag an edit with its time put back as damage. Without
        // that checksum the comparison with the synced revision must find the edit.
        await Drive.WaitUntilAsync(async () => resumed.GetState().DamagedFileCount > 0 ||
            (resumed.GetState().Status == OverallStatus.UpToDate && File.Exists(finalPath)
                && await web.Browser.ListAsync(remote, Ct) is [var folder] && folder.Id == parent.Id && folder.Name == directoryName
                && await web.Browser.ListAsync(parent.Id, Ct) is [var child] && child.Id == file.Id && child.Name == fileName),
            "move applied or damage reported");
        Assert.Equal(id, TestFolder.IdOf(finalPath));
        Assert.Equal(contents, File.ReadAllText(finalPath));
        if (!wipe && resumed.GetState().DamagedFileCount > 0) return;

        Assert.Equal(0, resumed.GetState().DamagedFileCount);
        var copy = Drive.Folder.Combine("copy");
        await web.Browser.DownloadAsync(file.Id, copy, null, Ct);
        Assert.Equal(contents, File.ReadAllText(copy));
        Assert.Equal(contents == "old" ? 1 : 2, Server.Find(file.Id)!.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft));
    }
}
