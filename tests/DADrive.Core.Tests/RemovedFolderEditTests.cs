// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A folder removed on the Drive goes to the Trash here only with what was synced in it. A file edited here with its old
/// size and time put back, whose record a damage check then made from the edit itself, took the edit to the Trash while
/// DA Drive said it was up to date (review of 18dedea, finding 1, whose test this is). Made after Delete checksums, while
/// the folder was paused, such an edit now goes up when the folder resumes (review of 16484d0): the folder goes to the
/// Trash with it then, as the Drive has it. Never lost either way, and never said to be synced while it is not.
/// </summary>
public sealed class RemovedFolderEditTests : HostileServerTestsBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_folder_removed_on_the_Drive_stays_here_with_an_edit_whose_time_was_put_back(bool scan)
    {
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        var sub = Directory.CreateDirectory(Path.Combine(local, "sub")).FullName;
        var path = Path.Combine(sub, "notes.txt");
        await ProtonDriveHarness.WriteOldAsync(path, "data");
        await using var a = await Drive.StartServiceAsync();
        var remote = await a.CreateDriveFolderAsync(a.DriveRoot()!, "Sync", Ct);
        int folderId = (await a.AddFolderAsync(local, remote, "Sync", Ct)).Id;
        await Drive.WaitUntilAsync(async () => a.GetState().Status == OverallStatus.UpToDate &&
            a.ContentRecordsOf(folderId)?.Count == 1 && (await a.ListDriveAsync(remote, Ct)).Any(i => i.Name == "sub"), "synced");
        var onDrive = Assert.Single(await a.ListDriveAsync(remote, Ct));
        var file = Assert.Single(await a.ListDriveAsync(onDrive.Id, Ct));
        await a.SetFolderPausedAsync(folderId, true, Ct);
        await a.WipeDamageRecordsAsync(Ct);
        var time = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, "edit");
        File.SetLastWriteTimeUtc(path, time);
        await a.SetFolderPausedAsync(folderId, false, Ct);
        var plain = Drive.Folder.Combine("from-drive");
        await using var web = await Drive.SignInAsync();
        async Task<string> OnDriveAsync()
        {
            await web.Browser.DownloadAsync(file.Id, plain, null, Ct);
            return File.ReadAllText(plain);
        }

        await Drive.WaitUntilAsync(async () => a.ContentRecordsOf(folderId) != null && a.GetState().Status == OverallStatus.UpToDate
            && await OnDriveAsync() == "edit", "resumed, the edit uploaded");
        if (scan)
        {
            a.CheckForDamageNow(folderId);
            await Drive.WaitUntilAsync(() => a.ContentRecordsOf(folderId)?.LastPassFinishedUtc != null, "local baseline");
            Assert.Equal(0, a.GetState().DamagedFileCount);
        }

        // Recorded as synced by its upload.
        var records = a.ContentRecordsOf(folderId)!;
        bool? verified = records.TryGet(DADrive.Sync.Linux.Tests.TestFolder.IdOf(path), out var record) ? record.Verified : null;
        Assert.True(verified);
        await a.TrashDriveItemAsync(onDrive.Id, Ct);
        await Drive.WaitUntilAsync(() => !Directory.Exists(sub) || a.GetState().Folders.Single().NotSynced is { Length: > 0 }, "removal taken or held");
        if (!Directory.Exists(sub))
        {
            await Drive.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate || a.GetState().Folders.Single().NotSynced is { Length: > 0 }, "settled after deletion");
        }
        // The Drive has the edit (in its trash now, with the folder), and so does the desktop Trash.
        var trash = Directory.Exists(Drive.TrashPath) ? string.Join(",", Directory.GetFiles(Drive.TrashPath, "notes.txt", SearchOption.AllDirectories).Select(File.ReadAllText)) : "absent";
        Assert.True(!File.Exists(path) && trash == "edit",
            $"local={(File.Exists(path) ? File.ReadAllText(path) : "gone")}, local Trash={trash}, status={a.GetState().Status}, problem={a.GetState().Folders.Single().NotSynced}");
    }
}
