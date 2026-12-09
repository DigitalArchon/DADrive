// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using System.Text.Json.Nodes;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;
using Proton.Cryptography.Pgp;

namespace DADrive.Core.Tests;

/// <summary>
/// What an editor makes in a folder the user shared with them is signed with the editor's key. It reads in the user's
/// Drive once the editor is proven one (the user's signature on what invited them, to their pinned key, and theirs on
/// accepting), and only then: an address the server merely lists keys for still signs nothing in the user's Drive
/// (review of 6 December, finding 3). Found live on 9 December 2026, where all of an editor's work was held.
/// </summary>
public sealed class EditorSignatureTests : HostileServerTestsBase, IDisposable
{
    private const string Friend = "friend@proton.me";
    private const string Stranger = "stranger@proton.me";

    private readonly PgpPrivateKey _friendKey = ServerCrypto.NewKey(Friend);
    private readonly PgpPrivateKey _strangerKey = ServerCrypto.NewKey(Stranger);

    public EditorSignatureTests()
    {
        var friend = Encoding.ASCII.GetString(_friendKey.ToPublic().ToBytes(PgpEncoding.AsciiArmor));
        var stranger = Encoding.ASCII.GetString(_strangerKey.ToPublic().ToBytes(PgpEncoding.AsciiArmor));
        Drive.Proton.KeysDirectory = email =>
            string.Equals(email, Friend, StringComparison.OrdinalIgnoreCase) ? friend
            : string.Equals(email, Stranger, StringComparison.OrdinalIgnoreCase) ? stranger
            : null;
    }

    public new void Dispose()
    {
        _friendKey.Dispose();
        _strangerKey.Dispose();
        base.Dispose();
    }

    /// <summary>
    /// The invitation to <paramref name="folderId"/> accepted, as Proton's apps accept one: the share's session key,
    /// opened with the invitee's key, signed with it; the invitation becomes a member. <paramref name="change"/> lets a
    /// test make the member what a server might say instead.
    /// </summary>
    private JsonObject Accepted(string folderId, PgpPrivateKey memberKey, Action<JsonObject>? change = null)
    {
        var share = Server.ItemShares.Values.Single(s => s.RootLinkId == folderId);
        var (id, invitation) = share.Invitations.Single();
        var keyPacket = Convert.FromBase64String(invitation["KeyPacket"]!.GetValue<string>());
        using var sessionKey = PgpDecrypter.DecryptSessionKey(keyPacket, new PgpPrivateKeyRing([memberKey]));
        using var context = PgpSigningContext.Create(ProtonDriveSharing.MemberContext, isCritical: true);
        var signature = PgpSigner.Sign(sessionKey.Export(), new PgpPrivateKeyRing([memberKey]), PgpEncoding.None, SigningOutputType.SignatureOnly, signingContext: context);

        var member = new JsonObject
        {
            ["MemberID"] = "member-" + id,
            ["InviterEmail"] = invitation["InviterEmail"]!.DeepClone(),
            ["Email"] = invitation["InviteeEmail"]!.DeepClone(),
            ["Permissions"] = invitation["Permissions"]!.DeepClone(),
            ["KeyPacket"] = invitation["KeyPacket"]!.DeepClone(),
            ["KeyPacketSignature"] = invitation["KeyPacketSignature"]!.DeepClone(),
            ["SessionKeySignature"] = Convert.ToBase64String(signature),
            ["CreateTime"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        change?.Invoke(member);
        share.Invitations.Remove(id);
        share.Members[member["MemberID"]!.GetValue<string>()] = member;

        return member;
    }

    private async Task<(DADriveService Service, string FolderId)> SharedFolderAsync(bool editor = true)
    {
        var service = await Drive.StartServiceAsync();
        var folder = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Plans", Ct);
        await service.ShareWithAsync(folder, Friend, editor, Ct);

        return (service, folder);
    }

    private async Task<DriveItemInfo> ListedAsync(DADriveService service, string folderId, string id) =>
        (await service.ListDriveAsync(folderId, Ct)).Single(i => i.Id == id);

    [Fact]
    public async Task A_file_an_editor_made_in_a_folder_the_user_shared_with_them_reads()
    {
        var (service, folder) = await SharedFolderAsync();
        await using var _ = service;
        Accepted(folder, _friendKey);

        var file = ServerCrypto.PlantFile(Server, folder, "from the friend.txt", "the friend's notes"u8.ToArray(), _friendKey, Friend);
        var listed = await ListedAsync(service, folder, file.Id);
        Assert.Equal(("from the friend.txt", false), (listed.Name, listed.Held));

        var into = Directory.CreateDirectory(Drive.Folder.Combine("downloads")).FullName;
        var transfer = service.StartDownload(file.Id, listed.Name, into);
        await Drive.WaitUntilAsync(() => service.GetState().Transfers.Single(t => t.Id == transfer).Status is ActivityStatus.Done, "downloaded");
        Assert.Equal("the friend's notes", await File.ReadAllTextAsync(Path.Combine(into, listed.Name), Ct));
    }

    [Fact]
    public async Task A_file_signed_by_someone_only_invited_or_never_invited_is_held()
    {
        var (service, folder) = await SharedFolderAsync();
        await using var _ = service;

        // Invited, not accepted: nothing they signed is proven theirs to make here.
        var invited = ServerCrypto.PlantFile(Server, folder, "early.txt", "x"u8.ToArray(), _friendKey, Friend);
        Assert.True((await ListedAsync(service, folder, invited.Id)).Held);

        // Never invited, though Proton lists keys for the address: the server's word alone.
        var planted = ServerCrypto.PlantFile(Server, folder, "planted.txt", "x"u8.ToArray(), _strangerKey, Stranger);
        Assert.True((await ListedAsync(service, folder, planted.Id)).Held);
    }

    [Fact]
    public async Task A_member_the_server_made_up_from_the_users_signature_on_someone_elses_invitation_is_not_trusted()
    {
        var (service, folder) = await SharedFolderAsync();
        await using var _ = service;

        // The user's real signature, on the key packet to the friend's key, put under another address that "accepted".
        Accepted(folder, _friendKey, member =>
        {
            member["Email"] = Stranger;
            using var sessionKey = PgpDecrypter.DecryptSessionKey(Convert.FromBase64String(member["KeyPacket"]!.GetValue<string>()), new PgpPrivateKeyRing([_friendKey]));
            using var context = PgpSigningContext.Create(ProtonDriveSharing.MemberContext, isCritical: true);
            member["SessionKeySignature"] = Convert.ToBase64String(PgpSigner.Sign(sessionKey.Export(), new PgpPrivateKeyRing([_strangerKey]), PgpEncoding.None, SigningOutputType.SignatureOnly, signingContext: context));
        });

        var planted = ServerCrypto.PlantFile(Server, folder, "planted.txt", "x"u8.ToArray(), _strangerKey, Stranger);
        Assert.True((await ListedAsync(service, folder, planted.Id)).Held);
    }

    [Fact]
    public async Task A_member_whose_acceptance_is_not_signed_with_their_pinned_key_is_not_trusted()
    {
        var (service, folder) = await SharedFolderAsync();
        await using var _ = service;

        // The server says the friend accepted, but the acceptance is signed by a key of its own.
        using var serverKey = ServerCrypto.NewKey(Friend);
        Accepted(folder, _friendKey, member =>
        {
            using var sessionKey = PgpDecrypter.DecryptSessionKey(Convert.FromBase64String(member["KeyPacket"]!.GetValue<string>()), new PgpPrivateKeyRing([_friendKey]));
            using var context = PgpSigningContext.Create(ProtonDriveSharing.MemberContext, isCritical: true);
            member["SessionKeySignature"] = Convert.ToBase64String(PgpSigner.Sign(sessionKey.Export(), new PgpPrivateKeyRing([serverKey]), PgpEncoding.None, SigningOutputType.SignatureOnly, signingContext: context));
        });
        var unsigned = ServerCrypto.PlantFile(Server, folder, "a.txt", "x"u8.ToArray(), _friendKey, Friend);
        Assert.True((await ListedAsync(service, folder, unsigned.Id)).Held);
    }

    [Fact]
    public async Task A_member_whose_invitation_was_signed_by_a_key_not_the_users_is_not_trusted()
    {
        var (service, folder) = await SharedFolderAsync();
        await using var _ = service;
        using var serverKey = ServerCrypto.NewKey(FakeProton.Email);
        Accepted(folder, _friendKey, member =>
        {
            using var context = PgpSigningContext.Create(ProtonDriveSharing.InviterContext, isCritical: true);
            member["KeyPacketSignature"] = Convert.ToBase64String(PgpSigner.Sign(Convert.FromBase64String(member["KeyPacket"]!.GetValue<string>()), new PgpPrivateKeyRing([serverKey]), PgpEncoding.None, SigningOutputType.SignatureOnly, signingContext: context));
        });

        var file = ServerCrypto.PlantFile(Server, folder, "a.txt", "x"u8.ToArray(), _friendKey, Friend);
        Assert.True((await ListedAsync(service, folder, file.Id)).Held);
    }

    [Fact]
    public async Task A_viewer_makes_nothing_so_what_is_signed_in_a_viewers_name_is_held()
    {
        var (service, folder) = await SharedFolderAsync(editor: false);
        await using var _ = service;
        Accepted(folder, _friendKey);

        var file = ServerCrypto.PlantFile(Server, folder, "a.txt", "x"u8.ToArray(), _friendKey, Friend);
        Assert.True((await ListedAsync(service, folder, file.Id)).Held);
    }

    [Fact]
    public async Task What_an_editor_made_still_reads_after_they_are_taken_off_the_share_and_the_service_restarts()
    {
        var (service, folder) = await SharedFolderAsync();
        var member = Accepted(folder, _friendKey);
        var file = ServerCrypto.PlantFile(Server, folder, "kept.txt", "kept"u8.ToArray(), _friendKey, Friend);
        Assert.False((await ListedAsync(service, folder, file.Id)).Held);

        // Taken off (the owner's choice: what they made while an editor stays readable).
        await service.RemovePersonAsync(folder, member["MemberID"]!.GetValue<string>(), pending: false, Ct);
        await using var again = await RestartAsync(service);
        Assert.False((await ListedAsync(again, folder, file.Id)).Held);
    }

    [Fact]
    public async Task A_file_an_editor_made_in_a_shared_sync_folder_arrives_here()
    {
        var (service, local, remote) = await SyncedEmptyFolderAsync();
        await using var _ = service;
        await service.ShareWithAsync(remote, Friend, editor: true, Ct);
        Accepted(remote, _friendKey);

        ServerCrypto.PlantFile(Server, remote, "from the friend.txt", "the friend's notes"u8.ToArray(), _friendKey, Friend);
        var copy = Path.Combine(local, "from the friend.txt");
        await Drive.WaitUntilAsync(async () => File.Exists(copy) && await File.ReadAllTextAsync(copy, Ct) == "the friend's notes", "the editor's file downloaded");
        Assert.Empty(service.GetState().HeldDriveItems ?? []);
    }
}
