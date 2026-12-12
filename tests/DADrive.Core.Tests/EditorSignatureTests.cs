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
    public async Task A_real_editors_proof_shown_under_another_address_does_not_make_a_key_the_server_lists_there_trusted()
    {
        var (service, folder) = await SharedFolderAsync();
        await using var _ = service;

        // An address the user never met, for which the server lists the friend's real key and one of its own.
        using var serverKey = ServerCrypto.NewKey(Stranger);
        var friend = ServerCrypto.ArmoredPublicKey(_friendKey);
        var both = friend + ServerCrypto.ArmoredPublicKey(serverKey);
        Drive.Proton.KeysDirectory = email =>
            string.Equals(email, Friend, StringComparison.OrdinalIgnoreCase) ? friend
            : string.Equals(email, Stranger, StringComparison.OrdinalIgnoreCase) ? both
            : null;

        // The friend's real membership, every signature in it genuine, shown under that address.
        Accepted(folder, _friendKey, member => member["Email"] = Stranger);

        var planted = ServerCrypto.PlantFile(Server, folder, "planted.txt", "x"u8.ToArray(), serverKey, Stranger);
        Assert.True((await ListedAsync(service, folder, planted.Id)).Held);
    }

    [Fact]
    public async Task A_real_editor_is_still_read_with_their_own_key_when_the_server_lists_another_beside_it()
    {
        // Listed from the first meeting on: the friend's key and one of the server's.
        using var serverKey = ServerCrypto.NewKey(Friend);
        var both = ServerCrypto.ArmoredPublicKey(_friendKey) + ServerCrypto.ArmoredPublicKey(serverKey);
        Drive.Proton.KeysDirectory = email => string.Equals(email, Friend, StringComparison.OrdinalIgnoreCase) ? both : null;

        var (service, folder) = await SharedFolderAsync();
        await using var _ = service;
        Accepted(folder, _friendKey);

        // What the friend signed reads; what the other key signed in the friend's name does not, though it is pinned
        // for the address just the same: it was not what the user's invitation went to, nor did it accept.
        var real = ServerCrypto.PlantFile(Server, folder, "real.txt", "x"u8.ToArray(), _friendKey, Friend);
        var planted = ServerCrypto.PlantFile(Server, folder, "planted.txt", "x"u8.ToArray(), serverKey, Friend);
        Assert.False((await ListedAsync(service, folder, real.Id)).Held);
        Assert.True((await ListedAsync(service, folder, planted.Id)).Held);
    }

    [Fact]
    public async Task An_editor_whose_keys_could_not_be_had_at_the_first_look_is_proven_by_a_later_one()
    {
        Drive.EditorLooksApart = TimeSpan.FromMilliseconds(200);
        var (service, folder) = await SharedFolderAsync();
        Accepted(folder, _friendKey);
        var file = ServerCrypto.PlantFile(Server, folder, "a.txt", "x"u8.ToArray(), _friendKey, Friend);

        // DA Drive starts again (what the directory listed is asked for anew), and the directory gives no answer for
        // the friend's address while the shares are first looked through.
        var directory = Drive.Proton.KeysDirectory;
        Drive.Proton.KeysDirectory = _ => null;
        await using var again = await RestartAsync(service);
        Assert.True((await ListedAsync(again, folder, file.Id)).Held);

        // It answers again: a later look proves the friend, without DA Drive being started once more.
        Drive.Proton.KeysDirectory = directory;
        await Drive.WaitUntilAsync(async () => !(await ListedAsync(again, folder, file.Id)).Held, "the editor proven by a later look");
    }

    [Fact]
    public async Task The_key_directory_is_not_asked_again_for_each_signature_in_a_folder_an_editor_filled()
    {
        var (service, folder) = await SharedFolderAsync();
        Accepted(folder, _friendKey);
        for (var i = 0; i < 20; i++)
        {
            ServerCrypto.PlantFile(Server, folder, $"file {i}.txt", "x"u8.ToArray(), _friendKey, Friend);
        }

        // Started again, so that nothing is known of the friend's keys but what is pinned.
        await using var again = await RestartAsync(service);
        int Asked() => Drive.Proton.Requests.Count(r => r.Uri.AbsolutePath.EndsWith("/keys/all", StringComparison.Ordinal));
        var before = Asked();
        var listed = await again.ListDriveAsync(folder, Ct);

        // Each file has eight signatures in the friend's name: 161 requests, before the answer was kept.
        Assert.Equal((20, 0), (listed.Count, listed.Count(i => i.Held)));
        Assert.InRange(Asked() - before, 1, 2);
    }

    [Fact]
    public async Task A_proven_editors_new_key_counts_once_the_user_says_it_is_theirs()
    {
        var (service, folder) = await SharedFolderAsync();
        await using var _ = service;
        Accepted(folder, _friendKey);
        var before = ServerCrypto.PlantFile(Server, folder, "before.txt", "x"u8.ToArray(), _friendKey, Friend);
        Assert.False((await ListedAsync(service, folder, before.Id)).Held);

        // The friend makes a new key; Proton lists both. What the new one signs is held: nothing proves it theirs.
        using var newKey = ServerCrypto.NewKey(Friend);
        var both = ServerCrypto.ArmoredPublicKey(_friendKey) + ServerCrypto.ArmoredPublicKey(newKey);
        Drive.Proton.KeysDirectory = email => string.Equals(email, Friend, StringComparison.OrdinalIgnoreCase) ? both : null;
        await using var again = await RestartAsync(service);
        var after = ServerCrypto.PlantFile(Server, folder, "after.txt", "x"u8.ToArray(), newKey, Friend);
        Assert.True((await ListedAsync(again, folder, after.Id)).Held);
        Assert.False((await ListedAsync(again, folder, before.Id)).Held);

        // The user's word that the new key is the friend's: it counts as an editor's too.
        await again.TrustChangedKeysAsync(Friend, Ct);
        await Drive.WaitUntilAsync(async () => !(await ListedAsync(again, folder, after.Id)).Held, "what the new key signed read");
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

    [Fact]
    public async Task An_address_the_server_lists_as_a_member_is_not_pinned_unless_its_keys_prove_something()
    {
        var (service, folder) = await SharedFolderAsync();
        await using var _ = service;

        // A member made up under a stranger's address, beside the user's real signatures on the friend's invitation; the
        // key directory lists a key of the server's for the stranger.
        using var serverKey = ServerCrypto.NewKey(Stranger);
        var friend = ServerCrypto.ArmoredPublicKey(_friendKey);
        Drive.Proton.KeysDirectory = email =>
            string.Equals(email, Friend, StringComparison.OrdinalIgnoreCase) ? friend
            : string.Equals(email, Stranger, StringComparison.OrdinalIgnoreCase) ? ServerCrypto.ArmoredPublicKey(serverKey)
            : null;
        Accepted(folder, _friendKey, member => member["Email"] = Stranger);
        var planted = ServerCrypto.PlantFile(Server, folder, "planted.txt", "x"u8.ToArray(), serverKey, Stranger);
        Assert.True((await ListedAsync(service, folder, planted.Id)).Held);

        // Met for real later, with the stranger's own key: the first meeting, not a change of keys from the server's.
        Drive.Proton.KeysDirectory = email => string.Equals(email, Stranger, StringComparison.OrdinalIgnoreCase) ? ServerCrypto.ArmoredPublicKey(_strangerKey) : null;
        var other = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Other", Ct);
        await service.ShareWithAsync(other, Stranger, editor: false, Ct);
        Assert.Empty(service.GetState().ChangedKeys!);
    }

    [Fact]
    public async Task An_item_signed_in_a_name_never_proven_does_not_have_the_shares_looked_through_each_time_it_is_read()
    {
        Drive.EditorLooksApart = TimeSpan.FromMilliseconds(100);
        var (service, folder) = await SharedFolderAsync();
        await using var _ = service;
        var planted = ServerCrypto.PlantFile(Server, folder, "planted.txt", "x"u8.ToArray(), _strangerKey, Stranger);

        var before = Looks();
        var until = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < until)
        {
            Assert.True((await ListedAsync(service, folder, planted.Id)).Held);
            await Task.Delay(50, Ct);
        }

        // Read about thirty times in two seconds: looked through after 0, 0.1, 0.3, 0.7 and 1.5 seconds at most, not
        // every 0.1 seconds.
        Assert.InRange(Looks() - before, 1, 6);
    }

    // --- With the setting that checks roles: an editor counts only where DA Drive made them one, or the user says so.

    private async Task CheckRolesAsync(DADriveService service, bool on) =>
        await service.UpdateSettingsAsync(service.GetState().Settings with { CheckEditorRoles = on }, Ct);

    private int Looks() => Drive.Log.Lines.Count(l => l.Contains("Looked through the shared items for editors", StringComparison.Ordinal));

    /// <summary>
    /// Roles are checked from now on, and the look through the shares that turning the setting on starts is over.
    /// </summary>
    /// <remarks>
    /// Turning the setting on only starts that look. A read that comes while it is under way is told "not proven" at
    /// once (the look goes through the shares once more, and what was held is read again), so a test that has someone
    /// accept and reads their file straight away saw it held whenever the look was slower than the test: on a loaded
    /// machine (With_roles_checked_an_editor_DA_Drive_made_one_reads, 12 December 2026). A test whose next read is to
    /// start a look of its own, and wait for it, turns the setting on with this.
    /// </remarks>
    private async Task RolesCheckedAndLookedAsync(DADriveService service)
    {
        var before = Looks();
        await CheckRolesAsync(service, on: true);
        await Drive.WaitUntilAsync(() => Looks() > before, "the look that turning the setting on starts, over");
    }

    /// <summary>
    /// Waits until what someone made reads. The look's last line is written just before the look is given up, so a
    /// read may still find it taken: it is then held for now, and read again once the look has gone through once more.
    /// </summary>
    private Task ReadsAsync(DADriveService service, string folderId, string id) =>
        Drive.WaitUntilAsync(async () => !(await ListedAsync(service, folderId, id)).Held, "what the editor made reads");

    [Fact]
    public async Task With_roles_checked_an_editor_DA_Drive_made_one_reads()
    {
        var (service, folder) = await SharedFolderAsync();
        await using var _ = service;
        await RolesCheckedAndLookedAsync(service);
        Accepted(folder, _friendKey);

        var file = ServerCrypto.PlantFile(Server, folder, "a.txt", "x"u8.ToArray(), _friendKey, Friend);
        await ReadsAsync(service, folder, file.Id);
        Assert.Empty(service.GetState().EditorsToConfirm!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task With_roles_checked_a_viewer_the_server_says_is_an_editor_is_held_and_asked_about(bool editor)
    {
        var (service, folder) = await SharedFolderAsync(editor: false);
        await using var _ = service;
        await CheckRolesAsync(service, on: true);
        Accepted(folder, _friendKey, member => member["Permissions"] = 6);

        var file = ServerCrypto.PlantFile(Server, folder, "a.txt", "x"u8.ToArray(), _friendKey, Friend);
        Assert.True((await ListedAsync(service, folder, file.Id)).Held);
        await Drive.WaitUntilAsync(() => service.GetState().EditorsToConfirm is [Friend], "asked about the friend");

        await service.AnswerAboutEditorAsync(Friend, editor, Ct);
        Assert.Empty(service.GetState().EditorsToConfirm!);
        if (editor)
        {
            await Drive.WaitUntilAsync(async () => !(await ListedAsync(service, folder, file.Id)).Held, "what the friend made read");
        }
        else
        {
            // Not asked again, after DA Drive starts again too.
            await using var again = await RestartAsync(service);
            await CheckRolesAsync(again, on: true);
            Assert.True((await ListedAsync(again, folder, file.Id)).Held);
            Assert.Empty(again.GetState().EditorsToConfirm!);
        }
    }

    [Fact]
    public async Task Roles_checked_later_take_back_an_editor_DA_Drive_did_not_make_until_the_user_says()
    {
        var (service, folder) = await SharedFolderAsync(editor: false);
        await using var _ = service;
        Accepted(folder, _friendKey, member => member["Permissions"] = 6);
        var file = ServerCrypto.PlantFile(Server, folder, "a.txt", "x"u8.ToArray(), _friendKey, Friend);
        Assert.False((await ListedAsync(service, folder, file.Id)).Held);

        await CheckRolesAsync(service, on: true);
        Assert.True((await ListedAsync(service, folder, file.Id)).Held);
        await Drive.WaitUntilAsync(() => service.GetState().EditorsToConfirm is [Friend], "asked about the friend");

        // Off again: as before.
        await CheckRolesAsync(service, on: false);
        Assert.Empty(service.GetState().EditorsToConfirm!);
        Assert.False((await ListedAsync(service, folder, file.Id)).Held);
    }

    [Fact]
    public async Task With_roles_checked_making_a_viewer_an_editor_in_DA_Drive_is_the_users_word()
    {
        var (service, folder) = await SharedFolderAsync(editor: false);
        await using var _ = service;
        await CheckRolesAsync(service, on: true);
        var member = Accepted(folder, _friendKey);
        var file = ServerCrypto.PlantFile(Server, folder, "a.txt", "x"u8.ToArray(), _friendKey, Friend);
        Assert.True((await ListedAsync(service, folder, file.Id)).Held);

        var person = (await service.ListPeopleAsync(folder, Ct)).Single(p => p.Email == Friend);
        await service.ChangeRoleAsync(folder, person.Id, person.Pending, editor: true, Ct, person.Email);
        Assert.Equal(6, Server.ItemShares.Values.Single(s => s.RootLinkId == folder).Members[member["MemberID"]!.GetValue<string>()]["Permissions"]!.GetValue<int>());
        await Drive.WaitUntilAsync(async () => !(await ListedAsync(service, folder, file.Id)).Held, "what the friend made read");
    }

    /// <summary>
    /// Review of 1.0.0-beta.3: whom the user made an editor was asked of the server again, by the person's ID, when
    /// they clicked. A server that named another address for that ID then had that one noted as made an editor by the
    /// user. The address the user was shown is noted, and the server is not asked.
    /// </summary>
    [Fact]
    public async Task With_roles_checked_making_someone_an_editor_notes_the_address_the_user_was_shown_whatever_the_server_names_then()
    {
        var (service, folder) = await SharedFolderAsync(editor: false);
        await using var _ = service;
        await CheckRolesAsync(service, on: true);
        var member = Accepted(folder, _friendKey);
        var file = ServerCrypto.PlantFile(Server, folder, "a.txt", "x"u8.ToArray(), _friendKey, Friend);
        var person = (await service.ListPeopleAsync(folder, Ct)).Single(p => p.Email == Friend);

        // While the user's click is under way, the server says that person is someone else.
        member["Email"] = Stranger;
        await service.ChangeRoleAsync(folder, person.Id, person.Pending, editor: true, Ct, person.Email);
        member["Email"] = Friend;

        await Drive.WaitUntilAsync(async () => !(await ListedAsync(service, folder, file.Id)).Held, "what the friend made read");
        Assert.Empty(service.GetState().EditorsToConfirm!);
    }

    /// <summary>
    /// Review of 1.0.0-beta.3: the user's own addresses were compared as given, others' keys kept under the address
    /// trimmed and in lower case. A member shown under the user's address with a space after it was not taken for the
    /// user's own, and its key was kept, and asked about, under the user's own address.
    /// (<see cref="PinnedKeysTests"/> has the spelling that needs no space.)
    /// </summary>
    [Fact]
    public async Task A_member_shown_under_a_spelling_of_the_users_own_address_is_neither_proven_nor_asked_about()
    {
        var mine = FakeProton.Email + " ";
        var friend = ServerCrypto.ArmoredPublicKey(_friendKey);
        var stranger = ServerCrypto.ArmoredPublicKey(_strangerKey);
        Drive.Proton.KeysDirectory = email =>
            string.Equals(email, Friend, StringComparison.OrdinalIgnoreCase) || email == mine ? friend
            : string.Equals(email, Stranger, StringComparison.OrdinalIgnoreCase) ? stranger
            : null;

        var (service, folder) = await SharedFolderAsync(editor: false);
        await using var _ = service;
        await RolesCheckedAndLookedAsync(service);
        Accepted(folder, _friendKey, member =>
        {
            member["Email"] = mine;
            member["Permissions"] = 6;
        });

        // Something signed in a name never proven has the shares looked through; the listing waits for that look.
        var planted = ServerCrypto.PlantFile(Server, folder, "planted.txt", "x"u8.ToArray(), _strangerKey, Stranger);
        Assert.True((await ListedAsync(service, folder, planted.Id)).Held);
        Assert.Empty(service.GetState().EditorsToConfirm!);

        // And what the member's key signs under that spelling is not the user's.
        var theirs = ServerCrypto.PlantFile(Server, folder, "theirs.txt", "x"u8.ToArray(), _friendKey, mine);
        Assert.True((await ListedAsync(service, folder, theirs.Id)).Held);
        Assert.Empty(service.GetState().EditorsToConfirm!);
    }

    /// <summary>
    /// Review of 1.0.0-beta.3: the user's signature covers an invitation's key packet, not whom it was for. One member's
    /// invitation and acceptance, shown under another address too that lists the member's key, proved under each: each
    /// was pinned, and asked about. An invitation proves under one address.
    /// </summary>
    [Fact]
    public async Task One_invitation_shown_under_two_addresses_proves_under_one()
    {
        var friend = ServerCrypto.ArmoredPublicKey(_friendKey);
        Drive.Proton.KeysDirectory = email =>
            string.Equals(email, Friend, StringComparison.OrdinalIgnoreCase) || string.Equals(email, Stranger, StringComparison.OrdinalIgnoreCase) ? friend : null;

        var (service, folder) = await SharedFolderAsync();
        await using var _ = service;
        await RolesCheckedAndLookedAsync(service);
        var member = Accepted(folder, _friendKey);
        var again = (JsonObject)member.DeepClone();
        again["MemberID"] = "member-again";
        again["Email"] = Stranger;
        Server.ItemShares.Values.Single(s => s.RootLinkId == folder).Members["member-again"] = again;

        var file = ServerCrypto.PlantFile(Server, folder, "a.txt", "x"u8.ToArray(), _friendKey, Friend);
        await ReadsAsync(service, folder, file.Id);
        Assert.Empty(service.GetState().EditorsToConfirm!);
    }

    /// <summary>
    /// Review of 1.0.0-beta.3: turning the setting on asked about someone DA Drive did not make an editor only when
    /// something of theirs was next read. The shares are looked through when it is turned on.
    /// </summary>
    [Fact]
    public async Task Turning_roles_on_asks_about_an_editor_DA_Drive_did_not_make_without_waiting_for_their_next_change()
    {
        var (service, folder) = await SharedFolderAsync(editor: false);
        await using var _ = service;
        Accepted(folder, _friendKey, member => member["Permissions"] = 6);
        var file = ServerCrypto.PlantFile(Server, folder, "a.txt", "x"u8.ToArray(), _friendKey, Friend);
        Assert.False((await ListedAsync(service, folder, file.Id)).Held);

        await CheckRolesAsync(service, on: true);
        await Drive.WaitUntilAsync(() => service.GetState().EditorsToConfirm is [Friend], "asked about the friend, nothing of theirs read since");
    }

    /// <summary>
    /// Found by the lab run of the review of 1.0.0-beta.3: a read that came while the shares were being looked through
    /// was told "not proven" and left at that. If the look had passed the share before the item's signer became a
    /// member of it, nothing looked again until the held items' hourly reading. The look goes through once more.
    /// </summary>
    [Fact]
    public async Task Someone_who_accepts_while_the_shares_are_being_looked_through_is_seen_when_that_look_ends()
    {
        var (service, folder) = await SharedFolderAsync(editor: false);
        await using var _ = service;

        // The look that turning the setting on starts has read who the folder is shared with (nobody yet), and waits.
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Drive.Proton.HoldAnswer = request =>
        {
            if (request.Method != HttpMethod.Get || !request.RequestUri!.AbsolutePath.EndsWith("/members", StringComparison.Ordinal))
            {
                return null;
            }

            reading.TrySetResult();

            return release.Task;
        };
        await CheckRolesAsync(service, on: true);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        Drive.Proton.HoldAnswer = null;

        // Meanwhile the friend accepts, and something of theirs is read.
        Accepted(folder, _friendKey, member => member["Permissions"] = 6);
        var file = ServerCrypto.PlantFile(Server, folder, "a.txt", "x"u8.ToArray(), _friendKey, Friend);
        Assert.True((await ListedAsync(service, folder, file.Id)).Held);

        release.SetResult();
        await Drive.WaitUntilAsync(() => service.GetState().EditorsToConfirm is [Friend], "asked about the friend by the look that was under way");
    }

    /// <summary>
    /// Found by the lab run of the review of 1.0.0-beta.3: the look that turning the setting on starts counted as the
    /// look of that minute, so someone who accepted just afterwards was not looked for when their first file was read.
    /// </summary>
    [Fact]
    public async Task Someone_who_accepts_just_after_roles_were_turned_on_is_asked_about_when_their_first_file_is_read()
    {
        var (service, folder) = await SharedFolderAsync(editor: false);
        await using var _ = service;
        await RolesCheckedAndLookedAsync(service);

        Accepted(folder, _friendKey, member => member["Permissions"] = 6);
        var file = ServerCrypto.PlantFile(Server, folder, "a.txt", "x"u8.ToArray(), _friendKey, Friend);
        Assert.True((await ListedAsync(service, folder, file.Id)).Held);
        await Drive.WaitUntilAsync(() => service.GetState().EditorsToConfirm is [Friend], "asked about the friend");
    }
}
