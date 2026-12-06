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
using Proton.Drive.Sdk.Sync.Client.Configuration;
using Proton.Drive.Sdk.Sync.Client.Sdk;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// Public links to items on the Drive, as Proton's own apps make them (ported from Proton's JavaScript SDK, which has
/// them; its C# SDK does not): a share of the item, and a link to the share with a password of its own.
/// </summary>
/// <remarks>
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
internal sealed class ProtonDriveSharing(ProtonApi api, string volumeId)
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

        var url = await UrlOfAsync(shareId, urlId, cancellationToken).ConfigureAwait(false);
        if (url is null)
        {
            return null;
        }

        var secrets = await SecretsAsync(id, cancellationToken).ConfigureAwait(false);

        return ToLink(url.Value, secrets);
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
            sharePassphrase = await SharePassphraseAsync(shareId, secrets, cancellationToken).ConfigureAwait(false);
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

    /// <summary>Changes a link's expiry or the user's password for it; the link itself stays the same.</summary>
    public async Task<DriveLink> UpdateLinkAsync(string id, DateTime? expiresUtc, string? password, CancellationToken cancellationToken)
    {
        var secrets = await SecretsAsync(id, cancellationToken).ConfigureAwait(false);
        var (shareId, urlId) = await SharingOfAsync(id, cancellationToken).ConfigureAwait(false);
        if (shareId is null || urlId is null || await UrlOfAsync(shareId, urlId, cancellationToken).ConfigureAwait(false) is not { } url)
        {
            throw new ServiceException("This item has no link.");
        }

        var link = ToLink(url, secrets);
        var generated = link.Url[(link.Url.IndexOf('#', StringComparison.Ordinal) + 1)..];
        if (generated.Length != GeneratedPasswordLength)
        {
            throw new ServiceException("This link was made in an older way, and cannot be changed: remove it and make a new one.");
        }

        var sharePassphrase = await SharePassphraseAsync(shareId, secrets, cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    /// The session key of an existing share's passphrase, from the share as the Drive keeps it: only if its passphrase
    /// was signed by the user's own address key.
    /// </summary>
    private async Task<PgpSessionKey> SharePassphraseAsync(string shareId, NodeSharingSecrets secrets, CancellationToken cancellationToken)
    {
        using var answer = await SendAsync(HttpMethod.Get, $"shares/{Escape(shareId)}", null, cancellationToken).ConfigureAwait(false);
        var root = answer.RootElement;
        if (!root.TryGetProperty("Passphrase", out var passphraseText) || passphraseText.GetString() is not { Length: > 0 } armored
            || !root.TryGetProperty("PassphraseSignature", out var signatureText) || signatureText.GetString() is not { Length: > 0 } armoredSignature)
        {
            throw new InvalidDataException("Proton's answer holds no share passphrase");
        }

        var message = OpenPgpPackets.Dearmor(armored);
        var keyPackets = OpenPgpPackets.KeyPackets(message);
        var sessionKey = PgpDecrypter.DecryptSessionKey(keyPackets, new PgpPrivateKeyRing([secrets.NodeKey, .. secrets.AddressKeys]));
        var passphrase = PgpDecrypter.Decrypt(message, sessionKey);
        var verified = PgpVerifier.Verify(passphrase, OpenPgpPackets.Dearmor(armoredSignature), new PgpKeyRing(secrets.AddressKeys.Select(k => k.ToPublic()).ToList()));
        if (verified.Status != PgpVerificationStatus.Ok)
        {
            sessionKey.Dispose();
            throw new ServiceException("This item's share on the Drive was not made by you (its signature is not yours), so DA Drive does not add a link to it. Stop sharing it, then share it again.");
        }

        return sessionKey;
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

    /// <summary>A link as the Drive keeps it, with its password read back from what the user's address key opens.</summary>
    private static DriveLink ToLink(JsonElement url, NodeSharingSecrets secrets)
    {
        var armored = url.TryGetProperty("Password", out var password) ? password.GetString() : null;
        var flags = Number(url, "Flags") is { } f and >= 0 and <= int.MaxValue ? (int)f : 0;
        if (armored is not { Length: > 0 })
        {
            throw new InvalidDataException("Proton's answer holds no link password");
        }

        var plain = Encoding.UTF8.GetString(PgpDecrypter.Decrypt(OpenPgpPackets.Dearmor(armored), new PgpPrivateKeyRing([.. secrets.AddressKeys])));
        var generated = flags is FlagsGenerated or FlagsGeneratedAndCustom && plain.Length >= GeneratedPasswordLength ? plain[..GeneratedPasswordLength] : plain;
        // A link that does not expire has its time as null: a number is read only where there is one.
        DateTime? expires = Number(url, "ExpirationTime") is { } seconds and > 0 and < 253402300800
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
            : null;
        var created = Number(url, "CreateTime") is { } made and > 0 and < 253402300800
            ? DateTimeOffset.FromUnixTimeSeconds(made).UtcDateTime
            : DateTime.UtcNow;

        return new DriveLink($"{PublicUrlOf(url)}#{generated}", created, expires, flags == FlagsGeneratedAndCustom);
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

    private ProtonDriveClient Client() => api.Services.GetRequiredService<ISdkClientFactory>().GetOrCreateClient();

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
        await stream.CopyToAsync(limited, cancellationToken).ConfigureAwait(false);
        var document = limited.Length > 0 ? JsonDocument.Parse(limited.ToArray()) : JsonDocument.Parse("{}");
        if (!response.IsSuccessStatusCode)
        {
            var code = Number(document.RootElement, "Code") is { } number and > 0 and < int.MaxValue ? (int)number : (int)response.StatusCode;
            document.Dispose();
            throw new ServiceException($"Proton refused it (its answer: {code}).");
        }

        return document;
    }
}

/// <summary>A public link to an item: the whole address, the password after <c>#</c> included. Never logged.</summary>
/// <param name="HasPassword">A password of the user's is asked for besides the link.</param>
public sealed record DriveLink(string Url, DateTime CreatedUtc, DateTime? ExpiresUtc, bool HasPassword)
{
    public override string ToString() => "DriveLink";
}
