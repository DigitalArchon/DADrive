// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Core.Docs;
using DADrive.Ipc;
using Microsoft.Extensions.DependencyInjection;
using Proton.Cryptography.Pgp;
using Proton.Drive.Sdk.Nodes;
using Proton.Drive.Sdk.Sync.Client.Sdk;

namespace DADrive.Core.Tests;

/// <summary>
/// A Proton Doc of the Drive written as Markdown, read from the stand-in Docs service as Proton's editor would have
/// written it: the fixtures' changes, each signed by its author and encrypted with the document's key. And what a
/// server could do instead: a key of its own for the document, a change moved to another author, a signature that is
/// not the author's.
/// </summary>
public sealed class DocsExportTests : HostileServerTestsBase
{
    private const string DocType = "application/vnd.proton.doc";

    /// <summary>A document on the Drive, made as Proton's web app would (here: an empty file given the document's type).</summary>
    private sealed record Document(DADriveService Service, string Id, FakeDrive.Node Node, byte[] Key, PgpPrivateKey AuthorKey, PgpPrivateKey ItemKey);

    private async Task<Document> DocumentAsync(string type = DocType)
    {
        string id;
        using (var web = new ProtonDriveHarness(Drive.Proton))
        {
            await using var maker = await web.StartServiceAsync();
            var source = Path.Combine(Directory.CreateDirectory(web.Folder.Combine("sources")).FullName, "Notes");
            await ProtonDriveHarness.WriteOldAsync(source, Array.Empty<byte>());
            maker.StartUpload(source, maker.DriveRoot()!);
            await web.WaitUntilAsync(() => maker.GetState().Transfers.Any(t => t.Name == "Notes" && t.Status == ActivityStatus.Done), "the upload");
            id = (await maker.ListDriveAsync(maker.DriveRoot()!, Ct)).Single(i => i.Name == "Notes").Id;
        }

        var node = Server.Find(id)!;
        node.MediaType = type;
        node.Active!.XAttr = null;
        Server.Changed(node, FakeDrive.EventType.UpdateMetadata);

        // The document's key and the user's address key, as Proton's editor has them.
        await using var backend = await Drive.SignInAsync();
        var client = ((ProtonDriveBackend)backend).Api.Services.GetRequiredService<ISdkClientFactory>().GetOrCreateClient();
        var secrets = await client.GetNodeSharingSecretsAsync(NodeUid.Parse($"{FakeDrive.VolumeId}~{id}"), Ct);
        using var sessionKey = secrets.NodeKey.DecryptSessionKey(Convert.FromBase64String(node.ContentKeyPacket!));

        return new Document(await Drive.StartServiceAsync(), id, node, sessionKey.Export(), secrets.AddressKey, secrets.NodeKey);
    }

    /// <summary>One change as Proton's editor writes it: signed by its author in its context, then encrypted with the document's key.</summary>
    private static byte[] Change(byte[] key, byte[] yjsUpdate, string author, ulong timestamp, PgpPrivateKey? signer, string? signedAs = null)
    {
        var context = new DocsUpdate([], 1, timestamp, signedAs ?? author).Context;
        var signature = signer is not { } signing ? [] : signing.Sign(yjsUpdate, PgpEncoding.None, SigningOutputType.SignatureOnly, signingContext: PgpSigningContext.Create(context, isCritical: true)).ToArray();
        byte[] content = [.. DocsReaderTests.Protobuf.Bytes(1, yjsUpdate), .. signature.Length > 0 ? DocsReaderTests.Protobuf.Bytes(2, signature) : []];

        return DocsNative.Seal(key, content, context, RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(16));
    }

    /// <summary>The fixture's Yjs updates, each a change by the given author (all by the user, unless said otherwise).</summary>
    private static List<byte[]> FixtureUpdates(string name)
    {
        var framed = DocsReaderTests.Fixture($"{name}.updates");
        var updates = new List<byte[]>();
        for (var at = 0; at < framed.Length;)
        {
            var length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(framed.AsSpan(at, 4));
            updates.Add(framed[(at + 4)..(at + 4 + length)]);
            at += 4 + length;
        }

        return updates;
    }

    private void Publish(Document document, IEnumerable<byte[]> changes)
    {
        var commit = DocsReaderTests.Protobuf.Commit([.. changes]);
        Server.DocumentCommits[document.Id] = [("commit-1", [0x0a, 0x00]), ("commit-2", commit)];
    }

    private static IEnumerable<byte[]> AsTheUser(Document document, IEnumerable<byte[]> updates, ulong from = 1_700_000_000_000) =>
        updates.Select((update, i) => DocsReaderTests.Protobuf.Update(Change(document.Key, update, FakeProton.Email, from + (ulong)i, document.AuthorKey), 1, from + (ulong)i, FakeProton.Email));

    private string Target(string name = "Notes.md") => Path.Combine(Directory.CreateDirectory(Drive.Folder.Combine("exports")).FullName, name);

    [Fact]
    public async Task A_doc_is_written_as_Protons_own_export_writes_it_with_every_change_checked()
    {
        var document = await DocumentAsync();
        await using var service = document.Service;
        var updates = FixtureUpdates("rich");
        Publish(document, AsTheUser(document, updates));

        var target = Target();
        var result = await document.Service.ExportDocumentAsync(document.Id, target, Ct);

        Assert.Equal(Encoding.UTF8.GetString(DocsReaderTests.Fixture("rich.md")) + "\n", await File.ReadAllTextAsync(target, Ct));
        Assert.Equal(new DocumentExportInfo(updates.Count, [], 0, false), result with { Unchecked = [] });
        Assert.Empty(result.Unchecked);

        // Only the latest commit is fetched, as Proton's client does; and nothing is left beside the file.
        Assert.Contains(Drive.Proton.Requests, r => r.Uri.AbsolutePath.EndsWith("/commits/commit-2", StringComparison.Ordinal));
        Assert.DoesNotContain(Drive.Proton.Requests, r => r.Uri.AbsolutePath.EndsWith("/commits/commit-1", StringComparison.Ordinal));
        Assert.Equal(["Notes.md"], Directory.GetFiles(Path.GetDirectoryName(target)!).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_second_export_waits_without_fetching_a_second_commit_and_can_be_cancelled()
    {
        var document = await DocumentAsync();
        await using var service = document.Service;
        Publish(document, AsTheUser(document, FixtureUpdates("rich")));
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commits = 0;
        Drive.Proton.HoldAnswer = request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/commits/commit-2", StringComparison.Ordinal))
            {
                return null;
            }

            Interlocked.Increment(ref commits);
            reading.TrySetResult();

            return release.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        };

        var first = service.ExportDocumentAsync(document.Id, Target(), Ct);
        try
        {
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var second = service.ExportDocumentAsync(document.Id, Target("other.md"), cancel.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
            Assert.Equal(1, Volatile.Read(ref commits));
        }
        finally
        {
            release.TrySetResult();
            Drive.Proton.HoldAnswer = null;
        }

        await first;
        Assert.False(File.Exists(Target("other.md")));
        await service.ExportDocumentAsync(document.Id, Target("next.md"), Ct);
    }

    /// <summary>
    /// Security review of 18 December: the Markdown was written into a sync folder if chosen, and synced to the Drive as a
    /// new file, in plain where the Doc sat in an encrypted folder. Nor is it written into DA Drive's own folders.
    /// </summary>
    [Fact]
    public async Task A_doc_is_not_written_into_a_sync_folder_or_DA_Drives_own()
    {
        var document = await DocumentAsync();
        await using var service = document.Service;
        Publish(document, AsTheUser(document, FixtureUpdates("rich")));
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync here")).FullName;
        var folder = await service.AddFolderAsync(local, remote, "Sync", Ct);
        await service.SetFolderPausedAsync(folder.Id, true, Ct);
        Directory.CreateDirectory(Path.Combine(local, "Inside"));

        foreach (var (target, said) in new[]
        {
            (Path.Combine(local, "Notes.md"), "inside a sync folder"),
            (Path.Combine(local, "Inside", "Notes.md"), "inside a sync folder"),
            (Path.Combine(Drive.Paths.DataDirectory, "Notes.md"), "DA Drive's own folders"),
        })
        {
            var refusal = await Assert.ThrowsAsync<ServiceException>(() => service.ExportDocumentAsync(document.Id, target, Ct));
            Assert.Contains(said, refusal.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(target));
        }

        // Beside it, outside, it is written.
        var beside = Target();
        await service.ExportDocumentAsync(document.Id, beside, Ct);
        Assert.True(File.Exists(beside));
    }

    [Fact]
    public async Task Nothing_is_written_over_and_a_sheet_or_a_file_is_not_a_doc()
    {
        var document = await DocumentAsync();
        await using var service = document.Service;
        Publish(document, AsTheUser(document, FixtureUpdates("concurrent")));
        var target = Target();
        await File.WriteAllTextAsync(target, "mine", Ct);

        var refusal = await Assert.ThrowsAsync<ServiceException>(() => document.Service.ExportDocumentAsync(document.Id, target, Ct));
        Assert.Contains("does not write over it", refusal.Message, StringComparison.Ordinal);
        Assert.Equal("mine", await File.ReadAllTextAsync(target, Ct));

        document.Node.MediaType = "application/vnd.proton.sheet";
        Server.Changed(document.Node, FakeDrive.EventType.UpdateMetadata);
        await using var restarted = await RestartAsync(document.Service);
        refusal = await Assert.ThrowsAsync<ServiceException>(() => restarted.ExportDocumentAsync(document.Id, Target("sheet.md"), Ct));
        Assert.Contains("Sheet", refusal.Message, StringComparison.Ordinal);

        document.Node.MediaType = "text/plain";
        Server.Changed(document.Node, FakeDrive.EventType.UpdateMetadata);
        await using var again = await RestartAsync(restarted);
        await Assert.ThrowsAsync<ServiceException>(() => again.ExportDocumentAsync(document.Id, Target("file.md"), Ct));
        Assert.False(File.Exists(Target("sheet.md")));
        Assert.False(File.Exists(Target("file.md")));
    }

    [Fact]
    [Trait("Attack", "Docs")]
    public async Task A_key_of_the_servers_own_for_the_document_is_refused()
    {
        // The server hands out a content key it made (encrypted to the item's public key, which it has), and a document
        // written with it: everything in it would open. Its signature is not the item's key's, nor the user's.
        var document = await DocumentAsync();
        await using var service = document.Service;
        using var forged = PgpSessionKey.Generate();
        string forgedPacket;
        using (var packets = new MemoryStream())
        {
            forged.ToKeyPackets(new PgpKeyRing(document.ItemKey.ToPublic()), packets);
            forgedPacket = Convert.ToBase64String(packets.ToArray());
        }

        Publish(document, AsTheUser(document with { Key = forged.Export() }, FixtureUpdates("concurrent")));
        var honestPacket = document.Node.ContentKeyPacket;

        // Shown to everyone: Proton's SDK, reading the item, holds it already.
        document.Node.ContentKeyPacket = forgedPacket;
        var refusal = await Assert.ThrowsAsync<ServiceException>(() => service.ExportDocumentAsync(document.Id, Target(), Ct));
        Assert.Contains("could not be read or verified", refusal.Message, StringComparison.Ordinal);

        // And DA Drive's own read of the document's key, which is a request of its own (the server could answer it
        // otherwise than the SDK's): the forged key refused there too, the honest one taken, signed by the item's key
        // or (as older Proton apps signed it) by the user's address key.
        var signature = Encoding.ASCII.GetString(document.ItemKey.Sign(document.Key, PgpEncoding.AsciiArmor, SigningOutputType.SignatureOnly));
        var byAddress = Encoding.ASCII.GetString(document.AuthorKey.Sign(document.Key, PgpEncoding.AsciiArmor, SigningOutputType.SignatureOnly));
        using var serverKey = ServerCrypto.NewKey(FakeProton.Email);
        var byServer = Encoding.ASCII.GetString(serverKey.Sign(forged.Export(), PgpEncoding.AsciiArmor, SigningOutputType.SignatureOnly));
        Assert.Equal(document.Key, ProtonDocsReader.ContentKey(document.ItemKey, [document.AuthorKey.ToPublic()], honestPacket!, signature));
        Assert.Equal(document.Key, ProtonDocsReader.ContentKey(document.ItemKey, [document.AuthorKey.ToPublic()], honestPacket!, byAddress));
        refusal = Assert.Throws<ServiceException>(() => ProtonDocsReader.ContentKey(document.ItemKey, [document.AuthorKey.ToPublic()], forgedPacket, byServer));
        Assert.Contains("not signed by the item's own key or yours", refusal.Message, StringComparison.Ordinal);
        refusal = Assert.Throws<ServiceException>(() => ProtonDocsReader.ContentKey(document.ItemKey, [document.AuthorKey.ToPublic()], forgedPacket, signature));
        Assert.Contains("not signed by the item's own key or yours", refusal.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Target()));
    }

    [Fact]
    [Trait("Attack", "Docs")]
    public async Task A_change_moved_to_another_author_or_time_is_refused()
    {
        var document = await DocumentAsync();
        await using var service = document.Service;
        var updates = FixtureUpdates("concurrent");
        var changes = AsTheUser(document, updates).ToList();

        // The last change said to be someone else's: its context, which its encryption covers, no longer matches.
        changes[^1] = DocsReaderTests.Protobuf.Update(Change(document.Key, updates[^1], FakeProton.Email, 5, document.AuthorKey), 1, 5, "someone@proton.invalid");
        Publish(document, changes);
        var refusal = await Assert.ThrowsAsync<ServiceException>(() => document.Service.ExportDocumentAsync(document.Id, Target(), Ct));
        Assert.Contains("does not open with the document's key", refusal.Message, StringComparison.Ordinal);

        // Or to another time.
        changes[^1] = DocsReaderTests.Protobuf.Update(Change(document.Key, updates[^1], FakeProton.Email, 5, document.AuthorKey), 1, 6, FakeProton.Email);
        Publish(document, changes);
        refusal = await Assert.ThrowsAsync<ServiceException>(() => document.Service.ExportDocumentAsync(document.Id, Target(), Ct));
        Assert.Contains("does not open with the document's key", refusal.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Target()));
    }

    [Fact]
    [Trait("Attack", "Docs")]
    public async Task A_change_said_to_be_the_users_but_signed_with_another_key_is_refused()
    {
        // Encrypted with the document's key (whoever has it can), and said to be by the user: its signature is not.
        var document = await DocumentAsync();
        await using var service = document.Service;
        using var serverKey = ServerCrypto.NewKey(FakeProton.Email);
        var updates = FixtureUpdates("concurrent");
        var changes = AsTheUser(document, updates).ToList();
        changes[^1] = DocsReaderTests.Protobuf.Update(Change(document.Key, updates[^1], FakeProton.Email, 9, serverKey), 1, 9, FakeProton.Email);
        Publish(document, changes);

        var refusal = await Assert.ThrowsAsync<ServiceException>(() => document.Service.ExportDocumentAsync(document.Id, Target(), Ct));
        Assert.Contains("not signed by " + FakeProton.Email, refusal.Message, StringComparison.Ordinal);

        // Nor unsigned.
        changes[^1] = DocsReaderTests.Protobuf.Update(Change(document.Key, updates[^1], FakeProton.Email, 9, null), 1, 9, FakeProton.Email);
        Publish(document, changes);
        refusal = await Assert.ThrowsAsync<ServiceException>(() => document.Service.ExportDocumentAsync(document.Id, Target(), Ct));
        Assert.Contains("not signed by " + FakeProton.Email, refusal.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Target()));
    }

    [Fact]
    public async Task Changes_by_someone_without_a_trusted_key_or_without_an_account_are_read_and_said()
    {
        var document = await DocumentAsync();
        await using var service = document.Service;
        using var theirs = ServerCrypto.NewKey("someone@proton.invalid");
        var updates = FixtureUpdates("concurrent");
        var changes = AsTheUser(document, updates).ToList();
        changes[^1] = DocsReaderTests.Protobuf.Update(Change(document.Key, updates[^1], "Someone@Proton.invalid", 9, theirs), 1, 9, "Someone@Proton.invalid");
        changes[^2] = DocsReaderTests.Protobuf.Update(Change(document.Key, updates[^2], "", 8, null), 1, 8, "");
        Publish(document, changes);

        var result = await document.Service.ExportDocumentAsync(document.Id, Target(), Ct);

        Assert.Equal(["someone@proton.invalid"], result.Unchecked);
        Assert.Equal(1, result.Anonymous);
        Assert.Equal(Encoding.UTF8.GetString(DocsReaderTests.Fixture("concurrent.md")) + "\n", await File.ReadAllTextAsync(Target(), Ct));
    }

    [Fact]
    public async Task A_document_missing_a_change_others_build_on_says_so()
    {
        var document = await DocumentAsync();
        await using var service = document.Service;
        var updates = FixtureUpdates("rich");
        Publish(document, AsTheUser(document, updates.Where((_, i) => i != 1)));

        var result = await document.Service.ExportDocumentAsync(document.Id, Target(), Ct);

        Assert.True(result.Incomplete);
    }

    [Fact]
    public async Task A_document_with_no_commit_yet_is_written_empty()
    {
        var document = await DocumentAsync();
        await using var service = document.Service;
        Server.DocumentCommits[document.Id] = [];

        var result = await document.Service.ExportDocumentAsync(document.Id, Target(), Ct);

        Assert.Equal(0, result.Changes);
        Assert.Equal("", await File.ReadAllTextAsync(Target(), Ct));
    }
}
