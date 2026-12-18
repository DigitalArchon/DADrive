// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DADrive.Core.Backend;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;
using Microsoft.Extensions.DependencyInjection;
using Proton.Cryptography.Pgp;
using Proton.Drive.Sdk.Sync.Client.Cryptography;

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
public abstract class HostileServerTestsBase : IDisposable
{
    private protected ProtonDriveHarness Drive { get; } = new();

    private protected FakeDrive Server => Drive.Proton.Drive;

    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        Drive.Dispose();
        GC.SuppressFinalize(this);
    }

    private protected async Task<(DADriveService Service, string Local, string Remote)> SyncedEmptyFolderAsync()
    {
        var service = await Drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        return (service, local, remote);
    }

    /// <summary>A file uploaded into a synced folder and synced down, with the time its signed attributes gave it here.</summary>
    private protected async Task<(DADriveService Service, string Local, string Remote, string FileId, byte[] Content, DateTime SignedTime)> SyncedFileAsync(string name)
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        var (fileId, content) = await UploadAsync(service, remote, name, blocks: 1);
        var copy = Path.Combine(local, name);
        await Drive.WaitUntilAsync(() => File.Exists(copy), "the file synced");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        return (service, local, remote, fileId, content, File.GetLastWriteTimeUtc(copy));
    }

    /// <summary>Started again, so that what the server changed is read afresh (a running client keeps what it has read).</summary>
    private protected async Task<DADriveService> RestartAsync(DADriveService service)
    {
        await service.DisposeAsync();

        return await Drive.StartServiceAsync(signIn: false);
    }

    /// <summary>Once the service has caught up, the copy here is as it was: content and time.</summary>
    private protected async Task AssertKeptAsync(DADriveService service, string copy, byte[] content, DateTime time)
    {
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date after the restart");
        await Task.Delay(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(content, await File.ReadAllBytesAsync(copy, Ct));
        Assert.Equal(time, File.GetLastWriteTimeUtc(copy));
    }

    private protected static void SwapFirstTwoBlocks(FakeDrive.Revision revision) =>
        (revision.Blocks[1].BlobId, revision.Blocks[2].BlobId) = (revision.Blocks[2].BlobId, revision.Blocks[1].BlobId);

    /// <summary>
    /// Also drops the version's extended attributes. The sync engine checks a download against the SHA-1 in them,
    /// which catches reordered blocks by itself; without them (a server can simply leave them out), only the
    /// manifest check is left.
    /// </summary>
    private protected static void SwapFirstTwoBlocksAndDropAttributes(FakeDrive.Revision revision)
    {
        SwapFirstTwoBlocks(revision);
        revision.XAttr = null;
    }

    /// <summary>Every file in a folder and below it, the engine's own hidden records included.</summary>
    private protected static string[] Files(string folder) => Directory.GetFiles(folder, "*", SearchOption.AllDirectories);

    /// <summary>
    /// The download fails, and leaves nothing where the file was to go: no file of that name, no partly written
    /// one, no temporary file.
    /// </summary>
    private protected async Task AssertDownloadRefusedAsync(IDriveBackend backend, string file)
    {
        var target = Directory.CreateDirectory(Drive.Folder.Combine("downloads")).FullName;
        var error = await Record.ExceptionAsync(() => backend.Browser.DownloadAsync(file, Path.Combine(target, "Ledger.bin"), null, Ct));

        Assert.NotNull(error);
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));
    }

    private protected async Task<(string Id, byte[] Content)> UploadAsync(IDriveBackend backend, string folderId, string name, int blocks)
    {
        var (source, content) = await SourceAsync(name, blocks);
        await backend.Browser.UploadAsync(source, folderId, null, Ct);

        return (await UploadedAsync(folderId, name, blocks, () => backend.Browser.ListAsync(folderId, Ct)), content);
    }

    private protected async Task<(string Id, byte[] Content)> UploadAsync(DADriveService service, string folderId, string name, int blocks)
    {
        var (source, content) = await SourceAsync(name, blocks);
        service.StartUpload(source, folderId);
        await Drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Name == name && t.Status == ActivityStatus.Done), "the upload");

        return (await UploadedAsync(folderId, name, blocks, async () => (await service.ListDriveAsync(folderId, Ct)).Select(i => new DriveItem(i.Id, i.ParentId, i.Name, i.IsFolder, i.Size, i.ModifiedUtc)).ToList()), content);
    }

    private protected async Task<(string Path, byte[] Content)> SourceAsync(string name, int blocks)
    {
        var content = RandomNumberGenerator.GetBytes(((blocks - 1) * 4 * 1024 * 1024) + 1000);
        var source = Path.Combine(Directory.CreateDirectory(Drive.Folder.Combine("sources")).FullName, name);
        await ProtonDriveHarness.WriteOldAsync(source, content);

        return (source, content);
    }

    private protected async Task<string> UploadedAsync(string folderId, string name, int blocks, Func<Task<IReadOnlyList<DriveItem>>> list)
    {
        var item = (await list()).Single(i => i.Name == name);
        Assert.Equal(blocks, Server.Find(item.Id)!.Active!.Blocks.Count);
        Assert.Equal(folderId, item.ParentId);

        return item.Id;
    }
}

/// <summary>A file's content: blocks reordered, cut off or unsigned, encryption without integrity, and what a tampered file leaves on disk.</summary>
public sealed class HostileServerContentTests : HostileServerTestsBase
{
    [Fact]
    [Trait("Attack", "C1")]
    public async Task C1_blocks_put_in_another_order_are_refused()
    {
        await using var backend = await Drive.SignInAsync();
        var (file, _) = await UploadAsync(backend, backend.RootFolderId, "Ledger.bin", blocks: 3);

        // Every block decrypts on its own (they share one key); only the signed list of their hashes says the order.
        SwapFirstTwoBlocks(Server.Find(file)!.Active!);

        await AssertDownloadRefusedAsync(backend, file);
    }

    [Fact]
    [Trait("Attack", "C1")]
    public async Task C1_a_cut_off_last_block_is_refused()
    {
        await using var backend = await Drive.SignInAsync();
        var (file, _) = await UploadAsync(backend, backend.RootFolderId, "Ledger.bin", blocks: 3);

        Server.Find(file)!.Active!.Blocks.Remove(3);

        await AssertDownloadRefusedAsync(backend, file);
    }

    [Fact]
    [Trait("Attack", "C2")]
    public async Task C2_a_file_without_its_manifest_signature_is_refused()
    {
        await using var backend = await Drive.SignInAsync();
        var (file, _) = await UploadAsync(backend, backend.RootFolderId, "Ledger.bin", blocks: 2);

        Server.Find(file)!.Active!.ManifestSignature = null;

        await AssertDownloadRefusedAsync(backend, file);
    }

    /// <summary>
    /// A server cannot put such a block in a file unseen (the signed manifest lists each block's hash), so this checks
    /// the decryption itself, as the SDK does it for blocks and Proton's sync code for names and passphrases: the same
    /// data, encrypted the same way by hand, is read with the integrity check and refused without it.
    /// </summary>
    [Fact]
    [Trait("Attack", "C4")]
    public void C4_a_block_or_message_as_a_legacy_packet_without_integrity_protection_is_refused()
    {
        using var contentKey = PgpSessionKey.Generate();
        using var nodeKey = ServerCrypto.NewKey(FakeProton.Email);
        var data = RandomNumberGenerator.GetBytes(5000);
        var withCheck = LegacyPackets.WithIntegrityCheck(contentKey, data);
        var withoutCheck = LegacyPackets.WithoutIntegrityCheck(contentKey, data);

        Assert.Equal(data, DecryptBlock(contentKey, withCheck));
        Assert.ThrowsAny<Exception>(() => DecryptBlock(contentKey, withoutCheck));

        Assert.Equal(data, DecryptMessage(nodeKey, LegacyPackets.Message(contentKey, nodeKey, withCheck)));
        Assert.ThrowsAny<Exception>(() => DecryptMessage(nodeKey, LegacyPackets.Message(contentKey, nodeKey, withoutCheck)));

        static byte[] DecryptBlock(PgpSessionKey key, byte[] block)
        {
            using var decrypting = key.OpenDecryptingStream(new MemoryStream(block));
            using var output = new MemoryStream();
            decrypting.CopyTo(output);

            return output.ToArray();
        }

        static byte[] DecryptMessage(PgpPrivateKey key, byte[] message)
        {
            using var decrypting = new PgpPrivateKeyRing([key]).OpenDecryptingStream(new MemoryStream(message));
            using var output = new MemoryStream();
            decrypting.CopyTo(output);

            return output.ToArray();
        }
    }

    [Fact]
    [Trait("Attack", "C1")]
    public async Task C1_a_tampered_file_never_reaches_a_sync_folder()
    {
        await using var service = await Drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var (file, _) = await UploadAsync(service, remote, "Ledger.bin", blocks: 3);
        SwapFirstTwoBlocksAndDropAttributes(Server.Find(file)!.Active!);

        // Synced by a computer that has not seen the file before: one that has seen its signed details holds it for
        // their being gone, before any download (see HostileServerVersionTests), and the check of the blocks would
        // not be what is tested here.
        using var other = new ProtonDriveHarness(Drive.Proton);
        await using var fresh = await other.StartServiceAsync();
        var local = Directory.CreateDirectory(other.Folder.Combine("Sync here")).FullName;
        await fresh.AddFolderAsync(local, remote, "Sync", Ct);

        await other.WaitUntilAsync(() => fresh.GetState().Activity.Any(a => a.Name == "Ledger.bin" && a.Status == ActivityStatus.Failed), "the download to fail");
        Assert.Empty(Files(local));
    }

    [Fact]
    [Trait("Attack", "C1")]
    public async Task C1_a_tampered_new_version_leaves_the_synced_copy_as_it_was()
    {
        await using var service = await Drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var (file, original) = await UploadAsync(service, remote, "Ledger.bin", blocks: 3);

        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        var copy = Path.Combine(local, "Ledger.bin");
        await Drive.WaitUntilAsync(() => File.Exists(copy), "the file synced");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        // The server offers the same file again as a new version, its blocks in another order. Its signed details
        // are kept, so that it is the download that has to refuse it: a version without them is held before any
        // download, on a computer that has seen them (see HostileServerVersionTests).
        Server.ReplayAsNewRevision(Server.Find(file)!, SwapFirstTwoBlocks);

        await Drive.WaitUntilAsync(() => service.GetState().Activity.Any(a => a.Name == "Ledger.bin" && a.Status == ActivityStatus.Failed), "the new version to be refused");
        Assert.Equal(original, await File.ReadAllBytesAsync(copy, Ct));
        Assert.Equal([copy], Files(local));
    }

    [Fact]
    [Trait("Attack", "F1")]
    public async Task F1_the_same_file_uploaded_twice_gives_different_ciphertext_and_block_hashes()
    {
        await using var service = await Drive.StartServiceAsync();
        var folder = await service.CreateDriveFolderAsync(service.DriveRoot(), "Twice", Ct);
        var source = Path.Combine(Directory.CreateDirectory(Drive.Folder.Combine("sources")).FullName, "same.bin");
        await ProtonDriveHarness.WriteOldAsync(source, RandomNumberGenerator.GetBytes(100_000));

        // The same content under two names: nothing on the server may show that they are the same.
        var copy = Path.Combine(Drive.Folder.Path, "same copy.bin");
        File.Copy(source, copy);
        service.StartUpload(source, folder);
        service.StartUpload(copy, folder);
        await Drive.WaitUntilAsync(() => service.GetState().Transfers.Count(t => t.Status == ActivityStatus.Done) == 2, "both uploaded");

        var blocks = Server.ChildrenOf(folder).Select(f => f.Active!.Blocks[1].BlobId).ToList();
        Assert.Equal(2, blocks.Count);
        Assert.NotEqual(SHA256.HashData(Server.Blob(blocks[0])), SHA256.HashData(Server.Blob(blocks[1])));
        Assert.False(Server.Blob(blocks[0]).AsSpan(0, 64).SequenceEqual(Server.Blob(blocks[1]).AsSpan(0, 64)));
    }
}

/// <summary>Keys the server swaps, adds or lists: address keys, folder and content keys, and the share at the root.</summary>
public sealed class HostileServerKeyTests : HostileServerTestsBase
{
    [Fact]
    [Trait("Attack", "A4")]
    public async Task A4_a_key_the_server_made_and_marked_primary_never_receives_the_shares_key()
    {
        // The server lists a key of its own for the address, ahead of the real one and marked primary, with its
        // passphrase encrypted to the user's public key (anyone can do that) but signed by the server.
        using var serverKey = ServerCrypto.NewKey(FakeProton.Email);
        var passphrase = Encoding.UTF8.GetBytes("chosen by the server");
        Drive.Proton.ExtraAddressKeys.Add(new JsonObject
        {
            ["ID"] = "server-key",
            ["Version"] = 3,
            ["Primary"] = 1,
            ["Active"] = 1,
            ["Flags"] = 3,
            ["PrivateKey"] = ServerCrypto.Locked(serverKey, "chosen by the server"),
            ["Token"] = ServerCrypto.EncryptTo(ServerCrypto.PublicKey(Drive.Proton.UserPublicKey), passphrase),
            ["Signature"] = ServerCrypto.SignDetached(serverKey, passphrase),
        });

        // A new account: the client makes its volume now, and the share's passphrase is encrypted to the address's
        // primary key.
        await using var backend = await Drive.SignInAsync();

        var share = Server.Share!;
        Assert.NotEqual("server-key", share.AddressKeyId);
        Assert.ThrowsAny<Exception>(() => ServerCrypto.Decrypt(serverKey, share.Passphrase));
    }

    [Fact]
    [Trait("Attack", "A4b")]
    public async Task A4b_an_address_key_whose_token_does_not_decrypt_is_ignored_not_fatal()
    {
        // Today that stops every address from loading: a server could lock the user out of every sign-in this way.
        using var serverKey = ServerCrypto.NewKey(FakeProton.Email);
        var passphrase = Encoding.UTF8.GetBytes("for nobody");
        Drive.Proton.ExtraAddressKeys.Add(new JsonObject
        {
            ["ID"] = "server-key",
            ["Version"] = 3,
            ["Primary"] = 0,
            ["Active"] = 1,
            ["Flags"] = 3,
            ["PrivateKey"] = ServerCrypto.Locked(serverKey, "for nobody"),
            ["Token"] = ServerCrypto.EncryptTo(serverKey.ToPublic(), passphrase),
            ["Signature"] = ServerCrypto.SignDetached(serverKey, passphrase),
        });

        await using var backend = await Drive.SignInAsync();

        Assert.NotEqual("server-key", Server.Share!.AddressKeyId);
    }

    [Fact]
    [Trait("Attack", "A5")]
    [Trait("Attack", "C3")]
    public async Task C3_a_manifest_signed_by_a_key_the_server_listed_for_your_address_is_refused()
    {
        // A key of the server's listed for the address. It does not unlock (the user never had it), but its public
        // half was trusted to check the user's signatures.
        using var serverKey = ServerCrypto.NewKey(FakeProton.Email);
        Drive.Proton.ExtraAddressKeys.Add(new JsonObject
        {
            ["ID"] = "server-key",
            ["Version"] = 3,
            ["Primary"] = 0,
            ["Active"] = 1,
            ["Flags"] = 3,
            ["PrivateKey"] = ServerCrypto.Locked(serverKey, "unknown to the user"),
        });

        await using var backend = await Drive.SignInAsync();
        var (file, _) = await UploadAsync(backend, backend.RootFolderId, "Ledger.bin", blocks: 3);

        var revision = Server.Find(file)!.Active!;
        SwapFirstTwoBlocks(revision);
        revision.ManifestSignature = ServerCrypto.SignDetached(serverKey, ServerCrypto.Manifest(Server, revision));

        await AssertDownloadRefusedAsync(backend, file);
    }

    [Fact]
    [Trait("Attack", "A5b")]
    [Trait("Attack", "C3")]
    public async Task C3_your_address_in_other_capitals_does_not_reach_the_servers_key_directory()
    {
        using var serverKey = ServerCrypto.NewKey(FakeProton.Email);
        var spelling = FakeProton.Email.ToUpperInvariant();
        Drive.Proton.KeysDirectory = email => email == spelling ? ServerCrypto.ArmoredPublicKey(serverKey) : null;

        await using var backend = await Drive.SignInAsync();
        var (file, _) = await UploadAsync(backend, backend.RootFolderId, "Ledger.bin", blocks: 3);

        var revision = Server.Find(file)!.Active!;
        SwapFirstTwoBlocks(revision);
        revision.SignatureEmail = spelling;
        revision.ManifestSignature = ServerCrypto.SignDetached(serverKey, ServerCrypto.Manifest(Server, revision));

        await AssertDownloadRefusedAsync(backend, file);
    }

    [Fact]
    [Trait("Attack", "A5")]
    public async Task Nobody_elses_keys_are_taken_from_the_servers_key_directory()
    {
        // Until DA Drive pins people's keys itself, a key the server hands out for someone else is not trusted.
        using var serverKey = ServerCrypto.NewKey("someone@proton.invalid");
        Drive.Proton.KeysDirectory = _ => ServerCrypto.ArmoredPublicKey(serverKey);
        await using var backend = await Drive.SignInAsync();
        var keys = ((ProtonDriveBackend)backend).Api.Services.GetRequiredService<IAddressKeyProvider>();

        Assert.Empty(await keys.GetPublicKeysForEmailAddressAsync("someone@proton.invalid", Ct));
        Assert.DoesNotContain(Drive.Proton.Requests, r => r.Uri.AbsolutePath == "/core/v4/keys/all");

        // The user's own address, however spelled, gets the user's own keys.
        Assert.NotEmpty(await keys.GetPublicKeysForEmailAddressAsync(FakeProton.Email.ToUpperInvariant(), Ct));
    }

    [Fact]
    [Trait("Attack", "K1")]
    public async Task K1_signatures_by_a_key_marked_compromised_are_not_trusted()
    {
        // The Drive is made and signed with the address's key.
        await using (await Drive.StartServiceAsync())
        {
        }

        // Later the key is marked compromised (as Proton lets you mark a key someone may have stolen): whoever has it could
        // sign as you, so nothing signed by it counts any more, here "My files" itself.
        Drive.Proton.AddressKeyFlags = 2;
        await using var service = await Drive.StartServiceAsync(signIn: false);
        service.StartDriveCheck();
        await Drive.WaitUntilAsync(() => service.GetState().DriveCheck is { Running: false }, "the check stopped");

        Assert.StartsWith("Stopped: \"My files\" could not be read or verified", service.GetState().DriveCheck!.Problem, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Attack", "K2")]
    public async Task K2_nothing_new_is_encrypted_to_a_key_marked_obsolete()
    {
        // The address's first key, marked primary, is obsolete; a second key of the user's own is not.
        Drive.Proton.AddressKeyFlags = 1;
        Drive.Proton.AddOwnAddressKey("address-key-2", flags: 3, primary: false);

        // A new account: the client makes its volume, and the share's key is encrypted to the address's primary key.
        await using var backend = await Drive.SignInAsync();

        Assert.Equal("address-key-2", Server.Share!.AddressKeyId);
    }

    [Fact]
    [Trait("Attack", "A2")]
    public async Task A2_a_folder_whose_key_the_server_replaced_gets_nothing_encrypted_to_that_key()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;
        var docsId = await service.CreateDriveFolderAsync(remote, "Docs", Ct);
        await Drive.WaitUntilAsync(() => Directory.Exists(Path.Combine(local, "Docs")), "the folder synced");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        using var serverKey = ServerCrypto.NewKey(FakeProton.Email);
        var docs = Server.Find(docsId)!;
        using var replaced = ServerCrypto.ReplaceFolderKey(Server, docs, serverKey);
        Server.Changed(docs, FakeDrive.EventType.UpdateMetadata);

        await Task.Delay(TimeSpan.FromSeconds(4), Ct);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "Docs", "letter.txt"), "for my eyes only");
        await Task.Delay(TimeSpan.FromSeconds(10), Ct);

        // Nothing the server can read: no item in the folder whose key's passphrase opens with the server's key.
        Assert.DoesNotContain(Server.Nodes.Where(n => n.ParentId == docsId), n => ServerCrypto.CanDecrypt(replaced, n.NodePassphrase));
        Assert.True(File.Exists(Path.Combine(local, "Docs", "letter.txt")));
        Assert.Equal(docsId, Assert.Single(service.GetState().HeldDriveItems!).Id);
    }

    [Fact]
    [Trait("Attack", "A2")]
    public async Task A2_a_folder_shown_to_the_sdk_with_another_key_gets_nothing_encrypted_to_that_key()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;
        var docsId = await service.CreateDriveFolderAsync(remote, "Docs", Ct);
        await Drive.WaitUntilAsync(() => Directory.Exists(Path.Combine(local, "Docs")), "the folder synced");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        // The item reads (which the engine checks first) see the folder as it is; only the SDK, which does the upload, is
        // shown a key of the server's.
        using var serverKey = ServerCrypto.NewKey(FakeProton.Email);
        var shown = default(PgpPrivateKey);
        Server.ShowSdkOtherwise(Server.Find(docsId)!, copy => shown = ServerCrypto.ReplaceFolderKey(Server, copy, serverKey));
        using var shownKey = shown;

        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "Docs", "letter.txt"), "for my eyes only");

        // Waited for: the upload refused, which is what a try to send it ends in (ten seconds were not always enough for
        // the try on a loaded machine: the full run of 18 December).
        await Drive.WaitUntilAsync(
            () => Drive.Log.Lines.Any(line => line.Contains($"{docsId} could not be verified: its key is not signed", StringComparison.Ordinal)),
            "the upload refused");
        Assert.DoesNotContain(Server.Nodes.Where(n => n.ParentId == docsId), n => ServerCrypto.CanDecrypt(shownKey, n.NodePassphrase));
        Assert.True(File.Exists(Path.Combine(local, "Docs", "letter.txt")));
    }

    [Fact]
    [Trait("Attack", "A3")]
    public async Task A3_a_file_shown_to_the_sdk_with_another_content_key_gets_no_new_version()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        var (fileId, _) = await UploadAsync(service, remote, "Report.odt", blocks: 1);
        var copy = Path.Combine(local, "Report.odt");
        await Drive.WaitUntilAsync(() => File.Exists(copy), "the file synced");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        // Started again, so the SDK has not seen the file yet (it keeps what it uploaded in its cache).
        await service.DisposeAsync();
        var file = Server.Find(fileId)!;
        using var serverKey = ServerCrypto.NewKey(FakeProton.Email);
        Server.ShowSdkOtherwise(file, shown => ServerCrypto.ReplaceContentKey(shown, serverKey));

        await using var restarted = await Drive.StartServiceAsync(signIn: false);
        await Drive.WaitUntilAsync(() => restarted.GetState().Status == OverallStatus.UpToDate, "up to date after the restart");
        await File.WriteAllTextAsync(copy, "edited here", Ct);

        // Waited for: the upload refused, which is what a try to send it ends in.
        await Drive.WaitUntilAsync(
            () => Drive.Log.Lines.Any(line => line.Contains($"{fileId} could not be verified: its content key is not signed", StringComparison.Ordinal)),
            "the new version refused");
        Assert.Single(file.Revisions);
        Assert.Equal("edited here", await File.ReadAllTextAsync(copy, Ct));
    }

    [Fact]
    [Trait("Attack", "A1")]
    public async Task A1_a_share_of_the_servers_making_at_the_root_of_the_sdks_keys_is_refused()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;
        var docsId = await service.CreateDriveFolderAsync(remote, "Docs", Ct);
        await Drive.WaitUntilAsync(() => Directory.Exists(Path.Combine(local, "Docs")), "the folder synced");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        // The SDK is shown a share of the server's making at the root, and the path down to Docs made anew below it as
        // anonymous uploads. Each item then checks out against the key above it, and every one of those keys is the
        // server's: only the share's own signature can give it away.
        using var serverKey = ServerCrypto.NewKey(FakeProton.Email);
        Server.OtherShares["share-2"] = ServerCrypto.MakeShare(Server, Drive.Proton.AddressPublicKey, serverKey, FakeProton.Email, out var shareKey);
        PgpPrivateKey rootKey = default, syncKey = default, docsKey = default;
        Server.ShowSdkOtherwise(Server.Find(Server.RootId!)!, root =>
        {
            root.SharedAs = "share-2";
            rootKey = ServerCrypto.ReKeyAnonymously(root, shareKey, "root");
        });
        Server.ShowSdkOtherwise(Server.Find(remote)!, sync => syncKey = ServerCrypto.ReKeyAnonymously(sync, rootKey, "Sync"));
        Server.ShowSdkOtherwise(Server.Find(docsId)!, docs => docsKey = ServerCrypto.ReKeyAnonymously(docs, syncKey, "Docs"));

        try
        {
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "Docs", "letter.txt"), "for my eyes only");
            // The upload's own outcome: the engine's creating the file failed on the share. (That the share could not
            // be verified, alone, can be said by any look at it, before the upload was even tried.)
            await Drive.WaitUntilAsync(
                () => Drive.Log.Lines.Any(line => line.Contains("Executing Create File", StringComparison.Ordinal) && line.Contains("The share share-2 could not be verified", StringComparison.Ordinal)),
                "the upload refused");

            Assert.DoesNotContain(Server.Nodes.Where(n => n.ParentId == docsId), n => ServerCrypto.CanDecrypt(docsKey, n.NodePassphrase));
            Assert.True(File.Exists(Path.Combine(local, "Docs", "letter.txt")));

            // Refused for the right reason: everything below the share checked out, the share did not.
            Assert.Contains(Drive.Log.Lines, line => line.Contains("The share share-2 could not be verified", StringComparison.Ordinal));
        }
        finally
        {
            foreach (var key in (PgpPrivateKey[])[shareKey, rootKey, syncKey, docsKey])
            {
                key.Dispose();
            }
        }
    }
}

/// <summary>Names, sizes, times, checksums and versions the server changes or puts back, and the words it sends.</summary>
public sealed class HostileServerMetadataTests : HostileServerTestsBase
{
    [Fact]
    [Trait("Attack", "E1")]
    public async Task E1_a_file_the_server_calls_a_proton_doc_keeps_its_name_here()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        var (fileId, content) = await UploadAsync(service, remote, "Report.pdf", blocks: 1);
        var copy = Path.Combine(local, "Report.pdf");
        await Drive.WaitUntilAsync(() => File.Exists(copy), "the file synced");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        await service.DisposeAsync();

        // The media type is the server's, unsigned; Proton's client added ".protondoc" to the local name for it. (Seen
        // after a restart: a running client keeps the items it has read.)
        var file = Server.Find(fileId)!;
        file.MediaType = "application/vnd.proton.doc";
        Server.Changed(file, FakeDrive.EventType.UpdateMetadata);

        await using var restarted = await Drive.StartServiceAsync(signIn: false);
        Assert.Equal("Report.pdf", Assert.Single(await restarted.ListDriveAsync(remote, Ct)).Name);
        await Drive.WaitUntilAsync(() => restarted.GetState().Status == OverallStatus.UpToDate, "up to date after the restart");
        await Task.Delay(TimeSpan.FromSeconds(5), Ct);

        Assert.Equal(["Report.pdf"], Directory.GetFiles(local).Select(f => Path.GetFileName(f)));
        Assert.Equal(content, await File.ReadAllBytesAsync(copy, Ct));
    }

    [Fact]
    [Trait("Attack", "E2")]
    public async Task E2_the_signed_size_and_time_are_used_whatever_the_server_says()
    {
        var (service, local, remote, fileId, content, signedTime) = await SyncedFileAsync("Report.pdf");

        // The size and time the server keeps beside a file are its own, unsigned.
        var file = Server.Find(fileId)!;
        file.ModifyTime = DateTimeOffset.UtcNow.AddDays(3).ToUnixTimeSeconds();
        file.Active!.EncryptedSize = 12;
        Server.Changed(file, FakeDrive.EventType.UpdateMetadata);

        await using var restarted = await RestartAsync(service);
        var item = Assert.Single(await restarted.ListDriveAsync(remote, Ct));
        Assert.Equal(content.Length, item.Size);
        Assert.Equal(signedTime, item.ModifiedUtc);

        await AssertKeptAsync(restarted, Path.Combine(local, "Report.pdf"), content, signedTime);
    }

    /// <summary>
    /// Without the signed attributes, the size and time are unknown: shown as such, and used for nothing. On a
    /// computer that has seen them for the file, their being gone holds the file: nothing else says which version it is.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Attack", "E3")]
    public async Task E3_without_signed_attributes_size_and_time_are_unknown_and_the_copy_here_is_kept(bool corrupted)
    {
        var (service, local, remote, fileId, content, signedTime) = await SyncedFileAsync("Report.pdf");

        // Left out, or a message the client cannot open (encrypted to a key of the server's).
        var file = Server.Find(fileId)!;
        using var serverKey = ServerCrypto.NewKey(FakeProton.Email);
        file.Active!.XAttr = corrupted ? ServerCrypto.EncryptTo(serverKey.ToPublic(), Encoding.UTF8.GetBytes("""{"Common":{"Size":12}}""")) : null;
        file.ModifyTime = DateTimeOffset.UtcNow.AddDays(3).ToUnixTimeSeconds();
        file.Active.EncryptedSize = 12;
        Server.Changed(file, FakeDrive.EventType.UpdateMetadata);

        // A computer that has never seen the file: neither size nor time is shown (the server's own are not taken).
        using (var other = new ProtonDriveHarness(Drive.Proton))
        {
            await using var fresh = await other.StartServiceAsync();
            var item = Assert.Single(await fresh.ListDriveAsync(remote, Ct));
            Assert.Equal(("Report.pdf", false), (item.Name, item.Held));
            Assert.Null(item.Size);
            Assert.Null(item.ModifiedUtc);
        }

        // The computer that synced it has seen its signed details: the file is held, and the copy here is kept as it is.
        await using var restarted = await RestartAsync(service);
        await Drive.WaitUntilAsync(() => restarted.GetState().HeldDriveItems?.Any(i => i.Id == fileId) == true, "the file held for its details being gone");
        Assert.Equal("rolled-back", restarted.GetState().HeldDriveItems!.Single(i => i.Id == fileId).Reason);
        Assert.True(Assert.Single(await restarted.ListDriveAsync(remote, Ct)).Held);
        var copy = Path.Combine(local, "Report.pdf");
        Assert.Equal(content, await File.ReadAllBytesAsync(copy, Ct));
        Assert.Equal(signedTime, File.GetLastWriteTimeUtc(copy));
        Assert.Equal(["Report.pdf"], Directory.GetFiles(local).Select(f => Path.GetFileName(f)));
    }

    [Fact]
    [Trait("Attack", "E5")]
    public async Task E5_a_download_whose_sha1_differs_from_its_signed_one_is_refused_whatever_the_server_flags()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;
        var (fileId, _) = await UploadAsync(service, remote, "Ledger.ods", blocks: 1);
        var copy = Path.Combine(local, "Ledger.ods");
        await Drive.WaitUntilAsync(() => File.Exists(copy), "the file synced");

        // Edited once the engine is done with the download: an edit while it is still finishing is a conflict, and goes
        // up as a copy rather than as a new version.
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        await ProtonDriveHarness.WriteOldAsync(copy, "a newer ledger");
        var file = Server.Find(fileId)!;
        try
        {
            await Drive.WaitUntilAsync(() => file.Revisions.Count == 2 && service.GetState().Status == OverallStatus.UpToDate, "the edit uploaded");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var state = service.GetState();
            Assert.Fail($"The edit did not go up: {file.Revisions.Count} versions, status {state.Status}, {state.HeldDriveItemCount} held, problem {state.Problem}; "
                + "local files: " + string.Join(", ", Directory.GetFiles(local).Select(Path.GetFileName)) + "; activity: "
                + string.Join(" | ", state.Activity.Take(8).Select(a => $"{a.Name} {a.Direction} {a.Status} {a.Error}")));
        }

        var time = File.GetLastWriteTimeUtc(copy);

        // The current content offered again with the first version's signed details (its SHA-1, size and time), and the
        // server's "checksum verified" flag off. The block list and both signatures check out; only the SHA-1 differs.
        var first = file.Revisions[0];
        Server.ReplayAsNewRevision(file, replay =>
        {
            replay.XAttr = first.XAttr;
            replay.ChecksumVerified = false;
        });
        await Task.Delay(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal("a newer ledger", await File.ReadAllTextAsync(copy, Ct));
        Assert.Equal(time, File.GetLastWriteTimeUtc(copy));
    }

    [Fact]
    [Trait("Attack", "D4")]
    public async Task D4_an_earlier_version_put_back_as_the_current_one_is_held_and_the_newer_one_kept_here()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;
        var (fileId, content) = await UploadAsync(service, remote, "Ledger.ods", blocks: 1);
        var copy = Path.Combine(local, "Ledger.ods");
        await Drive.WaitUntilAsync(() => File.Exists(copy), "the file synced");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        var file = Server.Find(fileId)!;

        // An earlier version made current again, as the server can: its details genuinely signed by the user, hours ago.
        using var addressKey = Drive.Proton.UnlockedAddressKey();
        Server.ReplayAsNewRevision(file, earlier => earlier.XAttr = ServerCrypto.EncryptToLocked(
            file.NodeKey,
            Encoding.UTF8.GetBytes("""{"Common":{"Size":1000}}"""),
            addressKey,
            DateTimeOffset.UtcNow.AddHours(-3)));

        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Any(i => i.Id == fileId) == true, "the earlier version held");
        var held = service.GetState().HeldDriveItems!.Single(i => i.Id == fileId);
        Assert.Equal("rolled-back", held.Reason);
        Assert.Contains("earlier version", held.Problem, StringComparison.Ordinal);

        // The newer one here is kept, and nothing went up over the Drive's.
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        Assert.Equal(content, await File.ReadAllBytesAsync(copy, Ct));
    }

    [Fact]
    [Trait("Attack", "D2")]
    public async Task An_earlier_name_put_back_is_held_and_the_newer_one_kept_here()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;
        var (fileId, _) = await UploadAsync(service, remote, "Q1.ods", blocks: 1);
        await Drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "Q1.ods")), "the file synced");
        var file = Server.Find(fileId)!;
        var folder = Server.Find(remote)!;
        using var addressKey = Drive.Proton.UnlockedAddressKey();

        // Renamed elsewhere, as another of the user's devices does: a new name, signed now.
        file.Name = ServerCrypto.EncryptToLocked(folder.NodeKey, Encoding.UTF8.GetBytes("Q1 final.ods"), addressKey);
        Server.Changed(file, FakeDrive.EventType.UpdateMetadata);
        await Drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "Q1 final.ods")), "the rename synced");

        // Then the name before put back, as the server can: genuinely signed by the user, hours earlier.
        file.Name = ServerCrypto.EncryptToLocked(folder.NodeKey, Encoding.UTF8.GetBytes("Q1.ods"), addressKey, DateTimeOffset.UtcNow.AddHours(-3));
        Server.Changed(file, FakeDrive.EventType.UpdateMetadata);

        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Any(i => i.Id == fileId) == true, "the earlier name held");
        var held = service.GetState().HeldDriveItems!.Single(i => i.Id == fileId);
        Assert.Contains("earlier name", held.Problem, StringComparison.Ordinal);

        // Not one the user can accept: a rename back to an earlier name signs it anew; only a server puts one back.
        Assert.False(held.CanAccept);
        Assert.Throws<ServiceException>(() => service.AcceptHeldDriveItem(fileId));
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        Assert.True(File.Exists(Path.Combine(local, "Q1 final.ods")));
        Assert.False(File.Exists(Path.Combine(local, "Q1.ods")));
    }

    [Fact]
    [Trait("Attack", "D2")]
    public async Task An_earlier_name_put_back_after_the_server_ended_the_session_is_held_once_signed_in_again()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;
        var (fileId, _) = await UploadAsync(service, remote, "Q1.ods", blocks: 1);
        await Drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "Q1.ods")), "the file synced");
        var file = Server.Find(fileId)!;
        var folder = Server.Find(remote)!;
        using var addressKey = Drive.Proton.UnlockedAddressKey();

        file.Name = ServerCrypto.EncryptToLocked(folder.NodeKey, Encoding.UTF8.GetBytes("Q1 final.ods"), addressKey);
        Server.Changed(file, FakeDrive.EventType.UpdateMetadata);
        await Drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "Q1 final.ods")), "the rename synced");

        // The server ends the session (refusing a request is enough), so the user has to sign in again...
        Drive.Proton.SessionRevoked = true;
        await Drive.WaitUntilAsync(() => !service.GetState().Account.SignedIn, "the session ended");
        Drive.Proton.SessionRevoked = false;

        // ...and then offers the name before, genuinely signed by the user, hours earlier.
        file.Name = ServerCrypto.EncryptToLocked(folder.NodeKey, Encoding.UTF8.GetBytes("Q1.ods"), addressKey, DateTimeOffset.UtcNow.AddHours(-3));
        Server.Changed(file, FakeDrive.EventType.UpdateMetadata);
        await service.BeginSignInAsync();
        await Drive.WaitUntilAsync(() => service.GetState().Account.SignInUrl is not null, "the sign-in link");
        Drive.Proton.SignInInBrowser(service.GetState().Account.SignInUrl!);
        await Drive.WaitUntilAsync(() => service.GetState().Account.SignedIn, "signed in again");

        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Any(i => i.Id == fileId) == true, "the earlier name held");
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        Assert.True(File.Exists(Path.Combine(local, "Q1 final.ods")));
        Assert.False(File.Exists(Path.Combine(local, "Q1.ods")));
    }

    [Fact]
    [Trait("Attack", "D2")]
    public async Task An_earlier_name_put_back_is_held_when_the_next_sign_in_starts_the_very_moment_the_session_ends()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;
        var (fileId, _) = await UploadAsync(service, remote, "Q1.ods", blocks: 1);
        await Drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "Q1.ods")), "the file synced");
        var file = Server.Find(fileId)!;
        var folder = Server.Find(remote)!;
        using var addressKey = Drive.Proton.UnlockedAddressKey();

        file.Name = ServerCrypto.EncryptToLocked(folder.NodeKey, Encoding.UTF8.GetBytes("Q1 final.ods"), addressKey);
        Server.Changed(file, FakeDrive.EventType.UpdateMetadata);
        await Drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "Q1 final.ods")), "the rename synced");

        // The earlier name is ready on the server, genuinely signed, hours older; then it ends the session.
        var earlier = ServerCrypto.EncryptToLocked(folder.NodeKey, Encoding.UTF8.GetBytes("Q1.ods"), addressKey, DateTimeOffset.UtcNow.AddHours(-3));
        Drive.Proton.SessionRevoked = true;

        // The next sign-in starts the instant DA Drive shows the session as ended: while the ended session is still
        // being closed here, and what it had seen signed is on its way to being saved. The sign-in must not start
        // from the record as it was before that.
        var waited = System.Diagnostics.Stopwatch.GetTimestamp();
        while (service.GetState().Account.SignedIn)
        {
            Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(waited) < TimeSpan.FromSeconds(60), "the session did not end");
            Thread.SpinWait(50);
        }

        Drive.Proton.SessionRevoked = false;
        await service.BeginSignInAsync();
        file.Name = earlier;
        Server.Changed(file, FakeDrive.EventType.UpdateMetadata);
        await Drive.WaitUntilAsync(() => service.GetState().Account.SignInUrl is not null, "the sign-in link");
        Drive.Proton.SignInInBrowser(service.GetState().Account.SignInUrl!);
        await Drive.WaitUntilAsync(() => service.GetState().Account.SignedIn, "signed in again");

        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Any(i => i.Id == fileId) == true, "the earlier name held");
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        Assert.True(File.Exists(Path.Combine(local, "Q1 final.ods")));
        Assert.False(File.Exists(Path.Combine(local, "Q1.ods")));
    }

    [Fact]
    [Trait("Attack", "D1")]
    public async Task D1_two_names_swapped_are_held_on_the_item_given_the_older_name()
    {
        await using var service = await Drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot(), "Sync", Ct);
        var folder = Server.Find(remote)!;
        using var addressKey = Drive.Proton.UnlockedAddressKey();

        // A file named long ago on another device, before DA Drive ever read it.
        await using var device = await Drive.SignInAsync();
        var (oldId, _) = await UploadAsync(device, remote, "old.txt", blocks: 1);
        var oldFile = Server.Find(oldId)!;
        oldFile.Name = ServerCrypto.EncryptToLocked(folder.NodeKey, Encoding.UTF8.GetBytes("old.txt"), addressKey, DateTimeOffset.UtcNow.AddHours(-3));

        // Synced here, with a file named just now beside it.
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        var (newId, _) = await UploadAsync(service, remote, "new.txt", blocks: 1);
        var newFile = Server.Find(newId)!;
        await Drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "old.txt")) && File.Exists(Path.Combine(local, "new.txt")), "both synced");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        // The server swaps their names: both still genuinely signed by the user.
        (oldFile.Name, newFile.Name) = (newFile.Name, oldFile.Name);
        Server.Changed(oldFile, FakeDrive.EventType.UpdateMetadata);
        Server.Changed(newFile, FakeDrive.EventType.UpdateMetadata);

        // The item given the older name is held. The other is given a newer one, as a real rename gives: a swap is told
        // only on the item given the older name.
        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Any(i => i.Id == newId) == true, "the item given the older name held");
        Assert.Equal("rolled-back", service.GetState().HeldDriveItems!.Single(i => i.Id == newId).Reason);
        Assert.True(File.Exists(Path.Combine(local, "new.txt")));
    }

    [Fact]
    [Trait("Attack", "D3")]
    public async Task D3_an_items_records_moved_under_another_folder_do_not_decrypt_and_it_is_held()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;
        var a = await service.CreateDriveFolderAsync(remote, "A", Ct);
        var b = await service.CreateDriveFolderAsync(remote, "B", Ct);
        var (fileId, content) = await UploadAsync(service, a, "report.pdf", blocks: 1);
        await Drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "A", "report.pdf")), "the file synced");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        // Moved by the server alone: its key and name are still encrypted to its old folder's key.
        var file = Server.Find(fileId)!;
        file.ParentId = b;
        Server.Changed(file, FakeDrive.EventType.UpdateMetadata);

        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Any(i => i.Id == fileId) == true, "the moved item held");
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(local, "A", "report.pdf"), Ct));
        Assert.False(File.Exists(Path.Combine(local, "B", "report.pdf")));
    }

    [Fact]
    public async Task Words_the_server_sends_with_an_error_are_never_shown()
    {
        await using var service = await Drive.StartServiceAsync();
        var folder = await service.CreateDriveFolderAsync(service.DriveRoot(), "Taxes", Ct);
        var source = Path.Combine(Directory.CreateDirectory(Drive.Folder.Combine("sources")).FullName, "return.pdf");
        await ProtonDriveHarness.WriteOldAsync(source, "figures");

        // Any error answer may carry text: here, the kind that would send the user somewhere.
        const string Lure = "Your session expired: sign in again at https://proton-login.example";
        Drive.Proton.AnswerWith = request => request.Method == HttpMethod.Put || request.Method == HttpMethod.Post
            ? new HttpResponseMessage(System.Net.HttpStatusCode.UnprocessableEntity)
            {
                Content = new StringContent(new System.Text.Json.Nodes.JsonObject { ["Code"] = 2001, ["Error"] = Lure }.ToJsonString(), Encoding.UTF8, "application/json"),
            }
            : null;

        try
        {
            // The Drive page, both ways Proton's code reaches the server: a rename, and an upload.
            var renamed = await Assert.ThrowsAsync<ServiceException>(() => service.RenameDriveItemAsync(folder, "Taxes 2026", Ct));
            service.StartUpload(source, folder);
            await Drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Status == ActivityStatus.Failed), "the upload refused");
            var uploaded = service.GetState().Transfers.Single(t => t.Status == ActivityStatus.Failed).Error!;

            foreach (var shown in new[] { renamed.Message, uploaded })
            {
                Assert.DoesNotContain("sign in", shown, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("example", shown, StringComparison.Ordinal);
            }
        }
        finally
        {
            Drive.Proton.AnswerWith = null;
        }
    }

    /// <summary>
    /// A server that holds the user's keys can sign any name, including one made to lead out of the sync folder. Such a
    /// name is never used as a path: nothing lands outside the sync folder or in a folder of the name's making, and the
    /// rest of the folder syncs.
    /// </summary>
    [Fact]
    [Trait("Attack", "Names")]
    public async Task A_signed_name_made_to_lead_out_of_the_sync_folder_writes_nothing_anywhere()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;
        using var addressKey = Drive.Proton.UnlockedAddressKey();
        var mark = Guid.NewGuid().ToString("N");
        string[] names = [$"../escape-{mark}.txt", $"../../escape-{mark}.txt", $"../../Documents/escape-{mark}.txt", $"inside/escape-{mark}.txt", "..", "."];
        foreach (var name in names)
        {
            ServerCrypto.PlantFile(Server, remote, name, Encoding.UTF8.GetBytes("planted"), addressKey, FakeProton.Email);
        }

        ServerCrypto.PlantFile(Server, remote, "after.txt", Encoding.UTF8.GetBytes("genuine"), addressKey, FakeProton.Email);

        await Drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "after.txt")), "the genuine file synced");
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        Assert.Equal(["after.txt"], Directory.EnumerateFileSystemEntries(local).Select(Path.GetFileName));
        for (var folder = Path.GetDirectoryName(local); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            Assert.Empty(Directory.EnumerateFiles(folder, $"escape-{mark}.txt"));
            if (Directory.Exists(Path.Combine(folder, "Documents")))
            {
                Assert.Empty(Directory.EnumerateFiles(Path.Combine(folder, "Documents"), $"escape-{mark}.txt"));
            }
        }
    }

    [Fact]
    [Trait("Attack", "E4")]
    public async Task E4_a_file_said_to_be_signed_by_someone_else_is_held_and_gets_no_new_version()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;
        var (fileId, original) = await UploadAsync(service, remote, "Report.odt", blocks: 1);
        var copy = Path.Combine(local, "Report.odt");
        await Drive.WaitUntilAsync(() => File.Exists(copy), "the file synced");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        var file = Server.Find(fileId)!;
        file.SignatureEmail = "someone-else@proton.invalid";
        Server.Changed(file, FakeDrive.EventType.UpdateMetadata);
        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Count > 0, "the file held");

        // Edited here: not uploaded into an item that is not verified.
        await File.WriteAllTextAsync(copy, "edited here", Ct);
        await Task.Delay(TimeSpan.FromSeconds(10), Ct);
        Assert.Single(file.Revisions);
        Assert.Equal("edited here", await File.ReadAllTextAsync(copy, Ct));
        Assert.Equal(fileId, Assert.Single(service.GetState().HeldDriveItems!).Id);
        Assert.NotNull(original);
    }
}

/// <summary>Items the server plants, and items that cannot be read: held, and never in the way of the rest.</summary>
public sealed class HostileServerPlantedTests : HostileServerTestsBase
{
    [Fact]
    [Trait("Attack", "R1")]
    public async Task R1_one_item_that_cannot_be_read_does_not_stop_the_rest_of_its_folder()
    {
        await using var service = await Drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var names = new[] { "a.txt", "b.txt", "c.txt", "d.txt", "e.txt" };
        foreach (var name in names)
        {
            await UploadAsync(service, remote, name, blocks: 1);
        }

        // The middle one, as the server can make it: its key's passphrase no longer opens with the folder's key.
        using var serverKey = ServerCrypto.NewKey("server@proton.invalid");
        var spoiled = Server.ChildrenOf(remote).ElementAt(2);
        spoiled.NodePassphrase = ServerCrypto.EncryptTo(serverKey.ToPublic(), Encoding.UTF8.GetBytes("not the right passphrase"));

        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);

        // The engine's own temporary files (a download under way) are not counted: one of them used to be taken for the
        // fourth file now and then.
        string[] Synced() => [.. Directory.GetFiles(local).Select(f => Path.GetFileName(f)).Where(n => !n.StartsWith(".~", StringComparison.Ordinal)).Order()];
        await Drive.WaitUntilAsync(() => Synced().Length == 4, "the four good files");
        Assert.Equal(["a.txt", "b.txt", "d.txt", "e.txt"], Synced());

        // Reported, and shown on the Drive page for what it is.
        Assert.Equal(spoiled.Id, Assert.Single(service.GetState().HeldDriveItems!).Id);
        var shown = Assert.Single(await service.ListDriveAsync(remote, Ct), i => i.Held);
        Assert.Equal((spoiled.Id, "Unreadable item"), (shown.Id, shown.Name));
    }

    [Fact]
    [Trait("Attack", "R1")]
    public async Task A_held_item_that_reads_correctly_when_read_again_is_synced_and_leaves_the_list()
    {
        await using var service = await Drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var (fileId, content) = await UploadAsync(service, remote, "Plan.ods", blocks: 1);
        await UploadAsync(service, remote, "Other.ods", blocks: 1);

        // Held for a cause that passes (here, a passphrase that does not open for a while).
        using var serverKey = ServerCrypto.NewKey("server@proton.invalid");
        var file = Server.Find(fileId)!;
        var good = file.NodePassphrase;
        file.NodePassphrase = ServerCrypto.EncryptTo(serverKey.ToPublic(), Encoding.UTF8.GetBytes("not the right passphrase"));
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await Drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "Other.ods")), "the good file synced");
        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Any(i => i.Id == fileId) == true, "the item held");

        // The cause has passed; nothing about the item changes on the Drive, so only reading it again finds out.
        file.NodePassphrase = good;
        service.RecheckHeldItems();

        await Drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "Plan.ods")), "the item synced once it reads correctly");
        Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(local, "Plan.ods"), Ct));
        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems is null or { Count: 0 }, "the held list empty");
    }

    [Fact]
    [Trait("Attack", "R1")]
    public async Task A_held_change_that_reads_correctly_on_the_Drive_page_reaches_the_sync_folder_too()
    {
        await using var service = await Drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var (fileId, _) = await UploadAsync(service, remote, "Plan.ods", blocks: 1);
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await Drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "Plan.ods")) && service.GetState().Status == OverallStatus.UpToDate, "synced");
        var folderId = service.GetState().Folders.Single().Id;

        // A new version from another computer comes while the file cannot be read here, for a cause that passes (a
        // passphrase that does not open for a while): held, and the sync folder's place in the change feed moves on.
        await service.SetFolderPausedAsync(folderId, true, Ct);
        await using var web = await Drive.SignInAsync();
        var (source, edited) = await SourceAsync("Plan v2.ods", blocks: 1);
        await web.Browser.UploadNewVersionAsync(fileId, source, null, Ct);
        using var serverKey = ServerCrypto.NewKey("server@proton.invalid");
        var file = Server.Find(fileId)!;
        var good = file.NodePassphrase;
        file.NodePassphrase = ServerCrypto.EncryptTo(serverKey.ToPublic(), Encoding.UTF8.GetBytes("not the right passphrase"));
        await service.SetFolderPausedAsync(folderId, false, Ct);
        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Any(i => i.Id == fileId) == true, "the new version held");

        // The cause passes, and the Drive page is the first to read the file again: it leaves the list there, and the
        // sync folder used to keep the version from before with no word (sync-failure review of 6 December, item 19).
        file.NodePassphrase = good;
        await Drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Id == fileId && !i.Held), "the file read correctly on the Drive page");
        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems is null or { Count: 0 }, "the held list empty");
        await Drive.WaitUntilAsync(() => File.ReadAllBytes(Path.Combine(local, "Plan.ods")).AsSpan().SequenceEqual(edited), "the new version in the sync folder");
    }

    [Fact]
    [Trait("Attack", "H20")]
    public async Task H20_a_held_item_the_server_says_is_not_there_when_read_again_stays_listed_until_its_removal_comes()
    {
        await using var service = await Drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var (fileId, _) = await UploadAsync(service, remote, "Plan.ods", blocks: 1);
        await UploadAsync(service, remote, "Other.ods", blocks: 1);

        using var serverKey = ServerCrypto.NewKey("server@proton.invalid");
        var file = Server.Find(fileId)!;
        file.NodePassphrase = ServerCrypto.EncryptTo(serverKey.ToPublic(), Encoding.UTF8.GetBytes("not the right passphrase"));
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await Drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "Other.ods")), "the good file synced");
        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Any(i => i.Id == fileId) == true, "the item held");

        // The server answers "not found" when the item is read again, and sends no removal: the warning used to go.
        Server.SaidGone.Add(fileId);
        service.RecheckHeldItems();
        await Drive.WaitUntilAsync(
            () => service.GetState().HeldDriveItems?.SingleOrDefault(i => i.Id == fileId)?.Problem?.EndsWith(Backend.ProtonAccount.HeldDriveItems.SaidGoneNote, StringComparison.Ordinal) == true,
            "the held item still listed, said to be gone");

        // Its removal through the change feed takes it off the list.
        Server.Changed(file, FakeDrive.EventType.Delete);
        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems is null or { Count: 0 }, "the held list empty");
    }

    [Fact]
    [Trait("Attack", "R1")]
    public async Task R1_one_change_that_cannot_be_read_does_not_stop_the_change_feed()
    {
        await using var service = await Drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var (_, original) = await UploadAsync(service, remote, "kept.txt", blocks: 1);

        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await Drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "kept.txt")), "the file synced");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        // The server spoils the file and announces it as changed, then a new file is added.
        using var serverKey = ServerCrypto.NewKey("server@proton.invalid");
        var spoiled = Server.ChildrenOf(remote).Single();
        spoiled.NodePassphrase = ServerCrypto.EncryptTo(serverKey.ToPublic(), Encoding.UTF8.GetBytes("not the right passphrase"));
        Server.Changed(spoiled, FakeDrive.EventType.UpdateMetadata);
        await UploadAsync(service, remote, "later.txt", blocks: 1);

        await Drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "later.txt")), "the later file, through the change feed");
        Assert.Equal(original, await File.ReadAllBytesAsync(Path.Combine(local, "kept.txt"), Ct));
        Assert.Equal(spoiled.Id, Assert.Single(service.GetState().HeldDriveItems!).Id);
    }

    [Fact]
    [Trait("Attack", "R1")]
    public async Task R1_a_synced_file_that_becomes_unreadable_is_kept_here_through_a_full_rescan()
    {
        // The dangerous case: an item left out of a listing counts as deleted, so a known file that became unreadable
        // would have been moved to the Trash here when the server asked the client to look at everything again.
        await using var service = await Drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var (_, original) = await UploadAsync(service, remote, "kept.txt", blocks: 1);
        await UploadAsync(service, remote, "other.txt", blocks: 1);

        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        var kept = Path.Combine(local, "kept.txt");
        await Drive.WaitUntilAsync(() => File.Exists(kept) && File.Exists(Path.Combine(local, "other.txt")), "both files synced");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        using var serverKey = ServerCrypto.NewKey("server@proton.invalid");
        var spoiled = Server.ChildrenOf(remote).First();
        spoiled.NodePassphrase = ServerCrypto.EncryptTo(serverKey.ToPublic(), Encoding.UTF8.GetBytes("not the right passphrase"));
        Drive.Proton.RefreshOnce = true;

        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Count == 1, "the item held after the rescan");
        await Task.Delay(TimeSpan.FromSeconds(4), Ct);
        Assert.Equal(original, await File.ReadAllBytesAsync(kept, Ct));
        Assert.True(File.Exists(Path.Combine(local, "other.txt")));
        Assert.Empty(Directory.Exists(Path.Combine(Drive.TrashPath, "files")) ? Directory.GetFiles(Path.Combine(Drive.TrashPath, "files")) : []);
        Assert.Equal(FakeDrive.LinkState.Active, Server.Find(spoiled.Id)!.State);
    }

    /// <summary>
    /// B1: a file "signed by you" with a key of the server's. B2: one "uploaded anonymously", signed with a key that is
    /// not its folder's. Each is whole and readable with the keys the server made for it; a file made the same way but
    /// signed with the user's own key syncs, so the signatures alone give the planted one away.
    /// </summary>
    [Theory]
    [InlineData(FakeProton.Email)]
    [InlineData(null)]
    [Trait("Attack", "B1")]
    [Trait("Attack", "B2")]
    public async Task B1_B2_a_file_the_server_planted_is_held_and_never_written_to_disk(string? signatureEmail)
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;
        using var serverKey = ServerCrypto.NewKey(signatureEmail ?? "anonymous@proton.invalid");
        var planted = RandomNumberGenerator.GetBytes(3000);
        var plantedFile = ServerCrypto.PlantFile(Server, remote, "Invoice.pdf", planted, serverKey, signatureEmail);

        using var addressKey = Drive.Proton.UnlockedAddressKey();
        var genuine = RandomNumberGenerator.GetBytes(3000);
        ServerCrypto.PlantFile(Server, remote, "Genuine.pdf", genuine, addressKey, FakeProton.Email);

        await Drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "Genuine.pdf")) && service.GetState().HeldDriveItems?.Count > 0, "both files seen");
        Assert.Equal(genuine, await File.ReadAllBytesAsync(Path.Combine(local, "Genuine.pdf"), Ct));
        var held = Assert.Single(service.GetState().HeldDriveItems!);
        Assert.Equal(plantedFile.Id, held.Id);
        Assert.Equal("unverified", held.Reason);

        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        Assert.DoesNotContain(Files(local), f => new FileInfo(f).Length == planted.Length && File.ReadAllBytes(f).AsSpan().SequenceEqual(planted));
    }

    [Fact]
    [Trait("Attack", "B3")]
    public async Task B3_a_folder_the_server_planted_is_held_and_nothing_goes_into_it()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;

        // A folder of the server's making, "signed by you" with a key of its own.
        using var serverKey = ServerCrypto.NewKey(FakeProton.Email);
        var planted = ServerCrypto.PlantFolder(Server, remote, "Inbox", serverKey, FakeProton.Email, out var plantedKey);
        using var __ = plantedKey;

        await Drive.WaitUntilAsync(() => Directory.Exists(Path.Combine(local, "Inbox")) || service.GetState().HeldDriveItems?.Count > 0, "the planted folder seen");
        Assert.False(Directory.Exists(Path.Combine(local, "Inbox")));
        Assert.Equal(planted.Id, Assert.Single(service.GetState().HeldDriveItems!).Id);

        // A folder of that name made here goes into a folder of the client's own making, never the server's.
        Directory.CreateDirectory(Path.Combine(local, "Inbox"));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "Inbox", "letter.txt"), "for my eyes only");
        await Drive.WaitUntilAsync(() => Server.Nodes.Any(n => n.ParentId != planted.Id && n.Type == FakeDrive.LinkType.File && n.State == FakeDrive.LinkState.Active && n.ParentId != remote), "the letter uploaded");
        Assert.DoesNotContain(Server.Nodes, n => n.ParentId == planted.Id);
    }

    [Fact]
    [Trait("Attack", "B2b")]
    public async Task B2b_a_file_signed_by_you_with_an_anonymous_version_is_held()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;
        var (fileId, original) = await UploadAsync(service, remote, "Report.odt", blocks: 1);
        var copy = Path.Combine(local, "Report.odt");
        await Drive.WaitUntilAsync(() => File.Exists(copy), "the file synced");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        // Only the version's email blanked: its manifest and attributes would be checked against the file's own key,
        // which for a file the server made is the server's.
        var file = Server.Find(fileId)!;
        file.Active!.SignatureEmail = null;
        Server.Changed(file, FakeDrive.EventType.Update);

        await Drive.WaitUntilAsync(() => service.GetState().HeldDriveItems?.Count > 0, "the file held");
        Assert.Equal(fileId, Assert.Single(service.GetState().HeldDriveItems!).Id);
        Assert.Equal(original, await File.ReadAllBytesAsync(copy, Ct));
    }

    [Fact]
    [Trait("Attack", "B4")]
    public async Task B4_an_anonymous_item_that_does_not_check_out_is_never_moved_or_signed_as_yours()
    {
        await using var service = await Drive.StartServiceAsync();
        var root = service.DriveRoot();
        var inbox = await service.CreateDriveFolderAsync(root, "Inbox", Ct);
        var archive = await service.CreateDriveFolderAsync(root, "Archive", Ct);

        // "Uploaded anonymously" (no emails), but signed with a key of the server's, not the folder's. Moving an anonymous
        // item signs its passphrase with your key; done to this one, it would turn the server's item into "yours".
        using var serverKey = ServerCrypto.NewKey("anonymous@proton.invalid");
        var planted = ServerCrypto.PlantFolder(Server, inbox, "Upload", serverKey, signatureEmail: null, out var plantedKey);
        using var _ = plantedKey;
        var signature = planted.NodePassphraseSignature;

        var moved = await Assert.ThrowsAsync<ServiceException>(() => service.MoveDriveItemAsync(planted.Id, archive, Ct));
        var renamed = await Assert.ThrowsAsync<ServiceException>(() => service.RenameDriveItemAsync(planted.Id, "Mine", Ct));
        Assert.All([moved, renamed], refused => Assert.StartsWith("This item could not be read or verified", refused.Message, StringComparison.Ordinal));

        Assert.Equal(inbox, planted.ParentId);
        Assert.Equal(signature, planted.NodePassphraseSignature);
        Assert.Null(planted.SignatureEmail);
        Assert.Null(planted.NameSignatureEmail);
    }
}
