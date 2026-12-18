// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Integrity;
using DADrive.Encryption;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

// In four classes, which run side by side: in one, its cases one after another made the class the longest of the suite
// (over ten minutes on the lab's VMs), and the suite ran into the runner's limit on Fedora.

/// <summary>Does the archive still contain the right bytes after a rename over an existing entry?</summary>
public sealed class ArchiveOverwriteTests : ArchiveOverwriteTestsBase
{
    [Theory]
    [InlineData(ArchiveEncryption.None, Checksums.Deleted, "two", false)]
    [InlineData(ArchiveEncryption.None, Checksums.Earlier, "two", false)]
    [InlineData(ArchiveEncryption.None, Checksums.Current, "two", false)]
    public Task The_first_and_second_restores_match_the_source(ArchiveEncryption mode, Checksums records, string replacement, bool changeTime, bool swap = false) =>
        CheckOverwriteAsync(mode, records, replacement, changeTime, swap, moveParent: false);
}

/// <inheritdoc cref="ArchiveOverwriteTests"/>
public sealed class ArchiveOverwriteEditTests : ArchiveOverwriteTestsBase
{
    [Theory]
    [InlineData(ArchiveEncryption.None, Checksums.Deleted, "xyz", false)]
    [InlineData(ArchiveEncryption.None, Checksums.Deleted, "two", true)]
    public Task The_first_and_second_restores_match_the_source(ArchiveEncryption mode, Checksums records, string replacement, bool changeTime) =>
        CheckOverwriteAsync(mode, records, replacement, changeTime, swap: false, moveParent: false);
}

/// <inheritdoc cref="ArchiveOverwriteTests"/>
public sealed class ArchiveOverwriteEncryptedTests : ArchiveOverwriteTestsBase
{
    [Theory]
    [InlineData(ArchiveEncryption.DriveCode, Checksums.Deleted)]
    [InlineData(ArchiveEncryption.DriveCode, Checksums.Earlier)]
    public Task The_first_and_second_restores_match_the_source(ArchiveEncryption mode, Checksums records) =>
        CheckOverwriteAsync(mode, records, "two", changeTime: false, swap: false, moveParent: false);
}

/// <summary>Two files swapped and edited back to each other's bytes: the archive holds each at its own path.</summary>
public sealed class ArchiveSwapOverwriteTests : ArchiveOverwriteTestsBase
{
    [Theory]
    [InlineData(ArchiveEncryption.None, Checksums.Deleted)]
    [InlineData(ArchiveEncryption.DriveCode, Checksums.Earlier)]
    public Task The_first_and_second_restores_match_the_source(ArchiveEncryption mode, Checksums records) =>
        CheckOverwriteAsync(mode, records, "two", changeTime: false, swap: true, moveParent: false);
}

/// <summary>Moving a directory preserves the name and immediate parent ID of every file in it.</summary>
public sealed class ArchiveParentOverwriteTests : ArchiveOverwriteTestsBase
{
    [Theory]
    [InlineData(ArchiveEncryption.None, Checksums.Deleted, "two")]
    [InlineData(ArchiveEncryption.None, Checksums.Earlier, "two")]
    [InlineData(ArchiveEncryption.DriveCode, Checksums.Earlier, "two")]
    [InlineData(ArchiveEncryption.None, Checksums.Deleted, "xyz")]
    [InlineData(ArchiveEncryption.None, Checksums.Deleted, "two", true)]
    [InlineData(ArchiveEncryption.None, Checksums.Earlier, "two", true)]
    public Task Restores_follow_the_file_when_its_parent_replaces_another_directory(ArchiveEncryption mode, Checksums records, string replacement, bool swap = false) =>
        CheckOverwriteAsync(mode, records, replacement, changeTime: false, swap, moveParent: true);
}

public abstract class ArchiveOverwriteTestsBase : ArchiveMoveTestsBase
{
    public enum Checksums { Current, Deleted, Earlier }

    private protected async Task CheckOverwriteAsync(ArchiveEncryption mode, Checksums records, string replacement, bool changeTime, bool swap, bool moveParent)
    {
        A.Integrity = new IntegrityCheckOptions();
        var local = Directory.CreateDirectory(A.Folder.Combine("source")).FullName;
        var left = Path.Combine(local, "left");
        var right = Path.Combine(local, "right");
        var source = moveParent ? Path.Combine(Directory.CreateDirectory(left).FullName, "notes.txt") : Path.Combine(local, "one.txt");
        var target = moveParent ? Path.Combine(Directory.CreateDirectory(right).FullName, "notes.txt") : Path.Combine(local, "other.txt");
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
        if (moveParent)
        {
            var outside = A.Folder.Combine("outside");
            Directory.Move(right, outside);
            Directory.Move(left, right);
            if (swap) Directory.Move(outside, left);
        }
        else if (swap)
        {
            var temp = Path.Combine(local, "temp");
            File.Move(target, temp);
            File.Move(source, target);
            File.Move(temp, source);
        }
        else
        {
            File.Move(source, target, overwrite: true);
        }

        if (swap)
        {
            File.WriteAllText(source, "old");
            File.SetLastWriteTimeUtc(source, time);
        }

        File.WriteAllText(target, replacement);
        File.SetLastWriteTimeUtc(target, changeTime ? time.AddMinutes(-2) : time);
        await using var a = await A.StartServiceAsync(signIn: false);
        async Task CheckRestoreAsync(string where, bool confirmRemoval)
        {
            var date = Card(a).Archive!.DoneUtc;
            await a.UpdateArchiveAsync(card.Id, null, false, Ct);
            if (confirmRemoval)
            {
                await A.WaitUntilAsync(() => a.GetState().HeldFolderRemovals.Count > 0 || Card(a).Paused, "missing folder decision");
                if (a.GetState().HeldFolderRemovals is [var held]) a.ConfirmFolderRemoval(held.RemoteFolderId);
            }

            await A.WaitUntilAsync(() => (Card(a).Paused && Card(a).Archive!.DoneUtc > date) ||
                Card(a).Status is FolderStatus.Incomplete or FolderStatus.Failed, () => $"update ended - {Card(a)}");
            if (!Card(a).Paused) Assert.Fail($"Update held {Card(a)} log={await A.KeepLogAsync()}");
            Assert.True(string.IsNullOrEmpty(Card(a).NotSynced), Card(a).NotSynced);
            var into = Directory.CreateDirectory(A.Folder.Combine(where)).FullName;
            var id = a.StartDownloadFolder(card.RemoteFolderId, "Box", into);
            await A.WaitUntilAsync(() => a.GetState().Transfers.Single(t => t.Id == id).Status == ActivityStatus.Done, "downloaded");
            var files = Directory.GetFiles(Path.Combine(into, "Box"), "*", SearchOption.AllDirectories);
            Assert.Equal(swap ? 2 : 1, files.Length);
            string Restored(string path) => File.ReadAllText(Path.Combine(into, "Box", Path.GetRelativePath(local, path)));
            Assert.Equal(replacement, Restored(target));
            if (swap) Assert.Equal("old", Restored(source));
        }

        await CheckRestoreAsync("first", confirmRemoval: moveParent && !swap);
        await CheckRestoreAsync("second", confirmRemoval: false);
        Assert.Equal(replacement, File.ReadAllText(target));
        if (swap) Assert.Equal("old", File.ReadAllText(source));
    }
}
