// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// After Delete checksums, a file renamed on another computer while DA Drive was stopped is compared with its own Drive
/// link. When that comparison cannot be made as usual (the Drive's version has no signed digest, or the file here cannot
/// be read), the rename must still arrive: refused, the engine's listing of the folder failed every minute and nothing
/// in it synced (review of f7db3f5).
/// </summary>
public sealed class SyncUnverifiableMoveTests : HostileServerTestsBase
{
    public enum Kind { NoDigest, Unreadable }

    [Theory]
    [InlineData(Kind.NoDigest, false, null)]
    [InlineData(Kind.NoDigest, true, null)]
    [InlineData(Kind.NoDigest, false, "xyz")]
    [InlineData(Kind.Unreadable, false, null)]
    [InlineData(Kind.Unreadable, true, null)]
    public async Task A_rename_on_the_Drive_arrives(Kind kind, bool renameParent, string? editedHere)
    {
        if (kind == Kind.Unreadable && Environment.UserName == "root")
        {
            Assert.Skip("root reads every file");
        }

        Drive.Integrity = new Integrity.IntegrityCheckOptions();
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        var before = Path.Combine(local, "Before");
        var path = Path.Combine(before, "notes.txt");
        string? remote = null;
        if (kind == Kind.NoDigest)
        {
            // Made on the Drive by another client and never seen with its details (an old upload): a digest taken away
            // from a version seen with one is refused as the server's doing, which is another matter.
            using var other = new ProtonDriveHarness(Drive.Proton);
            await using var maker = await other.StartServiceAsync();
            remote = await maker.CreateDriveFolderAsync(maker.DriveRoot()!, "Sync", Ct);
            var made = await maker.CreateDriveFolderAsync(remote, "Before", Ct);
            var sources = Directory.CreateDirectory(other.Folder.Combine("sources")).FullName;
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(sources, "notes.txt"), "old");
            File.WriteAllText(Path.Combine(sources, "second.txt"), "second");
            maker.StartUpload(Path.Combine(sources, "notes.txt"), made);
            maker.StartUpload(Path.Combine(sources, "second.txt"), made);
            await other.WaitUntilAsync(() => maker.GetState().Transfers.Count(t => t.Status == ActivityStatus.Done) == 2, "the uploads");
            Server.Find((await maker.ListDriveAsync(made, Ct)).Single(i => i.Name == "notes.txt").Id)!.Active!.XAttr = null;
        }
        else
        {
            Directory.CreateDirectory(before);
            await ProtonDriveHarness.WriteOldAsync(path, "old");
            File.WriteAllText(Path.Combine(before, "second.txt"), "second");
        }

        await using (var first = await Drive.StartServiceAsync())
        {
            remote ??= await first.CreateDriveFolderAsync(first.DriveRoot()!, "Sync", Ct);
            var folder = await first.AddFolderAsync(local, remote, "Sync", Ct);
            await Drive.WaitUntilAsync(() => first.GetState().Status == OverallStatus.UpToDate &&
                first.ContentRecordsOf(folder.Id)?.Count == 2, "original files synced");
            await first.WipeDamageRecordsAsync(Ct);
        }

        if (editedHere is not null)
        {
            var time = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path, editedHere);
            File.SetLastWriteTimeUtc(path, time);
        }

        await using var web = await Drive.SignInAsync();
        var parent = (await web.Browser.ListAsync(remote, Ct)).Single(f => f.Name == "Before");
        var file = (await web.Browser.ListAsync(parent.Id, Ct)).Single(f => f.Name == "notes.txt");
        if (kind == Kind.Unreadable)
        {
            File.SetUnixFileMode(path, UnixFileMode.None);
        }

        if (renameParent)
        {
            await web.Browser.RenameAsync(parent.Id, "After", Ct);
        }
        else
        {
            await web.Browser.RenameAsync(file.Id, "renamed.txt", Ct);
        }

        var finalPath = renameParent ? Path.Combine(local, "After", "notes.txt") : Path.Combine(before, "renamed.txt");
        await using var resumed = await Drive.StartServiceAsync(signIn: false);
        try
        {
            await Drive.WaitUntilAsync(() => File.Exists(finalPath) && resumed.GetState().Status == OverallStatus.UpToDate, "the rename arrived");
        }
        finally
        {
            foreach (var each in Directory.GetFiles(local, "*", SearchOption.AllDirectories))
            {
                File.SetUnixFileMode(each, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }

        var expected = editedHere ?? "old";
        Assert.Equal(expected, File.ReadAllText(finalPath));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(finalPath)!, "second.txt")));

        // An edit made here goes up with the move; a file that was only moved goes up again only where it cannot be
        // compared (here, one that cannot be read is left as the engine had it).
        await Drive.WaitUntilAsync(async () => await DownloadedAsync(web, file.Id) == expected, "the Drive's copy");
        Assert.Equal(editedHere is null ? 1 : 2, Server.Find(file.Id)!.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft));
    }

    private async Task<string> DownloadedAsync(IDriveBackend web, string id)
    {
        var copy = Drive.Folder.Combine("copy-" + Guid.NewGuid().ToString("N"));
        await web.Browser.DownloadAsync(id, copy, null, Ct);

        return File.ReadAllText(copy);
    }
}
