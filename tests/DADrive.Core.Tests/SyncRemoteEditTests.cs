// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>After Delete checksums a newer Drive revision cannot tell us whether this copy was edited.</summary>
public sealed class SyncRemoteEditTests : HostileServerTestsBase
{
    public enum Move { None, File, Parent, ParentOnDrive }

    [Theory]
    [InlineData(Move.None, false)]
    [InlineData(Move.None, true)]
    [InlineData(Move.File, false)]
    [InlineData(Move.File, true)]
    [InlineData(Move.Parent, false)]
    [InlineData(Move.Parent, true)]
    [InlineData(Move.ParentOnDrive, false)]
    [InlineData(Move.ParentOnDrive, true)]
    public async Task The_new_Drive_version_survives_and_no_local_edit_is_lost(Move move, bool alsoEdit)
    {
        Drive.Integrity = new Integrity.IntegrityCheckOptions();
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        var sub = Directory.CreateDirectory(Path.Combine(local, "Before")).FullName;
        var path = Path.Combine(sub, "notes.txt");
        await ProtonDriveHarness.WriteOldAsync(path, "old");
        var time = File.GetLastWriteTimeUtc(path);
        string remote;
        int folderId;
        await using (var first = await Drive.StartServiceAsync())
        {
            remote = await first.CreateDriveFolderAsync(first.DriveRoot()!, "Sync", Ct);
            folderId = (await first.AddFolderAsync(local, remote, "Sync", Ct)).Id;
            await Drive.WaitUntilAsync(() => first.GetState().Status == OverallStatus.UpToDate &&
                first.ContentRecordsOf(folderId)?.Count == 1, "original file synced");
            await first.WipeDamageRecordsAsync(Ct);
        }

        await using var web = await Drive.SignInAsync();
        var parent = Assert.Single(await web.Browser.ListAsync(remote, Ct));
        var file = Assert.Single(await web.Browser.ListAsync(parent.Id, Ct));
        var upload = Drive.Folder.Combine("remote");
        File.WriteAllText(upload, "new");
        await web.Browser.UploadNewVersionAsync(file.Id, upload, null, Ct);
        if (alsoEdit)
        {
            File.WriteAllText(path, "xyz");
            File.SetLastWriteTimeUtc(path, time);
        }

        if (move == Move.File) File.Move(path, Path.Combine(sub, "other.txt"));
        if (move == Move.Parent) Directory.Move(sub, Path.Combine(local, "After"));
        if (move == Move.ParentOnDrive) await web.Browser.RenameAsync(parent.Id, "After", Ct);
        await using var resumed = await Drive.StartServiceAsync(signIn: false);
        bool Held() => resumed.GetState().Folders.Single().NotSynced is { Length: > 0 } || resumed.GetState().DamagedFileCount > 0;
        await Drive.WaitUntilAsync(() => Held() || resumed.GetState().Status == OverallStatus.UpToDate, "change held or synced");
        if (move == Move.None)
        {
            // Follow the notice all the way through to retrieving the newer version.
            Assert.Contains("move the file out", resumed.GetState().Folders.Single().NotSynced, StringComparison.Ordinal);
            var records = resumed.ContentRecordsOf(folderId)!;
            var previous = records.LastPassFinishedUtc;
            resumed.CheckForDamageNow(folderId);
            await Drive.WaitUntilAsync(() => records.LastPassFinishedUtc != previous, "damage check");
            Assert.Equal(0, resumed.GetState().DamagedFileCount);
            var saved = Drive.Folder.Combine("safe");
            File.Move(path, saved);
            resumed.SyncNow();
            await Drive.WaitUntilAsync(() => File.Exists(path), "newer version downloaded");
            Assert.Equal("new", File.ReadAllText(path));
            Assert.Equal(alsoEdit ? "xyz" : "old", File.ReadAllText(saved));
        }

        var here = Directory.GetFiles(local, "*", SearchOption.AllDirectories).Select(File.ReadAllText).ToList();
        var there = new List<string>();
        foreach (var item in await web.Browser.ListAsync(parent.Id, Ct))
        {
            var copy = Drive.Folder.Combine("copy" + there.Count);
            await web.Browser.DownloadAsync(item.Id, copy, null, Ct);
            there.Add(File.ReadAllText(copy));
        }

        Assert.Contains("new", there);
        if (alsoEdit && move != Move.None) Assert.Contains("xyz", here);
        if (!Held()) Assert.Equal(here.Order(), there.Order());
    }
}
