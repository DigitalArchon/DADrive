// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using System.Text.Json.Nodes;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;
using Proton.Cryptography.Pgp;

namespace DADrive.Core.Tests;

/// <summary>
/// Sharing with people by their Proton address, both ways, on the stand-in Drive: what an invitation gives the person
/// invited is opened with their key, as their apps would; and an invitation to the user is read, checked against
/// who it says it is from, and accepted in the user's name. A friend's keys are made by the test.
/// </summary>
public sealed class SharingPeopleTests : IDisposable
{
    private const string Friend = "friend@proton.me";

    private readonly ProtonDriveHarness _drive = new();
    private readonly PgpPrivateKey _friendKey = PgpPrivateKey.Generate("friend", Friend, KeyGenerationAlgorithm.Default);

    public SharingPeopleTests()
    {
        var friendPublic = Encoding.ASCII.GetString(_friendKey.ToPublic().ToBytes(PgpEncoding.AsciiArmor));
        _drive.Proton.KeysDirectory = email => string.Equals(email, Friend, StringComparison.OrdinalIgnoreCase) ? friendPublic : null;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _friendKey.Dispose();
        _drive.Dispose();
    }

    private async Task<(DADriveService Service, string FileId)> FileOnDriveAsync()
    {
        var service = await _drive.StartServiceAsync();
        var folder = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Plans", Ct);
        var sources = Directory.CreateDirectory(_drive.Folder.Combine("sources")).FullName;
        await File.WriteAllTextAsync(Path.Combine(sources, "plan.txt"), "the plan", Ct);
        var upload = service.StartUpload(Path.Combine(sources, "plan.txt"), folder);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Single(t => t.Id == upload).Status == ActivityStatus.Done, "uploaded");

        return (service, (await service.ListDriveAsync(folder, Ct)).Single(i => i.Name == "plan.txt").Id);
    }

    private static byte[] AfterKeyPackets(byte[] message) => message[OpenPgpPackets.KeyPacketsLength(message)..];

    [Fact]
    public async Task An_invitation_gives_the_person_the_item_through_their_own_key_in_the_users_name()
    {
        var (service, fileId) = await FileOnDriveAsync();
        await using var _s = service;

        var invited = await service.ShareWithAsync(fileId, " " + Friend + " ", editor: true, Ct);
        Assert.Equal((Friend, true, true), (invited.Email, invited.Editor, invited.Pending));
        var share = _drive.Proton.Drive.ItemShares.Values.Single(s => s.RootLinkId == fileId);
        var invitation = share.Invitations.Values.Single();
        Assert.Equal(6, invitation["Permissions"]!.GetValue<int>());

        // What the friend's apps do with it: the share's key through their own key, and the item's name through that.
        var keyPacket = Convert.FromBase64String(invitation["KeyPacket"]!.GetValue<string>());
        using var sessionKey = PgpDecrypter.DecryptSessionKey(keyPacket, new PgpPrivateKeyRing([_friendKey]));
        var passphrase = PgpDecrypter.Decrypt(AfterKeyPackets(OpenPgpPackets.Dearmor(share.Made["SharePassphrase"]!.GetValue<string>())), sessionKey);
        using var shareKey = PgpPrivateKey.ImportAndUnlock(Encoding.ASCII.GetBytes(share.Made["ShareKey"]!.GetValue<string>()), passphrase, PgpEncoding.AsciiArmor);
        var node = _drive.Proton.Drive.Find(fileId)!;
        var name = Encoding.UTF8.GetString(PgpDecrypter.Decrypt(
            [.. Convert.FromBase64String(share.Made["NameKeyPacket"]!.GetValue<string>()), .. AfterKeyPackets(OpenPgpPackets.Dearmor(node.Name))],
            new PgpPrivateKeyRing([shareKey])));
        Assert.Equal("plan.txt", name);

        // Signed by the user, in the sense Proton's apps check it in.
        using (var addressKey = _drive.Proton.UnlockedAddressKey())
        using (var context = PgpVerificationContext.Create(ProtonDriveSharing.InviterContext))
        {
            Assert.Equal(PgpVerificationStatus.Ok, PgpVerifier.Verify(keyPacket, Convert.FromBase64String(invitation["KeyPacketSignature"]!.GetValue<string>()), new PgpKeyRing(addressKey.ToPublic()), PgpEncoding.None, context).Status);
        }

        // The item's name is not given to Proton for its email.
        Assert.Null(share.EmailDetails?["ItemName"]);
        Assert.DoesNotContain("plan.txt", share.EmailDetails?.ToJsonString() ?? string.Empty, StringComparison.Ordinal);

        // Made a viewer instead, its email sent once more, then made an editor again.
        await service.ChangeRoleAsync(fileId, invited.Id, pending: true, editor: false, Ct);
        Assert.Equal(4, invitation["Permissions"]!.GetValue<int>());
        Assert.False((await service.ListPeopleAsync(fileId, Ct)).Single().Editor);
        await service.ResendInvitationAsync(fileId, invited.Id, Ct);
        Assert.Equal([invited.Id], share.EmailsSentAgain);
        await service.ChangeRoleAsync(fileId, invited.Id, pending: true, editor: true, Ct);
        Assert.True((await service.ListPeopleAsync(fileId, Ct)).Single().Editor);

        // Listed, and withdrawn.
        Assert.Equal([(Friend, true)], (await service.ListPeopleAsync(fileId, Ct)).Select(p => (p.Email, p.Pending)));
        await service.RemovePersonAsync(fileId, invited.Id, pending: true, Ct);
        Assert.Empty(await service.ListPeopleAsync(fileId, Ct));
        Assert.Empty(_drive.Proton.Unexpected);
    }

    [Fact]
    public async Task A_share_the_server_says_is_an_items_is_used_only_if_it_was_made_for_that_item()
    {
        // Found by the review of 6 December (finding 1): the folder's share, signed by the user, passed for the file's,
        // and a link or an invitation to the file gave the whole folder.
        var (service, fileId) = await FileOnDriveAsync();
        await using var _s = service;
        var folderId = (await service.ListDriveAsync(service.DriveRoot()!, Ct)).Single(i => i.Name == "Plans").Id;
        await service.ShareWithAsync(folderId, Friend, editor: false, Ct);
        var drive = _drive.Proton.Drive;
        var folderShare = drive.ItemShares.Values.Single();

        // The server says the file is the top of the folder's share, and the share, read, says so too.
        drive.SharingSaidOf[fileId] = folderShare.Id;
        drive.ShareSaidToBeOf[folderShare.Id] = fileId;

        Assert.Contains("not one made for it", (await Assert.ThrowsAsync<ServiceException>(() => service.CreateDriveLinkAsync(fileId, null, null, Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("not one made for it", (await Assert.ThrowsAsync<ServiceException>(() => service.ShareWithAsync(fileId, Friend, editor: true, Ct))).Message, StringComparison.Ordinal);
        Assert.Empty(folderShare.Urls);
        Assert.Single(folderShare.Invitations);
    }

    [Fact]
    public async Task Who_is_not_on_Proton_or_is_no_address_is_not_invited_and_neither_is_an_encrypted_item()
    {
        var (service, fileId) = await FileOnDriveAsync();
        await using var _s = service;

        Assert.Contains("not a Proton address", (await Assert.ThrowsAsync<ServiceException>(() => service.ShareWithAsync(fileId, "someone@example.com", false, Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("not an email address", (await Assert.ThrowsAsync<ServiceException>(() => service.ShareWithAsync(fileId, "no address", false, Ct))).Message, StringComparison.Ordinal);
        Assert.Empty(_drive.Proton.Drive.ItemShares.Values.SelectMany(s => s.Invitations.Values));
    }

    /// <summary>An invitation to the user from the friend, to a file on the friend's Drive, as Proton's API gives one.</summary>
    private void InvitationFromFriend(string id, string itemName, PgpPrivateKey signer)
    {
        using var addressKey = _drive.Proton.UnlockedAddressKey();
        using var shareKey = PgpPrivateKey.Generate("Drive key", "no-reply@proton.me", KeyGenerationAlgorithm.Default);
        var passphrase = Encoding.ASCII.GetBytes(Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
        using var sessionKey = PgpSessionKey.Generate();

        // The share's passphrase, encrypted under a session key that the invitation gives the user's key.
        var passphraseMessage = PgpEncrypter.Encrypt(passphrase, new EncryptionSecrets(new PgpKeyRing(_friendKey.ToPublic()), sessionKey), PgpEncoding.AsciiArmor);
        using var keyPacketStream = new MemoryStream();
        sessionKey.ToKeyPackets(new PgpKeyRing(addressKey.ToPublic()), keyPacketStream);
        var keyPacket = keyPacketStream.ToArray();
        using var context = PgpSigningContext.Create(ProtonDriveSharing.InviterContext, isCritical: true);
        var signature = PgpSigner.Sign(keyPacket, new PgpPrivateKeyRing([signer]), PgpEncoding.None, SigningOutputType.SignatureOnly, signingContext: context);
        var name = PgpEncrypter.Encrypt(Encoding.UTF8.GetBytes(itemName), shareKey.ToPublic(), PgpEncoding.AsciiArmor);

        _drive.Proton.Drive.IncomingInvitations[id] = new FakeDrive.Incoming
        {
            Invitation = new JsonObject
            {
                ["InvitationID"] = id,
                ["InviterEmail"] = Friend,
                ["InviteeEmail"] = FakeProton.Email,
                ["Permissions"] = 4,
                ["KeyPacket"] = Convert.ToBase64String(keyPacket),
                ["KeyPacketSignature"] = Convert.ToBase64String(signature),
                ["CreateTime"] = 1_796_000_000,
            },
            Share = new JsonObject
            {
                ["ShareID"] = "friends-share",
                ["VolumeID"] = "friends-volume",
                ["ShareKey"] = Encoding.ASCII.GetString(shareKey.Lock(passphrase).ToBytes(PgpEncoding.AsciiArmor)),
                ["Passphrase"] = Encoding.ASCII.GetString(passphraseMessage),
                ["CreatorEmail"] = Friend,
                ["ShareTargetType"] = 1,
            },
            Link = new JsonObject { ["LinkID"] = "friends-file", ["Type"] = 2, ["Name"] = Encoding.ASCII.GetString(name), ["MIMEType"] = "text/plain" },
        };
    }

    [Fact]
    public async Task An_invitation_to_the_user_is_read_checked_against_its_sender_and_accepted_in_the_users_name()
    {
        await using var service = await _drive.StartServiceAsync();
        InvitationFromFriend("invitation-a", "holiday photos.zip", _friendKey);
        using (var stranger = PgpPrivateKey.Generate("stranger", Friend, KeyGenerationAlgorithm.Default))
        {
            InvitationFromFriend("invitation-b", "not from the friend.txt", stranger);
        }

        var invitations = (await service.ListInvitationsAsync(Ct)).OrderBy(i => i.Id, StringComparer.Ordinal).ToList();
        Assert.Equal(
            [("invitation-a", Friend, "holiday photos.zip", true), ("invitation-b", Friend, "not from the friend.txt", false)],
            invitations.Select(i => (i.Id, i.From, i.Name, i.Verified)));
        Assert.All(invitations, i => Assert.False(i.Editor));

        // Accepted: the session key the invitation gave, signed by the user, in the sense Proton checks it in.
        await service.AcceptInvitationAsync("invitation-a", invitations[0].Token, Ct);
        var accepted = _drive.Proton.Drive.IncomingInvitations["invitation-a"];
        Assert.Equal("accepted", accepted.Answer);
        using (var addressKey = _drive.Proton.UnlockedAddressKey())
        using (var sessionKey = PgpDecrypter.DecryptSessionKey(Convert.FromBase64String(accepted.Invitation["KeyPacket"]!.GetValue<string>()), new PgpPrivateKeyRing([addressKey])))
        using (var context = PgpVerificationContext.Create(ProtonDriveSharing.MemberContext))
        {
            Assert.Equal(PgpVerificationStatus.Ok, PgpVerifier.Verify(sessionKey.Export(), Convert.FromBase64String(accepted.SessionKeySignature!), new PgpKeyRing(addressKey.ToPublic()), PgpEncoding.None, context).Status);
        }

        // Declined.
        await service.DeclineInvitationAsync("invitation-b", Ct);
        Assert.Equal("rejected", _drive.Proton.Drive.IncomingInvitations["invitation-b"].Answer);
        Assert.Empty(await service.ListInvitationsAsync(Ct));
    }
}
