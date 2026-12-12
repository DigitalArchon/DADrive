// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DADrive.Ipc;
using Microsoft.Extensions.DependencyInjection;
using Proton.Cryptography.Pgp;
using Proton.Cryptography.Srp;
using Proton.Drive.Sdk.Sync.Client.Configuration;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// The address of a public link someone gave: <c>https://drive.proton.me/urls/&lt;token&gt;#&lt;password&gt;</c>. The
/// password after <c>#</c> never reaches Proton: a browser does not send it, and DA Drive uses it only here. Never
/// logged.
/// </summary>
public sealed partial record PublicLinkAddress(string Token, string Password)
{
    /// <summary>The address read, or a refusal that says what is wrong with it.</summary>
    /// <exception cref="ServiceException">It is not the address of a Proton Drive link, or not over HTTPS.</exception>
    public static PublicLinkAddress Parse(string text)
    {
        if (!Uri.TryCreate(text?.Trim(), UriKind.Absolute, out var address))
        {
            throw new ServiceException("That is not an address. Paste the whole link, as it was given to you.");
        }

        if (address.Scheme != Uri.UriSchemeHttps)
        {
            // Never quietly made into https: the user is told, and nothing is sent.
            throw new ServiceException("That link is not an https:// address, so DA Drive does not open it. A Proton Drive link begins with https://drive.proton.me/urls/.");
        }

        if (!address.IdnHost.Equals("drive.proton.me", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrEmpty(address.UserInfo) || !address.IsDefaultPort)
        {
            throw new ServiceException("That is not a Proton Drive link: one begins with https://drive.proton.me/urls/.");
        }

        var path = address.AbsolutePath.TrimEnd('/');
        if (!path.StartsWith("/urls/", StringComparison.Ordinal) || TokenPattern().Match(path["/urls/".Length..]) is not { Success: true } token)
        {
            throw new ServiceException("That is not a Proton Drive link: one begins with https://drive.proton.me/urls/.");
        }

        var password = Uri.UnescapeDataString(address.Fragment.TrimStart('#'));
        if (password.Length == 0)
        {
            throw new ServiceException("The link is missing its part after \"#\", which opens it. Paste the whole link, as it was given to you.");
        }

        if (password.Length > 256 || password.Any(char.IsControl))
        {
            throw new ServiceException("The part of the link after \"#\" is not one Proton makes. Paste the whole link, as it was given to you.");
        }

        return new PublicLinkAddress(token.Value, password);
    }

    public override string ToString() => "PublicLinkAddress";

    /// <summary>Proton's link tokens: letters and digits.</summary>
    [GeneratedRegex("^[A-Za-z0-9]{1,64}\\z")]
    private static partial Regex TokenPattern();
}

/// <summary>
/// A public link someone else made, opened as a visitor opens it in Proton's web app (Proton's JavaScript SDK:
/// protonDrivePublicLinkClient and sharingPublic): a session of the link's own, never the user's, so Proton is not told
/// which account opened it; then the shared item and what is below it, read and downloaded with the share's key.
/// Nothing can be changed through it.
/// </summary>
/// <remarks>
/// <para>
/// What is checked, and what cannot be. The server's side of the password handshake is checked (its proof), so a
/// server that does not know the link's password verifier is not believed. Every block of a file is checked against
/// the hash the version lists for it, and what was written against the SHA-1 the uploader put in the file's encrypted
/// details where there is one. Who made the content cannot be checked: the uploader's signatures are by keys a
/// visitor has no way to know (Proton's own public page does not check them either), and a server can make an item
/// that opens with the share's key, which it holds the public half of. What a link gives is as trustworthy as Proton
/// and the person who shared it.
/// </para>
/// <para>
/// Requests go to Proton's API host with DA Drive's usual handlers (HTTPS to Proton only, the app's version), carrying
/// the link's session explicitly: the handler that adds the user's session leaves a request that names one alone.
/// </para>
/// </remarks>
internal sealed class ProtonPublicLink : IPublicLink
{
    private const int LongestId = 256;

    /// <summary>Items asked for in one request (Proton's clients ask for up to 100).</summary>
    private const int DetailsAtOnce = 50;

    /// <summary>The most blocks a file may list: 4 MiB blocks make this 4 TiB, past any file Proton keeps.</summary>
    private const int MostBlocks = 1 << 20;

    /// <summary>The most an encrypted block may be: Proton's are 4 MiB of content, a little more encrypted.</summary>
    private const int MostBlockBytes = 4 * 1024 * 1024 + 64 * 1024;

    private const int MostChildren = 500_000;

    private readonly ProtonApi _api;
    private readonly PublicLinkAddress _address;
    private readonly string _fullPassword;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Item> _items = new(StringComparer.Ordinal);
    private string _uid;
    private string _accessToken;
    private readonly PgpPrivateKey _shareKey;
    private bool _disposed;

    private ProtonPublicLink(ProtonApi api, PublicLinkAddress address, string fullPassword, Session session)
    {
        _api = api;
        _address = address;
        _fullPassword = fullPassword;
        (_uid, _accessToken, _shareKey) = (session.Uid, session.AccessToken, session.ShareKey);
        VolumeId = session.VolumeId;
        RootId = session.RootId;
    }

    public string VolumeId { get; }

    /// <summary>The shared item: a file, or the folder whose content the link gives.</summary>
    public string RootId { get; }

    /// <summary>Whether the link needs a password of the sharer's besides its address (asked of Proton before anything else).</summary>
    public static async Task<bool> NeedsPasswordAsync(ProtonApi api, PublicLinkAddress address, CancellationToken cancellationToken)
    {
        using var info = await InfoAsync(api, address, cancellationToken).ConfigureAwait(false);

        return (Number(info.RootElement, "Flags") ?? 0) % 2 == 1;
    }

    /// <summary>Opens the link: the password handshake, a session of its own, and the share's key.</summary>
    /// <param name="password">The sharer's password, where the link has one besides its address.</param>
    public static async Task<ProtonPublicLink> OpenAsync(ProtonApi api, PublicLinkAddress address, string? password, CancellationToken cancellationToken)
    {
        var full = address.Password + (password ?? "");
        var session = await AuthenticateAsync(api, address, full, cancellationToken).ConfigureAwait(false);

        return new ProtonPublicLink(api, address, full, session);
    }

    /// <summary>
    /// Lets go of the link's keys, once: the share's, each folder's, and each file's content key. What is asked of the
    /// link afterwards is refused, and what a request still under way brings is let go of as it arrives.
    /// </summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _shareKey.Dispose();
            foreach (var item in _items.Values)
            {
                Release(item);
            }

            _items.Clear();
        }
    }

    private static void Release(Item item)
    {
        item.Key?.Dispose();
        if (item.Content is { } content)
        {
            CryptographicOperations.ZeroMemory(content.Token);
        }
    }

    /// <summary>The share's key, for as long as the link is open.</summary>
    private PgpPrivateKey ShareKeyNow()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            return _shareKey;
        }
    }

    private sealed record Session(string Uid, string AccessToken, PgpPrivateKey ShareKey, string VolumeId, string RootId);

    private static async Task<JsonDocument> InfoAsync(ProtonApi api, PublicLinkAddress address, CancellationToken cancellationToken)
    {
        // No session of any kind: the link's own comes with the handshake.
        using var request = new HttpRequestMessage(HttpMethod.Get, $"urls/{address.Token}/info");

        return await SendAsync(api, request, "the link", cancellationToken).ConfigureAwait(false);
    }

    private static async Task<Session> AuthenticateAsync(ProtonApi api, PublicLinkAddress address, string fullPassword, CancellationToken cancellationToken)
    {
        using var info = await InfoAsync(api, address, cancellationToken).ConfigureAwait(false);
        var root = info.RootElement;
        if ((Number(root, "Flags") ?? 0) % 2 == 1 && fullPassword.Length == address.Password.Length)
        {
            throw new ServiceException("This link needs the password its owner gave it, besides its address.");
        }

        var modulus = Text(root, "Modulus") ?? throw Unreadable();
        var serverEphemeral = Base64(Text(root, "ServerEphemeral"));
        var salt = Base64(Text(root, "UrlPasswordSalt"));
        var srpSession = Text(root, "SRPSession") is { Length: > 0 and <= LongestId } s ? s : throw Unreadable();

        SrpClient srp;
        try
        {
            // The modulus is checked against Proton's modulus key here: a server's own is refused.
            srp = SrpClient.Create("link", Encoding.UTF8.GetBytes(fullPassword), salt, modulus);
        }
        catch (CryptographicException)
        {
            throw new ServiceException("Proton's answer for this link is not signed as Proton signs it, so the link was not opened.");
        }

        using (srp)
        using (var handshake = srp.ComputeHandshake(serverEphemeral, 2048))
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"urls/{address.Token}/auth")
            {
                Content = JsonContent.Create(new JsonObject
                {
                    ["ClientProof"] = Convert.ToBase64String(handshake.Proof),
                    ["ClientEphemeral"] = Convert.ToBase64String(handshake.Ephemeral),
                    ["SRPSession"] = srpSession,
                }),
            };
            using var auth = await SendAsync(api, request, "the link", cancellationToken, wrongPassword: true, ownersPassword: fullPassword.Length > address.Password.Length).ConfigureAwait(false);
            var answer = auth.RootElement;

            // Proton proves it knows the link's verifier: otherwise it is not believed.
            if (!handshake.TryComputeSharedKey(Base64(Text(answer, "ServerProof"))))
            {
                throw new ServiceException("Proton's answer for this link does not prove it knows the link, so the link was not opened.");
            }

            var uid = Text(answer, "UID") is { Length: > 0 and <= LongestId } u ? u : throw Unreadable();
            var accessToken = Text(answer, "AccessToken") is { Length: > 0 and <= 4096 } t ? t : throw Unreadable();
            if (!answer.TryGetProperty("Share", out var share) || share.ValueKind != JsonValueKind.Object)
            {
                throw Unreadable();
            }

            var volumeId = Id(Text(share, "VolumeID"));
            var rootId = Id(Text(share, "LinkID"));
            var shareKey = ShareKey(fullPassword, Text(share, "ShareKey"), Text(share, "SharePassphrase"), Text(share, "SharePasswordSalt"));

            return new Session(uid, accessToken, shareKey, volumeId, rootId);
        }
    }

    /// <summary>The share's key, unlocked with its passphrase, which is encrypted to a key made from the link's password.</summary>
    private static PgpPrivateKey ShareKey(string fullPassword, string? armoredKey, string? armoredPassphrase, string? passwordSalt)
    {
        if (armoredKey is null || armoredPassphrase is null || passwordSalt is null)
        {
            throw Unreadable();
        }

        try
        {
            var keyPassword = SrpClient.HashPassword(Encoding.UTF8.GetBytes(fullPassword), Base64(passwordSalt)).AsSpan(29).ToArray();
            var passphrase = PgpDecrypter.Decrypt(OpenPgpPackets.Dearmor(armoredPassphrase), new DecryptionSecrets(keyPassword));

            return PgpPrivateKey.ImportAndUnlock(Encoding.ASCII.GetBytes(armoredKey), passphrase, PgpEncoding.AsciiArmor);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or InvalidDataException)
        {
            throw new ServiceException("The link's key does not open with its password, so it was not opened.");
        }
    }

    // --- Items.

    /// <summary>
    /// An item of the link, read: its name, and what is needed of it later. A folder keeps its key, which reads what is
    /// in it. A file keeps only the key of its content (32 bytes), taken out with the file's key when it is read: a
    /// folder of hundreds of thousands of files then holds no unlocked key for each of them until the last is
    /// downloaded (review of 12 December).
    /// </summary>
    private sealed record Item(DriveItem Info, PgpPrivateKey? Key, ContentKey? Content, string? RevisionId, string? MediaType, byte[]? Sha1);

    /// <summary>The key a file's content is encrypted with, as its bytes.</summary>
    private sealed record ContentKey(byte[] Token, SymmetricCipher Cipher, bool Aead)
    {
        public static ContentKey Of(PgpPrivateKey fileKey, string? packet)
        {
            using var key = PgpDecrypter.DecryptSessionKey(Convert.FromBase64String(packet ?? throw Unreadable()), new PgpPrivateKeyRing([fileKey]));
            if (!key.TryGetCipher(out var cipher))
            {
                throw new InvalidDataException("A content key of no known cipher");
            }

            return new ContentKey(key.Export(), cipher.Value, key.IsAead());
        }

        public PgpSessionKey Open() => Aead ? PgpSessionKey.ImportForAead(Token, Cipher) : PgpSessionKey.Import(Token, Cipher);
    }

    /// <summary>The shared item itself.</summary>
    public async Task<DriveItem> RootAsync(CancellationToken cancellationToken) =>
        (await ItemAsync(RootId, cancellationToken).ConfigureAwait(false)).Info;

    public async Task<IReadOnlyList<DriveItem>> ListAsync(string folderId, CancellationToken cancellationToken)
    {
        var items = new List<DriveItem>();
        await foreach (var item in EnumerateAsync(folderId, cancellationToken).ConfigureAwait(false))
        {
            items.Add(item);
        }

        return items;
    }

    /// <summary>
    /// A folder's items as they are read: each page of the listing has its items' details asked for and given on
    /// before the next page is. (They were given only once the whole folder was read: a large one showed nothing, and
    /// could run into the limit on the wait for the next item, while its details were arriving. Review of 12 December.)
    /// </summary>
    public async IAsyncEnumerable<DriveItem> EnumerateAsync(string folderId, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var folder = await ItemAsync(folderId, cancellationToken).ConfigureAwait(false);
        if (!folder.Info.IsFolder || folder.Key is not { } folderKey)
        {
            throw new ServiceException(folder.Info.IsFolder ? "That folder cannot be read with the link's keys." : "That is a file, not a folder.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? anchor = null;
        while (true)
        {
            var fresh = new List<string>();
            string? next;
            bool more;
            var path = $"v2/volumes/{Escape(VolumeId)}/folders/{Escape(folderId)}/children" + (anchor is null ? "" : $"?AnchorID={Escape(anchor)}");
            using (var page = await GetAsync(path, "the folder's content", cancellationToken).ConfigureAwait(false))
            {
                if (!page.RootElement.TryGetProperty("LinkIDs", out var linkIds) || linkIds.ValueKind != JsonValueKind.Array)
                {
                    throw Unreadable();
                }

                foreach (var linkId in linkIds.EnumerateArray())
                {
                    var id = Id(linkId.ValueKind == JsonValueKind.String ? linkId.GetString() : null);
                    if (seen.Add(id))
                    {
                        fresh.Add(id);
                    }
                }

                // No word on more is the list's end; a word that is neither yes nor no is an answer not to be read.
                more = page.RootElement.TryGetProperty("More", out var said) && said.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False or JsonValueKind.Null => false,
                    _ => throw Unreadable(),
                };
                next = Text(page.RootElement, "AnchorID");
            }

            if (seen.Count > MostChildren)
            {
                throw new ServiceException("That folder holds more than DA Drive reads in one folder.");
            }

            foreach (var chunk in fresh.Chunk(DetailsAtOnce))
            {
                // Every item listed is asked for until Proton has answered for it: given, or one that is left out
                // (still being uploaded, in the trash, moved elsewhere since it was listed). An answer that is short
                // (fewer at once than were asked for) is asked for the rest, so a download does not end as whole
                // without them. Those Proton says nothing of even when asked again were deleted after they were
                // listed: Proton's own SDK gives such an item as not found and goes on with the rest (its
                // NodeProvider, EnumerateFetchResults). A folder its owner is changing is still downloaded.
                IReadOnlyList<string> ask = chunk;
                while (ask.Count > 0)
                {
                    var (items, unanswered) = await ReadAsync(ask, folderKey, folderId, cancellationToken).ConfigureAwait(false);
                    foreach (var item in items)
                    {
                        yield return item.Info;
                    }

                    if (unanswered.Count == ask.Count)
                    {
                        break;
                    }

                    ask = unanswered;
                }
            }

            if (!more)
            {
                yield break;
            }

            if (next is not { Length: > 0 and <= LongestId } || next == anchor || fresh.Count == 0)
            {
                throw new ServiceException("Proton said there was more in the shared folder but did not give the rest of the list.");
            }

            anchor = next;
        }
    }

    public async Task<string?> DocumentKindAsync(string id, CancellationToken cancellationToken) =>
        ProtonDocuments.KindOf((await ItemAsync(id, cancellationToken).ConfigureAwait(false)).MediaType);

    public async Task<bool?> IsFolderAsync(string id, CancellationToken cancellationToken) =>
        (await ItemAsync(id, cancellationToken).ConfigureAwait(false)).Info.IsFolder;

    public async Task<string?> NameOfAsync(string id, CancellationToken cancellationToken) =>
        (await ItemAsync(id, cancellationToken).ConfigureAwait(false)).Info.Name;

    /// <summary>An item already read (the root, or one listed in its folder); the root is read on first asking.</summary>
    private async Task<Item> ItemAsync(string id, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_items.TryGetValue(id, out var known))
            {
                return known;
            }
        }

        if (id != RootId)
        {
            throw new ServiceException("That item is not one of the link's.");
        }

        var (read, _) = await ReadAsync([id], ShareKeyNow(), null, cancellationToken).ConfigureAwait(false);

        return read.SingleOrDefault() ?? throw new ServiceException("The link's item is not there any more (it was deleted, or the link was removed).");
    }

    /// <summary>
    /// Items by ID, with the key of the folder they are in (the share's key for the shared item itself), and those
    /// asked for that Proton's answer said nothing of. (An item it answered for but that is not there to download,
    /// such as one in the trash, is in neither.)
    /// </summary>
    private async Task<(IReadOnlyList<Item> Items, IReadOnlyList<string> Unanswered)> ReadAsync(IReadOnlyList<string> ids, PgpPrivateKey parentKey, string? parentId, CancellationToken cancellationToken)
    {
        var body = new JsonObject { ["LinkIDs"] = new JsonArray([.. ids.Select(id => (JsonNode)id)]) };
        using var answer = await PostAsync($"v2/volumes/{Escape(VolumeId)}/links", body, "the link's items", cancellationToken).ConfigureAwait(false);
        var items = new List<Item>();
        if (!answer.RootElement.TryGetProperty("Links", out var links) || links.ValueKind != JsonValueKind.Array)
        {
            throw Unreadable();
        }

        var asked = new HashSet<string>(ids, StringComparer.Ordinal);
        foreach (var link in links.EnumerateArray())
        {
            if (!link.TryGetProperty("Link", out var details) || Text(details, "LinkID") is not { } id || !asked.Remove(id))
            {
                continue;
            }

            // Only what is there (not a draft still being uploaded, nor what is in the trash), and in the folder asked for.
            if (Number(details, "State") != 1 || (parentId is not null && Text(details, "ParentLinkID") != parentId))
            {
                continue;
            }

            var item = Read(id, details, link, parentKey, parentId);
            lock (_lock)
            {
                if (_disposed)
                {
                    // Let go of while this was asked: what it brought is let go of too, not kept past the link.
                    Release(item);
                    ObjectDisposedException.ThrowIf(true, this);
                }

                if (_items.TryGetValue(id, out var earlier))
                {
                    // Read before: a folder keeps the key it had, which a listing of it under way may be using.
                    if (earlier.Key is { } kept && item.Key is { } again)
                    {
                        again.Dispose();
                        item = item with { Key = kept };
                    }
                    else
                    {
                        earlier.Key?.Dispose();
                    }

                    if (earlier.Content is { } old && !ReferenceEquals(old, item.Content))
                    {
                        CryptographicOperations.ZeroMemory(old.Token);
                    }
                }

                _items[id] = item;
            }

            items.Add(item);
        }

        return (items, [.. ids.Where(asked.Contains)]);
    }

    private Item Read(string id, JsonElement details, JsonElement link, PgpPrivateKey parentKey, string? parentId)
    {
        var isFolder = Number(details, "Type") == 1;
        PgpPrivateKey? unlocked = null;
        var kept = false;
        try
        {
            var ring = new PgpPrivateKeyRing([parentKey]);
            var name = Encoding.UTF8.GetString(PgpDecrypter.Decrypt(OpenPgpPackets.Dearmor(Text(details, "Name") ?? throw Unreadable()), ring));
            var passphrase = PgpDecrypter.Decrypt(OpenPgpPackets.Dearmor(Text(details, "NodePassphrase") ?? throw Unreadable()), ring);
            var key = PgpPrivateKey.ImportAndUnlock(Encoding.ASCII.GetBytes(Text(details, "NodeKey") ?? throw Unreadable()), passphrase, PgpEncoding.AsciiArmor);
            unlocked = key;
            if (isFolder)
            {
                kept = true;

                return new Item(new DriveItem(id, parentId ?? "", name, true, null, null), key, null, null, null, null);
            }

            var file = link.TryGetProperty("File", out var f) && f.ValueKind == JsonValueKind.Object ? f : throw Unreadable();
            var revision = file.TryGetProperty("ActiveRevision", out var r) && r.ValueKind == JsonValueKind.Object ? r : throw Unreadable();
            var (size, modified, sha1) = Attributes(Text(revision, "XAttr"), key);

            // The file's own key is needed for its details and its content key, both read here, and is then let go of.
            return new Item(
                new DriveItem(id, parentId ?? "", name, false, size, modified, RevisionId: Text(revision, "RevisionID")),
                null,
                ContentKey.Of(key, Text(file, "ContentKeyPacket")),
                Id(Text(revision, "RevisionID")),
                Text(file, "MediaType"),
                sha1);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or InvalidDataException)
        {
            // Not to be read with the link's keys: shown as such, and nothing of it is downloaded.
            return new Item(new DriveItem(id, parentId ?? "", "Unreadable item", isFolder, null, null, Held: true), null, null, null, null, null);
        }
        finally
        {
            // On every way out but a folder read whole: an answer that could not be read after its key was unlocked
            // left that key behind.
            if (!kept)
            {
                unlocked?.Dispose();
            }
        }
    }

    /// <summary>
    /// A file's size, time and SHA-1 from its encrypted details, as its uploader wrote them (encrypted to the item's
    /// key; their signature is not checked, as nothing of the uploader's is known here).
    /// </summary>
    private static (long? Size, DateTime? Modified, byte[]? Sha1) Attributes(string? armored, PgpPrivateKey key)
    {
        if (armored is null)
        {
            return (null, null, null);
        }

        try
        {
            using var json = JsonDocument.Parse(PgpDecrypter.Decrypt(OpenPgpPackets.Dearmor(armored), new PgpPrivateKeyRing([key])));
            if (!json.RootElement.TryGetProperty("Common", out var common) || common.ValueKind != JsonValueKind.Object)
            {
                return (null, null, null);
            }

            long? size = common.TryGetProperty("Size", out var s) && s.TryGetInt64(out var bytes) && bytes >= 0 ? bytes : null;
            DateTime? modified = common.TryGetProperty("ModificationTime", out var m) && m.ValueKind == JsonValueKind.String && m.TryGetDateTime(out var time) ? time.ToUniversalTime() : null;
            byte[]? sha1 = common.TryGetProperty("Digests", out var d) && d.ValueKind == JsonValueKind.Object && d.TryGetProperty("SHA1", out var h) && h.GetString() is { Length: 40 } hex
                ? Convert.FromHexString(hex)
                : null;

            return (size, modified, sha1);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            return (null, null, null);
        }
    }

    // --- Download.

    public async Task<string> DownloadAsync(string id, string localFilePath, IProgress<double>? progress, CancellationToken cancellationToken, Action<string>? named = null)
    {
        var item = await ItemAsync(id, cancellationToken).ConfigureAwait(false);
        if (item.Info.IsFolder || item.Content is not { } content || item.RevisionId is null)
        {
            throw new ServiceException(item.Info.Held ? "That item cannot be read with the link's keys, so it was not downloaded." : "That is not a file.");
        }

        using var contentKey = content.Open();

        // One buffer for the file's blocks, as large as its largest: each block is read into it, checked and decrypted
        // from it.
        var encrypted = new BlockBuffer(MostBlockBytes);
        var temporary = DownloadTemporary.For(localFilePath);
        var created = false;
        var isNamed = false;
        try
        {
            string digest;
            await using (var destination = new FileStream(temporary, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.Asynchronous }))
            {
                created = true;
                var room = DiskRoom.For(temporary);
                if (item.Info.Size is { } size)
                {
                    Sha1WriteStream.ThrowIfNoRoomFor(size, room);
                }

                using var written = new Sha1WriteStream(destination, Sha1WriteStream.AtMostFor(item.Info.Size ?? -1), room);
                long done = 0;
                var expected = 1;
                while (true)
                {
                    var path = $"v2/volumes/{Escape(VolumeId)}/files/{Escape(id)}/revisions/{Escape(item.RevisionId)}?PageSize=20&FromBlockIndex={expected}";
                    using var page = await GetAsync(path, "the file's content", cancellationToken).ConfigureAwait(false);
                    if (!page.RootElement.TryGetProperty("Revision", out var revision) || !revision.TryGetProperty("Blocks", out var blocks) || blocks.ValueKind != JsonValueKind.Array)
                    {
                        throw Unreadable();
                    }

                    var count = 0;
                    foreach (var block in blocks.EnumerateArray().OrderBy(b => Number(b, "Index") ?? 0))
                    {
                        // In order, each once, from the first: a server cannot leave one out, repeat one or swap two.
                        if (Number(block, "Index") != expected || expected > MostBlocks)
                        {
                            throw new ServiceException("The file's content came out of order from Proton, so it was not kept.");
                        }

                        var plain = await BlockAsync(block, contentKey, encrypted, cancellationToken).ConfigureAwait(false);
                        await written.WriteAsync(plain, cancellationToken).ConfigureAwait(false);
                        done += plain.Length;
                        if (item.Info.Size is > 0 and var total)
                        {
                            progress?.Report(Math.Min(0.99, (double)done / total));
                        }

                        expected++;
                        count++;
                    }

                    if (count == 0)
                    {
                        break;
                    }
                }

                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                destination.Flush(flushToDisk: true);
                var sha1 = written.Digest();
                digest = Convert.ToHexStringLower(sha1);
                if (item.Sha1 is { } stated && !sha1.AsSpan().SequenceEqual(stated))
                {
                    throw new ServiceException("The file that came is not the one its uploader described, so it was not kept.");
                }

                if (item.Info.Size is { } size2 && done != size2)
                {
                    throw new ServiceException("The file that came is not as large as its uploader said, so it was not kept.");
                }
            }

            if (item.Info.ModifiedUtc is { } modified)
            {
                File.SetLastWriteTimeUtc(temporary, modified);
            }

            cancellationToken.ThrowIfCancellationRequested();
            DownloadTemporary.GiveName(temporary, localFilePath, () =>
            {
                isNamed = true;
                named?.Invoke(digest);
            });
            progress?.Report(1);

            return digest;
        }
        finally
        {
            if (created && !isNamed)
            {
                File.Delete(temporary);
            }
        }
    }

    /// <summary>One block: fetched with its token, checked against the hash listed for it, and decrypted.</summary>
    private async Task<ReadOnlyMemory<byte>> BlockAsync(JsonElement block, PgpSessionKey contentKey, BlockBuffer buffer, CancellationToken cancellationToken)
    {
        var address = Text(block, "BareURL") is { } bare && Uri.TryCreate(bare, UriKind.Absolute, out var parsed) ? parsed : throw Unreadable();
        var token = Text(block, "Token") is { Length: > 0 and <= 4096 } t ? t : throw Unreadable();
        var hash = Base64(Text(block, "Hash"));

        var http = _api.Services.GetRequiredService<IHttpClientFactory>().CreateClient(ApiClientConfigurator.DriveHttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Add("pm-storage-token", token);
        Authorize(request);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new ServiceException($"Proton did not give a part of the file (its answer: {(int)response.StatusCode}).");
        }

        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var encrypted = await buffer.FillAsync(body, response.Content.Headers.ContentLength, cancellationToken).ConfigureAwait(false);
        if (!SHA256.HashData(encrypted.Span).AsSpan().SequenceEqual(hash))
        {
            throw new ServiceException("A part of the file is not the one listed for it, so the file was not kept.");
        }

        try
        {
            // What Proton's library decrypted into, as it is: not copied once more.
            return PgpDecrypter.Decrypt(encrypted.Span, contentKey);
        }
        catch (CryptographicException)
        {
            throw new ServiceException("A part of the file does not open with the file's key, so the file was not kept.");
        }
    }

    /// <summary>
    /// Where a file's encrypted blocks are read into, one after another: as large as the largest so far, and never more
    /// than a block may be. (Each block went through a stream that grew by doubling and was then copied whole: about
    /// 12 MiB allocated for a 4 MiB block, and 20 MiB for one a little over. Review of 12 December.)
    /// </summary>
    internal sealed class BlockBuffer(int limit)
    {
        private readonly byte[] _one = new byte[1];
        private byte[] _bytes = [];

        /// <summary>The whole of <paramref name="body"/>, read into the buffer; refused once it is past the limit.</summary>
        public async ValueTask<ReadOnlyMemory<byte>> FillAsync(Stream body, long? expected, CancellationToken cancellationToken)
        {
            if (expected > limit)
            {
                throw TooLarge();
            }

            // As large as the answer says it is, at once; what it says is not trusted beyond that (it may send more).
            if (expected is { } length && length > _bytes.Length)
            {
                _bytes = new byte[length];
            }
            else if (_bytes.Length == 0)
            {
                _bytes = new byte[Math.Min(limit, 64 * 1024)];
            }

            var filled = 0;
            while (true)
            {
                if (filled == _bytes.Length)
                {
                    // Full: fine if that is the end of it (a block is usually exactly as long as was said), and only
                    // made larger for a byte that is really there.
                    if (await body.ReadAsync(_one, cancellationToken).ConfigureAwait(false) == 0)
                    {
                        break;
                    }

                    if (filled >= limit)
                    {
                        throw TooLarge();
                    }

                    Array.Resize(ref _bytes, (int)Math.Min(limit, Math.Max(_bytes.Length * 2L, 64 * 1024)));
                    _bytes[filled++] = _one[0];

                    continue;
                }

                var read = await body.ReadAsync(_bytes.AsMemory(filled), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                filled += read;
            }

            return _bytes.AsMemory(0, filled);
        }

        private static ServiceException TooLarge() => new("A part of the file is larger than any Proton makes, so it was not kept.");
    }

    // --- Requests, with the link's session.

    private Task<JsonDocument> GetAsync(string path, string what, CancellationToken cancellationToken) =>
        WithSessionAsync(() => new HttpRequestMessage(HttpMethod.Get, "unauth/" + path), what, cancellationToken);

    private Task<JsonDocument> PostAsync(string path, JsonObject body, string what, CancellationToken cancellationToken) =>
        WithSessionAsync(() => new HttpRequestMessage(HttpMethod.Post, "unauth/" + path) { Content = JsonContent.Create(body) }, what, cancellationToken);

    /// <summary>A request with the link's session; once more after the handshake again if Proton says the session has ended.</summary>
    private async Task<JsonDocument> WithSessionAsync(Func<HttpRequestMessage> make, string what, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = make();
            Authorize(request);
            try
            {
                return await SendAsync(_api, request, what, cancellationToken).ConfigureAwait(false);
            }
            catch (SessionEndedException) when (attempt == 0)
            {
                var session = await AuthenticateAsync(_api, _address, _fullPassword, cancellationToken).ConfigureAwait(false);
                using var renewedKey = session.ShareKey;
                lock (_lock)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (session.VolumeId != VolumeId || session.RootId != RootId
                        || OpenPgpPackets.Fingerprint(renewedKey.ToPublic()) != OpenPgpPackets.Fingerprint(_shareKey.ToPublic()))
                    {
                        throw new ServiceException("The shared item changed while the link was open. Open the link again to check it.");
                    }

                    // The request being retried may itself still be using the original share key to read the root.
                    (_uid, _accessToken) = (session.Uid, session.AccessToken);
                }
            }
        }
    }

    private void Authorize(HttpRequestMessage request)
    {
        lock (_lock)
        {
            // Both named: the handler that adds the user's session leaves such a request as it is.
            request.Headers.Add("x-pm-uid", _uid);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
        }
    }

    private sealed class SessionEndedException() : Exception("The link's session ended");

    /// <param name="wrongPassword">The password handshake: a refusal is of the address or password, not the session.</param>
    /// <param name="ownersPassword">An owner's password was given besides the address: a refusal is said to be of it.</param>
    private static async Task<JsonDocument> SendAsync(ProtonApi api, HttpRequestMessage request, string what, CancellationToken cancellationToken, bool wrongPassword = false, bool ownersPassword = false)
    {
        var http = api.Services.GetRequiredService<IHttpClientFactory>().CreateClient(ApiClientConfigurator.DriveHttpClientName);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var limited = new LimitedMemoryStream(8 * 1024 * 1024, () => new InvalidDataException($"Proton's answer for {what} is larger than any real one"));
        await stream.CopyToAsync(limited, cancellationToken).ConfigureAwait(false);
        JsonDocument? json = null;
        try
        {
            // Read from the stream's own buffer, which the document then holds: not copied once more.
            json = limited.Length > 0 ? JsonDocument.Parse(new ReadOnlyMemory<byte>(limited.GetBuffer(), 0, (int)limited.Length)) : null;
        }
        catch (JsonException)
        {
            // Said by its status below.
        }

        if (response.IsSuccessStatusCode && json is not null)
        {
            return json;
        }

        var code = json is null ? null : Number(json.RootElement, "Code");
        json?.Dispose();
        if (response.StatusCode == HttpStatusCode.Unauthorized && !wrongPassword)
        {
            throw new SessionEndedException();
        }

        throw response.StatusCode switch
        {
            // Proton says a link that is gone, expired or not there as "not found".
            HttpStatusCode.NotFound or HttpStatusCode.Gone => new ServiceException("That link does not open: it was removed, it expired, or the address is not quite right."),
            _ when wrongPassword && code is 2011 or 8002 or 2028 => new ServiceException("That password does not open the link."),
            HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadRequest when wrongPassword && ownersPassword => new ServiceException("That password does not open the link."),
            HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadRequest when wrongPassword => new ServiceException("That link does not open with that address and password: one of them is not right, or the link expired."),
            HttpStatusCode.TooManyRequests => new ServiceException("Proton asks to wait a little before this link is tried again."),
            _ => new ServiceException($"Proton did not give {what} (its answer: {(int)response.StatusCode}{(code is { } c ? $", {c}" : "")})."),
        };
    }

    private static ServiceException Unreadable() => new("Proton's answer for this link could not be read, so it was not opened.");

    private static string Id(string? id) => id is { Length: > 0 and <= LongestId } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '=') ? id : throw Unreadable();

    private static byte[] Base64(string? text)
    {
        try
        {
            return Convert.FromBase64String(text ?? throw Unreadable());
        }
        catch (FormatException)
        {
            throw Unreadable();
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Number(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

    private static string Escape(string id) => Uri.EscapeDataString(id);

    // --- Nothing can be changed through a link.

    public Task<string> CreateFolderAsync(string parentId, string name, CancellationToken cancellationToken) => throw ReadOnly();

    public Task<IReadOnlyList<string>> AncestryAsync(string id, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>([id]);

    public Task RenameAsync(string id, string newName, CancellationToken cancellationToken) => throw ReadOnly();

    public Task MoveAsync(string id, string newParentId, CancellationToken cancellationToken) => throw ReadOnly();

    public Task TrashAsync(string id, CancellationToken cancellationToken) => throw ReadOnly();

    public Task UploadAsync(string localFilePath, string parentId, IProgress<double>? progress, CancellationToken cancellationToken) => throw ReadOnly();

    private static NotSupportedException ReadOnly() => new("Nothing is changed through a link");
}
