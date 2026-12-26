// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json.Nodes;
using DADrive.Core.Backend.ProtonAccount;

namespace DADrive.Core.Tests;

/// <summary>
/// Another account's Drive (a friend's), as far as the user sees it: the items the friend shares with the user, on the
/// friend's volume, and the friend's share of them, with the user a member once they accept the friend's invitation.
/// Answered in the shapes Proton's Drive SDK reads for a member: the share's passphrase opened to the user's address
/// key by the key packet the invitation gave, and the top item with no parent of its own (the friend's folder above it
/// is not the user's to see).
/// </summary>
internal sealed partial class FakeDrive
{
    public const string FriendVolumeId = "friends-volume";

    /// <summary>A share of the friend's, as the friend made it; the user is a member once an invitation to it is accepted.</summary>
    public sealed class FriendShare
    {
        public required string Id { get; init; }

        public required string RootLinkId { get; init; }

        public required bool RootIsFolder { get; init; }

        /// <summary>The share's key, locked with its passphrase, armored.</summary>
        public required string Key { get; init; }

        /// <summary>The share's passphrase message without its key packets: what each member's key packet opens.</summary>
        public required byte[] PassphraseData { get; init; }

        public required string PassphraseSignature { get; init; }

        public required string CreatorEmail { get; init; }

        /// <summary>The user's membership, once they accepted: their key packet for the passphrase, and the inviter's signature on it.</summary>
        public string? MemberId { get; set; }

        public byte[]? MemberKeyPacket { get; set; }

        public string? InviterSignature { get; set; }

        public int Permissions { get; set; } = 4;

        public long InviteTime { get; set; }
    }

    /// <summary>The friend's shares, by their IDs.</summary>
    public Dictionary<string, FriendShare> FriendShares { get; } = new(StringComparer.Ordinal);

    private readonly HashSet<string> _friendNodes = new(StringComparer.Ordinal);

    /// <summary>Puts an item onto the friend's Drive, unannounced: the user's own change feed knows nothing of it.</summary>
    public Node AddFriendNode(Node node)
    {
        PlantQuietly(node);
        _friendNodes.Add(node.Id);

        return node;
    }

    private FriendShare? FriendShareOf(string rootLinkId) => FriendShares.Values.FirstOrDefault(s => s.RootLinkId == rootLinkId);

    private HttpResponseMessage? FriendAnswer(string method, string[] parts, Dictionary<string, string> query, JsonObject? json)
    {
        return (method, parts) switch
        {
            // The user has no Photos: as Proton answers then (what tells the SDK which volumes are the user's own).
            ("GET", ["drive", "v2", "shares", "photos"]) => Refuse(2501, "Photos share does not exist"),
            ("GET", ["drive", "v2", "sharedwithme"]) => Ok(new JsonObject
            {
                ["Links"] = new JsonArray([.. FriendShares.Values.Where(s => s.MemberId is not null).Select(s => (JsonNode)new JsonObject
                {
                    ["VolumeID"] = FriendVolumeId,
                    ["ShareID"] = s.Id,
                    ["LinkID"] = s.RootLinkId,
                    ["ShareTargetType"] = s.RootIsFolder ? 1 : 2,
                })]),
                ["AnchorID"] = null,
                ["More"] = false,
            }),
            ("POST", ["drive", "v2", "volumes", FriendVolumeId, "links"]) => Ok(new JsonObject
            {
                ["Links"] = new JsonArray([.. json!["LinkIDs"]!.AsArray()
                    .Select(i => i!.GetValue<string>())
                    .Where(id => _friendNodes.Contains(id) && IsSeenByMember(id))
                    .Select(id => (JsonNode)FriendLink(_nodes[id]))]),
            }),
            ("GET", ["drive", "v2", "volumes", FriendVolumeId, "folders", var id, "children"]) when _friendNodes.Contains(id) && IsSeenByMember(id) => Ok(new JsonObject
            {
                ["LinkIDs"] = new JsonArray([.. ChildrenOf(id).Where(n => _friendNodes.Contains(n.Id)).Select(n => (JsonNode)n.Id)]),
                ["AnchorID"] = null,
                ["More"] = false,
            }),
            ("GET", ["drive", "v2", "volumes", FriendVolumeId, "files", var id, "revisions", var rev]) when _friendNodes.Contains(id) && IsSeenByMember(id) => RevisionAnswer(id, rev, query),
            ("POST", ["drive", "v2", "volumes", FriendVolumeId, "links", var id, "checkAvailableHashes"]) when IsSeenByMember(id) => AvailableHashes(id, json!),
            ("GET", ["drive", "volumes", FriendVolumeId, "links", var id, "context"]) when MembershipFor(id) is { } share =>
                Ok(new JsonObject { ["ContextShareID"] = share.Id }),
            ("POST", ["drive", "v2", "volumes", FriendVolumeId, "folders"]) when CanEdit(Text(json!, "ParentLinkID")) => CreateFolder(json!),
            ("POST", ["drive", "v2", "volumes", FriendVolumeId, "files"]) when CanEdit(Text(json!, "ParentLinkID")) => CreateFile(json!),
            ("POST", ["drive", "v2", "volumes", FriendVolumeId, "files", var id, "revisions"]) when CanEdit(id) => CreateRevision(id, json!),
            ("GET", ["drive", "v2", "volumes", FriendVolumeId, "links", var id, "revisions", var rev, "verification"]) when CanEdit(id) => Verification(id, rev),
            ("PUT", ["drive", "v2", "volumes", FriendVolumeId, "files", var id, "revisions", var rev]) when CanEdit(id) => Commit(id, rev, json!),
            ("POST", ["drive", "v2", "volumes", FriendVolumeId, "delete_multiple"]) when json!["LinkIDs"]!.AsArray().All(i => CanEdit(i!.GetValue<string>())) => DeleteDrafts(json!),
            ("PUT", ["drive", "volumes", FriendVolumeId, "links", "move-multiple"]) when CanEdit(Text(json!, "ParentLinkID")) => RenameFriendChildren(json!),
            ("POST", ["drive", "volumes", FriendVolumeId, "revisions", "thumbnails"]) => RevisionThumbnailTargets(json!),
            ("GET", ["drive", "shares", var id]) when FriendShares.TryGetValue(id, out var share) => share.MemberId is null ? Refuse(2501, "Share not found") : Ok(MemberShareAnswer(share)),
            ("DELETE", ["drive", "v2", "shares", var id, "members", var member]) when FriendShares.TryGetValue(id, out var share) && share.MemberId == member => Leave(share),
            _ => null,
        };
    }

    /// <summary>Whether the user, as a member, sees an item of the friend's: one in a share they are in, or below one.</summary>
    private bool IsSeenByMember(string id) => MembershipFor(id) is not null;

    private bool CanEdit(string? id) => id is not null && MembershipFor(id) is { } member && (member.Permissions & 2) != 0;

    private FriendShare? MembershipFor(string id)
    {
        for (var at = _nodes.GetValueOrDefault(id); at is not null; at = at.ParentId is { } parent ? _nodes.GetValueOrDefault(parent) : null)
            if (FriendShareOf(at.Id) is { MemberId: not null } member) return member;
        return null;
    }

    private HttpResponseMessage RenameFriendChildren(JsonObject request)
    {
        var results = new JsonArray();
        foreach (var link in request["Links"]!.AsArray().OfType<JsonObject>())
        {
            var id = Text(link, "LinkID")!;
            if (!CanEdit(id) || _nodes[id].ParentId != Text(request, "ParentLinkID")) return Refuse(2501, "No access");
            var item = link.DeepClone().AsObject();
            item["ParentLinkID"] = request["ParentLinkID"]?.DeepClone();
            item["NameSignatureEmail"] = request["NameSignatureEmail"]?.DeepClone();
            if (request["SignatureEmail"] is { } email) item["SignatureEmail"] = email.DeepClone();
            // The SDK move endpoint replaces the recipient key packets, preserving the encrypted passphrase data.
            var old = OpenPgpPackets.Dearmor(_nodes[id].NodePassphrase);
            var packets = OpenPgpPackets.Dearmor(Text(item, "NodePassphrase")!);
            item["NodePassphrase"] = Armor([.. packets, .. old[OpenPgpPackets.KeyPacketsLength(old)..]]);
            using var response = Move(id, item);
            var result = JsonNode.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())!;
            results.Add(new JsonObject { ["LinkID"] = id, ["Response"] = result });
        }
        return Ok(new JsonObject { ["Code"] = 1001, ["Responses"] = results });
    }

    private JsonObject FriendLink(Node node)
    {
        var link = SdkLink(node);
        if (FriendShareOf(node.Id) is { } share)
        {
            // The top of the share: no parent the member may see, and reached through the share.
            link["Link"]!["ParentLinkID"] = null;
            link["Sharing"] = new JsonObject { ["ShareID"] = share.Id, ["ShareURLID"] = null };
            link["Membership"] = new JsonObject
            {
                ["ShareID"] = share.Id,
                ["MembershipID"] = share.MemberId,
                ["Permissions"] = share.Permissions,
                ["InviteTime"] = share.InviteTime,
                ["InviterEmail"] = share.CreatorEmail,
                ["MemberSharePassphraseKeyPacket"] = Convert.ToBase64String(share.MemberKeyPacket!),
                ["InviterSharePassphraseKeyPacketSignature"] = share.InviterSignature,
            };
        }
        else
        {
            link["Sharing"] = null;
        }

        return link;
    }

    private JsonObject MemberShareAnswer(FriendShare share)
    {
        var now = Now();

        return new JsonObject
        {
            ["ShareID"] = share.Id,
            ["VolumeID"] = FriendVolumeId,
            ["Type"] = 2,
            ["State"] = 1,
            ["Creator"] = share.CreatorEmail,
            ["Locked"] = false,
            ["CreateTime"] = now,
            ["ModifyTime"] = now,
            ["LinkID"] = share.RootLinkId,
            ["LinkType"] = share.RootIsFolder ? 1 : 2,
            ["Key"] = share.Key,

            // The passphrase as the member opens it: their own key packet before what it opens.
            ["Passphrase"] = Armor([.. share.MemberKeyPacket!, .. share.PassphraseData]),
            ["PassphraseSignature"] = share.PassphraseSignature,
            ["AddressID"] = Share!.AddressId,
            ["Memberships"] = new JsonArray(new JsonObject
            {
                ["MemberID"] = share.MemberId,
                ["ShareID"] = share.Id,
                ["AddressID"] = Share!.AddressId,
                ["AddressKeyID"] = Share!.AddressKeyId,
                ["Inviter"] = share.CreatorEmail,
                ["Permissions"] = share.Permissions,
                ["KeyPacket"] = Convert.ToBase64String(share.MemberKeyPacket!),
                ["State"] = 1,
                ["CreateTime"] = share.InviteTime,
                ["ModifyTime"] = share.InviteTime,
                ["Unlockable"] = true,
            }),
        };
    }

    private static HttpResponseMessage Leave(FriendShare share)
    {
        share.MemberId = null;
        share.MemberKeyPacket = null;

        return Ok(new JsonObject());
    }

    /// <summary>A binary OpenPGP message (or signature), armored as Proton stores them.</summary>
    public static string Armor(byte[] message, Proton.Cryptography.Pgp.PgpBlockType type = Proton.Cryptography.Pgp.PgpBlockType.Message)
    {
        var buffer = new byte[Proton.Cryptography.Pgp.PgpArmorEncoder.GetMaxLengthAfterEncoding(message.Length)];
        var length = Proton.Cryptography.Pgp.PgpArmorEncoder.Encode(message, type, buffer);

        return System.Text.Encoding.ASCII.GetString(buffer, 0, length);
    }
}
