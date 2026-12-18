// SPDX-License-Identifier: GPL-3.0-or-later
// From the review of 8daf93c (docs/review-2026-12-18-8daf93c.md): its diagnostic tests, kept as regression tests.

using DADrive.Ipc;

namespace DADrive.Core.Tests;

public sealed class ConcurrentEditAndRenameTests : HostileServerTestsBase
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Both_edits_survive_when_the_remote_file_is_renamed(bool unreadable, bool editLocal)
    {
        if (unreadable && Environment.UserName == "root") Assert.Skip("Requires ordinary file permissions");
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        var path = Path.Combine(local, "notes.txt");
        await ProtonDriveHarness.WriteOldAsync(path, "old");
        int folderId;
        string remote;
        await using (var first = await Drive.StartServiceAsync())
        {
            remote = await first.CreateDriveFolderAsync(first.DriveRoot()!, "Sync", Ct);
            folderId = (await first.AddFolderAsync(local, remote, "Sync", Ct)).Id;
            await Drive.WaitUntilAsync(() => first.GetState().Status == OverallStatus.UpToDate &&
                first.ContentRecordsOf(folderId)?.Count == 1, "original sync");
            await first.SetFolderPausedAsync(folderId, true, Ct);
            await first.WipeDamageRecordsAsync(Ct);
        }
        await using var web = await Drive.SignInAsync();
        var original = Assert.Single(await web.Browser.ListAsync(remote, Ct));
        var source = Drive.Folder.Combine("other");
        File.WriteAllText(source, "new");
        await web.Browser.UploadNewVersionAsync(original.Id, source, null, Ct);
        await web.Browser.RenameAsync(original.Id, "renamed.txt", Ct);
        if (editLocal)
        {
            var time = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path, "xyz");
            File.SetLastWriteTimeUtc(path, time);
        }
        if (unreadable) File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            await using var resumed = await Drive.StartServiceAsync(signIn: false);
            await resumed.SetFolderPausedAsync(folderId, false, Ct);
            bool Settled() => resumed.GetState().Status == OverallStatus.UpToDate ||
                resumed.GetState().Folders.Single().NotSynced is { Length: > 0 } ||
                resumed.GetState().DamagedFileCount > 0;
            await Drive.WaitUntilAsync(Settled, "change acted on or held");
            foreach (var file in Directory.GetFiles(local))
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            await resumed.SetFolderPausedAsync(folderId, true, Ct);
            await resumed.SetFolderPausedAsync(folderId, false, Ct);
            await Drive.WaitUntilAsync(Settled, "change acted on after read access returned");
            var remoteCopies = new List<string>();
            foreach (var item in await web.Browser.ListAsync(remote, Ct))
            {
                var copy = Drive.Folder.Combine("result-" + remoteCopies.Count);
                await web.Browser.DownloadAsync(item.Id, copy, null, Ct);
                remoteCopies.Add(File.ReadAllText(copy));
            }
            var disk = Directory.GetFiles(local).Select(File.ReadAllText).ToList();
            var state = resumed.GetState();
            var card = state.Folders.Single();
            var detail = $"local={string.Join(",", disk)} remote={string.Join(",", remoteCopies)} status={card.Status} notice={card.NotSynced}";
            Assert.True(remoteCopies.Contains("new"), detail);
            if (editLocal) Assert.True(disk.Concat(remoteCopies).Contains("xyz"), detail);
            if (state.Status == OverallStatus.UpToDate) Assert.True(disk.Order().SequenceEqual(remoteCopies.Order()), detail);
        }
        finally
        {
            foreach (var file in Directory.GetFiles(local))
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
