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

    [Theory]
    [Trait("Attack", "D4")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_earlier_version_put_back_with_its_signed_details_taken_away_is_held_and_the_newer_one_kept_here(bool unreadable)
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
        var earlier = file.Revisions.First(r => r.State == FakeDrive.RevisionState.Obsolete);
        var time = File.GetLastWriteTimeUtc(ledger);

        // The earlier version made current again, with nothing to say which version it is: its signed details (time,
        // size, SHA-1) left out, or replaced by something that does not decrypt. Its blocks and their signature are
        // genuine. Details signed before those seen last would be held (D4); none at all were let through, the
        // download had no SHA-1 to be held against, and last year's ledger replaced this year's.
        Server.ReplayAsNewRevision(file, replay =>
        {
            replay.Blocks.Clear();
            foreach (var block in earlier.Blocks.Values)
            {
                replay.Blocks[block.Index] = new FakeDrive.Block { Index = block.Index, BlobId = block.BlobId, EncSignature = block.EncSignature };
            }

            replay.ManifestSignature = earlier.ManifestSignature;
            replay.EncryptedSize = earlier.EncryptedSize;
            replay.XAttr = unreadable ? "-----BEGIN PGP MESSAGE-----\n\nwcBMA0000000000000AQgAnothingthatdecrypts\n=AAAA\n-----END PGP MESSAGE-----\n" : null;
        });

        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Any(i => i.Id == fileId) == true, "the version without its details held");
        var held = service.GetState().HeldDriveItems!.Single(i => i.Id == fileId);
        Assert.Equal("rolled-back", held.Reason);
        Assert.Contains("are missing or cannot be read, and DA Drive has seen them for this file before", held.Problem, StringComparison.Ordinal);

        // Not one the user can accept: no Proton app makes a version without its details, a restored one included.
        Assert.False(held.CanAccept);
        Assert.Throws<ServiceException>(() => service.AcceptHeldDriveItem(fileId));

        // The newer one here is kept as it is, and is not in the Trash.
        Assert.Equal("the ledger as it is now, with this year's entries", await File.ReadAllTextAsync(ledger, Ct));
        Assert.Equal(time, File.GetLastWriteTimeUtc(ledger));
        Assert.False(Directory.Exists(Path.Combine(Drive.TrashPath, "files")) && Directory.EnumerateFiles(Path.Combine(Drive.TrashPath, "files")).Any());
    }
}

/// <summary>An earlier version made the current one again by the user: restored on the web.</summary>
public sealed class RestoredVersionTests : HostileServerTestsBase
{
    /// <summary>
    /// Restoring a version on the web makes an earlier version the current one, its details signed when it was made: to
    /// DA Drive that is an earlier version put back, as a server can, and it is held. On the user's word that they did it,
    /// it is taken for the current one and synced here, the version it replaces going to the Trash.
    /// </summary>
    [Fact]
    public async Task An_earlier_version_restored_on_the_web_is_held_and_synced_here_once_the_user_says_they_did_it()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;
        const string lastYear = "the ledger as it was a year ago";
        const string thisYear = "the ledger as it is now, with this year's entries";
        var ledger = Path.Combine(local, "Ledger.txt");
        await ProtonDriveHarness.WriteOldAsync(ledger, lastYear);
        await Drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == 1 && service.GetState().Status == OverallStatus.UpToDate, "the first version up");
        var fileId = (await service.ListDriveAsync(remote, Ct)).Single().Id;
        var file = Server.Find(fileId)!;
        await ProtonDriveHarness.WriteOldAsync(ledger, thisYear);
        await Drive.WaitUntilAsync(
            () => file.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft) == 2 && service.GetState().Status == OverallStatus.UpToDate,
            "the second version up");
        var earlier = file.Revisions.First(r => r.State == FakeDrive.RevisionState.Obsolete);

        // Restored on the web: the earlier version, its content and its details as they were, signed when it was made
        // (here three hours before; time apart beyond what clocks may differ by).
        using var addressKey = Drive.Proton.UnlockedAddressKey();
        var content = System.Text.Encoding.UTF8.GetBytes(lastYear);
        var sha1 = Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData(content));
        var details = "{\"Common\":{\"Size\":" + content.Length + ",\"Digests\":{\"SHA1\":\"" + sha1 + "\"}}}";
        Server.ReplayAsNewRevision(file, restored =>
        {
            restored.Blocks.Clear();
            foreach (var block in earlier.Blocks.Values)
            {
                restored.Blocks[block.Index] = new FakeDrive.Block { Index = block.Index, BlobId = block.BlobId, EncSignature = block.EncSignature };
            }

            restored.ManifestSignature = earlier.ManifestSignature;
            restored.EncryptedSize = earlier.EncryptedSize;
            restored.XAttr = ServerCrypto.EncryptToLocked(file.NodeKey, System.Text.Encoding.UTF8.GetBytes(details), addressKey, DateTimeOffset.UtcNow.AddHours(-3));
        });
        var versions = file.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft);

        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Any(i => i.Id == fileId) == true, "the restored version held");
        var held = service.GetState().HeldDriveItems!.Single(i => i.Id == fileId);
        Assert.Equal("rolled-back", held.Reason);
        Assert.True(held.CanAccept);
        Assert.Contains("If you did that yourself (restoring an old version on the web), this is expected", held.Problem, StringComparison.Ordinal);
        Assert.Equal(thisYear, await File.ReadAllTextAsync(ledger, Ct));

        service.AcceptHeldDriveItem(fileId);
        await Drive.WaitUntilAsync(
            async () => service.GetState().HeldDriveItems is not { Count: > 0 } && await File.ReadAllTextAsync(ledger, Ct) == lastYear && service.GetState().Status == OverallStatus.UpToDate,
            "the restored version synced here");

        // Nothing went up over it, and this year's ledger is in the Trash, not lost.
        Assert.Equal(versions, file.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft));
        Assert.Contains(Directory.EnumerateFiles(Path.Combine(Drive.TrashPath, "files")), trashed => File.ReadAllText(trashed) == thisYear);

        // Accepted once: it is not held any more, so there is nothing to accept.
        Assert.Throws<ServiceException>(() => service.AcceptHeldDriveItem(fileId));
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
        Assert.DoesNotContain(FolderContent.Of(bLocal).Values, text => text.Contains("a year ago", StringComparison.Ordinal));

        // It opened with the folder's key: DA Drive made it, and it is not called content DA Drive did not make, which
        // offered "move to the trash", and that would have removed the genuine file on every computer.
        Assert.DoesNotContain("not made by DA Drive", b.GetState().Folders.Single().EncryptionNote ?? string.Empty, StringComparison.Ordinal);
    }
}
