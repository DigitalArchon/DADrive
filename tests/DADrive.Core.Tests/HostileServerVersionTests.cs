// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A server that answers for a file's current version with an earlier version's content: its list of blocks and the
/// signature over that list, both genuine, sent in place of the current one's. The blocks belong together and are
/// the user's own, so Proton's check of the block list passes; only the SHA-1 in the current version's signed
/// details says it is not this version.
/// </summary>
public sealed class HostileServerVersionTests : HostileServerTestsBase
{
    private async Task<TransferInfo> EndedAsync(DADriveService service, int transfer)
    {
        await Drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == transfer && t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting)), "the transfer over");

        return service.GetState().Transfers.Single(t => t.Id == transfer);
    }

    [Fact]
    [Trait("Attack", "D4")]
    public async Task An_earlier_versions_content_answered_for_the_current_one_is_not_written_by_a_download_from_the_Drive_page()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;
        var ledger = Path.Combine(local, "Ledger.txt");
        await ProtonDriveHarness.WriteOldAsync(ledger, "the ledger as it was a year ago");
        await Drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == 1 && service.GetState().Status == OverallStatus.UpToDate, "the first version up");
        var fileId = (await service.ListDriveAsync(remote, Ct)).Single().Id;
        var file = Server.Find(fileId)!;
        await ProtonDriveHarness.WriteOldAsync(ledger, "the ledger as it is now, with this year's entries");
        await Drive.WaitUntilAsync(
            () => file.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft) == 2 && service.GetState().Status == OverallStatus.UpToDate,
            "the second version up");
        var (earlier, current) = (file.Revisions.First(r => r.State == FakeDrive.RevisionState.Obsolete), file.Active!);
        var downloads = Directory.CreateDirectory(Drive.Folder.Combine("downloads")).FullName;

        // From an honest server the download is the current version.
        Assert.Equal(ActivityStatus.Done, (await EndedAsync(service, service.StartDownload(fileId, "honest.txt", downloads))).Status);
        Assert.Equal("the ledger as it is now, with this year's entries", await File.ReadAllTextAsync(Path.Combine(downloads, "honest.txt"), Ct));

        // The server now answers for the current version with the earlier one's blocks and the signature over them.
        // The current version's details (its name, its time, its signed SHA-1) are as they were.
        current.Blocks.Clear();
        foreach (var block in earlier.Blocks.Values)
        {
            current.Blocks[block.Index] = new FakeDrive.Block { Index = block.Index, BlobId = block.BlobId, EncSignature = block.EncSignature };
        }

        current.ManifestSignature = earlier.ManifestSignature;
        current.EncryptedSize = earlier.EncryptedSize;

        // Nothing of it gets a name on this computer: last year's ledger is not handed out as this year's.
        var refused = await EndedAsync(service, service.StartDownload(fileId, "what came.txt", downloads));
        Assert.Equal(ActivityStatus.Failed, refused.Status);
        Assert.Equal(["honest.txt"], Directory.EnumerateFileSystemEntries(downloads).Select(Path.GetFileName));

        // A folder download holds each file to the same: the folder does not get its name.
        var whole = await EndedAsync(service, service.StartDownloadFolder(remote, "Sync", downloads));
        Assert.Equal(ActivityStatus.Failed, whole.Status);
        Assert.Contains("1 file of 1 could not be downloaded", whole.Error, StringComparison.Ordinal);
        Assert.Equal(["honest.txt"], Directory.EnumerateFileSystemEntries(downloads).Select(Path.GetFileName));
    }
}

/// <summary>The same in an encrypted folder, where the content opens with the folder's key whichever version of the file it is.</summary>
public sealed class HostileServerEncryptedVersionTests : EncryptedFolderSyncBase
{
    [Fact]
    [Trait("Attack", "D4")]
    [Trait("Attack", "Encrypted")]
    public async Task In_an_encrypted_folder_an_earlier_versions_content_answered_for_the_current_one_is_neither_synced_nor_downloaded()
    {
        var (a, aLocal, folder, code) = await FirstComputerAsync(("ledger.txt", Secret + "the ledger as it was a year ago"));
        await using var _a = a;
        var listed = Assert.Single(await a.ListDriveAsync(folder.RemoteFolderId, Ct));
        var file = A.Proton.Drive.Find(listed.Id)!;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(aLocal, "ledger.txt"), Secret + "the ledger as it is now, with this year's entries");
        await A.WaitUntilAsync(
            () => file.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft) == 2 && a.GetState().Status == OverallStatus.UpToDate,
            "the second version up");
        var (earlier, current) = (file.Revisions.First(r => r.State == FakeDrive.RevisionState.Obsolete), file.Active!);
        var downloads = Directory.CreateDirectory(A.Folder.Combine("downloads")).FullName;

        async Task<TransferInfo> DownloadAsync(string name)
        {
            var transfer = a.StartDownload(listed.Id, name, downloads);
            await A.WaitUntilAsync(() => a.GetState().Transfers.Any(t => t.Id == transfer && t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting)), "the download over");

            return a.GetState().Transfers.Single(t => t.Id == transfer);
        }

        Assert.Equal(ActivityStatus.Done, (await DownloadAsync("honest.txt")).Status);
        Assert.Equal(Secret + "the ledger as it is now, with this year's entries", await File.ReadAllTextAsync(Path.Combine(downloads, "honest.txt"), Ct));

        // The earlier version's blocks and signature, answered for the current version. It is the user's own content,
        // encrypted with this folder's key: it opens.
        current.Blocks.Clear();
        foreach (var block in earlier.Blocks.Values)
        {
            current.Blocks[block.Index] = new FakeDrive.Block { Index = block.Index, BlobId = block.BlobId, EncSignature = block.EncSignature };
        }

        current.ManifestSignature = earlier.ManifestSignature;
        current.EncryptedSize = earlier.EncryptedSize;

        // The Drive page writes nothing of it.
        Assert.Equal(ActivityStatus.Failed, (await DownloadAsync("what came.txt")).Status);
        Assert.Equal(["honest.txt"], Directory.EnumerateFileSystemEntries(downloads).Select(Path.GetFileName));

        // And a computer that syncs the folder does not take it for the file: last year's ledger never appears there
        // under the file's name, and the download is said to have failed.
        var (b, bLocal) = await SecondComputerAsync(code, folder.RemoteFolderId);
        await using var _b = b;
        await B.WaitUntilAsync(
            () => b.GetState().Activity.Any(x => x.Name == "ledger.txt" && x.Direction == TransferDirection.Download && x.Status == ActivityStatus.Failed),
            "the download refused on the second computer");
        Assert.False(File.Exists(Path.Combine(bLocal, "ledger.txt")));
        Assert.DoesNotContain(Directory.EnumerateFiles(bLocal, "*", SearchOption.AllDirectories), f => File.ReadAllText(f).Contains("a year ago", StringComparison.Ordinal));
    }
}
