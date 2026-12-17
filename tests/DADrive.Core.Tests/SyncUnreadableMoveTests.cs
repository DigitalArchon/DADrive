// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Ipc;
using DADrive.Sync.Linux.Tests;

namespace DADrive.Core.Tests;

/// <summary>
/// After Delete checksums, a synced file that cannot be read here while it moves (here or on another computer, the file
/// or its folder) is named as not synced until it can be read, and its bytes then reach the Drive. Left to the engine as
/// unchanged, an edit with its size and time put back was called up to date while the Drive kept the old bytes, also
/// after a damage check, a comparison and a restart; refused, it stopped the listing of its folder, and what came after
/// it there never synced (review of ec1169c).
/// </summary>
public sealed class SyncUnreadableEditTests : SyncUnreadableTestsBase
{
    [Theory]
    [InlineData(Move.Remote)]
    [InlineData(Move.Parent)]
    [InlineData(Move.RemoteParent)]
    [InlineData(Move.Local)]
    public Task An_edit_that_cannot_be_read_is_named_and_goes_up_once_it_can(Move move) => CheckAsync(move, edit: true);
}

/// <inheritdoc cref="SyncUnreadableEditTests"/>
public sealed class SyncUnreadableMoveTests : SyncUnreadableTestsBase
{
    [Theory]
    [InlineData(Move.Remote)]
    [InlineData(Move.Local)]
    public Task A_file_that_cannot_be_read_is_named_and_what_follows_it_still_syncs(Move move) => CheckAsync(move, edit: false);
}

public abstract class SyncUnreadableTestsBase : HostileServerTestsBase
{
    public enum Move { Local, Parent, Remote, RemoteParent }

    private protected async Task CheckAsync(Move move, bool edit)
    {
        if (Environment.UserName == "root")
        {
            Assert.Skip("root reads every file");
        }

        Drive.Integrity = new Integrity.IntegrityCheckOptions();
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        var before = Directory.CreateDirectory(Path.Combine(local, "Before")).FullName;
        var path = Path.Combine(before, "notes.txt");
        await ProtonDriveHarness.WriteOldAsync(path, "old");
        string remote;
        int folderId;
        await using (var first = await Drive.StartServiceAsync())
        {
            remote = await first.CreateDriveFolderAsync(first.DriveRoot()!, "Sync", Ct);
            folderId = (await first.AddFolderAsync(local, remote, "Sync", Ct)).Id;
            await Drive.WaitUntilAsync(() => first.GetState().Status == OverallStatus.UpToDate && first.ContentRecordsOf(folderId)?.Count == 1, "original sync");

            // Paused first, so that the start after the deletion does not record the file again before the test is set.
            await first.SetFolderPausedAsync(folderId, true, Ct);
            await first.WipeDamageRecordsAsync(Ct);
        }

        var originalId = TestFolder.IdOf(path);
        if (edit)
        {
            var time = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path, "xyz");
            File.SetLastWriteTimeUtc(path, time);
        }

        await using var web = await Drive.SignInAsync();
        var parent = Assert.Single(await web.Browser.ListAsync(remote, Ct));
        var file = Assert.Single(await web.Browser.ListAsync(parent.Id, Ct));
        File.SetUnixFileMode(path, UnixFileMode.None);
        if (move == Move.Local) File.Move(path, Path.Combine(before, "renamed.txt"));
        if (move == Move.Remote) await web.Browser.RenameAsync(file.Id, "renamed.txt", Ct);
        if (move == Move.Parent) Directory.Move(before, Path.Combine(local, "After"));
        if (move == Move.RemoteParent) await web.Browser.RenameAsync(parent.Id, "After", Ct);
        var directoryName = move is Move.Parent or Move.RemoteParent ? "After" : "Before";
        var fileName = move is Move.Local or Move.Remote ? "renamed.txt" : "notes.txt";
        var finalPath = Path.Combine(local, directoryName, fileName);

        // Files after it in the folder: listed, and synced, whatever becomes of it.
        var siblings = move == Move.Local ? 12 : 0;
        for (var i = 0; i < siblings; i++)
        {
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(before, $"other-{i}.txt"), "also new");
        }

        var expected = edit ? "xyz" : "old";
        try
        {
            await using (var resumed = await Drive.StartServiceAsync(signIn: false))
            {
                await resumed.SetFolderPausedAsync(folderId, false, Ct);

                // Not to be read: the move goes through, the file is named, and the folder is never said to be up to date.
                await Drive.WaitUntilAsync(async () => File.Exists(finalPath)
                    && resumed.GetState().Folders.Single().NotSynced?.Contains(fileName, StringComparison.Ordinal) == true
                    && (await web.Browser.ListAsync(remote, Ct)).Any(i => i.Id == parent.Id && i.Name == directoryName)
                    && await web.Browser.ListAsync(parent.Id, Ct) is var there && there.Any(i => i.Id == file.Id && i.Name == fileName)
                    && there.Count == 1 + siblings,
                    () => $"the move through, the file named (the folder says: {resumed.GetState().Folders.Single().Status}, {resumed.GetState().Folders.Single().NotSynced})");
                Assert.NotEqual(FolderStatus.UpToDate, resumed.GetState().Folders.Single().Status);
                Assert.NotEqual(OverallStatus.UpToDate, resumed.GetState().Status);
                Assert.Equal("old", await DownloadAsync(web, file.Id));

                // Once it can be read (Sync now, as the folder's words say it is tried again), its bytes go up.
                File.SetUnixFileMode(finalPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                resumed.SyncNow();
                await Drive.WaitUntilAsync(async () => resumed.GetState().Status == OverallStatus.UpToDate
                    && resumed.GetState().Folders.Single().NotSynced is null && await DownloadAsync(web, file.Id) == expected,
                    () => $"its bytes on the Drive (the folder says: {resumed.GetState().Folders.Single().Status}, {resumed.GetState().Folders.Single().NotSynced})");
                Assert.Equal(originalId, TestFolder.IdOf(finalPath));
                Assert.Equal(expected, File.ReadAllText(finalPath));

                var records = resumed.ContentRecordsOf(folderId)!;
                var previous = records.LastPassFinishedUtc;
                resumed.CheckForDamageNow(folderId);
                await Drive.WaitUntilAsync(() => records.LastPassFinishedUtc != previous, "damage check finished");
                Assert.Equal(0, resumed.GetState().DamagedFileCount);
            }

            await using var again = await Drive.StartServiceAsync(signIn: false);
            await Drive.WaitUntilAsync(() => again.GetState().Status == OverallStatus.UpToDate, "up to date after a restart");
            Assert.Equal(expected, await DownloadAsync(web, file.Id));
            Assert.Equal(expected, File.ReadAllText(finalPath));

            // An edit goes up once. One that was not edited may go up again once, as it could not be compared: the Drive
            // keeps the version it replaces, and nothing is lost.
            var versions = Server.Find(file.Id)!.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft);
            if (edit) Assert.Equal(2, versions);
            else Assert.InRange(versions, 1, 2);
        }
        finally
        {
            foreach (var each in Directory.GetFiles(local, "*", SearchOption.AllDirectories))
            {
                File.SetUnixFileMode(each, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }

    private async Task<string> DownloadAsync(IDriveBackend web, string id)
    {
        var copy = Drive.Folder.Combine("copy-" + Guid.NewGuid().ToString("N"));
        await web.Browser.DownloadAsync(id, copy, null, Ct);

        return File.ReadAllText(copy);
    }
}
