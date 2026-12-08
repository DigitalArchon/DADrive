// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;
using Proton.Cryptography.Pgp;

namespace DADrive.Core.Tests;

/// <summary>
/// What another Proton account shares with the user, through to its content: the friend's invitation read and accepted,
/// the shared folder listed under "Shared with me", opened, and a file in it and the whole folder downloaded. The
/// friend's Drive is on the stand-in as a second volume, its items made and signed with the friend's key by the test.
/// </summary>
public sealed class SharedWithMeTests : IDisposable
{
    private const string Friend = "friend@proton.me";

    private readonly ProtonDriveHarness _drive = new();
    private PgpPrivateKey _friendKey = PgpPrivateKey.Generate("friend", Friend, KeyGenerationAlgorithm.Default);
    private PgpPrivateKey? _ownerFolder;
    private readonly List<PgpPrivateKey> _oldKeys = [];

    public SharedWithMeTests()
    {
        _drive.Proton.KeysDirectory = email => string.Equals(email, Friend, StringComparison.OrdinalIgnoreCase)
            ? Encoding.ASCII.GetString(_friendKey.ToPublic().ToBytes(PgpEncoding.AsciiArmor))
            : null;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _friendKey.Dispose();
        foreach (var key in _oldKeys)
        {
            key.Dispose();
        }

        _drive.Dispose();
    }

    /// <summary>
    /// The friend shares a folder of theirs, holding the files given, and invites the user to it (as a viewer): returns
    /// the invitation's ID. Everything is made as the friend's apps make it, signed with <paramref name="signer"/> (the
    /// friend's key, unless a test wants another's).
    /// </summary>
    /// <param name="to">The key of the user's address it is to, and that address (the account's first, if none).</param>
    private string FriendSharesFolder(string folderName, (string Name, string Content)[] files, PgpPrivateKey? by = null, (PgpPrivateKey Key, string Email)? to = null, bool editor = false)
    {
        var signer = by ?? _friendKey;
        var drive = _drive.Proton.Drive;
        using var firstAddressKey = _drive.Proton.UnlockedAddressKey();
        var addressKey = to?.Key ?? firstAddressKey;

        // The share: its key locked with a passphrase, the passphrase encrypted under a session key the invitation gives
        // the user's key, and signed by the friend.
        using var shareKey = ServerCrypto.NewKey("Drive key <no-reply@proton.me>");
        var passphrase = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var sessionKey = PgpSessionKey.Generate();
        var passphraseMessage = PgpEncrypter.Encrypt(Encoding.ASCII.GetBytes(passphrase), new EncryptionSecrets(new PgpKeyRing(signer.ToPublic()), sessionKey), PgpEncoding.None).ToArray();
        using var keyPacketStream = new MemoryStream();
        sessionKey.ToKeyPackets(new PgpKeyRing(addressKey.ToPublic()), keyPacketStream);
        var keyPacket = keyPacketStream.ToArray();
        using var context = PgpSigningContext.Create(ProtonDriveSharing.InviterContext, isCritical: true);
        var keyPacketSignature = PgpSigner.Sign(keyPacket, new PgpPrivateKeyRing([signer]), PgpEncoding.None, SigningOutputType.SignatureOnly, signingContext: context).ToArray();

        // Above the folder, the share's key: what the folder's name and passphrase are encrypted to. Never listed.
        var holder = drive.AddFriendNode(new FakeDrive.Node
        {
            Id = drive.NewLinkId(),
            Type = FakeDrive.LinkType.Folder,
            State = FakeDrive.LinkState.Active,
            Name = string.Empty,
            NodeKey = ServerCrypto.Locked(shareKey, passphrase),
            NodePassphrase = string.Empty,
        });

        var folderPassphrase = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var folderKey = ServerCrypto.NewKey("Drive key <no-reply@proton.me>");
        _ownerFolder = folderKey;
        _oldKeys.Add(folderKey);
        var hashKey = Encoding.ASCII.GetBytes(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        var folder = drive.AddFriendNode(new FakeDrive.Node
        {
            Id = drive.NewLinkId(),
            ParentId = holder.Id,
            Type = FakeDrive.LinkType.Folder,
            State = FakeDrive.LinkState.Active,
            Name = ServerCrypto.EncryptToLocked(holder.NodeKey, Encoding.UTF8.GetBytes(folderName), signer),
            Hash = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
            NodeKey = ServerCrypto.Locked(folderKey, folderPassphrase),
            NodePassphrase = ServerCrypto.EncryptToLocked(holder.NodeKey, Encoding.ASCII.GetBytes(folderPassphrase)),
            NodePassphraseSignature = ServerCrypto.SignDetached(signer, Encoding.ASCII.GetBytes(folderPassphrase)),
            SignatureEmail = Friend,
            NameSignatureEmail = Friend,
            NodeHashKey = ServerCrypto.EncryptAndSign(folderKey.ToPublic(), hashKey, folderKey),
        });

        foreach (var (name, content) in files)
        {
            var file = ServerCrypto.MakeFile(drive, folder.Id, name, Encoding.UTF8.GetBytes(content), signer, Friend);
            file.Hash = Convert.ToHexStringLower(HMACSHA256.HashData(hashKey, Encoding.UTF8.GetBytes(name)));
            drive.AddFriendNode(file);
        }

        var shareId = "friends-share-" + drive.NewLinkId();
        drive.FriendShares[shareId] = new FakeDrive.FriendShare
        {
            Id = shareId,
            RootLinkId = folder.Id,
            RootIsFolder = true,
            Key = holder.NodeKey,
            PassphraseData = passphraseMessage[OpenPgpPackets.KeyPacketsLength(passphraseMessage)..],
            PassphraseSignature = ServerCrypto.SignDetached(signer, Encoding.ASCII.GetBytes(passphrase)),
            CreatorEmail = Friend,
        };

        var invitationId = "invitation-" + drive.NewLinkId();
        drive.IncomingInvitations[invitationId] = new FakeDrive.Incoming
        {
            Invitation = new JsonObject
            {
                ["InvitationID"] = invitationId,
                ["InviterEmail"] = Friend,
                ["InviteeEmail"] = to?.Email ?? FakeProton.Email,
                ["Permissions"] = editor ? 6 : 4,
                ["KeyPacket"] = Convert.ToBase64String(keyPacket),
                ["KeyPacketSignature"] = Convert.ToBase64String(keyPacketSignature),
                ["CreateTime"] = 1_796_000_000,
            },
            Share = new JsonObject
            {
                ["ShareID"] = shareId,
                ["VolumeID"] = FakeDrive.FriendVolumeId,
                ["ShareKey"] = holder.NodeKey,
                ["Passphrase"] = FakeDrive.Armor(passphraseMessage),
                ["CreatorEmail"] = Friend,
                ["ShareTargetType"] = 1,
            },
            Link = new JsonObject { ["LinkID"] = folder.Id, ["Type"] = 1, ["Name"] = folder.Name, ["MIMEType"] = "Folder" },
        };

        return invitationId;
    }

    private async Task<string> DownloadedAsync(DADriveService service, int transfer)
    {
        await _drive.WaitUntilAsync(
            () => service.GetState().Transfers.Single(t => t.Id == transfer).Status is ActivityStatus.Done or ActivityStatus.Failed,
            "the download ended");

        return service.GetState().Transfers.Single(t => t.Id == transfer) is { Status: ActivityStatus.Done } ? "done" : service.GetState().Transfers.Single(t => t.Id == transfer).Error ?? "failed";
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_shared_picture_has_a_preview_only_in_a_plain_folder(bool marked)
    {
        Assert.SkipUnless(File.Exists("/usr/bin/gdk-pixbuf-thumbnailer") && File.Exists("/usr/bin/bwrap"), "Needs the desktop image thumbnailer and bubblewrap");
        await using var service = await _drive.StartServiceAsync();
        var invitation = FriendSharesFolder("Photos", marked ? [(DADrive.Encryption.FolderHeader.FileName, "header")] : [], editor: true);
        var listed = Assert.Single(await service.ListInvitationsAsync(Ct));
        await service.AcceptInvitationAsync(invitation, listed.Token, Ct);
        var root = Assert.Single(await service.ListSharedWithMeAsync(Ct));
        var inside = await service.CreateDriveFolderAsync(root.Id, "Album", Ct);
        var local = _drive.Folder.Combine("sample.png");
        await File.WriteAllBytesAsync(local, SignedContentTests.Picture(), Ct);
        Assert.Equal("done", await DownloadedAsync(service, service.StartUpload(local, inside)));
        var file = Assert.Single(await service.ListDriveAsync(inside, Ct));
        var stored = _drive.Proton.Drive.Find(file.Id.Split('~')[1])!;
        Assert.Equal(!marked, stored.Active!.Thumbnails.Count > 0);
        Assert.Equal(!marked, await service.GetThumbnailAsync(file.Id, Ct) is { Length: > 0 });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Shared_edits_require_the_editor_role_and_the_editors_signature(bool editor)
    {
        await using var service = await _drive.StartServiceAsync();
        var invitation = FriendSharesFolder("Shared folder", [], editor: editor);
        var listed = Assert.Single(await service.ListInvitationsAsync(Ct));
        await service.AcceptInvitationAsync(invitation, listed.Token, Ct);
        var root = Assert.Single(await service.ListSharedWithMeAsync(Ct));
        Assert.Equal(editor, root.SharedEditor);
        if (!editor)
        {
            var before = _drive.Proton.Requests.Count;
            await Assert.ThrowsAsync<ServiceException>(() => service.CreateDriveFolderAsync(root.Id, "denied", Ct));
            Assert.Equal(before, _drive.Proton.Requests.Count);
            return;
        }

        var folder = await service.CreateDriveFolderAsync(root.Id, "From the editor", Ct);
        var created = _drive.Proton.Drive.Find(folder.Split('~')[1])!;
        var password = ServerCrypto.Decrypt(_ownerFolder!.Value, created.NodePassphrase);
        using var editorKey = _drive.Proton.UnlockedAddressKey();
        var pwSignature = PgpVerifier.Verify(password, OpenPgpPackets.Dearmor(created.NodePassphraseSignature!), new PgpKeyRing(editorKey.ToPublic()));
        Assert.True(pwSignature.Status == PgpVerificationStatus.Ok, $"folder passphrase signature: {pwSignature.Status}");
        using var createdKey = PgpPrivateKey.ImportAndUnlock(Encoding.ASCII.GetBytes(created.NodeKey), password, PgpEncoding.AsciiArmor);
        static void CheckHashKey(FakeDrive.Node folder, PgpPrivateKey key, PgpPrivateKey editor)
        {
            var cipher = OpenPgpPackets.Dearmor(folder.NodeHashKey!);
            using var session = key.DecryptSessionKey(cipher);
            _ = session.DecryptAndVerify(cipher, new PgpKeyRing([key, editor.ToPublic()]), out var verified);
            Assert.True(verified.Status == PgpVerificationStatus.Ok, $"folder hash signature: {verified.Status}");
        }
        CheckHashKey(created, createdKey, editorKey);
        var destination = Assert.Single(await service.ListDriveAsync(root.Id, Ct));
        Assert.Equal((folder, "From the editor", true), (destination.Id, destination.Name, destination.SharedEditor));
        var local = _drive.Folder.Combine("note.txt");
        await File.WriteAllTextAsync(local, "first version", Ct);
        Assert.Equal("done", await DownloadedAsync(service, service.StartUpload(local, folder)));
        var file = Assert.Single(await service.ListDriveAsync(folder, Ct));
        await service.RenameDriveItemAsync(file.Id, "edited.txt", Ct);
        Assert.Equal("edited.txt", Assert.Single(await service.ListDriveAsync(folder, Ct)).Name);
        await File.WriteAllTextAsync(local, "second version", Ct);
        Assert.Equal("done", await DownloadedAsync(service, service.StartUploadSharedVersion(local, file.Id)));
        var stored = _drive.Proton.Drive.Find(file.Id.Split('~')[1])!;
        Assert.Equal(FakeProton.Email, stored.NameSignatureEmail);
        var active = stored.Active!;
        Assert.Equal(FakeProton.Email, active.SignatureEmail);
        var manifest = active.Thumbnails.Values.Select(t => t.BlobId!).Concat(active.Blocks.Values.OrderBy(b => b.Index).Select(b => b.BlobId!))
            .SelectMany(id => SHA256.HashData(_drive.Proton.Drive.Blob(id))).ToArray();
        using var signer = _drive.Proton.UnlockedAddressKey();
        var signature = OpenPgpPackets.Dearmor(active.ManifestSignature!);
        Assert.Equal(PgpVerificationStatus.Ok, PgpVerifier.Verify(manifest, signature, new PgpKeyRing(signer.ToPublic())).Status);
        Assert.NotEqual(PgpVerificationStatus.Ok, PgpVerifier.Verify(manifest, signature, new PgpKeyRing(_friendKey.ToPublic())).Status);
        _oldKeys.Add(_friendKey);
        _friendKey = PgpPrivateKey.Generate("friend", Friend, KeyGenerationAlgorithm.Default);
        await Assert.ThrowsAsync<ServiceException>(() => service.CreateDriveFolderAsync(folder, "held", Ct));
    }

    [Fact]
    public async Task A_folder_another_account_shares_is_accepted_listed_opened_and_downloaded()
    {
        // Found by the review of 6 December (finding 3): an item signed by its owner, someone else, could not be checked
        // (only the user's own keys were trusted), and the whole of "Shared with me" failed to load.
        await using var service = await _drive.StartServiceAsync();
        var invitation = FriendSharesFolder("Holiday", [("notes.txt", "from the friend"), ("plan.txt", "the friend's plan")]);

        var listed = Assert.Single(await service.ListInvitationsAsync(Ct));
        Assert.Equal((Friend, "Holiday", true, true), (listed.From, listed.Name, listed.IsFolder, listed.Verified));
        await service.AcceptInvitationAsync(invitation, listed.Token, Ct);

        var shared = Assert.Single(await service.ListSharedWithMeAsync(Ct));
        Assert.Equal(("Holiday", true, false), (shared.Name, shared.IsFolder, shared.Held));
        var inside = await service.ListDriveAsync(shared.Id, Ct);
        Assert.Equal(["notes.txt", "plan.txt"], inside.Select(i => i.Name));
        Assert.All(inside, i => Assert.False(i.Held));

        var into = Directory.CreateDirectory(_drive.Folder.Combine("downloads")).FullName;
        Assert.Equal("done", await DownloadedAsync(service, service.StartDownload(inside[0].Id, "notes.txt", into)));
        Assert.Equal("from the friend", await File.ReadAllTextAsync(Path.Combine(into, "notes.txt"), Ct));

        Assert.Equal("done", await DownloadedAsync(service, service.StartDownloadFolder(shared.Id, "Holiday", into)));
        Assert.Equal("the friend's plan", await File.ReadAllTextAsync(Path.Combine(into, "Holiday", "plan.txt"), Ct));
    }

    [Fact]
    public async Task One_shared_item_that_cannot_be_checked_does_not_hide_the_others_or_the_invitations()
    {
        await using var service = await _drive.StartServiceAsync();
        var good = FriendSharesFolder("Good", [("a.txt", "a")]);
        using var stranger = PgpPrivateKey.Generate("stranger", Friend, KeyGenerationAlgorithm.Default);
        var forged = FriendSharesFolder("Forged", [("b.txt", "b")], by: stranger);
        var pending = FriendSharesFolder("Pending", [("c.txt", "c")]);

        var invitations = (await service.ListInvitationsAsync(Ct)).ToDictionary(i => i.Id);
        await service.AcceptInvitationAsync(good, invitations[good].Token, Ct);
        await service.AcceptInvitationAsync(forged, invitations[forged].Token, Ct);

        // The forged one is shown as what cannot be read, the good one as it is, and the invitation still waiting is listed.
        var shared = await service.ListSharedWithMeAsync(Ct);
        Assert.Equal(2, shared.Count);
        Assert.Contains(shared, i => i is { Name: "Good", Held: false });
        Assert.Contains(shared, i => i.Held);
        Assert.Equal([pending], (await service.ListInvitationsAsync(Ct)).Select(i => i.Id));
    }

    [Fact]
    public async Task Keys_that_change_after_they_were_first_seen_are_not_trusted_until_the_user_says_so()
    {
        await using var service = await _drive.StartServiceAsync();
        var invitation = FriendSharesFolder("Holiday", [("notes.txt", "from the friend")]);
        var listed = Assert.Single(await service.ListInvitationsAsync(Ct));
        Assert.True(listed.Verified);
        await service.AcceptInvitationAsync(invitation, listed.Token, Ct);
        Assert.False(Assert.Single(await service.ListSharedWithMeAsync(Ct)).Held);

        // The friend's keys, as Proton gives them, are others now: a key the server put in their place would look the
        // same. What is signed with the new one is not taken for the friend's until the user says the keys are theirs.
        _oldKeys.Add(_friendKey);
        _friendKey = PgpPrivateKey.Generate("friend, again", Friend, KeyGenerationAlgorithm.Default);
        var again = FriendSharesFolder("New", [("new.txt", "signed with the new key")]);
        var shown = (await service.ListInvitationsAsync(Ct)).Single(i => i.Id == again);
        Assert.False(shown.Verified);
        Assert.Equal([Friend], service.GetState().ChangedKeys);

        await service.TrustChangedKeysAsync(Friend, Ct);
        Assert.Empty(service.GetState().ChangedKeys!);
        Assert.True((await service.ListInvitationsAsync(Ct)).Single(i => i.Id == again).Verified);
    }

    [Fact]
    public async Task An_invitation_to_another_address_of_the_users_is_listed_and_accepted_with_that_addresses_key()
    {
        // Found by the review of 6 December (finding 6): read with the first address's keys, it was left out of the list,
        // and accepting it signed with the first address's key.
        const string Alias = "alias@proton.invalid";
        using var second = _drive.Proton.AddOtherAddress("address-2", Alias);
        await using var service = await _drive.StartServiceAsync();
        var invitation = FriendSharesFolder("Holiday", [("notes.txt", "from the friend")], to: (second, Alias));

        var listed = Assert.Single(await service.ListInvitationsAsync(Ct));
        Assert.Equal(("Holiday", true, true), (listed.Name, listed.Readable, listed.Verified));
        await service.AcceptInvitationAsync(invitation, listed.Token, Ct);

        var accepted = _drive.Proton.Drive.IncomingInvitations[invitation];
        using var sessionKey = PgpDecrypter.DecryptSessionKey(Convert.FromBase64String(accepted.Invitation["KeyPacket"]!.GetValue<string>()), new PgpPrivateKeyRing([second]));
        using var context = PgpVerificationContext.Create(ProtonDriveSharing.MemberContext);
        Assert.Equal(PgpVerificationStatus.Ok, PgpVerifier.Verify(sessionKey.Export(), Convert.FromBase64String(accepted.SessionKeySignature!), new PgpKeyRing(second.ToPublic()), PgpEncoding.None, context).Status);
    }

    [Fact]
    public async Task An_invitation_that_changed_since_it_was_shown_is_not_accepted()
    {
        // Found by the review of 6 December (finding 4): acceptance signed whatever the server gave at that moment.
        await using var service = await _drive.StartServiceAsync();
        var invitation = FriendSharesFolder("Holiday", [("notes.txt", "from the friend")]);
        var listed = Assert.Single(await service.ListInvitationsAsync(Ct));

        // The server gives another key packet when it is accepted.
        var other = FriendSharesFolder("Other", [("x.txt", "x")]);
        var incoming = _drive.Proton.Drive.IncomingInvitations[invitation];
        incoming.Invitation["KeyPacket"] = _drive.Proton.Drive.IncomingInvitations[other].Invitation["KeyPacket"]!.DeepClone();

        Assert.Contains("changed", (await Assert.ThrowsAsync<ServiceException>(() => service.AcceptInvitationAsync(invitation, listed.Token, Ct))).Message, StringComparison.Ordinal);
        Assert.Null(incoming.Answer);
    }
}
