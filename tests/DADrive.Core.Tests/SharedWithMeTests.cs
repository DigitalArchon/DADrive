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
    private PgpPrivateKey? _lastShareKey;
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
        // the user's key, and signed by the friend. Kept until the test ends, for a test in which the server holds it.
        var shareKey = ServerCrypto.NewDriveKey();
        _oldKeys.Add(shareKey);
        _lastShareKey = shareKey;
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
        var folderKey = ServerCrypto.NewDriveKey();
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

    /// <summary>The friend shares one file of theirs on its own, as an editor or viewer: returns the invitation's ID.</summary>
    private string FriendSharesFile(string name, string content, bool editor = true)
    {
        var drive = _drive.Proton.Drive;
        using var addressKey = _drive.Proton.UnlockedAddressKey();
        using var shareKey = ServerCrypto.NewDriveKey();
        var passphrase = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var sessionKey = PgpSessionKey.Generate();
        var passphraseMessage = PgpEncrypter.Encrypt(Encoding.ASCII.GetBytes(passphrase), new EncryptionSecrets(new PgpKeyRing(_friendKey.ToPublic()), sessionKey), PgpEncoding.None).ToArray();
        using var keyPacketStream = new MemoryStream();
        sessionKey.ToKeyPackets(new PgpKeyRing(addressKey.ToPublic()), keyPacketStream);
        var keyPacket = keyPacketStream.ToArray();
        using var context = PgpSigningContext.Create(ProtonDriveSharing.InviterContext, isCritical: true);
        var keyPacketSignature = PgpSigner.Sign(keyPacket, new PgpPrivateKeyRing([_friendKey]), PgpEncoding.None, SigningOutputType.SignatureOnly, signingContext: context).ToArray();

        var holder = drive.AddFriendNode(new FakeDrive.Node
        {
            Id = drive.NewLinkId(),
            Type = FakeDrive.LinkType.Folder,
            State = FakeDrive.LinkState.Active,
            Name = string.Empty,
            NodeKey = ServerCrypto.Locked(shareKey, passphrase),
            NodePassphrase = string.Empty,
        });
        var file = drive.AddFriendNode(ServerCrypto.MakeFile(drive, holder.Id, name, Encoding.UTF8.GetBytes(content), _friendKey, Friend));

        var shareId = "friends-share-" + drive.NewLinkId();
        drive.FriendShares[shareId] = new FakeDrive.FriendShare
        {
            Id = shareId,
            RootLinkId = file.Id,
            RootIsFolder = false,
            Key = holder.NodeKey,
            PassphraseData = passphraseMessage[OpenPgpPackets.KeyPacketsLength(passphraseMessage)..],
            PassphraseSignature = ServerCrypto.SignDetached(_friendKey, Encoding.ASCII.GetBytes(passphrase)),
            CreatorEmail = Friend,
        };

        var invitationId = "invitation-" + drive.NewLinkId();
        drive.IncomingInvitations[invitationId] = new FakeDrive.Incoming
        {
            Invitation = new JsonObject
            {
                ["InvitationID"] = invitationId,
                ["InviterEmail"] = Friend,
                ["InviteeEmail"] = FakeProton.Email,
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
                ["ShareTargetType"] = 2,
            },
            Link = new JsonObject { ["LinkID"] = file.Id, ["Type"] = 2, ["Name"] = file.Name, ["MIMEType"] = "text/plain" },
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

    /// <summary>What was sent since <paramref name="before"/> requests that could change something on the Drive.</summary>
    /// Reading items by ID (a POST of their IDs to "links") and looking for a name (checkAvailableHashes) change nothing.
    private List<FakeProton.Request> WritesSince(int before) =>
        [.. _drive.Proton.Requests.Skip(before).Where(r => r.Method != HttpMethod.Get
            && !r.Uri.AbsolutePath.EndsWith("/checkAvailableHashes", StringComparison.Ordinal)
            && !(r.Uri.AbsolutePath.EndsWith("/links", StringComparison.Ordinal) && r.Body?.StartsWith("{\"LinkIDs\":", StringComparison.Ordinal) == true))];

    /// <summary>
    /// Review of 01a6a8d, finding 1 (attack A1 of the hostile-server plan): Proton's SDK keeps a share's key by the share's
    /// ID alone, and checks the share's signature only when it reads it. A share read for "Shared with me", where other
    /// people's keys are taken as first met, stayed in the one cache, and the server could then give it, unchecked, as
    /// the root of the user's own folders: uploads into them went to keys of the server's. What others share is read
    /// through a client and cache of its own, so the user's own Drive reads the share afresh, with the user's trust.
    /// </summary>
    [Fact]
    [Trait("Attack", "A1")]
    public async Task A_share_read_for_shared_with_me_is_not_taken_for_the_root_of_the_users_own_folders()
    {
        await using var service = await _drive.StartServiceAsync();
        var server = _drive.Proton.Drive;
        var docs = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Docs", Ct);

        // A share whose key the server holds, made in the name of an address whose keys the server lists: taken up, and
        // read for "Shared with me".
        await AcceptedAsync(service, FriendSharesFolder("Pictures", [("cat.txt", "meow")]));
        var shareId = Assert.Single(server.FriendShares.Keys);
        var shareKey = _lastShareKey!.Value;

        // Then the SDK is shown the user's own Docs as an anonymous item with no folder above it, reached through that
        // share: it checks out against the share's key, which is the server's.
        PgpPrivateKey docsKey = default;
        server.ShowSdkOtherwise(server.Find(docs)!, shown =>
        {
            shown.ParentId = null;
            shown.SharedAs = shareId;
            docsKey = ServerCrypto.ReKeyAnonymously(shown, shareKey, "Docs");
        });

        try
        {
            var source = _drive.Folder.Combine("letter.txt");
            await File.WriteAllTextAsync(source, "for my eyes only", Ct);
            var transfer = service.StartUpload(source, docs);
            await _drive.WaitUntilAsync(
                () => service.GetState().Transfers.Single(t => t.Id == transfer).Status is ActivityStatus.Done or ActivityStatus.Failed,
                "the upload ended");

            Assert.DoesNotContain(server.Nodes.Where(n => n.ParentId == docs), n => ServerCrypto.CanDecrypt(docsKey, n.NodePassphrase));
            Assert.Equal(ActivityStatus.Failed, service.GetState().Transfers.Single(t => t.Id == transfer).Status);
        }
        finally
        {
            docsKey.Dispose();
        }
    }

    private async Task<DriveItemInfo> AcceptedAsync(DADriveService service, string invitation)
    {
        var listed = (await service.ListInvitationsAsync(Ct)).Single(i => i.Id == invitation);
        await service.AcceptInvitationAsync(invitation, listed.Token, Ct);

        // One share at a time in the tests that use this.
        return Assert.Single(await service.ListSharedWithMeAsync(Ct));
    }

    /// <summary>A folder in the friend's share, made by <paramref name="signer"/> in <paramref name="email"/>'s name.</summary>
    private FakeDrive.Node AddSharedFolder(string parentId, PgpPrivateKey parentKey, string name, PgpPrivateKey signer, string email)
    {
        var drive = _drive.Proton.Drive;
        var passphrase = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var key = ServerCrypto.NewDriveKey();
        _oldKeys.Add(key);
        var parent = drive.Find(parentId)!;

        return drive.AddFriendNode(new FakeDrive.Node
        {
            Id = drive.NewLinkId(),
            ParentId = parentId,
            Type = FakeDrive.LinkType.Folder,
            State = FakeDrive.LinkState.Active,
            Name = ServerCrypto.EncryptToLocked(parent.NodeKey, Encoding.UTF8.GetBytes(name), signer),
            Hash = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
            NodeKey = ServerCrypto.Locked(key, passphrase),
            NodePassphrase = ServerCrypto.EncryptToLocked(parent.NodeKey, Encoding.ASCII.GetBytes(passphrase)),
            NodePassphraseSignature = ServerCrypto.SignDetached(signer, Encoding.ASCII.GetBytes(passphrase)),
            SignatureEmail = email,
            NameSignatureEmail = email,
            NodeHashKey = ServerCrypto.EncryptAndSign(key.ToPublic(), Encoding.ASCII.GetBytes(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))), key),
        });
    }

    [Fact]
    public async Task A_folder_is_uploaded_into_a_shared_folder_by_an_editor()
    {
        await using var service = await _drive.StartServiceAsync();
        var root = await AcceptedAsync(service, FriendSharesFolder("Work", [], editor: true));
        var source = Directory.CreateDirectory(_drive.Folder.Combine("Report")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "Figures"));
        await File.WriteAllTextAsync(Path.Combine(source, "report.txt"), "the report", Ct);
        await File.WriteAllTextAsync(Path.Combine(source, "Figures", "one.csv"), new string('1', 300_000), Ct);
        Assert.Equal("done", await DownloadedAsync(service, service.StartUploadFolder(source, root.Id)));
        var report = Assert.Single(await service.ListDriveAsync(root.Id, Ct));
        var inside = await service.ListDriveAsync(report.Id, Ct);
        Assert.Equal(["Figures", "report.txt"], inside.Select(i => i.Name));
        Assert.Equal("one.csv", Assert.Single(await service.ListDriveAsync(inside[0].Id, Ct)).Name);

        // Added to: nothing is sent twice.
        var refused = service.StartUploadFolder(source, root.Id);
        Assert.Contains("already a folder called \"Report\"", await DownloadedAsync(service, refused), StringComparison.Ordinal);
        var again = service.ResumeTransfer(refused);
        Assert.Equal("done", await DownloadedAsync(service, again));
        Assert.Equal("Uploaded 0 files; 2 were there already (same name and content)", service.GetState().Transfers.Single(t => t.Id == again).Outcome);
    }

    /// <summary>Resumed first thing, before anything shared was looked at: the folder is found again by its ID alone.</summary>
    [Fact]
    public async Task A_folder_upload_into_a_shared_folder_goes_on_after_DA_Drive_was_closed()
    {
        var service = await _drive.StartServiceAsync();
        var root = await AcceptedAsync(service, FriendSharesFolder("Work", [], editor: true));
        var source = Directory.CreateDirectory(_drive.Folder.Combine("Report")).FullName;
        await File.WriteAllTextAsync(Path.Combine(source, "one.txt"), "1", Ct);
        await File.WriteAllTextAsync(Path.Combine(source, "two.txt"), "22", Ct);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = 0;
        _drive.Proton.HoldAnswer = request =>
            request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal) && Interlocked.Increment(ref asked) > 1 ? release.Task : null;
        service.StartUploadFolder(source, root.Id, new DrivePlace("Shared with me/Work", [root.Id]));
        await _drive.WaitUntilAsync(() => Volatile.Read(ref asked) == 2 && service.GetState().Transfers.Single().Folder is { Done: 1 }, "one file up, and one on its way");
        await service.DisposeAsync();
        _drive.Proton.HoldAnswer = null;
        release.TrySetResult();

        await using var after = await _drive.StartServiceAsync(signIn: false);
        var again = after.ResumeTransfer(Assert.Single(after.GetState().Transfers).Id);
        Assert.Equal("done", await DownloadedAsync(after, again));
        Assert.Equal("Uploaded 1 file; 1 was there already (same name and content)", after.GetState().Transfers.Single(t => t.Id == again).Outcome);
        var report = Assert.Single(await after.ListDriveAsync(root.Id, Ct));
        Assert.Equal(["one.txt", "two.txt"], (await after.ListDriveAsync(report.Id, Ct)).Select(i => i.Name));
    }

    [Fact]
    public async Task A_picture_uploaded_into_a_plain_shared_folder_has_a_preview()
    {
        Assert.SkipUnless(File.Exists("/usr/bin/gdk-pixbuf-thumbnailer") && File.Exists("/usr/bin/bwrap"), "Needs the desktop image thumbnailer and bubblewrap");
        await using var service = await _drive.StartServiceAsync();
        var root = await AcceptedAsync(service, FriendSharesFolder("Photos", [], editor: true));
        var inside = await service.CreateDriveFolderAsync(root.Id, "Album", Ct);
        var local = _drive.Folder.Combine("sample.png");
        await File.WriteAllBytesAsync(local, SignedContentTests.Picture(), Ct);
        Assert.Equal("done", await DownloadedAsync(service, service.StartUpload(local, inside)));
        var file = Assert.Single(await service.ListDriveAsync(inside, Ct));
        var stored = _drive.Proton.Drive.Find(file.Id.Split('~')[1])!;
        Assert.NotEmpty(stored.Active!.Thumbnails);
        Assert.True(await service.GetThumbnailAsync(file.Id, Ct) is { Length: > 0 });
    }

    [Fact]
    public async Task Nothing_is_written_into_an_encrypted_folder_shared_from_outside_DA_Drive()
    {
        // Found by the review of rc.10: the header was looked for only to leave the preview out, and a plain file, a plain
        // name or a plain new version went into the encrypted folder, where the owner's computers could not open them.
        await using var service = await _drive.StartServiceAsync();
        var root = await AcceptedAsync(service, FriendSharesFolder("Encrypted", [(DADrive.Encryption.FolderHeader.FileName, "header"), ("note.txt", "inside")], editor: true));
        var inside = await service.ListDriveAsync(root.Id, Ct);
        Assert.All(inside, i => Assert.False(i.SharedEditor));
        var note = inside.Single(i => i.Name == "note.txt");
        var local = _drive.Folder.Combine("plain.txt");
        await File.WriteAllTextAsync(local, "not encrypted", Ct);

        var before = _drive.Proton.Requests.Count;
        Assert.Contains("encrypted folder", (await Assert.ThrowsAsync<ServiceException>(() => service.CreateDriveFolderAsync(root.Id, "plain", Ct))).Message);
        await Assert.ThrowsAsync<ServiceException>(() => service.RenameDriveItemAsync(note.Id, "renamed.txt", Ct));
        Assert.Contains("encrypted folder", await DownloadedAsync(service, service.StartUpload(local, root.Id)));
        Assert.NotEqual("done", await DownloadedAsync(service, service.StartUploadSharedVersion(local, note.Id)));
        Assert.Empty(WritesSince(before));
    }

    [Fact]
    public async Task A_shared_folder_inside_an_encrypted_folder_is_told_by_its_name_and_not_written_into()
    {
        // Shared from inside an encrypted folder (outside DA Drive), it shows no header; its own name is encrypted.
        await using var service = await _drive.StartServiceAsync();
        var encrypted = System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(24));
        Assert.True(DADrive.Encryption.NameCipher.HasEncryptedForm(encrypted));
        var root = await AcceptedAsync(service, FriendSharesFolder(encrypted, [], editor: true));

        var before = _drive.Proton.Requests.Count;
        Assert.Contains("encrypted folder", (await Assert.ThrowsAsync<ServiceException>(() => service.CreateDriveFolderAsync(root.Id, "plain", Ct))).Message);
        Assert.Empty(WritesSince(before));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_shared_on_its_own_gets_a_new_version_only_if_it_is_not_an_encrypted_folders(bool encrypted)
    {
        // Found by the review of rc.11: a file shared on its own has no folder above it to look in, and only folders'
        // names were looked at. One from inside an encrypted folder got a plain version its owner could not open.
        await using var service = await _drive.StartServiceAsync();
        var name = encrypted ? System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(28)) : "notes.txt";
        var shared = await AcceptedAsync(service, FriendSharesFile(name, "the friend's"));
        Assert.False(shared.IsFolder);
        var local = _drive.Folder.Combine("new.txt");
        await File.WriteAllTextAsync(local, "a new version", Ct);

        var before = _drive.Proton.Requests.Count;
        var outcome = await DownloadedAsync(service, service.StartUploadSharedVersion(local, shared.Id));
        if (encrypted)
        {
            Assert.Contains("encrypted folder", outcome);
            Assert.Empty(WritesSince(before));
        }
        else
        {
            Assert.Equal("done", outcome);
        }
    }

    [Fact]
    public async Task A_folder_in_a_share_made_by_an_address_never_met_is_not_written_into()
    {
        // Found by the review of rc.10: keys first seen in a share were trusted for what the editor wrote. A server can
        // make a folder of keys of its own in a made-up address's name, and read what went into it.
        const string Stranger = "stranger@proton.me";
        using var stranger = PgpPrivateKey.Generate("stranger", Stranger, KeyGenerationAlgorithm.Default);
        _drive.Proton.KeysDirectory = email =>
            string.Equals(email, Friend, StringComparison.OrdinalIgnoreCase) ? Encoding.ASCII.GetString(_friendKey.ToPublic().ToBytes(PgpEncoding.AsciiArmor))
            : string.Equals(email, Stranger, StringComparison.OrdinalIgnoreCase) ? Encoding.ASCII.GetString(stranger.ToPublic().ToBytes(PgpEncoding.AsciiArmor))
            : null;
        await using var service = await _drive.StartServiceAsync();
        var invitation = FriendSharesFolder("Team", [], editor: true);
        var rootId = _drive.Proton.Drive.FriendShares.Values.Single().RootLinkId;
        var planted = AddSharedFolder(rootId, _ownerFolder!.Value, "Planted", stranger, Stranger);
        var root = await AcceptedAsync(service, invitation);
        var folder = Assert.Single(await service.ListDriveAsync(root.Id, Ct));
        Assert.Equal("Planted", folder.Name);
        var local = _drive.Folder.Combine("secret.txt");
        await File.WriteAllTextAsync(local, "for the team only", Ct);

        var before = _drive.Proton.Requests.Count;
        Assert.Contains(Stranger, (await Assert.ThrowsAsync<ServiceException>(() => service.CreateDriveFolderAsync(folder.Id, "inside", Ct))).Message);
        Assert.Contains(Stranger, await DownloadedAsync(service, service.StartUpload(local, folder.Id)));
        Assert.Empty(WritesSince(before));

        // Where the person who shared it made the folder, writing goes on.
        Assert.Equal("done", await DownloadedAsync(service, service.StartUpload(local, root.Id)));
        Assert.Empty(await service.ListDriveAsync(folder.Id, Ct));
        Assert.Equal(planted.Id, folder.Id.Split('~')[1]);
    }

    [Fact]
    public async Task A_key_a_known_contributor_adds_stops_writes_into_their_folder_at_once()
    {
        // Found by the review of rc.11: for a contributor other than the sharer, whether their keys had changed was asked
        // before their keys were looked up, and the lookup is what notes a change: the first write went through.
        const string Colleague = "colleague@proton.me";
        using var colleague = PgpPrivateKey.Generate("colleague", Colleague, KeyGenerationAlgorithm.Default);
        using var added = PgpPrivateKey.Generate("colleague, added", Colleague, KeyGenerationAlgorithm.Default);
        string Armored(PgpPrivateKey key) => Encoding.ASCII.GetString(key.ToPublic().ToBytes(PgpEncoding.AsciiArmor));
        var colleagueKeys = Armored(colleague);
        _drive.Proton.KeysDirectory = email =>
            string.Equals(email, Friend, StringComparison.OrdinalIgnoreCase) ? Armored(_friendKey)
            : string.Equals(email, Colleague, StringComparison.OrdinalIgnoreCase) ? colleagueKeys
            : null;
        await using var service = await _drive.StartServiceAsync();

        // Met through an invitation the user sent them.
        var own = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Ours", Ct);
        await service.ShareWithAsync(own, Colleague, editor: true, Ct);

        var invitation = FriendSharesFolder("Team", [], editor: true);
        var rootId = _drive.Proton.Drive.FriendShares.Values.Single().RootLinkId;
        AddSharedFolder(rootId, _ownerFolder!.Value, "Colleague's", colleague, Colleague);
        var root = await AcceptedAsync(service, invitation);
        var folder = Assert.Single(await service.ListDriveAsync(root.Id, Ct));
        await service.CreateDriveFolderAsync(folder.Id, "Allowed", Ct);

        colleagueKeys = Armored(colleague) + Armored(added);
        var before = _drive.Proton.Requests.Count;
        await Assert.ThrowsAsync<ServiceException>(() => service.CreateDriveFolderAsync(folder.Id, "Held", Ct));
        Assert.Empty(WritesSince(before));
        Assert.Contains(Colleague, service.GetState().ChangedKeys!);
    }

    [Fact]
    public async Task An_editor_share_opens_read_only_while_the_sharers_keys_cannot_be_checked()
    {
        await using var service = await _drive.StartServiceAsync();
        var root = await AcceptedAsync(service, FriendSharesFolder("Team", [], editor: true));
        await service.CreateDriveFolderAsync(root.Id, "Mine", Ct);
        Assert.True(Assert.Single(await service.ListDriveAsync(root.Id, Ct)).SharedEditor);

        // The key directory does not answer for the friend: the folder still opens, and nothing is written.
        _drive.Proton.KeysDirectory = _ => null;
        Assert.False(Assert.Single(await service.ListDriveAsync(root.Id, Ct)).SharedEditor);
        Assert.Equal(0, _drive.Log.Lines.Count(l => l.Contains("A Drive browser request failed", StringComparison.Ordinal)));
        var before = _drive.Proton.Requests.Count;
        Assert.Contains("nothing is written", (await Assert.ThrowsAsync<ServiceException>(() => service.CreateDriveFolderAsync(root.Id, "later", Ct))).Message);
        Assert.Empty(WritesSince(before));
    }

    [Fact]
    public async Task A_key_the_sharer_adds_stops_editing_until_the_user_says_it_is_theirs()
    {
        await using var service = await _drive.StartServiceAsync();
        var root = await AcceptedAsync(service, FriendSharesFolder("Team", [], editor: true));
        await service.CreateDriveFolderAsync(root.Id, "Before", Ct);

        // The old key is still listed, with a new one beside it: only the change of keys tells.
        using var added = PgpPrivateKey.Generate("friend, added", Friend, KeyGenerationAlgorithm.Default);
        _drive.Proton.KeysDirectory = email => string.Equals(email, Friend, StringComparison.OrdinalIgnoreCase)
            ? Encoding.ASCII.GetString(_friendKey.ToPublic().ToBytes(PgpEncoding.AsciiArmor)) + Encoding.ASCII.GetString(added.ToPublic().ToBytes(PgpEncoding.AsciiArmor))
            : null;
        var before = _drive.Proton.Requests.Count;
        await Assert.ThrowsAsync<ServiceException>(() => service.CreateDriveFolderAsync(root.Id, "Held", Ct));
        Assert.Empty(WritesSince(before));
        Assert.Equal([Friend], service.GetState().ChangedKeys);

        await service.TrustChangedKeysAsync(Friend, Ct);
        await service.CreateDriveFolderAsync(root.Id, "After", Ct);
    }

    [Fact]
    public async Task A_shared_Proton_document_is_not_replaced_by_a_file()
    {
        await using var service = await _drive.StartServiceAsync();
        var root = await AcceptedAsync(service, FriendSharesFolder("Team", [("plan.protondoc", "")], editor: true));
        var document = Assert.Single(await service.ListDriveAsync(root.Id, Ct));
        _drive.Proton.Drive.Find(document.Id.Split('~')[1])!.MediaType = "application/vnd.proton.doc";
        var local = _drive.Folder.Combine("plan.txt");
        await File.WriteAllTextAsync(local, "a file", Ct);

        var before = _drive.Proton.Requests.Count;
        Assert.Contains("Proton document", await DownloadedAsync(service, service.StartUploadSharedVersion(local, document.Id)));
        Assert.Empty(WritesSince(before));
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
        var held = _drive.Proton.Requests.Count;
        await Assert.ThrowsAsync<ServiceException>(() => service.CreateDriveFolderAsync(folder, "held", Ct));
        Assert.Empty(WritesSince(held));
    }

    [Fact]
    public async Task A_failed_shared_file_download_releases_the_storage_response_and_can_be_retried()
    {
        await using var service = await _drive.StartServiceAsync();
        var invitation = FriendSharesFolder("Shared folder", [("notes.txt", "from the friend")]);
        var listed = Assert.Single(await service.ListInvitationsAsync(Ct));
        await service.AcceptInvitationAsync(invitation, listed.Token, Ct);
        var shared = Assert.Single(await service.ListSharedWithMeAsync(Ct));
        var file = Assert.Single(await service.ListDriveAsync(shared.Id, Ct));
        var into = Directory.CreateDirectory(_drive.Folder.Combine("downloads")).FullName;

        using var body = new MemoryStream();
        _drive.Proton.AnswerWith = request => request.RequestUri!.Host == FakeDrive.StorageHost
            ? new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest) { Content = new StreamContent(body) }
            : null;
        Assert.NotEqual("done", await DownloadedAsync(service, service.StartDownload(file.Id, file.Name, into)));
        Assert.False(body.CanRead, "The SDK retained the failed storage response.");
        Assert.False(File.Exists(Path.Combine(into, file.Name)));

        _drive.Proton.AnswerWith = null;
        Assert.Equal("done", await DownloadedAsync(service, service.StartDownload(file.Id, file.Name, into)));
        Assert.Equal("from the friend", await File.ReadAllTextAsync(Path.Combine(into, file.Name), Ct));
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
    public async Task Invitations_are_looked_for_at_sign_in_and_regularly_and_one_answered_leaves_the_state_at_once()
    {
        var waiting = FriendSharesFolder("Holiday", [("notes.txt", "from the friend")]);
        await using var service = await _drive.StartServiceAsync(before: s => s.InvitationsEvery = TimeSpan.FromMilliseconds(200));
        await _drive.WaitUntilAsync(() => service.GetState().Invitations is [{ From: Friend, IsFolder: true, Verified: true }], "the invitation found at sign-in");
        Assert.Equal(waiting, service.GetState().Invitations![0].Id);

        // One that comes later is found by a later look, without the Drive page asking.
        var later = FriendSharesFolder("Plans", [("plan.txt", "the plan")]);
        await _drive.WaitUntilAsync(() => service.GetState().Invitations?.Any(i => i.Id == later) == true, "the later invitation found");

        // Answered here: gone from the state at once.
        var token = (await service.ListInvitationsAsync(Ct)).Single(i => i.Id == waiting).Token;
        await service.AcceptInvitationAsync(waiting, token, Ct);
        Assert.Equal([later], service.GetState().Invitations!.Select(i => i.Id));
        await service.DeclineInvitationAsync(later, Ct);
        Assert.Empty(service.GetState().Invitations!);
    }

    [Fact]
    public async Task What_the_Drive_pages_list_was_given_is_marked_as_listed_there_in_the_state_for_as_long_as_it_waits()
    {
        // Found by the second review of 10 December: the state with a new invitation reached the app before the page
        // that had asked for the list showed it, and the app said on the desktop what the user was looking at.
        var waiting = FriendSharesFolder("Holiday", [("notes.txt", "from the friend")]);
        await using var service = await _drive.StartServiceAsync(before: s => s.InvitationsEvery = TimeSpan.FromMilliseconds(50));
        await _drive.WaitUntilAsync(() => service.GetState().Invitations is [{ Listed: false }], "the invitation found by the regular look");

        // Listed for the Drive page: marked so in the state from the moment the list is given.
        Assert.Single(await service.ListInvitationsAsync(Ct));
        Assert.True(Assert.Single(service.GetState().Invitations!).Listed);

        // The regular look goes on finding it, and it stays marked; one that comes later is not.
        var later = FriendSharesFolder("Plans", [("plan.txt", "the plan")]);
        await _drive.WaitUntilAsync(() => service.GetState().Invitations?.Count == 2, "the later invitation found");
        var looked = service.GetState().InvitationsLooked;
        await _drive.WaitUntilAsync(() => service.GetState().InvitationsLooked >= looked + 2, "two more looks");
        Assert.Equal([(waiting, true), (later, false)], service.GetState().Invitations!.Select(i => (i.Id, i.Listed)));
    }

    /// <summary>How many times an invitation's details were asked for.</summary>
    private int DetailsAsked(string invitation) =>
        _drive.Proton.Requests.Count(r => r.Method == HttpMethod.Get && r.Uri.AbsolutePath.EndsWith("/shares/invitations/" + invitation, StringComparison.Ordinal));

    [Fact]
    public async Task The_regular_look_reads_only_invitations_it_has_not_read_and_the_Drive_page_reads_them_all()
    {
        // Found by the review of 10 December: every ten minutes, every invitation's details were asked for again, and the
        // keys of who sent it.
        var waiting = FriendSharesFolder("Holiday", [("notes.txt", "from the friend")]);
        await using var service = await _drive.StartServiceAsync(before: s => s.InvitationsEvery = TimeSpan.FromMilliseconds(50));
        await _drive.WaitUntilAsync(() => service.GetState() is { Invitations: [_], InvitationsLooked: >= 4 }, "a few looks for invitations");
        Assert.Equal(1, DetailsAsked(waiting));

        // One that comes later is read once, by the look that finds it.
        var later = FriendSharesFolder("Plans", [("plan.txt", "the plan")]);
        await _drive.WaitUntilAsync(() => service.GetState().Invitations?.Count == 2, "the later invitation found");
        var looked = service.GetState().InvitationsLooked;
        await _drive.WaitUntilAsync(() => service.GetState().InvitationsLooked >= looked + 3, "a few more looks");
        Assert.Equal((1, 1), (DetailsAsked(waiting), DetailsAsked(later)));

        // The Drive page reads each again: what it shows is as it is now.
        Assert.Equal(2, (await service.ListInvitationsAsync(Ct)).Count);
        Assert.Equal((2, 2), (DetailsAsked(waiting), DetailsAsked(later)));
    }

    [Fact]
    public async Task A_regular_look_for_invitations_given_up_at_its_limit_is_stopped()
    {
        // Found by the review of 10 December: given up at its limit, the look went on asking in the background.
        FriendSharesFolder("Holiday", [("notes.txt", "from the friend")]);
        var never = new TaskCompletionSource();
        _drive.Proton.HoldAnswer = request => request.RequestUri!.AbsolutePath.EndsWith("/shares/invitations", StringComparison.Ordinal) ? never.Task : null;
        var started = System.Diagnostics.Stopwatch.StartNew();
        // Looked for again soon after: on a loaded machine a look's limit can pass before its request has gone out, and
        // then there is no held request to see stopped (twice so in full runs, the next look being ten minutes away).
        await using var service = await _drive.StartServiceAsync(before: s =>
        {
            s.InvitationsLookLimit = TimeSpan.FromMilliseconds(300);
            s.InvitationsEvery = TimeSpan.FromMilliseconds(50);
        });
        await _drive.WaitUntilAsync(() => _drive.Proton.StoppedWhileHeld.Any(p => p.EndsWith("/shares/invitations", StringComparison.Ordinal)), "the held look stopped");

        // At its limit, and not only at the end of the client's own patience with a request (half a minute).
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(15), $"stopped only after {started.Elapsed}");
        Assert.Null(service.GetState().Invitations);
    }

    [Fact]
    public async Task With_the_desktop_notice_turned_off_invitations_are_not_looked_for_regularly_and_it_stays_off()
    {
        FriendSharesFolder("Holiday", [("notes.txt", "from the friend")]);
        await using (var service = await _drive.StartServiceAsync(before: s => s.InvitationsEvery = TimeSpan.FromMilliseconds(50)))
        {
            Assert.True(service.GetState().Settings.InvitationNotices);
            await _drive.WaitUntilAsync(() => service.GetState().InvitationsLooked >= 1, "a look for invitations");
            await service.UpdateSettingsAsync(service.GetState().Settings with { InvitationNotices = false }, Ct);

            // Given the time for several looks (and the one under way as it was turned off), none more is made.
            var looked = service.GetState().InvitationsLooked;
            await Task.Delay(TimeSpan.FromMilliseconds(500), Ct);
            Assert.InRange(service.GetState().InvitationsLooked, looked, looked + 1);
            var then = service.GetState().InvitationsLooked;
            await Task.Delay(TimeSpan.FromMilliseconds(300), Ct);
            Assert.Equal(then, service.GetState().InvitationsLooked);

            // The Drive page still lists them.
            Assert.Single(await service.ListInvitationsAsync(Ct));
        }

        await using var reopened = await _drive.StartServiceAsync(signIn: false);
        Assert.False(reopened.GetState().Settings.InvitationNotices);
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

    [Theory]
    [InlineData("long")]
    [InlineData("Your session has ended.\nSign in again at proton.example@evil.example")]
    [InlineData("friend\u202e@proton.me")]
    [InlineData("no address at all")]
    public async Task A_sender_the_server_gives_that_is_no_address_is_not_shown_or_sent_to_the_app(string sender)
    {
        // Megabytes of it, in each invitation, made the state longer than the app reads; a sentence of it read as a
        // message of its own in the desktop notification.
        await using var service = await _drive.StartServiceAsync();
        var invitation = FriendSharesFolder("Holiday", [("notes.txt", "from the friend")]);
        _drive.Proton.Drive.IncomingInvitations[invitation].Invitation["InviterEmail"] = sender == "long" ? new string('a', 3_000_000) + "@proton.me" : sender;

        var listed = Assert.Single(await service.ListInvitationsAsync(Ct));
        Assert.Equal((string.Empty, false), (listed.From, listed.Verified));
        Assert.Equal(string.Empty, Assert.Single(service.GetState().Invitations!).From);
    }

    [Fact]
    public async Task An_invitation_whose_items_name_is_longer_than_a_name_can_be_is_listed_as_one_that_cannot_be_read()
    {
        // Found by the second review of 10 December: the name is decrypted with keys the server gives, so it is the
        // server's to choose, at any length; a few of megabytes made the list longer than the app reads.
        await using var service = await _drive.StartServiceAsync();
        var longest = FriendSharesFolder(new string('\u20AC', ProtonDriveSharing.InvitationNameLongest), [("notes.txt", "from the friend")]);
        var tooLong = FriendSharesFolder(new string('n', ProtonDriveSharing.InvitationNameLongest + 1), [("notes.txt", "from the friend")]);
        var megabytes = FriendSharesFolder(new string('n', 2_000_000), [("notes.txt", "from the friend")]);

        var listed = (await service.ListInvitationsAsync(Ct)).ToDictionary(i => i.Id);
        Assert.Equal((true, ProtonDriveSharing.InvitationNameLongest), (listed[longest].Readable, listed[longest].Name.Length));
        Assert.Equal((false, string.Empty), (listed[tooLong].Readable, listed[tooLong].Name));
        Assert.Equal((false, string.Empty), (listed[megabytes].Readable, listed[megabytes].Name));

        // As any that cannot be read: not accepted, and declined.
        Assert.Contains("cannot be read here", (await Assert.ThrowsAsync<ServiceException>(() => service.AcceptInvitationAsync(tooLong, listed[tooLong].Token, Ct))).Message, StringComparison.Ordinal);
        await service.DeclineInvitationAsync(megabytes, Ct);
        Assert.Equal("rejected", _drive.Proton.Drive.IncomingInvitations[megabytes].Answer);
    }

    [Fact]
    public async Task Of_an_invitation_read_neither_its_items_name_nor_what_acceptance_is_bound_to_is_kept_for_the_next_look()
    {
        // They were kept, for as long as the server listed the invitation (second review of 10 December).
        var waiting = FriendSharesFolder("Holiday", [("notes.txt", "from the friend")]);
        await using var service = await _drive.StartServiceAsync();
        await _drive.WaitUntilAsync(() => service.GetState().InvitationsLooked >= 1, "the look for invitations at sign-in");
        var kept = Assert.Single(service.InvitationsKept);
        Assert.Equal((waiting, Friend, string.Empty, string.Empty), (kept.Id, kept.From, kept.Name, kept.Token));

        // The Drive page is given both, and still none is kept.
        var listed = Assert.Single(await service.ListInvitationsAsync(Ct));
        Assert.Equal(("Holiday", 64), (listed.Name, listed.Token.Length));
        kept = Assert.Single(service.InvitationsKept);
        Assert.Equal((string.Empty, string.Empty), (kept.Name, kept.Token));
    }

    /// <summary>Proton's answer to the request for one invitation's details, in place of the stand-in's; null, the stand-in's own.</summary>
    private void AnswerDetailsWith(string invitation, Func<HttpResponseMessage>? answer) =>
        _drive.Proton.AnswerWith = answer is null
            ? null
            : request => request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/shares/invitations/" + invitation, StringComparison.Ordinal) ? answer() : null;

    private static HttpResponseMessage Refused(System.Net.HttpStatusCode status, string body = "{\"Code\":2000,\"Error\":\"Refused\"}") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, body.StartsWith('{') ? "application/json" : "text/html") };

    /// <summary>A refusal that is not about what was asked, as Proton gives it at once (not one its own request handling tries again).</summary>
    private static HttpResponseMessage RefusedForNow(string why) => why switch
    {
        "it wants to see that a person is there" => Refused(
            System.Net.HttpStatusCode.UnprocessableEntity,
            "{\"Code\":9001,\"Error\":\"For security reasons, please complete CAPTCHA\",\"Details\":{\"HumanVerificationToken\":\"token\",\"HumanVerificationMethods\":[\"captcha\"]}}"),
        "it took Proton too long" => Refused(System.Net.HttpStatusCode.UnprocessableEntity, "{\"Code\":2503,\"Error\":\"Timeout\"}"),
        "Proton is being worked on" => Refused(System.Net.HttpStatusCode.UnprocessableEntity, "{\"Code\":7001,\"Error\":\"Offline\"}"),
        "a page in place of an answer" => Refused(System.Net.HttpStatusCode.Forbidden, "<html><body>403 Forbidden</body></html>"),
        _ => throw new ArgumentOutOfRangeException(nameof(why)),
    };

    [Theory]
    [InlineData("it wants to see that a person is there")]
    [InlineData("it took Proton too long")]
    [InlineData("Proton is being worked on")]
    [InlineData("a page in place of an answer")]
    public async Task An_invitation_Proton_refuses_to_give_for_a_reason_of_its_own_is_left_to_the_next_look_not_said_to_be_unreadable(string why)
    {
        // Found by the second review of 10 December: any refusal made it one that "cannot be read here" and "can only be
        // declined", said so on the desktop once and for good, though a later look read it.
        var waiting = FriendSharesFolder("Holiday", [("notes.txt", "from the friend")]);
        AnswerDetailsWith(waiting, () => RefusedForNow(why));
        await using var service = await _drive.StartServiceAsync(before: s => s.InvitationsEvery = TimeSpan.FromMilliseconds(50));

        // Looked for, more than once, and each time left out: not listed as one that cannot be read, and not kept.
        await _drive.WaitUntilAsync(() => service.GetState().InvitationsLooked >= 2, "two looks for invitations");
        Assert.Empty(service.GetState().Invitations!);
        Assert.Empty(service.InvitationsKept);
        Assert.Empty(await service.ListInvitationsAsync(Ct));

        // Proton answers again: the next look reads it, as what it is.
        AnswerDetailsWith(waiting, null);
        await _drive.WaitUntilAsync(() => service.GetState().Invitations is [{ Readable: true, Verified: true, From: Friend }], "the invitation read once Proton answers");
        Assert.Equal(waiting, service.GetState().Invitations![0].Id);
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.TooManyRequests)]
    [InlineData(System.Net.HttpStatusCode.ServiceUnavailable)]
    public async Task Too_many_requests_or_a_server_error_is_tried_again_until_the_look_is_stopped_and_marks_nothing(System.Net.HttpStatusCode status)
    {
        // Proton's own request handling tries these again, for longer than a look is given: the look is stopped at its
        // limit, with nothing found, and a later one reads the invitation. (So it was before the second review of 10
        // December, which took these for refusals that made an invitation unreadable: this holds it so.)
        var waiting = FriendSharesFolder("Holiday", [("notes.txt", "from the friend")]);
        AnswerDetailsWith(waiting, () => Refused(status));
        var unreadable = false;
        await using var service = await _drive.StartServiceAsync(before: s =>
        {
            s.InvitationsEvery = TimeSpan.FromMilliseconds(50);
            s.InvitationsLookLimit = TimeSpan.FromSeconds(1);
            s.Changed += (_, _) => unreadable |= s.GetState().Invitations?.Any(i => !i.Readable) == true;
        });

        // Asked again within one look, and again by the next look, after the first was stopped.
        await _drive.WaitUntilAsync(() => DetailsAsked(waiting) >= 5, "the details asked for again, by more than one look");
        Assert.Equal((0, null), (service.GetState().InvitationsLooked, service.GetState().Invitations));

        AnswerDetailsWith(waiting, null);
        await _drive.WaitUntilAsync(() => service.GetState().Invitations is [{ Readable: true }], "the invitation read once Proton answers");
        Assert.False(unreadable);
    }

    [Fact]
    public async Task After_a_refusal_that_may_pass_nothing_more_is_asked_in_that_look_and_what_was_read_before_stays_listed()
    {
        var known = FriendSharesFolder("Known", [("notes.txt", "from the friend")]);
        await using var service = await _drive.StartServiceAsync(before: s => s.InvitationsEvery = TimeSpan.FromMilliseconds(50));
        await _drive.WaitUntilAsync(() => service.GetState().Invitations is [_], "the first invitation found");

        // Two more come, and Proton refuses to give any but the one read before, for a reason of its own: the first of
        // them is asked for, and the other is not.
        var looked = service.GetState().InvitationsLooked;
        _drive.Proton.AnswerWith = request =>
            request.Method == HttpMethod.Get
            && request.RequestUri!.AbsolutePath.Contains("/shares/invitations/", StringComparison.Ordinal)
            && !request.RequestUri.AbsolutePath.EndsWith("/" + known, StringComparison.Ordinal)
                ? RefusedForNow("it wants to see that a person is there")
                : null;
        var refused = FriendSharesFolder("Holiday", [("notes.txt", "from the friend")]);
        var second = FriendSharesFolder("Plans", [("plan.txt", "the plan")]);
        await _drive.WaitUntilAsync(() => DetailsAsked(refused) >= 2, "two looks that asked for the refused one");
        Assert.Equal(0, DetailsAsked(second));
        Assert.Equal([known], service.GetState().Invitations!.Select(i => i.Id));
        Assert.True(service.GetState().InvitationsLooked > looked);

        _drive.Proton.AnswerWith = null;
        await _drive.WaitUntilAsync(() => service.GetState().Invitations?.Count == 3, "all three found once Proton answers");

        // The one read before was never read again, and the other only once Proton answered.
        Assert.Equal((1, 1), (DetailsAsked(known), DetailsAsked(second)));
    }

    [Fact]
    public async Task An_invitation_Proton_says_is_wrong_in_itself_is_listed_to_be_declined_and_not_read_again_at_every_look()
    {
        // The rule of 6 December stays: one that can never be read is listed, so that it can be declined. The regular
        // look read it again every time (second review of 10 December).
        var wrong = FriendSharesFolder("Holiday", [("notes.txt", "from the friend")]);
        AnswerDetailsWith(wrong, () => Refused(System.Net.HttpStatusCode.UnprocessableEntity, "{\"Code\":2001,\"Error\":\"Invalid\"}"));
        await using var service = await _drive.StartServiceAsync(before: s => s.InvitationsEvery = TimeSpan.FromMilliseconds(50));
        await _drive.WaitUntilAsync(() => service.GetState() is { Invitations: [{ Readable: false }], InvitationsLooked: >= 4 }, "a few looks for invitations");
        Assert.Equal(1, DetailsAsked(wrong));

        // The Drive page reads it again, and lists it to be declined.
        var listed = Assert.Single(await service.ListInvitationsAsync(Ct));
        Assert.Equal((wrong, false, 2), (listed.Id, listed.Readable, DetailsAsked(wrong)));
        await service.DeclineInvitationAsync(wrong, Ct);
        Assert.Equal("rejected", _drive.Proton.Drive.IncomingInvitations[wrong].Answer);
    }

    [Fact]
    public async Task No_more_invitations_are_taken_than_the_most_listed_however_many_one_page_holds_and_each_once()
    {
        // Found by the second review of 10 December: the limit was looked at after a whole page, and a page holds as
        // many as the server puts in one answer.
        await using var service = await _drive.StartServiceAsync();

        // The look at sign-in is over: what is counted below is asked for the Drive page's list alone.
        await _drive.WaitUntilAsync(() => service.GetState().InvitationsLooked >= 1, "the look for invitations at sign-in");
        var said = ProtonDriveSharing.InvitationsAtMost + 500;
        var detailsAsked = 0;
        _drive.Proton.AnswerWith = request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/shares/invitations", StringComparison.Ordinal))
            {
                // The first, said five times over, then the rest: more than are taken, on one page.
                var ids = Enumerable.Repeat(0, 5).Concat(Enumerable.Range(0, said)).Select(i => (JsonNode)new JsonObject { ["InvitationID"] = $"made-up-{i}" });

                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(new JsonObject { ["Code"] = 1000, ["Invitations"] = new JsonArray([.. ids]), ["More"] = false }.ToJsonString(), Encoding.UTF8, "application/json"),
                };
            }

            if (path.Contains("/shares/invitations/made-up-", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref detailsAsked);

                return new HttpResponseMessage(System.Net.HttpStatusCode.UnprocessableEntity)
                {
                    Content = new StringContent(new JsonObject { ["Code"] = 2501, ["Error"] = "No such invitation" }.ToJsonString(), Encoding.UTF8, "application/json"),
                };
            }

            return null;
        };

        var listed = await service.ListInvitationsAsync(Ct);
        Assert.Equal(ProtonDriveSharing.InvitationsAtMost, listed.Count);
        Assert.Equal(ProtonDriveSharing.InvitationsAtMost, listed.Select(i => i.Id).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(ProtonDriveSharing.InvitationsAtMost, Volatile.Read(ref detailsAsked));
    }
}
