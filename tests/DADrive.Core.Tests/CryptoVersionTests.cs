// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Proton's coming encryption (its "crypto V2"), as far as Proton has said what it looks like (its API schema of
/// 2 December 2026): a folder made "hybrid" keeps its keys and gains a V2 one, and holds items of either kind; a V2
/// item's keys are wrapped without OpenPGP, and its signatures are not OpenPGP ones, so this client cannot read it.
/// Seen, syncing stops until DA Drive is updated (<see cref="ProtonChangeTests"/>); if the user says to sync on, what
/// it cannot read it holds: never synced, never taken for a removal, its copy here kept as it was, the rest of the
/// folder syncing on. Before, an item without a passphrase signature stopped its whole page of the change feed.
/// </summary>
public sealed class CryptoVersionTests : HostileServerTestsBase
{
    /// <summary>
    /// The item as a V2 one is, to this client: its name and keys not OpenPGP (wrapped with a key-encryption key, in
    /// base64), and fields it does not know of. Proton has not published the rest, so the fields' names are a guess;
    /// what matters is that nothing of it can be read as before.
    /// </summary>
    private static void AsCryptoV2(FakeDrive.Node node)
    {
        node.Name = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        node.NodeKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
        node.NodePassphrase = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        node.NodePassphraseSignature = null;
        node.Extra = new JsonObject { ["CryptoVersion"] = 2, ["NodeKeyEncryptionKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) };
    }

    /// <summary>Syncing stops at the first sign of the new encryption, and goes on once the user says so.</summary>
    private async Task StoppedThenGoOnAsync(DADriveService service)
    {
        await Drive.WaitUntilAsync(() => service.GetState().ProtonChange is { Kind: "NewEncryption", SyncAnyway: false }, "syncing stopped for the new encryption");
        await Drive.WaitUntilAsync(() => service.GetState().Folders.Single().Status == FolderStatus.Paused, "the folder paused");
        await service.SyncDespiteProtonChangeAsync(Ct);
        await Drive.WaitUntilAsync(() => service.GetState().Folders.Single().Status is not (FolderStatus.Paused or FolderStatus.Starting), "syncing on");
    }

    /// <summary>
    /// Once the folder has caught up (its own status: with an item held, the app's as a whole asks for attention), the
    /// copy here is as it was, content and time.
    /// </summary>
    private async Task KeptAsync(DADriveService service, string copy, byte[] content, DateTime time)
    {
        await Drive.WaitUntilAsync(() => service.GetState().Folders.Single().Status == FolderStatus.UpToDate, "the folder caught up");
        await Task.Delay(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(content, await File.ReadAllBytesAsync(copy, Ct));
        Assert.Equal(time, File.GetLastWriteTimeUtc(copy));
    }

    [Fact]
    public async Task A_file_Proton_moves_to_its_new_encryption_is_held_and_its_copy_here_kept_while_the_rest_syncs_on()
    {
        var (service, local, remote, fileId, content, time) = await SyncedFileAsync("plan.txt");
        var copy = Path.Combine(local, "plan.txt");

        var file = Server.Find(fileId)!;
        AsCryptoV2(file);
        Server.Changed(file, FakeDrive.EventType.UpdateMetadata);
        await StoppedThenGoOnAsync(service);
        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Any(i => i.Id == fileId) == true, "the migrated file held");

        // The folder goes on syncing around it.
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "later.txt"), "written after");
        await Drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "later.txt"), "a later file uploaded");
        await KeptAsync(service, copy, content, time);

        // Read afresh, from the start: still held, and still here as it was.
        await using var again = await RestartAsync(service);
        await Drive.WaitUntilAsync(() => again.GetState().HeldDriveItems?.Any(i => i.Id == fileId) == true, "held after a restart");
        await KeptAsync(again, copy, content, time);
        Assert.Equal(["later.txt", "plan.txt"], Directory.GetFiles(local).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// An item of a kind this client does not know (Proton adding one), or a file without its file properties: held, and
    /// the rest of the folder syncs on. Before, each stopped its page of the change feed, as an item without a passphrase
    /// signature did before patch 0034 (review of 10 December).
    /// </summary>
    [Theory]
    [InlineData("Type", 4)]
    [InlineData("FileProperties", null)]
    public async Task An_item_of_a_kind_not_known_or_a_file_without_its_properties_is_held_while_the_rest_syncs_on(string field, int? value)
    {
        var (service, local, remote, fileId, content, time) = await SyncedFileAsync("plan.txt");
        var copy = Path.Combine(local, "plan.txt");

        var file = Server.Find(fileId)!;
        file.Replaced = new JsonObject { [field] = value };
        Server.Changed(file, FakeDrive.EventType.UpdateMetadata);
        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Any(i => i.Id == fileId) == true, "the file held");

        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "later.txt"), "written after");
        await Drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "later.txt"), "a later file uploaded");
        await KeptAsync(service, copy, content, time);
        await service.DisposeAsync();
    }

    [Fact]
    public async Task A_hybrid_folder_syncs_on_and_a_new_encryption_item_in_it_is_held_not_made_here()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;

        // Made hybrid: its own keys as they were, and a V2 key beside them.
        var folder = Server.Find(remote)!;
        folder.Extra = new JsonObject { ["CryptoVersion"] = 3, ["HybridFolderKey"] = "-----BEGIN PGP MESSAGE-----\n\n" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(96)) + "\n-----END PGP MESSAGE-----\n" };
        Server.Changed(folder, FakeDrive.EventType.UpdateMetadata);

        await StoppedThenGoOnAsync(service);

        // One item of each kind put in it.
        using var key = Drive.Proton.UnlockedAddressKey();
        ServerCrypto.PlantFile(Server, remote, "old kind.txt", Encoding.UTF8.GetBytes("readable as ever"), key, FakeProton.Email);
        var v2 = ServerCrypto.MakeFile(Server, remote, "new kind.txt", Encoding.UTF8.GetBytes("not for this client"), key, FakeProton.Email);
        AsCryptoV2(v2);
        Server.Plant(v2);

        var copy = Path.Combine(local, "old kind.txt");
        await Drive.WaitUntilAsync(async () => File.Exists(copy) && await File.ReadAllTextAsync(copy, Ct) == "readable as ever", "the V1 file synced");
        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Any(i => i.Id == v2.Id) == true, "the V2 file held");
        Assert.Equal(["old kind.txt"], Directory.EnumerateFileSystemEntries(local).Select(Path.GetFileName));

        // On the Drive page too: the folder opens, each item as it is.
        var listed = await service.ListDriveAsync(remote, Ct);
        Assert.Contains(listed, i => i is { Name: "old kind.txt", Held: false });
        Assert.Contains(listed, i => i.Id == v2.Id && i.Held);
    }
}
