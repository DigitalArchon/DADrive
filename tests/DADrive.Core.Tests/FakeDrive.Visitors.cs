// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using System.Text.Json.Nodes;
using DADrive.Core.Backend.ProtonAccount;
using Proton.Cryptography.Pgp;
using Proton.Cryptography.Srp;

namespace DADrive.Core.Tests;

/// <summary>
/// Visitors of a public link, as Proton's API serves them (its JavaScript SDK: sharingPublic): the link's details and
/// the password handshake (<c>drive/urls/&lt;token&gt;/info</c> and <c>/auth</c>, with no session), which gives the visitor a
/// session of the link's own; with it, the Drive's usual reads under <c>drive/unauth/</c>, of the shared item and what
/// is below it, and nothing else. The shared item's passphrase and name are handed out with the share's key packets,
/// so that the share's key opens them.
/// </summary>
internal sealed partial class FakeDrive
{
    private sealed record VisitorSession(string Uid, string AccessToken, ItemShare Share);

    private readonly Dictionary<string, (SrpServerHandshake Handshake, ItemShare Share, JsonObject Url)> _handshakes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, VisitorSession> _visitors = new(StringComparer.Ordinal);
    private int _nextVisitor;

    /// <summary>How many children one page of a folder's listing holds, for a visitor.</summary>
    public int VisitorChildrenPage { get; set; } = 150;

    /// <summary>As a server can: its proof of the link's password, given wrong.</summary>
    public bool VisitorProofWrong { get; set; }

    public string? VisitorRootId { get; set; }

    /// <summary>
    /// A folder's listing for a visitor naming what is in the trash as well, its details then giving it as trashed:
    /// what Proton's web client reckons with, and what an item trashed between the listing and its details looks like.
    /// </summary>
    public bool VisitorListsTrashed { get; set; }

    /// <summary>The most items one answer with details holds for a visitor, however many were asked for.</summary>
    public int VisitorDetailsAtMost { get; set; } = int.MaxValue;

    /// <summary>Visitors' sessions that ended: the next request with one is refused as a session that ended.</summary>
    public void EndVisitorSessions() => _visitors.Clear();

    /// <summary>The visitors' handshakes that succeeded.</summary>
    public int VisitorsLetIn { get; private set; }

    /// <summary>
    /// A visitor's request: the link's routes, answered with no session, or the Drive's reads under <c>drive/unauth/</c>,
    /// with the link's session. Null for any other request.
    /// </summary>
    public HttpResponseMessage? VisitorAnswer(string method, Uri uri, string? body, string? uid, string? authorization, byte[] bytes, string? contentType, string? storageToken)
    {
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        var json = body is { Length: > 0 } ? JsonNode.Parse(body) as JsonObject : null;
        switch (method, parts)
        {
            case ("GET", ["drive", "urls", var token, "info"]):
                return LinkInfo(token);
            case ("POST", ["drive", "urls", var token, "auth"]):
                return LinkAuth(token, json);
            case (_, ["drive", "unauth", .. var rest]):
                if (uid is null || !_visitors.TryGetValue(uid, out var visitor) || authorization != $"Bearer {visitor.AccessToken}")
                {
                    return Refuse(401, "Invalid access token", status: System.Net.HttpStatusCode.Unauthorized);
                }

                return VisitorRead(method, [.. rest], uri, json, visitor);
            default:
                return null;
        }
    }

    private (ItemShare Share, JsonObject Url)? LinkOf(string token)
    {
        foreach (var share in ItemShares.Values)
        {
            foreach (var url in share.Urls.Values)
            {
                if (url["Token"]?.GetValue<string>() == token
                    && (url["ExpirationTime"] is not { } expires || expires.GetValueKind() != System.Text.Json.JsonValueKind.Number || expires.GetValue<long>() > Now()))
                {
                    return (share, url);
                }
            }
        }

        return null;
    }

    private HttpResponseMessage LinkInfo(string token)
    {
        if (LinkOf(token) is not { } found)
        {
            return Refuse(2501, "Link not found", status: System.Net.HttpStatusCode.NotFound);
        }

        var (share, url) = found;

        var handshake = SrpServerHandshake.Generate(ModulusBytes(), Convert.FromBase64String(url["SRPVerifier"]!.GetValue<string>()), 2048);
        var session = $"srp-{++_nextVisitor}";
        _handshakes[session] = (handshake, share, url);

        return Ok(new JsonObject
        {
            ["Modulus"] = FakeProton.SignedModulus,
            ["ServerEphemeral"] = Convert.ToBase64String(handshake.Ephemeral),
            ["UrlPasswordSalt"] = url["UrlPasswordSalt"]!.DeepClone(),
            ["SRPSession"] = session,
            ["Version"] = 4,
            ["Flags"] = url["Flags"]?.DeepClone() ?? 2,
            ["VendorType"] = 0,
        });
    }

    private HttpResponseMessage LinkAuth(string token, JsonObject? json)
    {
        if (json is null || LinkOf(token) is null || !_handshakes.Remove(json["SRPSession"]?.GetValue<string>() ?? "", out var started))
        {
            return Refuse(2501, "Link not found", status: System.Net.HttpStatusCode.NotFound);
        }

        using var handshake = started.Handshake;
        if (!handshake.TryComputeSharedKey(Convert.FromBase64String(json["ClientProof"]!.GetValue<string>()), Convert.FromBase64String(json["ClientEphemeral"]!.GetValue<string>()), out var proof))
        {
            return Refuse(8002, "Incorrect login credentials");
        }

        if (VisitorProofWrong)
        {
            proof[0] ^= 1;
        }

        var visitor = new VisitorSession($"visitor-{++_nextVisitor}", $"visitor-token-{_nextVisitor}", started.Share);
        _visitors[visitor.Uid] = visitor;
        VisitorsLetIn++;
        var made = started.Share.Made;

        return Ok(new JsonObject
        {
            ["ServerProof"] = Convert.ToBase64String(proof),
            ["UID"] = visitor.Uid,
            ["AccessToken"] = visitor.AccessToken,
            ["Share"] = new JsonObject
            {
                ["ShareID"] = started.Share.Id,
                ["VolumeID"] = VolumeId,
                ["LinkID"] = VisitorRootId ?? started.Share.RootLinkId,
                ["ShareKey"] = made["ShareKey"]!.DeepClone(),
                // The share's passphrase, with the key packet the link's password opens in place of the owner's.
                ["SharePassphrase"] = Rewrapped(made["SharePassphrase"]!.GetValue<string>(), started.Url["SharePassphraseKeyPacket"]!.GetValue<string>()),
                ["SharePasswordSalt"] = started.Url["SharePasswordSalt"]!.DeepClone(),
                ["PublicPermissions"] = started.Url["Permissions"]?.DeepClone() ?? 4,
            },
        });
    }

    /// <summary>A visitor's read, of the shared item or what is below it; anything else as not there.</summary>
    private HttpResponseMessage VisitorRead(string method, string[] rest, Uri uri, JsonObject? json, VisitorSession visitor)
    {
        var rootId = visitor.Share.RootLinkId;
        bool Inside(string id)
        {
            for (var node = Find(id); node is not null; node = node.ParentId is { } parent ? Find(parent) : null)
            {
                if (node.Id == rootId)
                {
                    return node.State == LinkState.Active;
                }
            }

            return false;
        }

        switch (method, rest)
        {
            case ("POST", ["v2", "volumes", VolumeId, "links"]):
            {
                var asked = json!["LinkIDs"]!.AsArray().Select(i => i!.GetValue<string>()).Where(Inside).ToList();
                var links = new JsonArray();
                foreach (var node in asked.Select(Find).OfType<Node>().Where(n => !(n.Type == LinkType.File && n.State == LinkState.Draft)).Take(VisitorDetailsAtMost))
                {
                    var link = SdkLink(node);
                    if (node.Id == rootId)
                    {
                        // Opened with the share's key: the passphrase's and name's key packets are the share's.
                        link["Link"]!["NodePassphrase"] = Rewrapped(node.NodePassphrase, visitor.Share.Made["PassphraseKeyPacket"]!.GetValue<string>());
                        link["Link"]!["Name"] = Rewrapped(node.Name, visitor.Share.Made["NameKeyPacket"]!.GetValue<string>());
                    }

                    links.Add(link);
                }

                return Ok(new JsonObject { ["Links"] = links });
            }

            case ("GET", ["v2", "volumes", VolumeId, "folders", var id, "children"]) when Inside(id):
            {
                var query = Query(uri);
                var children = _order.Where(n => n.ParentId == id && (n.State == LinkState.Active || (VisitorListsTrashed && n.State == LinkState.Trashed))).Select(n => n.Id).ToList();
                var from = query.TryGetValue("AnchorID", out var anchor) ? children.IndexOf(anchor) + 1 : 0;
                var page = children.Skip(from).Take(VisitorChildrenPage).ToList();
                var more = from + page.Count < children.Count;

                return Ok(new JsonObject
                {
                    ["LinkIDs"] = new JsonArray([.. page.Select(c => (JsonNode)c)]),
                    ["More"] = more,
                    ["AnchorID"] = more ? page[^1] : null,
                });
            }

            case ("GET", ["v2", "volumes", VolumeId, "files", var id, "revisions", var revision]) when Inside(id):
                return RevisionAnswer(id, revision, Query(uri));

            default:
                return Refuse(2501, "File or folder not found", status: System.Net.HttpStatusCode.NotFound);
        }
    }

    /// <summary>An armored message with its key packets replaced by others (base64): what Proton hands a share's member or visitor.</summary>
    private static string Rewrapped(string armored, string keyPacket)
    {
        var message = OpenPgpPackets.Dearmor(armored);
        var data = message[OpenPgpPackets.KeyPacketsLength(message)..];

        return Encoding.ASCII.GetString(PgpArmorEncoder.Encode([.. Convert.FromBase64String(keyPacket), .. data], PgpBlockType.Message));
    }

    /// <summary>The modulus in the signed one Proton gives (and the fake too): base64, between the header and the signature.</summary>
    private static byte[] ModulusBytes()
    {
        var text = FakeProton.SignedModulus.Replace("\r", "", StringComparison.Ordinal);
        var start = text.IndexOf("\n\n", StringComparison.Ordinal) + 2;
        var end = text.IndexOf("\n-----BEGIN PGP SIGNATURE-----", StringComparison.Ordinal);

        return Convert.FromBase64String(text[start..end].Trim());
    }
}
