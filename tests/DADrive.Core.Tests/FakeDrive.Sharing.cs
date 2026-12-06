// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json.Nodes;

namespace DADrive.Core.Tests;

/// <summary>
/// Sharing on the stand-in Drive, as Proton's API has it (the shapes of Proton's JavaScript SDK, which shares; its C#
/// SDK does not): a share made of an item, the public links to it, "shared by me", and removing them. It keeps what
/// the client sent as it was sent, so a test can open a link as a visitor would and see that it works.
/// </summary>
internal sealed partial class FakeDrive
{
    /// <summary>A share made of an item for sharing it, with its links, as the client sent them.</summary>
    public sealed class ItemShare
    {
        public required string Id { get; init; }

        public required string RootLinkId { get; init; }

        public required JsonObject Made { get; init; }

        public Dictionary<string, JsonObject> Urls { get; } = new(StringComparer.Ordinal);

        /// <summary>Invitations to it not accepted yet, as the client sent them, by their IDs.</summary>
        public Dictionary<string, JsonObject> Invitations { get; } = new(StringComparer.Ordinal);

        /// <summary>What the last invitation asked Proton to put in its email.</summary>
        public JsonObject? EmailDetails { get; set; }

        /// <summary>The people in it, by their member IDs.</summary>
        public Dictionary<string, JsonObject> Members { get; } = new(StringComparer.Ordinal);

        /// <summary>The invitations whose email was asked to be sent again, in order.</summary>
        public List<string> EmailsSentAgain { get; } = [];
    }

    /// <summary>
    /// An invitation to the user, to an item someone else shares: as Proton's API gives one, with the share and the item
    /// (on the other's Drive), and what the user answered (the session key signature sent with an acceptance).
    /// </summary>
    public sealed class Incoming
    {
        public required JsonObject Invitation { get; init; }

        public required JsonObject Share { get; init; }

        public required JsonObject Link { get; init; }

        public string? Answer { get; set; }

        public string? SessionKeySignature { get; set; }
    }

    /// <summary>Invitations to the user from others, by their IDs.</summary>
    public Dictionary<string, Incoming> IncomingInvitations { get; } = new(StringComparer.Ordinal);

    /// <summary>The shares of items, by their IDs.</summary>
    public Dictionary<string, ItemShare> ItemShares { get; } = new(StringComparer.Ordinal);

    private int _nextShare;

    /// <summary>As a server can: the share an item is said to be the top of, by the item's ID (another item's share).</summary>
    public Dictionary<string, string> SharingSaidOf { get; } = new(StringComparer.Ordinal);

    /// <summary>As a server can: the item a share is said to be of, when it is read, by the share's ID.</summary>
    public Dictionary<string, string> ShareSaidToBeOf { get; } = new(StringComparer.Ordinal);

    /// <summary>As a server can: changes each link as it is listed (its flags, say), not as stored.</summary>
    public Action<JsonObject>? ShowUrlOtherwise { get; set; }

    private JsonObject? SharingOf(string linkId) =>
        (SharingSaidOf.TryGetValue(linkId, out var said) && ItemShares.TryGetValue(said, out var claimed) ? claimed : ItemShares.Values.FirstOrDefault(s => s.RootLinkId == linkId)) is { } share
            ? new JsonObject { ["ShareID"] = share.Id, ["ShareURLID"] = share.Urls.Keys.FirstOrDefault() }
            : null;

    private JsonNode ListedUrl(JsonObject url)
    {
        var shown = (JsonObject)url.DeepClone();
        ShowUrlOtherwise?.Invoke(shown);

        return shown;
    }

    private HttpResponseMessage? SharingAnswer(string method, string[] parts, Dictionary<string, string> query, JsonObject? json)
    {
        return (method, parts) switch
        {
            ("POST", ["drive", "volumes", VolumeId, "shares"]) => CreateItemShare(json!),
            ("GET", ["drive", "shares", var id]) when ItemShares.TryGetValue(id, out var share) => Ok(ItemShareAnswer(share)),
            ("DELETE", ["drive", "shares", var id]) when ItemShares.TryGetValue(id, out var share) => DeleteItemShare(share, query.GetValueOrDefault("Force") == "1"),
            ("POST", ["drive", "shares", var id, "urls"]) when ItemShares.TryGetValue(id, out var share) => CreateUrl(share, json!),
            ("GET", ["drive", "shares", var id, "urls"]) when ItemShares.TryGetValue(id, out var share) => Ok(new JsonObject { ["ShareURLs"] = new JsonArray([.. share.Urls.Values.Select(ListedUrl)]) }),
            ("PUT", ["drive", "shares", var id, "urls", var url]) when ItemShares.TryGetValue(id, out var share) && share.Urls.ContainsKey(url) => UpdateUrl(share, url, json!),
            ("DELETE", ["drive", "shares", var id, "urls", var url]) when ItemShares.TryGetValue(id, out var share) && share.Urls.Remove(url) => Ok(new JsonObject()),
            ("POST", ["drive", "v2", "shares", var id, "invitations"]) when ItemShares.TryGetValue(id, out var share) => Invite(share, json!),
            ("GET", ["drive", "v2", "shares", var id, "invitations"]) when ItemShares.TryGetValue(id, out var share) => Ok(new JsonObject { ["Invitations"] = new JsonArray([.. share.Invitations.Values.Select(i => (JsonNode)i.DeepClone())]) }),
            ("GET", ["drive", "v2", "shares", var id, "members"]) when ItemShares.TryGetValue(id, out var share) => Ok(new JsonObject { ["Members"] = new JsonArray([.. share.Members.Values.Select(m => (JsonNode)m.DeepClone())]) }),
            ("DELETE", ["drive", "v2", "shares", var id, "invitations", var invitation]) when ItemShares.TryGetValue(id, out var share) && share.Invitations.Remove(invitation) => Ok(new JsonObject()),
            ("PUT", ["drive", "v2", "shares", var id, "invitations", var invitation]) when ItemShares.TryGetValue(id, out var share) && share.Invitations.TryGetValue(invitation, out var invited) => SetPermissions(invited, json!),
            ("PUT", ["drive", "v2", "shares", var id, "members", var member]) when ItemShares.TryGetValue(id, out var share) && share.Members.TryGetValue(member, out var memberOf) => SetPermissions(memberOf, json!),
            ("POST", ["drive", "v2", "shares", var id, "invitations", var invitation, "sendemail"]) when ItemShares.TryGetValue(id, out var share) && share.Invitations.ContainsKey(invitation) => EmailSent(share, invitation),
            ("DELETE", ["drive", "v2", "shares", var id, "members", var member]) when ItemShares.TryGetValue(id, out var share) && share.Members.Remove(member) => Ok(new JsonObject()),
            ("GET", ["drive", "v2", "shares", "invitations"]) => Ok(new JsonObject
            {
                ["Invitations"] = new JsonArray([.. IncomingInvitations.Values.Where(i => i.Answer is null).Select(i => (JsonNode)new JsonObject
                {
                    ["InvitationID"] = i.Invitation["InvitationID"]!.DeepClone(),
                    ["VolumeID"] = i.Share["VolumeID"]!.DeepClone(),
                    ["ShareID"] = i.Share["ShareID"]!.DeepClone(),
                    ["ShareTargetType"] = 1,
                })]),
                ["More"] = false,
                ["AnchorID"] = null,
            }),
            ("GET", ["drive", "v2", "shares", "invitations", var id]) when IncomingInvitations.TryGetValue(id, out var incoming) && incoming.Answer is null => Ok(new JsonObject
            {
                ["Invitation"] = incoming.Invitation.DeepClone(),
                ["Share"] = incoming.Share.DeepClone(),
                ["Link"] = incoming.Link.DeepClone(),
            }),
            ("POST", ["drive", "v2", "shares", "invitations", var id, "accept"]) when IncomingInvitations.TryGetValue(id, out var incoming) && incoming.Answer is null => Answer(incoming, "accepted", Text(json!, "SessionKeySignature")),
            ("POST", ["drive", "v2", "shares", "invitations", var id, "reject"]) when IncomingInvitations.TryGetValue(id, out var incoming) && incoming.Answer is null => Answer(incoming, "rejected", null),
            ("GET", ["drive", "v2", "volumes", VolumeId, "shares"]) => Ok(new JsonObject
            {
                ["Links"] = new JsonArray([.. ItemShares.Values.Select(s => (JsonNode)new JsonObject { ["ShareID"] = s.Id, ["LinkID"] = s.RootLinkId, ["ContextShareID"] = ShareId })]),
                ["More"] = false,
            }),
            _ => null,
        };
    }

    private HttpResponseMessage CreateItemShare(JsonObject json)
    {
        var root = Text(json, "RootLinkID")!;
        if (!_nodes.TryGetValue(root, out var node) || node.State != LinkState.Active)
        {
            return Refuse(2501, "Link not found");
        }

        if (ItemShares.Values.Any(s => s.RootLinkId == root))
        {
            return Refuse(2500, "A share already exists for this link");
        }

        var share = new ItemShare { Id = $"item-share-{++_nextShare}", RootLinkId = root, Made = (JsonObject)json.DeepClone() };
        ItemShares[share.Id] = share;

        return Ok(new JsonObject { ["Share"] = new JsonObject { ["ID"] = share.Id } });
    }

    private JsonObject ItemShareAnswer(ItemShare share)
    {
        var now = Now();

        return new JsonObject
        {
            ["ShareID"] = share.Id,
            ["VolumeID"] = VolumeId,
            ["Type"] = 2,
            ["State"] = 1,
            ["Creator"] = Share?.CreatorEmail,
            ["CreateTime"] = now,
            ["ModifyTime"] = now,
            ["LinkID"] = ShareSaidToBeOf.GetValueOrDefault(share.Id, share.RootLinkId),
            ["Key"] = Text(share.Made, "ShareKey"),
            ["Passphrase"] = Text(share.Made, "SharePassphrase"),
            ["PassphraseSignature"] = Text(share.Made, "SharePassphraseSignature"),
            ["AddressID"] = Text(share.Made, "AddressID"),
        };
    }

    private HttpResponseMessage DeleteItemShare(ItemShare share, bool force)
    {
        if ((share.Invitations.Count > 0 || share.Members.Count > 0) && !force)
        {
            return Refuse(2005, "Share has members or links");
        }

        ItemShares.Remove(share.Id);

        return Ok(new JsonObject());
    }

    private HttpResponseMessage Invite(ItemShare share, JsonObject json)
    {
        var invitation = (JsonObject)json["Invitation"]!.DeepClone();
        var id = $"invitation-{++_nextShare}";
        invitation["InvitationID"] = id;
        invitation["CreateTime"] = Now();
        invitation["State"] = 1;
        share.Invitations[id] = invitation;

        // What Proton's invitation email would say: kept, to see that the item's name was not sent along.
        share.EmailDetails = json["EmailDetails"]?.DeepClone() as JsonObject;

        return Ok(new JsonObject { ["Invitation"] = invitation.DeepClone() });
    }

    private static HttpResponseMessage SetPermissions(JsonObject person, JsonObject json)
    {
        person["Permissions"] = json["Permissions"]!.DeepClone();

        return Ok(new JsonObject());
    }

    private static HttpResponseMessage EmailSent(ItemShare share, string invitation)
    {
        share.EmailsSentAgain.Add(invitation);

        return Ok(new JsonObject());
    }

    private HttpResponseMessage Answer(Incoming incoming, string answer, string? signature)
    {
        incoming.Answer = answer;
        incoming.SessionKeySignature = signature;

        // Accepted, to a share of the friend's on the stand-in: the user is a member of it from now on.
        if (answer == "accepted" && FriendShares.TryGetValue(Text(incoming.Share, "ShareID") ?? string.Empty, out var share))
        {
            share.MemberId = "member-" + Text(incoming.Invitation, "InvitationID");
            share.MemberKeyPacket = Convert.FromBase64String(Text(incoming.Invitation, "KeyPacket")!);
            share.InviterSignature = Armor(Convert.FromBase64String(Text(incoming.Invitation, "KeyPacketSignature")!), Proton.Cryptography.Pgp.PgpBlockType.Signature);
            share.Permissions = incoming.Invitation["Permissions"]!.GetValue<int>();
            share.InviteTime = long.Parse(incoming.Invitation["CreateTime"]!.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture);
        }

        return Ok(new JsonObject());
    }

    private HttpResponseMessage CreateUrl(ItemShare share, JsonObject json)
    {
        if (share.Urls.Count > 0)
        {
            return Refuse(2500, "A public link already exists");
        }

        var id = $"url-{++_nextShare}";
        var url = (JsonObject)json.DeepClone();
        url["ShareURLID"] = id;
        url["ShareID"] = share.Id;
        url["Token"] = $"TOKEN{_nextShare}";
        url["PublicUrl"] = $"https://drive.proton.me/urls/TOKEN{_nextShare}";
        url["CreateTime"] = Now();
        share.Urls[id] = url;

        return Ok(new JsonObject { ["ShareURL"] = url.DeepClone() });
    }

    private HttpResponseMessage UpdateUrl(ItemShare share, string id, JsonObject json)
    {
        var url = share.Urls[id];
        foreach (var (name, value) in json)
        {
            url[name] = value?.DeepClone();
        }

        return Ok(new JsonObject { ["ShareURL"] = url.DeepClone() });
    }
}
