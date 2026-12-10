// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Proton.Cryptography.Pgp;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// Who the user's own shares are shared with as editors, proven from what was signed when they were invited and when
/// they accepted: what they then make or change in the user's Drive is checked against their keys, not held.
/// </summary>
/// <remarks>
/// <para>
/// An editor's rename, new version or new file is signed with the editor's key. DA Drive trusts no one else's key in
/// the user's Drive on the server's word (review of 6 December, finding 3), so each was held as unreadable (found live
/// on 9 December 2026). An editor is proven one here, without trusting the server, by three things together:
/// </para>
/// <list type="bullet">
/// <item>the share is the item's own, and was made by the user (its passphrase signed by the user's key);</item>
/// <item>the key packet that gave the editor the share's key was signed by the user, in the inviter's context, and is
/// encrypted to a key pinned for the editor's address (so a server can pair the user's signature on one person's
/// invitation only with an address that person's own key is pinned for: see below on what that leaves);</item>
/// <item>the editor signed the share's session key with that same pinned key, in the member's context, when they accepted.</item>
/// </list>
/// <para>
/// What is proven is that key, and only it is then trusted in the user's Drive: not the address, whose other pinned
/// keys are whatever the server listed when the address was first met. (Until the review of 10 December the address
/// was taken: a server that listed a real editor's key and one of its own for an address of its choosing, and showed
/// that editor's signatures under it, had its own key count.) One key must both be what the user's invitation was
/// encrypted to and have signed the acceptance; a signing key cannot be put under another's key, as a subkey that
/// signs must itself sign its binding, which Proton's library checks.
/// </para>
/// <para>
/// What the user signed is the invitation's key packet, not whom it was for. The address comes in only through the
/// pins, and the first time an address is met its keys are the server's word; so a server working with someone the
/// user invited can show that person's invitation and acceptance under another address it lists that person's key
/// for, if DA Drive never met that address (invited elsewhere) or met it with that key already planted. The key
/// that then counts is that invitee's, never one the server made alone. An invitation proves under one address while
/// DA Drive runs; tying each invitation DA Drive makes to the address it was made for, for good, is still to come.
/// </para>
/// <para>
/// A viewer is not taken: a viewer makes nothing. Whether a member is an editor or a viewer is the server's word,
/// though: nothing signed says which. With the user's setting on (<see cref="PinnedKeys.CheckRoles"/>), a proven
/// editor counts only where DA Drive made them one, or the user says so when asked. Someone proven stays proven after they are taken off the share
/// (<see cref="PinnedKeys"/>); a key swapped in later counts only on the user's word that it is the person's.
/// </para>
/// </remarks>
internal sealed partial class ProtonDriveSharing
{
    /// <summary>Read and write, as Proton numbers a member's permissions: an editor (6) or an administrator (22).</summary>
    private const int WritePermission = 2;

    /// <summary>
    /// Members of the user's shares whose signatures are settled, by what was signed: proven, or not invited by the user
    /// at all (which the same signatures never will show). Not looked at again. One not proven for a reason that may
    /// pass (the key directory gave no answer, their keys wait for the user's word) is looked at again by the next look:
    /// remembered too, an editor stayed unproven, and their work held, until DA Drive was started again (review of 10
    /// December).
    /// </summary>
    private readonly HashSet<string> _membersSettled = new(StringComparer.Ordinal);

    /// <summary>How many are remembered at most; beyond that, all are looked at again.</summary>
    private const int MostSettled = 10_000;

    /// <summary>
    /// Under which address each invitation (its key packet, by hash) proved a key, while DA Drive runs: an invitation
    /// is one person's, so it proves under one address only. The user's signature covers the key packet, not the
    /// address it was for; a server could show one member's invitation and acceptance under any number of addresses
    /// that list that member's key, and have each pinned, and asked about (review of 1.0.0-beta.3). Which address
    /// comes first is still the server's word: see the manual on what the role setting does not close.
    /// </summary>
    private readonly Dictionary<string, string> _invitationOf = new(StringComparer.Ordinal);

    /// <summary>
    /// Looks through the items the user shares for editors not proven yet, and pins each that is proven (see above).
    /// One item that cannot be looked at does not stop the others.
    /// </summary>
    public async Task ProveMembersAsync(CancellationToken cancellationToken)
    {
        var keys = Keys();
        var proven = 0;
        await foreach (var id in EnumerateSharedAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                proven += await ProveMembersOfAsync(id, keys, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Not this item's members, this time.
                Logger().LogInformation("The people an item is shared with could not be checked: {ExceptionType}", ex.GetType().Name);
            }
        }

        Logger().LogInformation("Looked through the shared items for editors: {Count} newly proven", proven);
    }

    private async Task<int> ProveMembersOfAsync(string id, TrustedAddressKeys keys, CancellationToken cancellationToken)
    {
        var (shareId, _) = await SharingOfAsync(id, cancellationToken).ConfigureAwait(false);
        if (shareId is null)
        {
            return 0;
        }

        var editors = new List<(string Key, string Email, string Inviter, byte[] KeyPacket, byte[] KeyPacketSignature, byte[] SessionKeySignature)>();
        using (var members = await SendAsync(HttpMethod.Get, $"v2/shares/{Escape(shareId)}/members", null, cancellationToken).ConfigureAwait(false))
        {
            foreach (var member in ListOf(members.RootElement, "Members"))
            {
                // The address must have the shape of one: it is kept, and shown to the user when they are asked about it.
                if (AddressOrNone(Text(member, "Email")) is not { Length: > 0 } email
                    || Number(member, "Permissions") is not { } permissions || (permissions & WritePermission) == 0
                    || Text(member, "InviterEmail") is not { Length: > 0 } inviter
                    || Bytes(member, "KeyPacket") is not { Length: > 0 } keyPacket
                    || Bytes(member, "KeyPacketSignature") is not { Length: > 0 } keyPacketSignature
                    || Bytes(member, "SessionKeySignature") is not { Length: > 0 } sessionKeySignature)
                {
                    continue;
                }

                // With whether roles are checked: turned on, those settled before are looked at again, to be asked about.
                // Kept as a hash: the fields are the server's, of any length, and thousands are remembered. With who
                // invited, which decides it too: a record once shown with another inviter stayed settled as not the user's.
                var seen = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join(
                    "\n",
                    api.Pins.CheckRoles ? "roles" : "proof",
                    shareId,
                    AddressName.Normalized(email),
                    AddressName.Normalized(inviter),
                    Convert.ToBase64String(keyPacket),
                    Convert.ToBase64String(keyPacketSignature),
                    Convert.ToBase64String(sessionKeySignature)))));
                lock (_membersSettled)
                {
                    if (_membersSettled.Contains(seen))
                    {
                        continue;
                    }
                }

                editors.Add((seen, email, inviter, keyPacket, keyPacketSignature, sessionKeySignature));
            }
        }

        if (editors.Count == 0)
        {
            return 0;
        }

        // The share must be the item's own, and the user's (its passphrase signed by them): its session key is what each
        // editor signed when they accepted.
        var secrets = await SecretsAsync(id, cancellationToken).ConfigureAwait(false);
        using var sessionKey = await SharePassphraseAsync(shareId, id, secrets, cancellationToken).ConfigureAwait(false);
        var exported = sessionKey.Export().ToArray();
        var proven = 0;
        foreach (var editor in editors)
        {
            try
            {
                // An invitation that proved a key under another address is not looked at under this one.
                var invitation = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(editor.KeyPacket));
                lock (_membersSettled)
                {
                    if (_invitationOf.TryGetValue(invitation, out var owner) && owner != AddressName.Normalized(editor.Email))
                    {
                        continue;
                    }
                }

                var theirs = await ProvenKeysAsync(editor.Email, editor.Inviter, editor.KeyPacket, editor.KeyPacketSignature, editor.SessionKeySignature, exported, keys, cancellationToken).ConfigureAwait(false);
                if (theirs is { Count: 0 })
                {
                    // Not now: looked at again by the next look.
                    continue;
                }

                // Kept as proven either way; with roles checked, counted only on the user's word (asked about if not yet).
                if (theirs is not null)
                {
                    lock (_membersSettled)
                    {
                        if (_invitationOf.Count >= MostSettled)
                        {
                            _invitationOf.Clear();
                        }

                        _invitationOf.TryAdd(invitation, AddressName.Normalized(editor.Email));
                    }

                    var newly = api.Pins.MarkMember(editor.Email, theirs);
                    if (api.Pins.EditorOnUsersWord(editor.Email, shareId) && newly)
                    {
                        proven++;
                    }
                }

                lock (_membersSettled)
                {
                    if (_membersSettled.Count >= MostSettled)
                    {
                        _membersSettled.Clear();
                    }

                    _membersSettled.Add(editor.Key);
                }
            }
            catch (Exception ex) when (ex is PgpException or InvalidDataException or FormatException)
            {
                // Not proven, this time.
            }
        }

        return proven;
    }

    /// <summary>
    /// The keys of a member of one of the user's shares that are proven theirs by what they and the user signed (see
    /// above), by fingerprint. None if none is for now (their keys are not to be had, or not trusted yet); null if the
    /// user did not invite them, which nothing changes.
    /// </summary>
    internal static async Task<IReadOnlyList<string>?> ProvenKeysAsync(
        string email,
        string inviter,
        byte[] keyPacket,
        byte[] keyPacketSignature,
        byte[] sessionKeySignature,
        byte[] sessionKey,
        TrustedAddressKeys keys,
        CancellationToken cancellationToken)
    {
        // Invited by the user: by one of the user's own addresses, signed with a key of it that counts. And someone
        // else: one of the user's own addresses is no editor to prove (only the user's own keys answer for it).
        if (await keys.OwnAddressAsync(inviter, cancellationToken).ConfigureAwait(false) is null
            || await keys.OwnAddressAsync(email, cancellationToken).ConfigureAwait(false) is not null)
        {
            return null;
        }

        var mine = await keys.GetPublicKeysForEmailAddressAsync(inviter, cancellationToken).ConfigureAwait(false);
        if (mine.Count == 0)
        {
            return [];
        }

        using (var context = PgpVerificationContext.Create(InviterContext))
        {
            if (PgpVerifier.Verify(keyPacket, keyPacketSignature, new PgpKeyRing([.. mine]), PgpEncoding.None, context).Status != PgpVerificationStatus.Ok)
            {
                return null;
            }
        }

        // One key listed for the editor's address that the invitation is encrypted to, and nothing else, and that signed
        // the acceptance: each key on its own, so that one key's part does not stand in for another's. Looked for among
        // the keys listed before the address is pinned: a server could otherwise have any number of addresses pinned as
        // first met by listing them as members beside one real invitation's signatures (review of 10 December).
        var recipients = OpenPgpPackets.RecipientKeyIds(keyPacket);
        var proven = new List<string>();
        foreach (var key in await keys.ListedKeysAsync(email, cancellationToken).ConfigureAwait(false))
        {
            var ids = OpenPgpPackets.KeyIds(key);
            if (!recipients.All(ids.Contains))
            {
                continue;
            }

            using var memberContext = PgpVerificationContext.Create(MemberContext);
            if (PgpVerifier.Verify(sessionKey, sessionKeySignature, new PgpKeyRing([key]), PgpEncoding.None, memberContext).Status == PgpVerificationStatus.Ok)
            {
                proven.Add(OpenPgpPackets.Fingerprint(key));
            }
        }

        if (proven.Count == 0)
        {
            return [];
        }

        // And of those, only keys pinned for the address (pinned now, if it is met for the first time).
        var pinned = (await keys.OthersKeysAsync(email, cancellationToken).ConfigureAwait(false)).Select(k => OpenPgpPackets.Fingerprint(k.Key)).ToHashSet(StringComparer.Ordinal);

        return [.. proven.Where(pinned.Contains)];
    }

    private ILogger Logger() => (ILogger?)api.Services.GetService<ILoggerFactory>()?.CreateLogger<ProtonDriveSharing>() ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    /// <summary>A base64 field, or null if it is missing or not base64.</summary>
    private static byte[]? Bytes(JsonElement element, string name)
    {
        if (Text(element, name) is not { Length: > 0 } text)
        {
            return null;
        }

        try
        {
            return Convert.FromBase64String(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
