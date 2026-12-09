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
/// encrypted to a key pinned for the editor's address (so a server cannot pair the user's signature on one person's
/// invitation with an address of its choosing);</item>
/// <item>the editor signed the share's session key with that pinned key, in the member's context, when they accepted.</item>
/// </list>
/// <para>
/// A viewer is not taken: a viewer makes nothing. Someone proven stays proven after they are taken off the share
/// (<see cref="PinnedKeys"/>); only addresses whose keys are pinned can be, so a key swapped in later never counts.
/// </para>
/// </remarks>
internal sealed partial class ProtonDriveSharing
{
    /// <summary>Read and write, as Proton numbers a member's permissions: an editor (6) or an administrator (22).</summary>
    private const int WritePermission = 2;

    /// <summary>Members of the user's shares looked at in one look already, proven or not: not looked at again until the next.</summary>
    private readonly HashSet<string> _membersSeen = new(StringComparer.Ordinal);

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
                if (Text(member, "Email") is not { Length: > 0 and <= 320 } email
                    || api.Pins.IsMember(email)
                    || Number(member, "Permissions") is not { } permissions || (permissions & WritePermission) == 0
                    || Text(member, "InviterEmail") is not { Length: > 0 } inviter
                    || Bytes(member, "KeyPacket") is not { Length: > 0 } keyPacket
                    || Bytes(member, "KeyPacketSignature") is not { Length: > 0 } keyPacketSignature
                    || Bytes(member, "SessionKeySignature") is not { Length: > 0 } sessionKeySignature)
                {
                    continue;
                }

                var seen = string.Join("\n", shareId, email.ToLowerInvariant(), Convert.ToBase64String(keyPacket), Convert.ToBase64String(keyPacketSignature), Convert.ToBase64String(sessionKeySignature));
                lock (_membersSeen)
                {
                    if (!_membersSeen.Add(seen))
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
                if (await IsProvenAsync(editor.Email, editor.Inviter, editor.KeyPacket, editor.KeyPacketSignature, editor.SessionKeySignature, exported, keys, cancellationToken).ConfigureAwait(false))
                {
                    api.Pins.MarkMember(editor.Email);
                    proven++;
                }
            }
            catch (Exception ex) when (ex is PgpException or InvalidDataException or FormatException)
            {
                // Not proven.
            }
        }

        return proven;
    }

    /// <summary>Whether a member of one of the user's shares is proven by what they and the user signed (see above).</summary>
    internal static async Task<bool> IsProvenAsync(
        string email,
        string inviter,
        byte[] keyPacket,
        byte[] keyPacketSignature,
        byte[] sessionKeySignature,
        byte[] sessionKey,
        TrustedAddressKeys keys,
        CancellationToken cancellationToken)
    {
        // Invited by the user: by one of the user's own addresses, signed with a key of it that counts.
        if (await keys.OwnAddressAsync(inviter, cancellationToken).ConfigureAwait(false) is null)
        {
            return false;
        }

        var mine = await keys.GetPublicKeysForEmailAddressAsync(inviter, cancellationToken).ConfigureAwait(false);
        using (var context = PgpVerificationContext.Create(InviterContext))
        {
            if (mine.Count == 0 || PgpVerifier.Verify(keyPacket, keyPacketSignature, new PgpKeyRing([.. mine]), PgpEncoding.None, context).Status != PgpVerificationStatus.Ok)
            {
                return false;
            }
        }

        // To the editor's address: encrypted to a key pinned for it, and nothing else.
        var theirs = (await keys.OthersKeysAsync(email, cancellationToken).ConfigureAwait(false)).Select(k => k.Key).ToList();
        if (theirs.Count == 0)
        {
            return false;
        }

        var theirIds = theirs.SelectMany(OpenPgpPackets.KeyIds).ToHashSet();
        if (!OpenPgpPackets.RecipientKeyIds(keyPacket).All(theirIds.Contains))
        {
            return false;
        }

        // Accepted by the editor, with that key.
        using var memberContext = PgpVerificationContext.Create(MemberContext);

        return PgpVerifier.Verify(sessionKey, sessionKeySignature, new PgpKeyRing(theirs), PgpEncoding.None, memberContext).Status == PgpVerificationStatus.Ok;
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
