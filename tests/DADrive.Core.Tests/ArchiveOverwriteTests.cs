// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Integrity;
using DADrive.Encryption;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>Does the archive still contain the right bytes after a rename over an existing entry?</summary>
public sealed class ArchiveOverwriteTests : ArchiveMoveTestsBase
{
    public enum Checksums { Current, Deleted, Earlier }

    [Theory]
    [InlineData(ArchiveEncryption.None, Checksums.Deleted, "two", false)]
    [InlineData(ArchiveEncryption.DriveCode, Checksums.Deleted, "two", false)]
    [InlineData(ArchiveEncryption.None, Checksums.Earlier, "two", false)]
    [InlineData(ArchiveEncryption.DriveCode, Checksums.Earlier, "two", false)]
    [InlineData(ArchiveEncryption.None, Checksums.Current, "two", false)]
    [InlineData(ArchiveEncryption.None, Checksums.Deleted, "xyz", false)]
    [InlineData(ArchiveEncryption.None, Checksums.Deleted, "two", true)]
    [InlineData(ArchiveEncryption.None, Checksums.Deleted, "two", false, true)]
    [InlineData(ArchiveEncryption.DriveCode, Checksums.Earlier, "two", false, true)]
    public async Task The_first_and_second_restores_match_the_source(ArchiveEncryption mode, Checksums records, string replacement, bool changeTime, bool swap = false)
    {
        A.Integrity = new IntegrityCheckOptions();
        var local = Directory.CreateDirectory(A.Folder.Combine("source")).FullName;
        var source = Path.Combine(local, "one.txt");
        var target = Path.Combine(local, "other.txt");
        await ProtonDriveHarness.WriteOldAsync(source, "old");
        await ProtonDriveHarness.WriteOldAsync(target, "two");
        var time = File.GetLastWriteTimeUtc(source);
        File.SetLastWriteTimeUtc(target, time);
        FolderInfo card;
        await using (var first = await A.StartServiceAsync())
        {
            if (mode == ArchiveEncryption.DriveCode) await first.CreateCodeAsync(Ct);
            card = await RunAsync(first, local, mode);
            if (records == Checksums.Deleted) await first.WipeDamageRecordsAsync(Ct);
        }
        if (records == Checksums.Earlier) await WriteAsEarlierVersionAsync(card.Id, expectedFiles: 2);

        // The paths can end up holding the original bytes at each name but with the opposite file IDs.
        if (swap)
        {
            var temp = Path.Combine(local, "temp");
            File.Move(target, temp);
            File.Move(source, target);
            File.Move(temp, source);
            File.WriteAllText(source, "old");
            File.SetLastWriteTimeUtc(source, time);
        }
        else
        {
            File.Move(source, target, overwrite: true);
        }

        File.WriteAllText(target, replacement);
        File.SetLastWriteTimeUtc(target, changeTime ? time.AddMinutes(-2) : time);
        await using var a = await A.StartServiceAsync(signIn: false);
        async Task CheckRestoreAsync(string where)
        {
            var date = Card(a).Archive!.DoneUtc;
            await a.UpdateArchiveAsync(card.Id, null, false, Ct);
            await A.WaitUntilAsync(() => (Card(a).Paused && Card(a).Archive!.DoneUtc > date) ||
                Card(a).Status is FolderStatus.Incomplete or FolderStatus.Failed, () => $"update ended - {Card(a)}");
            Assert.True(Card(a).Paused, $"Update held {Card(a)}");
            Assert.True(string.IsNullOrEmpty(Card(a).NotSynced), Card(a).NotSynced);
            var into = Directory.CreateDirectory(A.Folder.Combine(where)).FullName;
            var id = a.StartDownloadFolder(card.RemoteFolderId, "Box", into);
            await A.WaitUntilAsync(() => a.GetState().Transfers.Single(t => t.Id == id).Status == ActivityStatus.Done, "downloaded");
            var files = Directory.GetFiles(Path.Combine(into, "Box"), "*", SearchOption.AllDirectories);
            Assert.Equal(swap ? 2 : 1, files.Length);
            Assert.Equal(replacement, File.ReadAllText(Path.Combine(into, "Box", "other.txt")));
            if (swap) Assert.Equal("old", File.ReadAllText(Path.Combine(into, "Box", "one.txt")));
        }

        await CheckRestoreAsync("first");
        await CheckRestoreAsync("second");
        Assert.Equal(replacement, File.ReadAllText(target));
        if (swap) Assert.Equal("old", File.ReadAllText(source));
    }
}
