// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using DADrive.Core.Integrity;
using DADrive.Ipc;
using DADrive.Secrets;
using Microsoft.Extensions.Logging.Abstractions;
using DADrive.Encryption;

namespace DADrive.Core.Tests;

public abstract class ArchiveMoveTestsBase : EncryptedFolderSyncBase
{
    private protected static FolderInfo Card(DADriveService a) => a.GetState().Archives!.Single();

    private protected async Task<FolderInfo> RunAsync(DADriveService a, string local, ArchiveEncryption how = ArchiveEncryption.None, string? code = null)
    {
        await a.ArchiveFolderAsync(new ArchiveRequest(local, "Box", how, code, KeepKey: false), Ct);
        await A.WaitUntilAsync(() => Card(a) is { Paused: true, Archive.DoneUtc: not null } && (how != ArchiveEncryption.OwnCode || !Card(a).Archive!.KeyHere), "archived and locked");
        return Card(a);
    }

    // Same conversion as UpgradedRecordsTests. Only the persisted checksum format changes.
    private protected async Task WriteAsEarlierVersionAsync(int folderId, int expectedFiles)
    {
        var vault = await SecretVault.OpenAsync(A.Keyring, A.Paths.VaultDirectory, NullLogger.Instance, Ct);
        var now = vault.Read(ContentRecords.ItemName(folderId))!;
        const int header = 1 + 8 + 8 + 4 + 8 + 4, entry = (8 * 5) + 32 + 20;
        var count = BinaryPrimitives.ReadInt32LittleEndian(now.AsSpan(17));
        Assert.Equal(4, now[0]);
        Assert.Equal(expectedFiles, count);
        Assert.Equal(header + (count * (entry + 1)), now.Length);
        var earlier = new byte[header + (count * entry)];
        now.AsSpan(0, header).CopyTo(earlier);
        earlier[0] = 3;
        for (var i = 0; i < count; i++)
        {
            now.AsSpan(header + (i * (entry + 1)), entry).CopyTo(earlier.AsSpan(header + (i * entry)));
        }

        vault.Write(ContentRecords.ItemName(folderId), earlier);
    }
}

/// <summary>
/// An archive's update checks a file moved since the last update as it checks any archived file: one edited with its
/// old size and time put back, after an upgrade from a version whose records are not confirmed ones, went up under its
/// new name with its old content, and the update said it was done (review of 18dedea, finding 2, whose test this is).
/// </summary>
public sealed class ArchiveRenameTests : ArchiveMoveTestsBase
{
    private async Task<string> MakeAsync()
    {
        var local = Directory.CreateDirectory(A.Folder.Combine("source")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "private-document.txt"), "old");
        return local;
    }

    [Theory]
    [InlineData(ArchiveEncryption.None, true, true, "new", false)]
    [InlineData(ArchiveEncryption.DriveCode, true, true, "new", false)]
    [InlineData(ArchiveEncryption.None, false, true, "new", false)]
    [InlineData(ArchiveEncryption.None, true, false, "new", false)]
    [InlineData(ArchiveEncryption.None, true, true, "old", false)]
    [InlineData(ArchiveEncryption.None, false, true, "old", false)]
    [InlineData(ArchiveEncryption.None, true, true, "new", true)]
    [InlineData(ArchiveEncryption.None, false, true, "new", true)]
    [InlineData(ArchiveEncryption.None, false, true, "new", false, true)]
    [InlineData(ArchiveEncryption.DriveCode, false, true, "new", false, true)]
    public async Task Updating_an_archive_checks_a_file_moved_since_the_last_update(ArchiveEncryption mode, bool upgrade, bool rename, string expected, bool newTime, bool deleteChecksums = false)
    {
        A.Integrity = new DADrive.Core.Integrity.IntegrityCheckOptions();
        var local = await MakeAsync();
        FolderInfo card;
        await using (var first = await A.StartServiceAsync())
        {
            if (mode == ArchiveEncryption.DriveCode) await first.CreateCodeAsync(Ct);
            card = await RunAsync(first, local, mode);
            await A.WaitUntilAsync(() => A.Log.Lines.Any(l => l.Contains("is all on the Drive: stopped", StringComparison.Ordinal)), "archive fully stopped");
            if (deleteChecksums) await first.WipeDamageRecordsAsync(Ct);
        }
        if (upgrade) await WriteAsEarlierVersionAsync(card.Id, expectedFiles: 1);
        var original = Path.Combine(local, "private-document.txt");
        var time = File.GetLastWriteTimeUtc(original);
        var path = rename ? Path.Combine(local, "renamed.txt") : original;
        if (rename) File.Move(original, path);
        if (expected != "old") await File.WriteAllTextAsync(path, expected, Ct);
        File.SetLastWriteTimeUtc(path, newTime ? time.AddMinutes(-2) : time);
        await using var a = await A.StartServiceAsync(signIn: false);
        await a.UpdateArchiveAsync(card.Id, null, false, Ct);
        await A.WaitUntilAsync(() => (Card(a).Paused && Card(a).Archive!.DoneUtc > card.Archive!.DoneUtc) || Card(a).Status is FolderStatus.Incomplete, () => $"updated - {Card(a)}");
        if (!Card(a).Paused) Assert.Fail($"Update held {Card(a)} log={await A.KeepLogAsync()}");
        await A.WaitUntilAsync(() => A.Log.Lines.Count(l => l.Contains("is all on the Drive: stopped", StringComparison.Ordinal)) == 2, "update fully stopped");
        var into = Directory.CreateDirectory(A.Folder.Combine("Downloads")).FullName;
        var transfer = a.StartDownloadFolder(card.RemoteFolderId, "Box", into);
        await A.WaitUntilAsync(() => a.GetState().Transfers.Single(t => t.Id == transfer).Status == ActivityStatus.Done, "downloaded");
        var downloaded = Path.Combine(into, "Box", Path.GetFileName(path));
        var copy = File.Exists(downloaded) ? File.ReadAllText(downloaded) : "(missing)";
        var listing = string.Join(",", Directory.GetFiles(into, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(into, f) + "=" + File.ReadAllText(f)));
        if (copy != expected)
        {
            // Check whether a second update recovers the missed content.
            var done = Card(a).Archive!.DoneUtc;
            var issue = Card(a).NotSynced;
            await a.UpdateArchiveAsync(card.Id, null, false, Ct);
            await A.WaitUntilAsync(() => Card(a).Paused && Card(a).Archive!.DoneUtc > done, "second update");
            var again = Directory.CreateDirectory(A.Folder.Combine("Again")).FullName;
            var next = a.StartDownloadFolder(card.RemoteFolderId, "Box", again);
            await A.WaitUntilAsync(() => a.GetState().Transfers.Single(t => t.Id == next).Status == ActivityStatus.Done, "second download");
            var second = File.ReadAllText(Path.Combine(again, "Box", Path.GetFileName(path)));
            Assert.Fail($"first={listing}, local={File.ReadAllText(path)}, after a second update={second}, omitted={issue}, first date={done:O}, previous={card.Archive!.DoneUtc:O}");
        }
        Assert.Equal(expected, File.ReadAllText(path));
    }
}
