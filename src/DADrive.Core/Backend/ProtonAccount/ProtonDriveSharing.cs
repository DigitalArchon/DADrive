// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DADrive.Ipc;
using Microsoft.Extensions.DependencyInjection;
using Proton.Cryptography.Pgp;
using Proton.Cryptography.Srp;
using Proton.Drive.Sdk;
using Proton.Drive.Sdk.Nodes;
using Proton.Drive.Sdk.Shares;
using Proton.Sdk;
using Proton.Drive.Sdk.Sync.Client.Configuration;
using Proton.Drive.Sdk.Sync.Client.Sdk;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// Public links to items on the Drive, as Proton's own apps make them (ported from Proton's JavaScript SDK, which has
/// them; its C# SDK does not): a share of the item, and a link to the share with a password of its own.
/// </summary>
/// <remarks>
/// <para>
/// Proton's JavaScript SDK is Copyright (c) 2025-2026 Proton AG, under the MIT License (github.com/ProtonDriveApps/sdk,
/// LICENSE.md; the AppImage carries its text). What was taken from it is how the requests and the keys are put
/// together; the code here is DA Drive's own.
/// </para>
/// <para>
/// What the link opens is guarded by its password, which the server never sees: it is the part of the address after
/// <c>#</c>, which browsers do not send. The share's passphrase is encrypted with a key made from it (Proton's key
/// password: bcrypt of the password and a salt), and the server is given an SRP verifier, so that it can check a
/// visitor knows the password without learning it. The password is also kept on the Drive, encrypted to the user's own
/// address key, so that the link can be shown again on any of the user's devices.
/// </para>
/// <para>
/// The share of an item is made here only for a link. One made before (by the web app, or another device) is used
/// only if its passphrase was signed by the user's own address key: one the server made up could hand the item's
/// keys to someone else. A link is never logged.
/// </para>
/// </remarks>
internal sealed partial class ProtonDriveSharing(ProtonApi api, string volumeId)
{
    /// <summary>The length of the password Proton's apps make for a link (letters and digits).</summary>
    internal const int GeneratedPasswordLength = 12;

    private const string PasswordCharacters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    private const int LongestId = 256;

    /// <summary>Read only, for a link: the permission Proton's apps give a link by default.</summary>
    private const int ViewerPermissions = 4;

    /// <summary>A link's password is the generated one alone, or that and one of the user's after it.</summary>
    private const int FlagsGenerated = 2;

    private const int FlagsGeneratedAndCustom = 3;

    /// <summary>The link to an item, or null if it has none.</summary>
    public async Task<DriveLink?> GetLinkAsync(string id, CancellationToken cancellationToken)
    {
        var (shareId, urlId) = await SharingOfAsync(id, cancellationToken).ConfigureAwait(false);
        if (shareId is null || urlId is null)
        {
            return null;
        }

        var secrets = await SecretsAsync(id, cancellationToken).ConfigureAwait(false);
        (await SharePassphraseAsync(shareId, id, secrets, cancellationToken).ConfigureAwait(false)).Dispose();
        var url = await UrlOfAsync(shareId, urlId, cancellationToken).ConfigureAwait(false);
        if (url is null)
        {
            return null;
        }

        return ReadLink(url.Value, secrets).Link;
    }

    /// <summary>Makes a link to an item (and a share of it, if it has none), read only.</summary>
    /// <param name="password">A password of the user's, asked for besides the link (null for none).</param>
    public async Task<DriveLink> CreateLinkAsync(string id, DateTime? expiresUtc, string? password, CancellationToken cancellationToken)
    {
        var secrets = await SecretsAsync(id, cancellationToken).ConfigureAwait(false);
        var (shareId, urlId) = await SharingOfAsync(id, cancellationToken).ConfigureAwait(false);
        if (urlId is not null)
        {
            throw new ServiceException("This item has a link already.");
        }

        PgpSessionKey sharePassphrase;
        if (shareId is null)
        {
            (shareId, sharePassphrase) = await CreateShareAsync(id, secrets, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            sharePassphrase = await SharePassphraseAsync(shareId, id, secrets, cancellationToken).ConfigureAwait(false);
        }

        var generated = GeneratePassword();
        var body = await LinkCryptoAsync(generated + password, password is { Length: > 0 }, expiresUtc, secrets, sharePassphrase, cancellationToken).ConfigureAwait(false);
        body["CreatorEmail"] = secrets.AddressEmail;
        using var answer = await SendAsync(HttpMethod.Post, $"shares/{Escape(shareId)}/urls", body, cancellationToken).ConfigureAwait(false);
        var made = answer.RootElement.TryGetProperty("ShareURL", out var shareUrl) ? shareUrl : throw new InvalidDataException("Proton's answer holds no link");

        return new DriveLink(
            $"{PublicUrlOf(made)}#{generated}",
            DateTime.UtcNow,
            expiresUtc,
            password is { Length: > 0 });
    }

    /// <summary>
    /// Changes a link's expiry or the user's password for it; the link itself stays the same. Each is kept as it is
    /// where it is not to change: a link is made anew with both, and one left out was dropped (a password, an expiry),
    /// so that the link already sent worked under weaker settings (review of 6 December, finding 5).
    /// </summary>
    public async Task<DriveLink> UpdateLinkAsync(string id, DateTime? expiresUtc, string? password, bool keepExpiry, bool keepPassword, CancellationToken cancellationToken)
    {
        var secrets = await SecretsAsync(id, cancellationToken).ConfigureAwait(false);
        var (shareId, urlId) = await SharingOfAsync(id, cancellationToken).ConfigureAwait(false);
        if (shareId is null || urlId is null || await UrlOfAsync(shareId, urlId, cancellationToken).ConfigureAwait(false) is not { } url)
        {
            throw new ServiceException("This item has no link.");
        }

        using var sharePassphrase = await SharePassphraseAsync(shareId, id, secrets, cancellationToken).ConfigureAwait(false);
        var (link, generated, custom) = ReadLink(url, secrets);
        if (generated is not { Length: GeneratedPasswordLength })
        {
            throw new ServiceException("This link was made in an older way, and cannot be changed: remove it and make a new one.");
        }

        if (keepExpiry)
        {
            expiresUtc = link.ExpiresUtc;
        }

        if (keepPassword)
        {
            password = custom;
        }

        var body = await LinkCryptoAsync(generated + password, password is { Length: > 0 }, expiresUtc, secrets, sharePassphrase, cancellationToken).ConfigureAwait(false);
        using var _ = await SendAsync(HttpMethod.Put, $"shares/{Escape(shareId)}/urls/{Escape(urlId)}", body, cancellationToken).ConfigureAwait(false);

        return link with { ExpiresUtc = expiresUtc, HasPassword = password is { Length: > 0 } };
    }

    /// <summary>Removes an item's link; the share goes too when nobody is invited to it.</summary>
    public async Task RemoveLinkAsync(string id, CancellationToken cancellationToken)
    {
        var (shareId, urlId) = await SharingOfAsync(id, cancellationToken).ConfigureAwait(false);
        if (shareId is null || urlId is null)
        {
            return;
        }

        await ThrowIfNotItsShareAsync(shareId, id, cancellationToken).ConfigureAwait(false);

        using (await SendAsync(HttpMethod.Delete, $"shares/{Escape(shareId)}/urls/{Escape(urlId)}", null, cancellationToken).ConfigureAwait(false))
        {
        }

        // Without Force, Proton refuses to remove a share that people are in: theirs stays.
        try
        {
            using var _ = await SendAsync(HttpMethod.Delete, $"shares/{Escape(shareId)}?Force=0", null, cancellationToken).ConfigureAwait(false);
        }
        catch (ServiceException)
        {
        }
    }

    /// <summary>Stops sharing an item: its link and everyone invited to it go.</summary>
    public async Task StopSharingAsync(string id, CancellationToken cancellationToken)
    {
        var (shareId, _) = await SharingOfAsync(id, cancellationToken).ConfigureAwait(false);
        if (shareId is null)
        {
            return;
        }

        await ThrowIfNotItsShareAsync(shareId, id, cancellationToken).ConfigureAwait(false);
        using var _ = await SendAsync(HttpMethod.Delete, $"shares/{Escape(shareId)}?Force=1", null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The items the user shares (by link or with people), by ID.</summary>
    public async IAsyncEnumerable<string> EnumerateSharedAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var prefix = volumeId + "~";
        await foreach (var uid in Client().EnumerateSharedNodeUidsAsync(cancellationToken).ConfigureAwait(false))
        {
            var text = uid.ToString();
            if (text.StartsWith(prefix, StringComparison.Ordinal) && text.Length - prefix.Length is > 0 and <= LongestId)
            {
                yield return text[prefix.Length..];
            }
        }
    }

    // --- People: invited to an item by their Proton address, and what others share with the user

    /// <summary>What an invitation is signed in the inviter's name for, in Proton's apps (a critical notation).</summary>
    internal const string InviterContext = "drive.share-member.inviter";

    /// <summary>What a member signs the share's session key in, accepting an invitation.</summary>
    internal const string MemberContext = "drive.share-member.member";

    /// <summary>A viewer and an editor, as Proton's API numbers them.</summary>
    private const int EditorPermissions = 6;

    /// <summary>
    /// Invites a Proton user to an item, as a viewer or an editor: the share's key is given to the key Proton has for
    /// their address, in the user's name (signed), and they see the item under "Shared with me" once they accept. The
    /// item's name is not sent along for Proton's invitation email: Proton would see it in plain.
    /// </summary>
    public async Task<DrivePerson> InviteAsync(string id, string email, bool editor, CancellationToken cancellationToken)
    {
        var secrets = await SecretsAsync(id, cancellationToken).ConfigureAwait(false);
        var keys = (await Keys().OthersKeysAsync(email, cancellationToken).ConfigureAwait(false)).Where(k => k.ForEncryption).Select(k => k.Key).ToList();
        if (keys.Count == 0)
        {
            throw new ServiceException(Keys().ChangedFor(email)
                ? $"The keys Proton lists for {email} have changed since DA Drive first met that address, so nothing is shared with it until you say the new keys are theirs (check with them first)."
                : $"{email} is not a Proton address that can be shared with: an item is shared only with people who have Proton.");
        }

        var (shareId, _) = await SharingOfAsync(id, cancellationToken).ConfigureAwait(false);
        PgpSessionKey sharePassphrase;
        if (shareId is null)
        {
            (shareId, sharePassphrase) = await CreateShareAsync(id, secrets, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            sharePassphrase = await SharePassphraseAsync(shareId, id, secrets, cancellationToken).ConfigureAwait(false);
        }

        using (sharePassphrase)
        {
            var keyPacket = KeyPacketBytes(sharePassphrase, keys[0]);
            using var context = PgpSigningContext.Create(InviterContext, isCritical: true);
            var signature = PgpSigner.Sign(keyPacket, new PgpPrivateKeyRing([secrets.AddressKey]), PgpEncoding.None, SigningOutputType.SignatureOnly, signingContext: context);
            var body = new JsonObject
            {
                ["Invitation"] = new JsonObject
                {
                    ["InviterEmail"] = secrets.AddressEmail,
                    ["InviteeEmail"] = email,
                    ["Permissions"] = editor ? EditorPermissions : ViewerPermissions,
                    ["KeyPacket"] = Convert.ToBase64String(keyPacket),
                    ["KeyPacketSignature"] = Convert.ToBase64String(signature),
                    ["ExternalInvitationID"] = null,
                },
                ["EmailDetails"] = new JsonObject(),
            };
            using var answer = await SendAsync(HttpMethod.Post, $"v2/shares/{Escape(shareId)}/invitations", body, cancellationToken).ConfigureAwait(false);
            api.Pins.MarkMet(email);
            if (editor)
            {
                api.Pins.GrantEditor(email, shareId);
            }

            return answer.RootElement.TryGetProperty("Invitation", out var made) && Person(made, pending: true) is { } person
                ? person
                : throw new InvalidDataException("Proton's answer holds no invitation");
        }
    }

    /// <summary>The people an item is shared with, and those invited to it who have not accepted yet.</summary>
    public async Task<IReadOnlyList<DrivePerson>> PeopleAsync(string id, CancellationToken cancellationToken)
    {
        var (shareId, _) = await SharingOfAsync(id, cancellationToken).ConfigureAwait(false);
        if (shareId is null)
        {
            return [];
        }

        await ThrowIfNotItsShareAsync(shareId, id, cancellationToken).ConfigureAwait(false);
        var people = new List<DrivePerson>();
        using (var members = await SendAsync(HttpMethod.Get, $"v2/shares/{Escape(shareId)}/members", null, cancellationToken).ConfigureAwait(false))
        {
            foreach (var member in ListOf(members.RootElement, "Members"))
            {
                if (Person(member, pending: false) is { } person)
                {
                    people.Add(person);
                }
            }
        }

        using (var invitations = await SendAsync(HttpMethod.Get, $"v2/shares/{Escape(shareId)}/invitations", null, cancellationToken).ConfigureAwait(false))
        {
            foreach (var invitation in ListOf(invitations.RootElement, "Invitations"))
            {
                if (Person(invitation, pending: true) is { } person)
                {
                    people.Add(person);
                }
            }
        }

        return people;
    }

    /// <summary>Takes someone off an item: an invitation is withdrawn, a member loses it.</summary>
    public async Task RemovePersonAsync(string id, DrivePerson person, CancellationToken cancellationToken)
    {
        var (shareId, _) = await SharingOfAsync(id, cancellationToken).ConfigureAwait(false);
        if (shareId is null)
        {
            return;
        }

        await ThrowIfNotItsShareAsync(shareId, id, cancellationToken).ConfigureAwait(false);
        using var _ = await SendAsync(HttpMethod.Delete, $"v2/shares/{Escape(shareId)}/{(person.Pending ? "invitations" : "members")}/{Escape(person.Id)}", null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Makes someone a viewer or an editor of an item: an invitation not accepted yet, or a member.</summary>
    public async Task ChangeRoleAsync(string id, DrivePerson person, bool editor, CancellationToken cancellationToken)
    {
        var (shareId, _) = await SharingOfAsync(id, cancellationToken).ConfigureAwait(false);
        if (shareId is null)
        {
            throw new ServiceException("This item is not shared with anyone.");
        }

        await ThrowIfNotItsShareAsync(shareId, id, cancellationToken).ConfigureAwait(false);
        // Whose role it is: the address the user was shown when they chose. Not asked of the server again by the person's
        // ID: it could name another address then, and have that one noted as made an editor by the user (review of
        // 1.0.0-beta.3). Without one, the role is changed and nothing is noted.
        var email = person.Email;
        if (editor && email.Length > 0)
        {
            // Pinned first, if the address was never met here (invited on Proton's website): the grant is kept with its keys.
            await Keys().OthersKeysAsync(email, cancellationToken).ConfigureAwait(false);
        }

        using var _ = await SendAsync(
            HttpMethod.Put,
            $"v2/shares/{Escape(shareId)}/{(person.Pending ? "invitations" : "members")}/{Escape(person.Id)}",
            new JsonObject { ["Permissions"] = editor ? EditorPermissions : ViewerPermissions },
            cancellationToken).ConfigureAwait(false);

        // Made an editor by the user, here: their word (made a viewer, what was granted stays, as a removed editor's does).
        if (editor && email.Length > 0)
        {
            Keys().LookAgainSoon();
            api.Pins.GrantEditor(email, shareId);
        }
    }

    /// <summary>Has Proton send the email of an invitation not accepted yet once more (it says only that something is shared).</summary>
    public async Task ResendInvitationAsync(string id, string invitationId, CancellationToken cancellationToken)
    {
        var (shareId, _) = await SharingOfAsync(id, cancellationToken).ConfigureAwait(false);
        if (shareId is null)
        {
            throw new ServiceException("This item is not shared with anyone.");
        }

        await ThrowIfNotItsShareAsync(shareId, id, cancellationToken).ConfigureAwait(false);
        using var _ = await SendAsync(HttpMethod.Post, $"v2/shares/{Escape(shareId)}/invitations/{Escape(invitationId)}/sendemail", null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The invitations to items others share with the user, not yet accepted: each with who it is from (when their
    /// signature on it is theirs, by the keys pinned for them) and the item's name, read with the key the invitation
    /// gives. One that cannot be read here is listed as such, to be declined: it was left out, and an invitation to
    /// another of the user's addresses with it (review of 6 December, finding 6).
    /// </summary>
    /// <param name="known">
    /// Invitations read before, by their IDs: those still listed are taken as they were, and not asked about again. The
    /// regular look for new invitations asked for every one's details, and their senders' keys, every ten minutes
    /// (review of 10 December). The Drive page reads each again.
    /// </param>
    /// <summary>The most invitations taken from Proton's list of them: far more than anyone has waiting.</summary>
    internal const int InvitationsAtMost = 1000;

    /// <summary>
    /// The longest name an invitation's item may have, in characters: Proton's names are 255 at most, and this leaves
    /// room. A longer one is not a name: the invitation is listed as one that cannot be read. The name is decrypted with
    /// keys the server gives, so it is the server's to choose, megabytes of it if it likes: a few such went to the app
    /// in one answer longer than it reads, and cut it off from the service each time Shared with me was opened (second
    /// review of 10 December).
    /// </summary>
    internal const int InvitationNameLongest = 1024;

    public async Task<IReadOnlyList<DriveInvitation>> InvitationsAsync(CancellationToken cancellationToken, IReadOnlyDictionary<string, DriveInvitation>? known = null)
    {
        // Each once, and no more than the most taken: counted as they are taken, not after a whole page, which holds as
        // many as the server likes to put in one answer (second review of 10 December).
        var ids = new List<string>();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        string? anchor = null;
        for (var page = 0; page < 50 && ids.Count < InvitationsAtMost; page++)
        {
            using var listed = await SendAsync(HttpMethod.Get, $"v2/shares/invitations?ShareTargetTypes[]=0&ShareTargetTypes[]=1&ShareTargetTypes[]=2{(anchor is null ? string.Empty : "&AnchorID=" + Escape(anchor))}", null, cancellationToken).ConfigureAwait(false);
            foreach (var invitation in ListOf(listed.RootElement, "Invitations"))
            {
                if (ids.Count >= InvitationsAtMost)
                {
                    break;
                }

                if (Text(invitation, "InvitationID") is { Length: > 0 and <= LongestId } invitationId && taken.Add(invitationId))
                {
                    ids.Add(invitationId);
                }
            }

            anchor = listed.RootElement.TryGetProperty("More", out var more) && more.ValueKind == JsonValueKind.True ? Text(listed.RootElement, "AnchorID") : null;
            if (anchor is null)
            {
                break;
            }
        }

        var found = new List<DriveInvitation>();
        var noMoreNow = false;
        foreach (var invitationId in ids)
        {
            if (known is not null && known.TryGetValue(invitationId, out var before))
            {
                found.Add(before);

                continue;
            }

            if (noMoreNow)
            {
                continue;
            }

            try
            {
                found.Add((await InvitationAsync(invitationId, cancellationToken).ConfigureAwait(false)).Invitation);
            }
            catch (Exception ex) when (MayPass(ex) && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                // Not read this time, for a reason that is not the invitation's and may pass: it is left out, and read
                // the next time. Listed as one that cannot be read, it was said on the desktop to be one that can only
                // be declined, once and for good, though a later look read it (second review of 10 December). Nothing
                // more is asked this time: what Proton refuses for now, it refuses for the next invitation too. (Being
                // stopped by whoever asked is not caught here, nor below: it ends the reading as it always did. A
                // refusal that comes just as the reading is stopped is one that may pass all the same.)
                noMoreNow = true;
            }
            catch (Exception ex) when (ex is InvalidDataException or ServiceException or FormatException or JsonException or PgpException)
            {
                // Wrong in itself (what it holds cannot be made out, or Proton says the request for it is wrong): listed
                // as one that cannot be read, so that it can be declined.
                found.Add(new DriveInvitation(invitationId, string.Empty, string.Empty, false, false, DateTime.UtcNow, false, string.Empty, Readable: false));
            }
        }

        return found;
    }

    /// <summary>
    /// A failure to read an invitation that is not the invitation's own, and may pass: Proton refusing for a reason of
    /// its own (it wants to see that a person is there, it no longer takes this version of the app, it is being
    /// worked on, too many requests, an error of its own), or not being reached. Only a refusal that says the request
    /// itself is wrong (<see cref="SaysTheRequestIsWrong"/>) is about the invitation.
    /// </summary>
    /// <remarks>
    /// Too many requests, a server error and no connection are tried again by Proton's own request handling, for
    /// longer than a look for invitations is given: those end the look at its limit, and seldom come this far. What
    /// does is what Proton answers at once.
    /// </remarks>
    internal static bool MayPass(Exception exception) => exception switch
    {
        ServiceException refused => refused.Data[RefusalStatusKey] is int && !SaysTheRequestIsWrong(refused),
        _ => exception is HttpRequestException or IOException or TimeoutException or OperationCanceledException or Proton.Sdk.Api.ProtonApiException,
    };

    /// <summary>
    /// Whether Proton's refusal says that what was asked is wrong: one of its answers 2000 to 2999 (a value that is not
    /// valid, something not allowed, something that does not exist), other than 2503 (it took Proton too long); or,
    /// where it gives no answer of its own, a status that says so (400, 404, 410, 422).
    /// </summary>
    private static bool SaysTheRequestIsWrong(ServiceException refused) => refused.Data[RefusalCodeKey] is int code
        ? code is >= 2000 and < 3000 and not 2503
        : refused.Data[RefusalStatusKey] is 400 or 404 or 410 or 422;

    /// <summary>A refusal by Proton, as its code number where it gave one (otherwise the status), with both noted for whoever must tell refusals apart.</summary>
    internal static ServiceException Refusal(int status, int? code)
    {
        var refused = new ServiceException($"Proton refused it (its answer: {code ?? status}).");
        refused.Data[RefusalStatusKey] = status;
        if (code is not null)
        {
            refused.Data[RefusalCodeKey] = code.Value;
        }

        return refused;
    }

    private const string RefusalStatusKey = "DADrive.RefusalStatus";

    private const string RefusalCodeKey = "DADrive.RefusalCode";

    /// <summary>
    /// Accepts an invitation, as it was shown: read again, and accepted only if it is still the same (the same key
    /// packet, from the same address, for the same share and item, verified as it was), with the keys of the address it
    /// is to. Accepting signed whatever the server gave at that moment (review of 6 December, finding 4). The share's
    /// session key, as given to the user's key, is signed by the user, and the item is theirs to open.
    /// </summary>
    /// <param name="token">What the invitation was when it was shown (<see cref="DriveInvitation.Token"/>).</param>
    public async Task AcceptInvitationAsync(string invitationId, string token, CancellationToken cancellationToken)
    {
        var read = await InvitationAsync(invitationId, cancellationToken).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(read.Invitation.Token), Encoding.ASCII.GetBytes(token ?? string.Empty)))
        {
            throw new ServiceException("This invitation has changed since it was shown (what it gives, whom it is from, or whether that is checked). Look at it again before you accept it.");
        }

        if (!read.Invitation.Readable || read.Mine is null)
        {
            throw new ServiceException("This invitation cannot be read here, so it cannot be accepted. Decline it, or ask whoever sent it to send it again.");
        }

        var mine = read.Mine;
        using var sessionKey = PgpDecrypter.DecryptSessionKey(read.KeyPacket, new PgpPrivateKeyRing([.. mine.Keys.Select(k => k.PrivateKey)]));
        using var context = PgpSigningContext.Create(MemberContext, isCritical: true);
        var signature = PgpSigner.Sign(sessionKey.Export(), new PgpPrivateKeyRing([mine.Keys[mine.PrimaryKeyIndex].PrivateKey]), PgpEncoding.None, SigningOutputType.SignatureOnly, signingContext: context);
        using var _ = await SendAsync(HttpMethod.Post, $"v2/shares/invitations/{Escape(invitationId)}/accept", new JsonObject { ["SessionKeySignature"] = Convert.ToBase64String(signature) }, cancellationToken).ConfigureAwait(false);
        if (read.Invitation.Verified)
        {
            api.Pins.MarkMet(read.Invitation.From);
        }
    }

    public async Task DeclineInvitationAsync(string invitationId, CancellationToken cancellationToken)
    {
        using var _ = await SendAsync(HttpMethod.Post, $"v2/shares/invitations/{Escape(invitationId)}/reject", null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The items others share with the user, by their IDs on the others' Drives ("volume~item").</summary>
    public async IAsyncEnumerable<string> EnumerateSharedWithMeAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var uid in SharedClient().EnumerateSharedWithMeNodeUidsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (uid.ToString() is { Length: > 0 and <= LongestId * 2 } text)
            {
                yield return text;
            }
        }
    }

    /// <summary>Leaves an item another shares with the user: it is no longer theirs to open.</summary>
    public async Task LeaveAsync(string uid, CancellationToken cancellationToken)
    {
        if (!NodeUid.TryParse(uid, out var parsed) || parsed is not { } node)
        {
            throw new ServiceException("That is not an item shared with you.");
        }

        await SharedClient().LeaveSharedNodeAsync(node, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The most items listed of what others share with the user (the top of "Shared with me").</summary>
    private const int SharedListedAtMost = 50_000;

    /// <summary>
    /// The most items of one folder another shares with the user that are read: more is refused, never cut short (a
    /// folder download took a listing cut short at 50,000 for the whole folder; review of 6 December, finding 7).
    /// </summary>
    private const int SharedFolderAtMost = FolderDownload.MostItems;

    /// <summary>
    /// The items others share with the user, as the Drive page shows items. One that cannot be read (or checked) is shown
    /// held, and the others as they are: one such failed the whole list (review of 6 December, finding 3).
    /// </summary>
    public async Task<IReadOnlyList<DriveItem>> SharedWithMeItemsAsync(CancellationToken cancellationToken)
    {
        var client = SharedClient();
        var uids = new List<NodeUid>();
        await foreach (var uid in client.EnumerateSharedWithMeNodeUidsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!IsOwn(uid))
            {
                uids.Add(uid);
            }

            if (uids.Count >= SharedListedAtMost)
            {
                break;
            }
        }

        return await ItemsOfAsync(client, uids, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>What is in a folder another shares with the user: all of it, or a refusal.</summary>
    public async Task<IReadOnlyList<DriveItem>> SharedFolderItemsAsync(string uid, CancellationToken cancellationToken)
    {
        var client = SharedClient();
        using var trust = TrustedAddressKeys.ForSharedContent();
        var access = await AccessAsync(uid, cancellationToken).ConfigureAwait(false);
        var folder = SharedUid(uid);
        var uids = new List<NodeUid>();
        var children = client.EnumerateFolderChildrenNodeUidsAsync(folder, cancellationToken).GetAsyncEnumerator(cancellationToken);
        try
        {
            while (true)
            {
                bool more;
                using (TrustedAddressKeys.ForSharedContent())
                {
                    more = await children.MoveNextAsync().ConfigureAwait(false);
                }

                if (!more)
                {
                    break;
                }

                if (uids.Count >= SharedFolderAtMost)
                {
                    throw new ServiceException($"This shared folder holds more than {SharedFolderAtMost:N0} items: too many to read in one go.");
                }

                uids.Add(children.Current);
            }
        }
        finally
        {
            await children.DisposeAsync().ConfigureAwait(false);
        }

        return await ItemsOfAsync(client, uids, cancellationToken, access.Editor).ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads a file another shares with the user, as any download is: checked by Proton's client block by block, held
    /// against the SHA-1 in its signed details where they were verified, to a local path that does not exist yet.
    /// </summary>
    public async Task<string> DownloadSharedAsync(string uid, string localFilePath, IProgress<double>? progress, CancellationToken cancellationToken, Action<string>? onNamed = null)
    {
        using var shared = TrustedAddressKeys.ForSharedContent();
        var client = SharedClient();
        if (await client.GetNodeAsync(SharedUid(uid), cancellationToken).ConfigureAwait(false) is not FileNode file)
        {
            throw new ServiceException("That is not a file shared with you.");
        }

        var revision = file.ActiveRevision;
        var size = revision.ClaimedSize ?? -1;
        var temporary = DownloadTemporary.For(localFilePath);
        var created = false;
        var named = false;
        string digest;
        try
        {
            using var downloader = await client.GetFileDownloaderAsync(revision.Uid, cancellationToken).ConfigureAwait(false);
            await using (var destination = new FileStream(temporary, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous }))
            {
                created = true;
                var room = DiskRoom.For(temporary);
                Sha1WriteStream.ThrowIfNoRoomFor(size, room);
                using var written = new Sha1WriteStream(destination, Sha1WriteStream.AtMostFor(size), room);
                await using (var controller = downloader.DownloadToStream(written, (done, total) => progress?.Report(total is > 0 ? Math.Clamp((double)done / total.Value, 0, 0.999) : 0), cancellationToken))
                {
                    await controller.Completion.ConfigureAwait(false);
                    if (controller.GetIsDownloadCompleteWithVerificationIssue())
                    {
                        throw new ServiceException("What came of this shared file could not be checked as it should be (its signature did not verify), so it was not kept.");
                    }
                }

                var sha1 = written.Digest();
                digest = Convert.ToHexStringLower(sha1);
                // Whenever the uploader signed one: not only where the server's own, unsigned "checksum verified" flag says so,
                // which a server could leave out to skip this (security review of 18 December).
                if (revision.ClaimedDigests is { Sha1: { } signed } && !Sha1WriteStream.Matches(sha1, signed))
                {
                    throw new ServiceException("The content that came is not what was signed for this version of the shared file, so it was not kept.");
                }

                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                destination.Flush(flushToDisk: true);
            }

            if (revision.ClaimedModificationTime is { } modified)
            {
                File.SetLastWriteTimeUtc(temporary, modified);
            }

            cancellationToken.ThrowIfCancellationRequested();
            DownloadTemporary.GiveName(temporary, localFilePath, () =>
            {
                named = true;
                onNamed?.Invoke(digest);
            });
        }
        finally
        {
            if (created && !named)
            {
                File.Delete(temporary);
            }
        }

        progress?.Report(1);

        return digest;
    }

    /// <summary>
    /// An item another shares with the user, by its ID ("volume~item"): never one of the user's own Drive, which is
    /// read only as the user's own (its signatures by the user's own keys alone).
    /// </summary>
    private NodeUid SharedUid(string uid) =>
        NodeUid.TryParse(uid, out var parsed) && parsed is { } node && !IsOwn(node) ? node : throw new ServiceException("That is not an item shared with you.");

    private bool IsOwn(NodeUid uid) => uid.ToString().StartsWith(volumeId + "~", StringComparison.Ordinal);

    /// <summary>How many items of others' Drives are asked for at once; a batch that fails is asked for item by item.</summary>
    private const int SharedBatch = 50;

    /// <summary>
    /// Items of others' Drives as the Drive page shows items: one that cannot be read or checked is shown held, and does
    /// not take the others with it (Proton's client fails a whole batch for one item).
    /// </summary>
    private async Task<IReadOnlyList<DriveItem>> ItemsOfAsync(ProtonDriveClient client, List<NodeUid> uids, CancellationToken cancellationToken, bool inheritedEditor = false)
    {
        using var shared = TrustedAddressKeys.ForSharedContent();
        var items = new List<DriveItem>();
        foreach (var batch in uids.Chunk(SharedBatch))
        {
            try
            {
                items.AddRange(await BatchOfAsync(client, batch, cancellationToken, inheritedEditor).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                foreach (var uid in batch)
                {
                    try
                    {
                        items.AddRange(await BatchOfAsync(client, [uid], cancellationToken, inheritedEditor).ConfigureAwait(false));
                    }
                    catch (Exception one) when (one is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        items.Add(new DriveItem(uid.ToString(), string.Empty, "Unreadable item", false, null, null, Held: true));
                    }
                }
            }
        }

        return items;
    }

    private async Task<List<DriveItem>> BatchOfAsync(ProtonDriveClient client, NodeUid[] uids, CancellationToken cancellationToken, bool inheritedEditor)
    {
        var items = new List<DriveItem>();
        await foreach (var node in client.EnumerateNodesAsync(uids.ToAsyncEnumerable(), cancellationToken).ConfigureAwait(false))
        {
            if (node.TrashTime is not null)
            {
                continue;
            }

            var id = node.Uid.ToString();
            var parent = node.ParentUid?.ToString() ?? string.Empty;
            var isFolder = node is not FileNode;
            if (!node.Name.TryGetValue(out var name) || string.IsNullOrEmpty(name))
            {
                items.Add(new DriveItem(id, parent, "Unreadable item", isFolder, null, null, Held: true));

                continue;
            }

            var editor = MayEdit(node, inheritedEditor);
            if (editor) _listedViewers.TryRemove(id, out _);
            else if (_listedViewers.Count < 10000) _listedViewers[id] = 0;
            items.Add(node is FileNode file
                ? new DriveItem(id, parent, name, false, file.ActiveRevision.ClaimedSize ?? file.ActiveRevision.StorageSize, file.ActiveRevision.ClaimedModificationTime, RevisionId: file.ActiveRevision.Uid.ToString(), SharedEditor: editor,
                    Sha1: file.ActiveRevision.ClaimedDigests is { Sha1: { Length: 20 } sha1 } ? Convert.ToHexStringLower(sha1.Span) : null)
                : new DriveItem(id, parent, name, true, null, null, SharedEditor: editor));
        }

        return items;
    }

    /// <summary>An invitation as read: what is shown, its key packet, and the user's own address it is to (null if none of theirs).</summary>
    private sealed record ReadInvitation(DriveInvitation Invitation, byte[] KeyPacket, Proton.Drive.Sdk.Sync.Client.Cryptography.Address? Mine);

    private async Task<ReadInvitation> InvitationAsync(string invitationId, CancellationToken cancellationToken)
    {
        using var details = await SendAsync(HttpMethod.Get, $"v2/shares/invitations/{Escape(invitationId)}", null, cancellationToken).ConfigureAwait(false);
        var root = details.RootElement;
        var invitation = root.TryGetProperty("Invitation", out var i) ? i : throw new InvalidDataException("No invitation");
        var share = root.TryGetProperty("Share", out var s) ? s : throw new InvalidDataException("No share");
        var link = root.TryGetProperty("Link", out var l) ? l : throw new InvalidDataException("No item");
        var keyPacketText = Text(invitation, "KeyPacket") ?? throw new InvalidDataException("No key packet");
        var keyPacket = Convert.FromBase64String(keyPacketText);
        var from = AddressOrNone(Text(invitation, "InviterEmail"));
        var to = AddressOrNone(Text(invitation, "InviteeEmail"));
        var signatureText = Text(invitation, "KeyPacketSignature");
        var editor = Number(invitation, "Permissions") is { } permissions && (permissions & 2) != 0;
        var since = Number(invitation, "CreateTime") is { } created and > 0 and < 253402300800 ? DateTimeOffset.FromUnixTimeSeconds(created).UtcDateTime : DateTime.UtcNow;
        var isFolder = Number(link, "Type") == 1;

        // Said to be from whom it says only if its signature is theirs, by the keys pinned for that address.
        var verified = false;
        if (signatureText is not null && from.Length > 0)
        {
            var theirs = await Keys().OthersKeysAsync(from, cancellationToken).ConfigureAwait(false);
            if (theirs.Count > 0)
            {
                using var context = PgpVerificationContext.Create(InviterContext);
                verified = PgpVerifier.Verify(keyPacket, Convert.FromBase64String(signatureText), new PgpKeyRing([.. theirs.Select(k => k.Key)]), PgpEncoding.None, context).Status == PgpVerificationStatus.Ok;
            }
        }

        // What acceptance is bound to: everything it signs for, and what was shown of it.
        var token = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(
            "\n",
            invitationId,
            from,
            to,
            keyPacketText,
            signatureText ?? string.Empty,
            Number(invitation, "Permissions")?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            Text(share, "ShareID") ?? string.Empty,
            Text(share, "VolumeID") ?? string.Empty,
            Text(share, "ShareKey") ?? string.Empty,
            Text(share, "Passphrase") ?? string.Empty,
            Text(link, "LinkID") ?? string.Empty,
            Text(link, "Name") ?? string.Empty,
            verified ? "verified" : "not verified"))));

        // The item's name, with the share's key opened through the session key given to the address it is to.
        var mine = await Keys().OwnAddressAsync(to, cancellationToken).ConfigureAwait(false);
        string? name = null;
        if (mine is not null)
        {
            try
            {
                using var sessionKey = PgpDecrypter.DecryptSessionKey(keyPacket, new PgpPrivateKeyRing([.. mine.Keys.Select(k => k.PrivateKey)]));
                var passphraseMessage = OpenPgpPackets.Dearmor(Text(share, "Passphrase") ?? throw new InvalidDataException("No passphrase"));
                var passphrase = PgpDecrypter.Decrypt(passphraseMessage.AsSpan(OpenPgpPackets.KeyPacketsLength(passphraseMessage)), sessionKey);
                using var shareKey = PgpPrivateKey.ImportAndUnlock(Encoding.ASCII.GetBytes(Text(share, "ShareKey") ?? throw new InvalidDataException("No share key")), passphrase, PgpEncoding.AsciiArmor);
                var nameBytes = PgpDecrypter.Decrypt(OpenPgpPackets.Dearmor(Text(link, "Name") ?? throw new InvalidDataException("No name")), new PgpPrivateKeyRing([shareKey]));

                // No longer than a name can be (a character is four bytes at most): otherwise not a name, and not read.
                name = nameBytes.Count <= InvitationNameLongest * 4 && Encoding.UTF8.GetString(nameBytes) is { Length: <= InvitationNameLongest } read ? read : null;
            }
            catch (PgpException)
            {
                name = null;
            }
        }

        return new ReadInvitation(
            new DriveInvitation(invitationId, from, name ?? string.Empty, isFolder, editor, since, verified, token, Readable: name is not null),
            keyPacket,
            name is null ? null : mine);
    }

    /// <summary>The key provider every signature check gets its keys from: the user's own, and others' as pinned.</summary>
    private TrustedAddressKeys Keys() => api.Services.GetRequiredService<Proton.Drive.Sdk.Sync.Client.Cryptography.IAddressKeyProvider>() as TrustedAddressKeys
        ?? throw new InvalidOperationException("DA Drive's key provider is not the one in use");

    /// <summary>
    /// An address as the server gives it, if it has the shape of one: short, one "@", and nothing in it that is not
    /// seen or breaks a line. Otherwise none. It is shown, in the app and in a desktop notification, and sent to the
    /// app with every state: text of the server's choosing and length (megabytes fit in one answer) made the state too
    /// long for the app to read, which cut it off from the service, and read as a message of its own in the
    /// notification (review of 10 December).
    /// </summary>
    /// <remarks>
    /// Looked at character by character, not by half of one (a character outside the first 65,536 is two
    /// <see cref="char"/>s, and each half alone passed every check: the invisible tag characters did). Refused: a
    /// control or format character, half a character, one of private use or not assigned, any separator (a space of any
    /// kind: the words of a sentence need one), a character that shows as nothing though it counts as a letter or a
    /// sign (<see cref="ShowsAsNothing"/>), and more than two combining marks in a row (a letter of an Indic script
    /// takes one or two; a pile of them is drawn over the lines around it). Found by the second review of 10 December:
    /// "Your session ended." and "Sign in at evil.example/@x" with a Hangul filler (U+3164) between them, which shows
    /// as a space, passed.
    /// </remarks>
    internal static string AddressOrNone(string? text)
    {
        if (text is not { Length: > 2 and <= 320 } || text[0] == '@' || text[^1] == '@')
        {
            return string.Empty;
        }

        var ats = 0;
        var marks = 0;
        for (var at = 0; at < text.Length;)
        {
            if (Rune.DecodeFromUtf16(text.AsSpan(at), out var rune, out var taken) != System.Buffers.OperationStatus.Done)
            {
                // Half a character, alone.
                return string.Empty;
            }

            at += taken;
            var category = Rune.GetUnicodeCategory(rune);
            if (category is System.Globalization.UnicodeCategory.Control
                    or System.Globalization.UnicodeCategory.Format
                    or System.Globalization.UnicodeCategory.Surrogate
                    or System.Globalization.UnicodeCategory.PrivateUse
                    or System.Globalization.UnicodeCategory.OtherNotAssigned
                    or System.Globalization.UnicodeCategory.SpaceSeparator
                    or System.Globalization.UnicodeCategory.LineSeparator
                    or System.Globalization.UnicodeCategory.ParagraphSeparator
                || ShowsAsNothing(rune.Value))
            {
                return string.Empty;
            }

            var mark = category is System.Globalization.UnicodeCategory.NonSpacingMark
                or System.Globalization.UnicodeCategory.SpacingCombiningMark
                or System.Globalization.UnicodeCategory.EnclosingMark;
            marks = mark ? marks + 1 : 0;
            if (marks > MarksInARow)
            {
                return string.Empty;
            }

            if (rune.Value == '@')
            {
                ats++;
            }
        }

        return ats == 1 ? text : string.Empty;
    }

    /// <summary>The most combining marks in a row an address may hold (<see cref="AddressOrNone"/>).</summary>
    private const int MarksInARow = 2;

    /// <summary>
    /// A character that is drawn as nothing, or as a blank, though Unicode counts it a letter, a mark or a sign, so that
    /// its category does not tell: the Hangul fillers (U+115F, U+1160, U+3164, U+FFA0), the blank Braille pattern
    /// (U+2800), the combining grapheme joiner (U+034F), the variation selectors (U+FE00 to U+FE0F, U+E0100 to
    /// U+E01EF, and Mongolian's, U+180B to U+180F), Khmer's unseen vowels (U+17B4, U+17B5), and the rest of what
    /// Unicode lists as ignorable when shown (its Default_Ignorable_Code_Point), most of which are format characters
    /// and refused as such.
    /// </summary>
    private static bool ShowsAsNothing(int character) => character
        is 0x00AD or 0x034F or 0x061C
        or 0x115F or 0x1160
        or 0x17B4 or 0x17B5
        or (>= 0x180B and <= 0x180F)
        or (>= 0x200B and <= 0x200F)
        or (>= 0x202A and <= 0x202E)
        or (>= 0x2060 and <= 0x206F)
        or 0x2800
        or 0x3164
        or (>= 0xFE00 and <= 0xFE0F)
        or 0xFEFF or 0xFFA0
        or (>= 0xFFF0 and <= 0xFFF8)
        or (>= 0x1BCA0 and <= 0x1BCA3)
        or (>= 0x1D173 and <= 0x1D17A)
        or (>= 0xE0000 and <= 0xE0FFF);

    private static DrivePerson? Person(JsonElement element, bool pending)
    {
        var id = Text(element, pending ? "InvitationID" : "MemberID");
        var email = Text(element, pending ? "InviteeEmail" : "Email");
        if (id is not { Length: > 0 and <= LongestId } || email is not { Length: > 0 and <= 320 })
        {
            return null;
        }

        var since = Number(element, "CreateTime") is { } created and > 0 and < 253402300800 ? DateTimeOffset.FromUnixTimeSeconds(created).UtcDateTime : DateTime.UtcNow;

        return new DrivePerson(id, email, Number(element, "Permissions") is { } permissions && (permissions & 2) != 0, pending, since);
    }

    private static IEnumerable<JsonElement> ListOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static byte[] KeyPacketBytes(PgpSessionKey sessionKey, PgpPublicKey key)
    {
        using var stream = new MemoryStream();
        sessionKey.ToKeyPackets(new PgpKeyRing(key), stream);

        return stream.ToArray();
    }

    // --- The share

    private async Task<(string Id, PgpSessionKey Passphrase)> CreateShareAsync(string id, NodeSharingSecrets secrets, CancellationToken cancellationToken)
    {
        // The share's own key, locked with a passphrase that the item's key and the user's address key can each open,
        // signed by the address key; and the item's passphrase and name opened to the share's key.
        using var shareKey = PgpPrivateKey.Generate("Drive key", "no-reply@proton.me", KeyGenerationAlgorithm.Default);
        var passphrase = Encoding.ASCII.GetBytes(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        var sessionKey = PgpSessionKey.Generate();
        var encryptedPassphrase = PgpEncrypter.EncryptAndSign(
            passphrase,
            new EncryptionSecrets(new PgpKeyRing(new List<PgpPublicKey> { secrets.NodeKey.ToPublic(), secrets.AddressKey.ToPublic() }), sessionKey),
            secrets.AddressKey,
            out var signature,
            PgpEncoding.AsciiArmor);
        var lockedKey = shareKey.Lock(passphrase);
        using var lockedStream = new MemoryStream();
        lockedKey.Export(lockedStream, PgpEncoding.AsciiArmor);

        var body = new JsonObject
        {
            ["RootLinkID"] = id,
            ["AddressID"] = secrets.AddressId,
            ["Name"] = "New Share",
            ["ShareKey"] = Encoding.ASCII.GetString(lockedStream.ToArray()),
            ["SharePassphrase"] = Encoding.ASCII.GetString(encryptedPassphrase),
            ["SharePassphraseSignature"] = Encoding.ASCII.GetString(signature),
            ["PassphraseKeyPacket"] = KeyPackets(secrets.PassphraseSessionKey, shareKey.ToPublic()),
            ["NameKeyPacket"] = KeyPackets(secrets.NameSessionKey, shareKey.ToPublic()),
        };
        using var answer = await SendAsync(HttpMethod.Post, $"volumes/{Escape(volumeId)}/shares", body, cancellationToken).ConfigureAwait(false);
        var shareId = answer.RootElement.TryGetProperty("Share", out var share) && share.TryGetProperty("ID", out var made) && made.GetString() is { Length: > 0 and <= LongestId } madeId
            ? madeId
            : throw new InvalidDataException("Proton's answer holds no share");

        return (shareId, sessionKey);
    }

    /// <summary>What is said of a share that is not the item's own, as far as DA Drive can tell.</summary>
    internal const string NotItsShareText =
        "This item's share on the Drive is not one made for it that DA Drive can check (one of another item, or one made by an older Proton app), so DA Drive does not use it. Manage this item's sharing on Proton's website.";

    /// <summary>
    /// The session key of an existing share's passphrase, from the share as the Drive keeps it: only if the share is the
    /// item's own. It must say it is of the item, its passphrase must open with the item's own key (Proton's apps encrypt
    /// a share's passphrase to the item's key; one of another item opens with that item's key alone), and the passphrase
    /// must be signed by the user's own address key. A passphrase that opened with the user's address key and was signed
    /// by it passed for any of the user's shares: a server that named another item's share for this one had a link or an
    /// invitation to this item give that one, a whole folder perhaps (review of 6 December, finding 1).
    /// </summary>
    private async Task<PgpSessionKey> SharePassphraseAsync(string shareId, string id, NodeSharingSecrets secrets, CancellationToken cancellationToken)
    {
        using var answer = await SendAsync(HttpMethod.Get, $"shares/{Escape(shareId)}", null, cancellationToken).ConfigureAwait(false);
        var root = answer.RootElement;
        if (Text(root, "LinkID") != id)
        {
            throw new ServiceException(NotItsShareText);
        }

        if (Text(root, "Passphrase") is not { Length: > 0 } armored || Text(root, "PassphraseSignature") is not { Length: > 0 } armoredSignature)
        {
            throw new InvalidDataException("Proton's answer holds no share passphrase");
        }

        var message = OpenPgpPackets.Dearmor(armored);
        PgpSessionKey sessionKey;
        try
        {
            sessionKey = PgpDecrypter.DecryptSessionKey(OpenPgpPackets.KeyPackets(message), new PgpPrivateKeyRing([secrets.NodeKey]));
        }
        catch (PgpException)
        {
            throw new ServiceException(NotItsShareText);
        }

        try
        {
            var passphrase = PgpDecrypter.Decrypt(message, sessionKey);
            var verified = PgpVerifier.Verify(passphrase, OpenPgpPackets.Dearmor(armoredSignature), new PgpKeyRing(secrets.AddressKeys.Select(k => k.ToPublic()).ToList()));
            if (verified.Status != PgpVerificationStatus.Ok)
            {
                throw new ServiceException("This item's share on the Drive was not made by you (its signature is not yours), so DA Drive does not use it. Stop sharing it on Proton's website, then share it again.");
            }

            return sessionKey;
        }
        catch
        {
            sessionKey.Dispose();
            throw;
        }
    }

    /// <summary>Fails unless the share is the item's own (see <see cref="SharePassphraseAsync"/>): before anything is changed or shown of it.</summary>
    private async Task ThrowIfNotItsShareAsync(string shareId, string id, CancellationToken cancellationToken)
    {
        var secrets = await SecretsAsync(id, cancellationToken).ConfigureAwait(false);
        (await SharePassphraseAsync(shareId, id, secrets, cancellationToken).ConfigureAwait(false)).Dispose();
    }

    // --- The link

    private async Task<JsonObject> LinkCryptoAsync(string password, bool custom, DateTime? expiresUtc, NodeSharingSecrets secrets, PgpSessionKey sharePassphrase, CancellationToken cancellationToken)
    {
        var passwordBytes = Encoding.UTF8.GetBytes(password);

        // The share's passphrase, opened to a key made from the password (Proton's key password).
        var keySalt = RandomNumberGenerator.GetBytes(16);
        var keyPassword = SrpClient.HashPassword(passwordBytes, keySalt).AsSpan(29).ToArray();
        var keyPacket = OpenPgpPackets.PasswordKeyPacket(sharePassphrase, keyPassword);

        // The password, for the user's own devices to show the link again.
        var encryptedPassword = PgpEncrypter.Encrypt(passwordBytes, secrets.AddressKey.ToPublic(), PgpEncoding.AsciiArmor);

        // What the server checks a visitor's password against, without learning it.
        var (modulus, modulusId) = await ModulusAsync(cancellationToken).ConfigureAwait(false);
        var srpSalt = RandomNumberGenerator.GetBytes(10);
        // The name is no part of a verifier of SRP's version 4, which Proton's links use.
        using var srp = SrpClient.Create("link", passwordBytes, srpSalt, modulus);
        var verifier = srp.DeriveVerifier(2048);

        return new JsonObject
        {
            ["Permissions"] = ViewerPermissions,
            ["Flags"] = custom ? FlagsGeneratedAndCustom : FlagsGenerated,
            ["ExpirationTime"] = expiresUtc is { } expires ? new DateTimeOffset(DateTime.SpecifyKind(expires, DateTimeKind.Utc)).ToUnixTimeSeconds() : null,
            ["SharePasswordSalt"] = Convert.ToBase64String(keySalt),
            ["SharePassphraseKeyPacket"] = Convert.ToBase64String(keyPacket),
            ["Password"] = Encoding.ASCII.GetString(encryptedPassword),
            ["UrlPasswordSalt"] = Convert.ToBase64String(srpSalt),
            ["SRPVerifier"] = Convert.ToBase64String(verifier),
            ["SRPModulusID"] = modulusId,
            ["MaxAccesses"] = 0,
        };
    }

    private async Task<(string Modulus, string Id)> ModulusAsync(CancellationToken cancellationToken)
    {
        using var answer = await SendAsync(HttpMethod.Get, "v4/auth/modulus", null, cancellationToken, core: true).ConfigureAwait(false);
        var root = answer.RootElement;

        return root.TryGetProperty("Modulus", out var modulus) && modulus.GetString() is { Length: > 0 } signed
            && root.TryGetProperty("ModulusID", out var id) && id.GetString() is { Length: > 0 and <= LongestId } modulusId
            ? (signed, modulusId)
            : throw new InvalidDataException("Proton's answer holds no modulus");
    }

    /// <summary>A link's flags of the older kinds, which Proton's apps still read: the whole password the address's, or the whole of it the user's.</summary>
    private const int FlagsLegacy = 0;

    private const int FlagsLegacyCustom = 1;

    /// <summary>What is said of a link whose details on the Drive do not fit together.</summary>
    internal const string UnreadableLinkText = "This link's details on the Drive do not fit together, so it is not shown (its address could give away more than it should). Remove it and make a new one.";

    /// <summary>
    /// A link as the Drive keeps it, with its password read back from what the user's address key opens, and the part of
    /// it that goes into the address (null if none does). What is kept is the generated password and the user's own after
    /// it, as one: where one ends is known from the link's flags, which the server gives unsigned. So the flags are
    /// trusted only as far as the length fits them, and the address never takes more than a generated password's length:
    /// flags that said "older kind" put the user's own password into the address (review of 6 December, finding 2).
    /// </summary>
    private static (DriveLink Link, string? Generated, string? Custom) ReadLink(JsonElement url, NodeSharingSecrets secrets)
    {
        var armored = url.TryGetProperty("Password", out var password) ? password.GetString() : null;
        if (armored is not { Length: > 0 })
        {
            throw new InvalidDataException("Proton's answer holds no link password");
        }

        var plain = Encoding.UTF8.GetString(PgpDecrypter.Decrypt(OpenPgpPackets.Dearmor(armored), new PgpPrivateKeyRing([.. secrets.AddressKeys])));
        var (generated, custom) = Number(url, "Flags") switch
        {
            FlagsGenerated when plain.Length == GeneratedPasswordLength => (plain, (string?)null),
            FlagsGeneratedAndCustom when plain.Length > GeneratedPasswordLength => (plain[..GeneratedPasswordLength], plain[GeneratedPasswordLength..]),

            // The older kinds, read as Proton's apps read them: a password that was all generated (no longer than one is
            // now, so nothing besides it), or one that is all the user's (none of it in the address).
            FlagsLegacy when plain.Length == GeneratedPasswordLength => (plain, null),
            FlagsLegacyCustom => ((string?)null, plain),
            _ => throw new ServiceException(UnreadableLinkText),
        };

        // A link that does not expire has its time as null: a number is read only where there is one.
        DateTime? expires = Number(url, "ExpirationTime") is { } seconds and > 0 and < 253402300800
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
            : null;
        var created = Number(url, "CreateTime") is { } made and > 0 and < 253402300800
            ? DateTimeOffset.FromUnixTimeSeconds(made).UtcDateTime
            : DateTime.UtcNow;

        return (new DriveLink(generated is null ? PublicUrlOf(url) : $"{PublicUrlOf(url)}#{generated}", created, expires, custom is not null), generated, custom);
    }

    /// <summary>A whole number in an answer, if the answer has one there (null, a string or nothing at all are not).</summary>
    private static long? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

    /// <summary>The link's address on Proton's site: only one of Proton's own, over HTTPS.</summary>
    private static string PublicUrlOf(JsonElement url)
    {
        var text = url.TryGetProperty("PublicUrl", out var publicUrl) ? publicUrl.GetString() : null;
        if (text is null || !Uri.TryCreate(text, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps
            || !(address.Host == "proton.me" || address.Host.EndsWith(".proton.me", StringComparison.Ordinal)) || !string.IsNullOrEmpty(address.Fragment))
        {
            throw new InvalidDataException("Proton's answer holds a link that is not to Proton's site");
        }

        return text;
    }

    private async Task<JsonElement?> UrlOfAsync(string shareId, string urlId, CancellationToken cancellationToken)
    {
        using var answer = await SendAsync(HttpMethod.Get, $"shares/{Escape(shareId)}/urls", null, cancellationToken).ConfigureAwait(false);
        if (!answer.RootElement.TryGetProperty("ShareURLs", out var urls) || urls.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Proton's answer holds no list of links");
        }

        foreach (var url in urls.EnumerateArray())
        {
            if (url.TryGetProperty("ShareURLID", out var found) && found.GetString() == urlId)
            {
                return url.Clone();
            }
        }

        return null;
    }

    /// <summary>The share an item is the top of, and its link, if it has either.</summary>
    private async Task<(string? ShareId, string? UrlId)> SharingOfAsync(string id, CancellationToken cancellationToken)
    {
        var body = new JsonObject { ["LinkIDs"] = new JsonArray(id) };
        using var answer = await SendAsync(HttpMethod.Post, $"v2/volumes/{Escape(volumeId)}/links", body, cancellationToken).ConfigureAwait(false);
        if (!answer.RootElement.TryGetProperty("Links", out var links) || links.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Proton's answer holds no item");
        }

        foreach (var link in links.EnumerateArray())
        {
            if (!link.TryGetProperty("Link", out var details) || !details.TryGetProperty("LinkID", out var linkId) || linkId.GetString() != id)
            {
                continue;
            }

            if (!link.TryGetProperty("Sharing", out var sharing) || sharing.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            var shareId = sharing.TryGetProperty("ShareID", out var share) && share.GetString() is { Length: > 0 and <= LongestId } s ? s : null;
            var urlId = sharing.TryGetProperty("ShareURLID", out var url) && url.GetString() is { Length: > 0 and <= LongestId } u ? u : null;

            return (shareId, urlId);
        }

        throw new ServiceException("That item is not on the Drive any more.");
    }

    private async Task<NodeSharingSecrets> SecretsAsync(string id, CancellationToken cancellationToken)
    {
        if (!NodeUid.TryParse($"{volumeId}~{id}", out var parsed) || parsed is not { } uid)
        {
            throw new ServiceException("That is not an item of this Drive.");
        }

        return await Client().GetNodeSharingSecretsAsync(uid, cancellationToken).ConfigureAwait(false);
    }

    internal NodeUid OwnUid(string id) => NodeUid.Parse($"{volumeId}~{id}");

    internal async Task<byte[]?> PreviewAsync(NodeUid uid, CancellationToken token) =>
        await Client().GetVerifiedPreviewAsync(uid, token).ConfigureAwait(false);

    internal async Task<VideoReader> VideoAsync(NodeUid uid, string? revision, CancellationToken token)
    {
        var client = Client();
        if (await client.GetNodeAsync(uid, token).ConfigureAwait(false) is not FileNode file || revision is null ||
            file.ActiveRevision.Uid.ToString() != revision)
        {
            throw new ServiceException("The video has changed. Refresh the list and try again.");
        }

        return await VideoReader.OpenAsync(client, file, token).ConfigureAwait(false);
    }

    public async Task<byte[]?> ThumbnailAsync(string id, CancellationToken cancellationToken)
    {
        var foreign = ProtonDriveBrowser.IsSharedWithMe(id);
        using var shared = foreign ? TrustedAddressKeys.ForSharedContent() : null;
        var uid = foreign ? SharedUid(id) : NodeUid.Parse($"{volumeId}~{id}");
        return await (foreign ? SharedClient() : Client()).GetVerifiedThumbnailAsync(uid, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Proton's SDK client for the user's own Drive.</summary>
    internal ProtonDriveClient Client() => api.Services.GetRequiredService<ISdkClientFactory>().GetOrCreateClient();

    /// <summary>
    /// Proton's SDK client for what others share with the user, with a cache of its own: nothing read under the trust
    /// given to other people's keys serves the user's own Drive (<see cref="SharedContentClients"/>).
    /// </summary>
    internal ProtonDriveClient SharedClient() => api.Services.GetRequiredService<SharedContentClients>().Client();

    private static string KeyPackets(PgpSessionKey sessionKey, PgpPublicKey key)
    {
        using var stream = new MemoryStream();
        sessionKey.ToKeyPackets(new PgpKeyRing(key), stream);

        return Convert.ToBase64String(stream.ToArray());
    }

    private static string GeneratePassword()
    {
        var password = new StringBuilder(GeneratedPasswordLength);
        for (var i = 0; i < GeneratedPasswordLength; i++)
        {
            password.Append(PasswordCharacters[RandomNumberGenerator.GetInt32(PasswordCharacters.Length)]);
        }

        return password.ToString();
    }

    private static string Escape(string id) => Uri.EscapeDataString(id);

    /// <summary>A request to Proton's Drive API (or its core API), and its answer; a refusal is said as Proton's code number.</summary>
    private async Task<JsonDocument> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken cancellationToken, bool core = false)
    {
        var http = api.Services.GetRequiredService<IHttpClientFactory>().CreateClient(core ? ApiClientConfigurator.CoreHttpClientName : ApiClientConfigurator.DriveHttpClientName);
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer");
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var limited = new LimitedMemoryStream(4 * 1024 * 1024, () => new InvalidDataException("Proton's answer is larger than any real one"));
        if (!response.IsSuccessStatusCode)
        {
            // A refusal, whatever comes with it: what stands in front of a server need not answer in JSON, and that
            // was taken for an answer that could not be read. The status and Proton's code go with the refusal, for
            // whoever must tell one that may pass from one of what was asked.
            int? code = null;
            try
            {
                await stream.CopyToAsync(limited, cancellationToken).ConfigureAwait(false);
                using var said = limited.Length > 0 ? JsonDocument.Parse(limited.ToArray()) : null;
                if (said is not null && said.RootElement.ValueKind == JsonValueKind.Object && Number(said.RootElement, "Code") is { } number and > 0 and < int.MaxValue)
                {
                    code = (int)number;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                // Told by its status alone.
            }

            throw Refusal((int)response.StatusCode, code);
        }

        await stream.CopyToAsync(limited, cancellationToken).ConfigureAwait(false);

        return limited.Length > 0 ? JsonDocument.Parse(limited.ToArray()) : JsonDocument.Parse("{}");
    }
}

/// <summary>Someone an item is shared with (a member), or invited to it (pending).</summary>
/// <param name="Id">The member's or the invitation's ID, as Proton has it.</param>
public sealed record DrivePerson(string Id, string Email, bool Editor, bool Pending, DateTime SinceUtc);

/// <summary>An invitation to an item someone shares with the user.</summary>
/// <param name="Verified">Its signature is that of the address it says it is from, by the keys pinned for it.</param>
/// <param name="Token">What it was when it was read: acceptance is bound to it.</param>
/// <param name="Readable">It could be read with the keys of the user's address it is to; one that cannot can only be declined.</param>
public sealed record DriveInvitation(string Id, string From, string Name, bool IsFolder, bool Editor, DateTime SinceUtc, bool Verified, string Token, bool Readable = true);

/// <summary>A public link to an item: the whole address, the password after <c>#</c> included. Never logged.</summary>
/// <param name="HasPassword">A password of the user's is asked for besides the link.</param>
public sealed record DriveLink(string Url, DateTime CreatedUtc, DateTime? ExpiresUtc, bool HasPassword)
{
    public override string ToString() => "DriveLink";
}
