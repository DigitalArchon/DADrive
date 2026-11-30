// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using DADrive.Core.Backend;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// The attacks of the hostile-server plan (docs/hostile-server-plan.md), each named by its row in the plan's test
/// table. The server here is the stand-in Drive, changed the way a malicious or compromised Proton could change it:
/// with what it stores and keys of its own, never with the user's.
/// </summary>
/// <remarks>
/// A test marked <c>Explicit</c> describes what DA Drive must do but does not do yet; it runs only when asked for
/// (<c>--explicit only</c>). The phase that makes it pass removes the mark.
/// </remarks>
public sealed class HostileServerTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private FakeDrive Server => _drive.Proton.Drive;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    [Trait("Attack", "C1")]
    public async Task C1_blocks_put_in_another_order_are_refused()
    {
        await using var backend = await _drive.SignInAsync();
        var (file, _) = await UploadAsync(backend, backend.RootFolderId, "Ledger.bin", blocks: 3);

        // Every block decrypts on its own (they share one key); only the signed list of their hashes says the order.
        SwapFirstTwoBlocks(Server.Find(file)!.Active!);

        await AssertDownloadRefusedAsync(backend, file);
    }

    [Fact]
    [Trait("Attack", "C1")]
    public async Task C1_a_cut_off_last_block_is_refused()
    {
        await using var backend = await _drive.SignInAsync();
        var (file, _) = await UploadAsync(backend, backend.RootFolderId, "Ledger.bin", blocks: 3);

        Server.Find(file)!.Active!.Blocks.Remove(3);

        await AssertDownloadRefusedAsync(backend, file);
    }

    [Fact]
    [Trait("Attack", "C2")]
    public async Task C2_a_file_without_its_manifest_signature_is_refused()
    {
        await using var backend = await _drive.SignInAsync();
        var (file, _) = await UploadAsync(backend, backend.RootFolderId, "Ledger.bin", blocks: 2);

        Server.Find(file)!.Active!.ManifestSignature = null;

        await AssertDownloadRefusedAsync(backend, file);
    }

    [Fact]
    [Trait("Attack", "C1")]
    public async Task C1_a_tampered_file_never_reaches_a_sync_folder()
    {
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var (file, _) = await UploadAsync(service, remote, "Ledger.bin", blocks: 3);
        SwapFirstTwoBlocksAndDropAttributes(Server.Find(file)!.Active!);

        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);

        await _drive.WaitUntilAsync(() => service.GetState().Activity.Any(a => a.Name == "Ledger.bin" && a.Status == ActivityStatus.Failed), "the download to fail");
        Assert.Empty(Files(local));
    }

    [Fact]
    [Trait("Attack", "C1")]
    public async Task C1_a_tampered_new_version_leaves_the_synced_copy_as_it_was()
    {
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var (file, original) = await UploadAsync(service, remote, "Ledger.bin", blocks: 3);

        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        var copy = Path.Combine(local, "Ledger.bin");
        await _drive.WaitUntilAsync(() => File.Exists(copy), "the file synced");
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        // The server offers the same file again as a new version, its blocks in another order.
        Server.ReplayAsNewRevision(Server.Find(file)!, SwapFirstTwoBlocksAndDropAttributes);

        await _drive.WaitUntilAsync(() => service.GetState().Activity.Any(a => a.Name == "Ledger.bin" && a.Status == ActivityStatus.Failed), "the new version to be refused");
        Assert.Equal(original, await File.ReadAllBytesAsync(copy, Ct));
        Assert.Equal([copy], Files(local));
    }

    private static void SwapFirstTwoBlocks(FakeDrive.Revision revision) =>
        (revision.Blocks[1].BlobId, revision.Blocks[2].BlobId) = (revision.Blocks[2].BlobId, revision.Blocks[1].BlobId);

    /// <summary>
    /// Also drops the version's extended attributes. The sync engine checks a download against the SHA-1 in them,
    /// which catches reordered blocks by itself; without them (a server can simply leave them out), only the
    /// manifest check is left.
    /// </summary>
    private static void SwapFirstTwoBlocksAndDropAttributes(FakeDrive.Revision revision)
    {
        SwapFirstTwoBlocks(revision);
        revision.XAttr = null;
    }

    /// <summary>Every file in a folder and below it, the engine's own hidden records included.</summary>
    private static string[] Files(string folder) => Directory.GetFiles(folder, "*", SearchOption.AllDirectories);

    /// <summary>
    /// The download fails, and leaves nothing where the file was to go: no file of that name, no partly written
    /// one, no temporary file.
    /// </summary>
    private async Task AssertDownloadRefusedAsync(IDriveBackend backend, string file)
    {
        var target = Directory.CreateDirectory(_drive.Folder.Combine("downloads")).FullName;
        var error = await Record.ExceptionAsync(() => backend.Browser.DownloadAsync(file, Path.Combine(target, "Ledger.bin"), null, Ct));

        Assert.NotNull(error);
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));
    }

    private async Task<(string Id, byte[] Content)> UploadAsync(IDriveBackend backend, string folderId, string name, int blocks)
    {
        var (source, content) = await SourceAsync(name, blocks);
        await backend.Browser.UploadAsync(source, folderId, null, Ct);

        return (await UploadedAsync(folderId, name, blocks, () => backend.Browser.ListAsync(folderId, Ct)), content);
    }

    private async Task<(string Id, byte[] Content)> UploadAsync(DADriveService service, string folderId, string name, int blocks)
    {
        var (source, content) = await SourceAsync(name, blocks);
        service.StartUpload(source, folderId);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Name == name && t.Status == ActivityStatus.Done), "the upload");

        return (await UploadedAsync(folderId, name, blocks, async () => (await service.ListDriveAsync(folderId, Ct)).Select(i => new DriveItem(i.Id, i.ParentId, i.Name, i.IsFolder, i.Size, i.ModifiedUtc)).ToList()), content);
    }

    private async Task<(string Path, byte[] Content)> SourceAsync(string name, int blocks)
    {
        var content = RandomNumberGenerator.GetBytes(((blocks - 1) * 4 * 1024 * 1024) + 1000);
        var source = Path.Combine(Directory.CreateDirectory(_drive.Folder.Combine("sources")).FullName, name);
        await ProtonDriveHarness.WriteOldAsync(source, content);

        return (source, content);
    }

    private async Task<string> UploadedAsync(string folderId, string name, int blocks, Func<Task<IReadOnlyList<DriveItem>>> list)
    {
        var item = (await list()).Single(i => i.Name == name);
        Assert.Equal(blocks, Server.Find(item.Id)!.Active!.Blocks.Count);
        Assert.Equal(folderId, item.ParentId);

        return item.Id;
    }
}
