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
    }

    /// <summary>The shares of items, by their IDs.</summary>
    public Dictionary<string, ItemShare> ItemShares { get; } = new(StringComparer.Ordinal);

    private int _nextShare;

    private JsonObject? SharingOf(string linkId) =>
        ItemShares.Values.FirstOrDefault(s => s.RootLinkId == linkId) is { } share
            ? new JsonObject { ["ShareID"] = share.Id, ["ShareURLID"] = share.Urls.Keys.FirstOrDefault() }
            : null;

    private HttpResponseMessage? SharingAnswer(string method, string[] parts, Dictionary<string, string> query, JsonObject? json)
    {
        return (method, parts) switch
        {
            ("POST", ["drive", "volumes", VolumeId, "shares"]) => CreateItemShare(json!),
            ("GET", ["drive", "shares", var id]) when ItemShares.TryGetValue(id, out var share) => Ok(ItemShareAnswer(share)),
            ("DELETE", ["drive", "shares", var id]) when ItemShares.TryGetValue(id, out var share) => DeleteItemShare(share, query.GetValueOrDefault("Force") == "1"),
            ("POST", ["drive", "shares", var id, "urls"]) when ItemShares.TryGetValue(id, out var share) => CreateUrl(share, json!),
            ("GET", ["drive", "shares", var id, "urls"]) when ItemShares.TryGetValue(id, out var share) => Ok(new JsonObject { ["ShareURLs"] = new JsonArray([.. share.Urls.Values.Select(u => (JsonNode)u.DeepClone())]) }),
            ("PUT", ["drive", "shares", var id, "urls", var url]) when ItemShares.TryGetValue(id, out var share) && share.Urls.ContainsKey(url) => UpdateUrl(share, url, json!),
            ("DELETE", ["drive", "shares", var id, "urls", var url]) when ItemShares.TryGetValue(id, out var share) && share.Urls.Remove(url) => Ok(new JsonObject()),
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
            ["LinkID"] = share.RootLinkId,
            ["Key"] = Text(share.Made, "ShareKey"),
            ["Passphrase"] = Text(share.Made, "SharePassphrase"),
            ["PassphraseSignature"] = Text(share.Made, "SharePassphraseSignature"),
            ["AddressID"] = Text(share.Made, "AddressID"),
        };
    }

    private HttpResponseMessage DeleteItemShare(ItemShare share, bool force)
    {
        if (share.Urls.Count > 0 && !force)
        {
            return Refuse(2005, "Share has members or links");
        }

        ItemShares.Remove(share.Id);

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
