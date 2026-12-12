// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json.Nodes;

namespace DADrive.Core.Tests;

/// <summary>
/// Proton Photos, as its API answers Proton's SDK and JavaScript SDK (driveTypes: photos): the Photos share and its root
/// (made on the first upload or album), the timeline, duplicates by name and content hash, favourites, and albums. The
/// stand-in keeps the Photos root on the one volume it has, under a share of its own: Proton gives Photos a volume of
/// their own, which changes nothing a client sends but the volume's ID, which DA Drive takes from the Photos share.
/// </summary>
internal sealed partial class FakeDrive
{
    public const string PhotosShareId = "share-photos";

    /// <summary>The Photos volume, as its share and volume answers name it; its routes are the main volume's.</summary>
    public const string PhotosVolumeId = "volume-photos";

    public string? PhotosRootId { get; private set; }

    private ShareRecord? _photosShare;

    /// <summary>How many photos one page of the timeline holds (Proton's default is 500).</summary>
    public int TimelinePage { get; set; } = 500;

    /// <summary>The timeline sends every photo whatever tag is asked for.</summary>
    public bool TimelineIgnoresTag { get; set; }

    /// <summary>The timeline refuses a request that asks for a tag.</summary>
    public bool TimelineRefusesTag { get; set; }

    /// <summary>How many albums, or an album's photos, one page holds.</summary>
    public int AlbumPage { get; set; } = 50;

    /// <summary>The Photos root's items, as they are: photos (committed) and albums.</summary>
    public IEnumerable<Node> PhotosItems => PhotosRootId is { } root ? _order.Where(n => n.ParentId == root && n.State == LinkState.Active) : [];

    private HttpResponseMessage? PhotosAnswer(string method, string[] parts, Dictionary<string, string> query, JsonObject? json) => (method, parts) switch
    {
        ("GET", ["drive", "v2", "shares", "photos"]) => PhotosShare(),
        ("GET", ["drive", "volumes", VolumeId, "links", var id, "context"]) when InPhotos(id) => Ok(new JsonObject { ["ContextShareID"] = PhotosShareId }),
        ("GET", ["drive", "shares", PhotosShareId]) when _photosShare is { } share => Ok(PhotosShareAnswer(share)),
        ("POST", ["drive", "photos", "volumes"]) => CreatePhotos(json!),
        ("GET", ["drive", "volumes", VolumeId, "photos"]) when PhotosRootId is not null => Timeline(query),
        ("POST", ["drive", "volumes", VolumeId, "photos", "duplicates"]) when PhotosRootId is not null => Duplicates(json!),
        ("POST", ["drive", "photos", "volumes", VolumeId, "links"]) => LinkDetails(json!),
        ("POST", ["drive", "photos", "volumes", VolumeId, "links", var id, "favorite"]) => Get(id, n => Tag(n, add: true, 0)),
        ("POST", ["drive", "photos", "volumes", VolumeId, "links", var id, "tags"]) => Get(id, n => Tags(n, add: true, json!)),
        ("DELETE", ["drive", "photos", "volumes", VolumeId, "links", var id, "tags"]) => Get(id, n => Tags(n, add: false, json!)),
        ("POST", ["drive", "photos", "volumes", VolumeId, "albums"]) when PhotosRootId is not null => CreateAlbum(json!),
        ("GET", ["drive", "photos", "volumes", VolumeId, "albums"]) => Anchored(PhotosItems.Where(n => n.Type == LinkType.Album).Select(n => (n.Id, (long?)null)), "Albums", query),
        ("GET", ["drive", "photos", "volumes", VolumeId, "albums", var id, "children"]) => Get(id, album => Anchored(
            album.AlbumPhotos.Select(Find).OfType<Node>().Where(p => p.State == LinkState.Active).OrderByDescending(Captured).Select(p => (p.Id, (long?)Captured(p))),
            "Photos",
            query)),
        ("POST", ["drive", "photos", "volumes", VolumeId, "albums", var id, "add-multiple"]) => Get(id, album => AddToAlbum(album, json!)),
        ("POST", ["drive", "photos", "volumes", VolumeId, "albums", var id, "remove-multiple"]) => Get(id, album => RemoveFromAlbum(album, json!)),
        ("PUT", ["drive", "photos", "volumes", VolumeId, "albums", var id]) => Get(id, album => UpdateAlbum(album, json!)),
        ("DELETE", ["drive", "photos", "volumes", VolumeId, "albums", var id]) => Get(id, DeleteAlbum),
        _ => null,
    };

    private HttpResponseMessage PhotosShare()
    {
        if (_photosShare is not { } share || PhotosRootId is not { } root)
        {
            return Refuse(2501, "No photos share", status: System.Net.HttpStatusCode.UnprocessableEntity);
        }

        return Ok(new JsonObject
        {
            ["Volume"] = new JsonObject { ["VolumeID"] = PhotosVolumeId, ["UsedSpace"] = 0 },
            ["Share"] = new JsonObject
            {
                ["ShareID"] = PhotosShareId,
                ["Type"] = 4,
                ["CreatorEmail"] = share.CreatorEmail,
                ["Key"] = share.Key,
                ["Passphrase"] = share.Passphrase,
                ["PassphraseSignature"] = share.PassphraseSignature,
                ["AddressID"] = share.AddressId,
            },
            ["Link"] = SdkLink(_nodes[root]),
        });
    }

    /// <summary>Whether an item is the Photos root or below it: its share is the Photos share.</summary>
    private bool InPhotos(string id)
    {
        for (var node = Find(id); node is not null; node = node.ParentId is { } parent ? Find(parent) : null)
        {
            if (node.Id == PhotosRootId)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The Photos share, as a share is read by its ID: of the Photos type, at the Photos root.</summary>
    private JsonObject PhotosShareAnswer(ShareRecord share)
    {
        var answer = ShareAnswer(PhotosShareId, share);
        answer["Type"] = 4;
        answer["VolumeID"] = PhotosVolumeId;
        answer["LinkID"] = PhotosRootId;

        return answer;
    }

    /// <summary>Photos made, as Proton's SDK asks for them (<c>photos/volumes</c>): a share of its own, and a root.</summary>
    private HttpResponseMessage CreatePhotos(JsonObject json)
    {
        if (_photosShare is not null)
        {
            return Refuse(2500, "A photos volume already exists");
        }

        var share = json["Share"]!.AsObject();
        var link = json["Link"]!.AsObject();
        var email = _ownerEmail();
        _photosShare = new ShareRecord
        {
            Key = Text(share, "Key")!,
            Passphrase = Text(share, "Passphrase")!,
            PassphraseSignature = Text(share, "PassphraseSignature")!,
            AddressId = Text(share, "AddressID")!,
            AddressKeyId = Text(share, "AddressKeyID")!,
            CreatorEmail = email,
        };
        var root = Add(new Node
        {
            Id = "photos-root",
            ParentId = null,
            Type = LinkType.Folder,
            State = LinkState.Active,
            Name = Text(link, "Name")!,
            NodeKey = Text(link, "NodeKey")!,
            NodePassphrase = Text(link, "NodePassphrase")!,
            NodePassphraseSignature = Text(link, "NodePassphraseSignature"),
            NodeHashKey = Text(link, "NodeHashKey"),
            SignatureEmail = email,
            NameSignatureEmail = email,
        });
        PhotosRootId = root.Id;

        return Ok(new JsonObject
        {
            ["Volume"] = new JsonObject
            {
                ["VolumeID"] = PhotosVolumeId,
                ["State"] = 1,
                ["Type"] = 2,
                ["UsedSpace"] = 0,
                ["Share"] = new JsonObject { ["ShareID"] = PhotosShareId, ["LinkID"] = root.Id },
            },
        });
    }

    private static long Captured(Node photo) =>
        photo.Photo?["CaptureTime"] is { } time ? time.GetValue<long>() : 0;

    /// <summary>The timeline, newest first, paged as Proton's is: after the last item of the page before.</summary>
    private HttpResponseMessage Timeline(Dictionary<string, string> query)
    {
        if (query.ContainsKey("Tag") && TimelineRefusesTag)
        {
            return Refuse(2001, "Invalid input");
        }

        // Only those of the tag asked for, as Proton's API description has it; or all of them, as a server would send
        // that does not know the parameter.
        var photos = PhotosItems.Where(n => n.Photo is not null && (TimelineIgnoresTag || !query.TryGetValue("Tag", out var tag) || n.Tags.Contains(int.Parse(tag, System.Globalization.CultureInfo.InvariantCulture))))
            .OrderByDescending(Captured).ThenBy(n => n.Id, StringComparer.Ordinal).ToList();
        var from = query.TryGetValue("PreviousPageLastLinkID", out var last) ? photos.FindIndex(n => n.Id == last) + 1 : 0;

        return Ok(new JsonObject
        {
            ["Photos"] = new JsonArray([.. photos.Skip(from).Take(TimelinePage).Select(n => (JsonNode)new JsonObject
            {
                ["LinkID"] = n.Id,
                ["CaptureTime"] = Captured(n),
                ["Hash"] = n.Hash,
                ["ContentHash"] = n.Photo!["ContentHash"]?.DeepClone(),
                ["RelatedPhotos"] = new JsonArray(),
                ["Tags"] = new JsonArray([.. n.Tags.Select(t => (JsonNode)t)]),
            })]),
        });
    }

    /// <summary>Photos whose name hash is among those asked for, with their content hash: the client compares that itself.</summary>
    private HttpResponseMessage Duplicates(JsonObject json)
    {
        var asked = json["NameHashes"]!.AsArray().Select(h => h!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);

        return Ok(new JsonObject
        {
            ["DuplicateHashes"] = new JsonArray([.. PhotosItems.Where(n => n.Photo is not null && n.Hash is { } hash && asked.Contains(hash)).Select(n => (JsonNode)new JsonObject
            {
                ["Hash"] = n.Hash,
                ["ContentHash"] = n.Photo!["ContentHash"]?.DeepClone(),
                ["LinkState"] = (int)n.State,
                ["ClientUID"] = null,
                ["LinkID"] = n.Id,
            })]),
        });
    }

    private HttpResponseMessage Tag(Node photo, bool add, int tag)
    {
        if (photo.Photo is null)
        {
            return Refuse(2501, "Not a photo");
        }

        if (add)
        {
            photo.Tags.Add(tag);
        }
        else
        {
            photo.Tags.Remove(tag);
        }

        return Ok(new JsonObject());
    }

    private HttpResponseMessage Tags(Node photo, bool add, JsonObject json)
    {
        var tags = json["Tags"]!.AsArray().Select(t => t!.GetValue<int>()).ToList();

        // As Proton does: the favourite is added through its own request, not this one.
        if (add && tags.Contains(0))
        {
            return Refuse(2000, "Use the favorite endpoint");
        }

        foreach (var tag in tags)
        {
            Tag(photo, add, tag);
        }

        return Ok(new JsonObject());
    }

    private HttpResponseMessage CreateAlbum(JsonObject json)
    {
        var link = json["Link"]!.AsObject();
        var email = _ownerEmail();
        var album = Add(new Node
        {
            Id = NewLinkId(),
            ParentId = PhotosRootId,
            Type = LinkType.Album,
            State = LinkState.Active,
            Name = Text(link, "Name")!,
            Hash = Text(link, "Hash"),
            NodeKey = Text(link, "NodeKey")!,
            NodePassphrase = Text(link, "NodePassphrase")!,
            NodePassphraseSignature = Text(link, "NodePassphraseSignature"),
            NodeHashKey = Text(link, "NodeHashKey"),
            SignatureEmail = Text(link, "SignatureEmail") ?? email,
            NameSignatureEmail = Text(link, "SignatureEmail") ?? email,
        });

        return Ok(new JsonObject { ["Album"] = new JsonObject { ["Link"] = new JsonObject { ["LinkID"] = album.Id } } });
    }

    private JsonObject AlbumDetails(Node album) => new()
    {
        ["NodeHashKey"] = album.NodeHashKey,
        ["XAttr"] = null,
        ["PhotoCount"] = album.AlbumPhotos.Count,
        ["CoverLinkID"] = album.AlbumPhotos.FirstOrDefault(),
        ["LastActivityTime"] = album.ModifyTime,
        ["Locked"] = false,
    };

    private JsonObject PhotoDetails(Node photo, JsonObject file)
    {
        file["LinkID"] = photo.Id;
        file["CaptureTime"] = Captured(photo);
        file["ContentHash"] = photo.Photo!["ContentHash"]?.DeepClone();
        file["Hash"] = photo.Hash;
        file["MainPhotoLinkID"] = photo.Photo["MainPhotoLinkID"]?.DeepClone();
        file["RelatedPhotosLinkIDs"] = new JsonArray();
        file["Tags"] = new JsonArray([.. photo.Tags.Select(t => (JsonNode)t)]);
        file["Albums"] = new JsonArray([.. PhotosItems.Where(a => a.Type == LinkType.Album && a.AlbumPhotos.Contains(photo.Id)).Select(a => (JsonNode)new JsonObject
        {
            ["AlbumLinkID"] = a.Id,
            ["Hash"] = photo.Hash,
            ["ContentHash"] = photo.Photo["ContentHash"]?.DeepClone(),
            ["AddedTime"] = a.ModifyTime,
        })]);

        return file;
    }

    private HttpResponseMessage AddToAlbum(Node album, JsonObject json)
    {
        var responses = new JsonArray();
        foreach (var entry in json["AlbumData"]!.AsArray())
        {
            var id = entry!["LinkID"]!.GetValue<string>();
            var photo = Find(id);
            JsonObject response;
            if (photo?.Photo is null || photo.State != LinkState.Active)
            {
                response = new JsonObject { ["Code"] = 2501, ["Error"] = "Photo not found" };
            }
            else if (album.AlbumPhotos.Contains(id))
            {
                // As Proton does: a photo is put into an album once.
                response = new JsonObject { ["Code"] = 2500, ["Error"] = "Photo is already in the album" };
            }
            else
            {
                album.AlbumPhotos.Add(id);
                response = new JsonObject { ["Code"] = 1000 };
            }

            responses.Add(new JsonObject { ["LinkID"] = id, ["Response"] = response });
        }

        album.ModifyTime = Now();

        return Ok(new JsonObject { ["Code"] = 1001, ["Responses"] = responses });
    }

    private HttpResponseMessage RemoveFromAlbum(Node album, JsonObject json)
    {
        var responses = new JsonArray();
        foreach (var id in json["LinkIDs"]!.AsArray().Select(i => i!.GetValue<string>()))
        {
            var removed = album.AlbumPhotos.Remove(id);
            responses.Add(new JsonObject { ["LinkID"] = id, ["Response"] = removed ? new JsonObject { ["Code"] = 1000 } : new JsonObject { ["Code"] = 2501, ["Error"] = "Not in the album" } });
        }

        return Ok(new JsonObject { ["Code"] = 1001, ["Responses"] = responses });
    }

    private HttpResponseMessage UpdateAlbum(Node album, JsonObject json)
    {
        if (json["Link"] is JsonObject link)
        {
            album.Name = Text(link, "Name")!;
            album.Hash = Text(link, "Hash");
            album.NameSignatureEmail = Text(link, "NameSignatureEmail") ?? album.NameSignatureEmail;
        }

        album.ModifyTime = Now();

        return Ok(new JsonObject());
    }

    private HttpResponseMessage DeleteAlbum(Node album)
    {
        // The album goes; its photos stay where they are (all of the stand-in's are in the timeline).
        _nodes.Remove(album.Id);
        _order.Remove(album);

        return Ok(new JsonObject());
    }

    /// <summary>A list paged by anchor, as Proton's albums and album children are.</summary>
    private HttpResponseMessage Anchored(IEnumerable<(string Id, long? Captured)> all, string field, Dictionary<string, string> query)
    {
        var items = all.ToList();
        var from = query.TryGetValue("AnchorID", out var anchor) ? items.FindIndex(i => i.Id == anchor) + 1 : 0;
        var page = items.Skip(from).Take(AlbumPage).ToList();
        var more = from + page.Count < items.Count;

        return Ok(new JsonObject
        {
            [field] = new JsonArray([.. page.Select(i => (JsonNode)(i.Captured is { } captured ? new JsonObject { ["LinkID"] = i.Id, ["CaptureTime"] = captured } : new JsonObject { ["LinkID"] = i.Id }))]),
            ["More"] = more,
            ["AnchorID"] = more ? page[^1].Id : null,
        });
    }
}
