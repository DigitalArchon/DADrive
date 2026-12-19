// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace DADrive.Core.Tests;

/// <summary>
/// Proton Drive's side of the files, for tests: a volume, its share, and the folders, files, versions and encrypted
/// blocks in it. It keeps exactly what DA Drive's client sends (keys, names, signatures, blocks) and hands it back in
/// the two shapes Proton's code reads: the Windows sync client's own ("legacy") API and the Drive SDK's. It does no
/// cryptography; every key and signature in it was made by the client, or by a test acting as the server.
/// </summary>
/// <remarks>
/// Called by <see cref="FakeProton"/> under its lock, one request at a time. The wire details (names, which booleans
/// are numbers, required members, paging) follow Proton's client code; where the real server's behaviour had to be
/// guessed, the guess is the strict one.
/// </remarks>
internal sealed partial class FakeDrive
{
    public const string VolumeId = "volume-1";
    public const string ShareId = "share-1";
    public const string StorageHost = "fake-storage.proton.me";

    private const int BlockPageLimit = 1000;

    private readonly Func<string> _ownerEmail;
    private readonly Dictionary<string, Node> _nodes = [];
    private readonly List<Node> _order = [];
    private readonly Dictionary<string, PendingUpload> _uploads = [];
    private readonly BlobStore _blobs = new();
    private readonly Dictionary<string, Node> _sdkView = [];
    private int _next = 1;

    /// <param name="serverLock">The lock the stand-in answers requests under: what a test acting as the server changes is changed under it too.</param>
    public FakeDrive(Func<string> ownerEmail, Func<int> feedHead, Action<int> setFeedHead, Lock? serverLock = null)
    {
        _serverLock = serverLock ?? new Lock();
        _ownerEmail = ownerEmail;
        FeedHead = feedHead;
        SetFeedHead = setFeedHead;
    }

    /// <summary>Whether the client has made the volume (the share and the root folder are then real).</summary>
    public bool HasVolume => Share is not null;

    public ShareRecord? Share { get; private set; }

    public string? RootId { get; private set; }

    /// <summary>Shares besides the volume's own, by ID: ones a test made, acting as the server.</summary>
    public Dictionary<string, ShareRecord> OtherShares { get; } = [];

    /// <summary>Every change, in order: the place in the feed, the kind (Proton's numbers), and the item. Under <see cref="_feed"/>.</summary>
    private readonly List<(int Place, int Type, string LinkId)> _events = [];

    /// <summary>
    /// Guards the change feed. A test acting as the server (<see cref="Plant"/>) changes the Drive from its own thread,
    /// outside the stand-in's lock for requests, while the service reads the feed under it: the feed was read while it
    /// was being added to ("Collection was modified"), and the read was lost (seen on a lab VM, 2026-12-13).
    /// </summary>
    private readonly Lock _feed = new();

    /// <summary>Everything stored, for tests to look at and (acting as the server) to change.</summary>
    public IReadOnlyCollection<Node> Nodes => _order;

    private Func<int> FeedHead { get; }

    private Action<int> SetFeedHead { get; }

    public Node? Find(string id) => _nodes.GetValueOrDefault(id);

    /// <summary>Every item on the Drive, as it is now.</summary>
    public IReadOnlyList<Node> All
    {
        get
        {
            lock (_nodes)
            {
                return [.. _nodes.Values];
            }
        }
    }

    /// <summary>The active item of that name in the folder, by the name's hash (names themselves are encrypted).</summary>
    public IEnumerable<Node> ChildrenOf(string parentId) => _order.Where(n => n.ParentId == parentId && n.State == LinkState.Active);

    /// <summary>The stored bytes of a block or thumbnail, as uploaded.</summary>
    public byte[] Blob(string blobId)
    {
        lock (_serverLock)
        {
            return _blobs[blobId];
        }
    }

    /// <summary>
    /// Keeps stored blocks in files in this folder instead of in memory: a test at the size of a real Drive would not
    /// fit. Set before anything is stored.
    /// </summary>
    public string? BlobDirectory
    {
        get => _blobs.Directory;
        set => _blobs.Directory = value;
    }

    /// <summary>
    /// Stores a block, from the test's own thread, under the lock the requests are answered under: a file planted
    /// while the service uploaded one wrote the store's index of blocks at the same moment as the upload, which lost
    /// the uploaded block, and the upload's commit failed (ChangeRecordsOnlyLookingTests, once on CachyOS, review of
    /// f7db3f5's fix: the record file's upload paused for a minute, and the accepted change waited behind it).
    /// </summary>
    public void ReplaceBlob(string blobId, byte[] bytes)
    {
        lock (_serverLock)
        {
            _blobs[blobId] = bytes;
        }
    }

    /// <summary>
    /// As a server can: offers the file's current version again as a new one (same blocks, same signatures), changed
    /// by <paramref name="change"/>, and announces it in the change feed.
    /// </summary>
    public Revision ReplayAsNewRevision(Node file, Action<Revision> change)
    {
        var current = file.Active ?? throw new InvalidOperationException("The file has no version");
        var replay = new Revision
        {
            Id = NewId("revision"),
            State = RevisionState.Active,
            ClientUid = current.ClientUid,
            CreateTime = Now(),
            VerificationCode = current.VerificationCode,
            ManifestSignature = current.ManifestSignature,
            SignatureEmail = current.SignatureEmail,
            XAttr = current.XAttr,
            ChecksumVerified = current.ChecksumVerified,
            EncryptedSize = current.EncryptedSize,
        };

        foreach (var block in current.Blocks.Values)
        {
            replay.Blocks[block.Index] = new Block { Index = block.Index, BlobId = block.BlobId, EncSignature = block.EncSignature };
        }

        change(replay);
        current.State = RevisionState.Obsolete;
        file.Revisions.Add(replay);
        file.ActiveRevisionId = replay.Id;
        file.ModifyTime = Now();
        Changed(file, EventType.Update);

        return replay;
    }

    /// <summary>An ID for a new item, as the server gives them.</summary>
    /// <summary>A link ID for an item a test plants: from the test's own thread, under the lock the requests are answered under.</summary>
    public string NewLinkId()
    {
        lock (_serverLock)
        {
            return NewId("link");
        }
    }

    /// <summary>
    /// As a server can: shows the SDK's reads a copy of an item, changed by <paramref name="change"/>, while the Windows
    /// client's own reads (and the change feed) still see the item as stored. Nothing is announced.
    /// </summary>
    public Node ShowSdkOtherwise(Node node, Action<Node> change)
    {
        var copy = node.Copy();
        change(copy);
        _sdkView[node.Id] = copy;

        return copy;
    }

    /// <summary>As a server can: items a folder's listing shows besides its own, each exactly as given (its parent as it claims).</summary>
    public Dictionary<string, List<Node>> AlsoListed { get; } = [];

    /// <summary>As a server can: items left out of their folder's listing, though they are there.</summary>
    public HashSet<string> NotListed { get; } = [];

    /// <summary>As a server can: items (and folders' listings) answered as not existing, though they do.</summary>
    public HashSet<string> SaidGone { get; } = [];

    /// <summary>As a server can: puts an item of its own making into the Drive, and announces it.</summary>
    public Node Plant(Node node)
    {
        // From the test's own thread, while the service's requests are answered: not in the middle of one.
        lock (_serverLock)
        {
            Add(node);
            Changed(node, EventType.Create);
        }

        return node;
    }

    private readonly Lock _serverLock;

    /// <summary>As a server can: puts an item into the Drive without a word of it in the change feed.</summary>
    public Node PlantQuietly(Node node)
    {
        lock (_serverLock)
        {
            Add(node);
        }

        return node;
    }

    /// <summary>As a server can: moves an item to the trash without a word of it in the change feed.</summary>
    public void TrashQuietly(Node node)
    {
        lock (_serverLock)
        {
            node.State = LinkState.Trashed;
            node.TrashTime = Now();
        }
    }

    /// <summary>Records a change to an item, as the server does when anything about it changes.</summary>
    public void Changed(Node node, int type)
    {
        if (_friendNodes.Contains(node.Id)) return;
        lock (_feed)
        {
            var place = FeedHead() + 1;
            SetFeedHead(place);
            _events.Add((place, type, node.Id));
        }
    }

    /// <summary>Answers a Drive or storage request, or null if it is not one of the Drive's.</summary>
    /// <summary>What the account's plan allows of old versions, as Proton's entitlements say it: days, and versions of one file.</summary>
    public int MaxRevisionDays { get; set; } = 3650;

    /// <summary>At most this many old versions of a file are kept besides its current one: the oldest go at a new one.</summary>
    public int MaxRevisionCount { get; set; } = 1000;

    /// <summary>The account's own setting for how long old versions are kept (null: none chosen), and the default.</summary>
    public int? RevisionRetentionDays { get; set; }

    public int DefaultRevisionRetentionDays { get; set; } = 3650;

    public HttpResponseMessage? Answer(string method, Uri uri, string? body, byte[] bytes, string? contentType, string? storageToken)
    {
        var path = uri.AbsolutePath;
        var query = Query(uri);
        // Photos have a volume of their own, as on Proton; the stand-in keeps their items with the rest, by the same routes.
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).Select(p => p == PhotosVolumeId ? VolumeId : p).ToArray();

        if (uri.Host == StorageHost)
        {
            return method switch
            {
                "POST" when path == "/storage/blocks" => StoreBlock(storageToken, bytes, contentType),
                "GET" when parts is ["storage", "blobs", var blob] => ReadBlob(blob, storageToken),
                _ => null,
            };
        }

        var json = body is { Length: > 0 } ? JsonNode.Parse(body) as JsonObject : null;

        if (parts is ["drive", "devices"]) return Computers(method, json);

        // An item is read through the share it is in, and only that one: a Computer's items through the Computer's
        // share, the rest through My files'. A share that let any item of its volume be read through it would let
        // whoever a folder is shared with read the owner's other items; Proton's SDK asks for an item's share first.
        if (parts is ["drive", "shares", var through and (ShareId or ComputerShare), "links" or "folders" or "files", var item, ..]
            && _nodes.ContainsKey(item) && InComputer(item) != (through == ComputerShare))
            return Refuse(2501, "File or folder not found");
        if (parts is ["drive", "shares", ComputerShare, ..] && parts.Length > 3) parts[2] = ShareId;
        if (parts is ["drive", "volumes", VolumeId, "links", var linked, "context"] && _nodes.ContainsKey(linked) && InComputer(linked))
            return Ok(new JsonObject { ["ContextShareID"] = ComputerShare });

        if ((PhotosAnswer(method, parts, query, json) ?? FriendAnswer(method, parts, query, json) ?? SharingAnswer(method, parts, query, json) ?? DocsAnswer(method, parts)) is { } sharing)
        {
            return sharing;
        }

        return (method, parts) switch
        {
            ("POST", ["drive", "volumes"]) => CreateVolume(json!),

            // The Windows client's own API.
            // Only the request by revision: the one by thumbnail ID is deprecated, and nothing of DA Drive's may send it.
            ("POST", ["drive", "volumes", VolumeId, "revisions", "thumbnails"]) => RevisionThumbnailTargets(json!),
            ("GET", ["drive", "shares", ShareId]) => Ok(ShareAnswer(ShareId, Share ?? throw new InvalidOperationException("No volume yet"))),
            ("GET", ["drive", "shares", var other]) when OtherShares.TryGetValue(other, out var share) => Ok(ShareAnswer(other, share)),
            ("GET", ["drive", "shares", ShareId, "links", var id]) => Get(id, n => Ok(new JsonObject { ["Link"] = LegacyLink(n) })),
            ("GET", ["drive", "shares", ShareId, "folders", var id, "children"]) => LegacyChildren(id, query),
            ("POST", ["drive", "shares", ShareId, "folders"]) => CreateFolder(json!),
            ("PUT", ["drive", "shares", ShareId, "links", var id, "rename"]) => Rename(id, json!),
            ("PUT", ["drive", "shares", ShareId, "links", var id, "move"]) => Move(id, json!),
            ("POST", ["drive", "shares", ShareId, "folders", _, "trash_multiple"]) => Trash(json!),
            ("DELETE", ["drive", "shares", ShareId, "files", var id, "revisions", var rev]) => DeleteDraftRevision(id, rev),

            // The SDK's API.
            ("GET", ["drive", "v2", "shares", "my-files"]) => MyFiles(),
            ("POST", ["drive", "v2", "volumes", VolumeId, "links"]) => LinkDetails(json!),
            ("GET", ["drive", "volumes", VolumeId, "links", _, "context"]) => Ok(new JsonObject { ["ContextShareID"] = ShareId }),
            ("POST", ["drive", "v2", "volumes", VolumeId, "links", var id, "checkAvailableHashes"]) => AvailableHashes(id, json!),
            ("POST", ["drive", "v2", "volumes", VolumeId, "files"]) => CreateFile(json!),
            ("POST", ["drive", "v2", "volumes", VolumeId, "files", var id, "revisions"]) => CreateRevision(id, json!),
            ("GET", ["drive", "v2", "volumes", VolumeId, "files", var id, "revisions"]) => RevisionList(id),
            ("GET", ["drive", "entitlements"]) => Ok(new JsonObject { ["Entitlements"] = new JsonObject { ["MaxRevisionDays"] = MaxRevisionDays, ["MaxRevisionCount"] = MaxRevisionCount, ["PublicCollaboration"] = false } }),
            ("GET", ["drive", "me", "settings"]) => Ok(new JsonObject
            {
                ["UserSettings"] = new JsonObject { ["RevisionRetentionDays"] = RevisionRetentionDays },
                ["Defaults"] = new JsonObject { ["RevisionRetentionDays"] = DefaultRevisionRetentionDays },
            }),
            ("GET", ["drive", "v2", "volumes", VolumeId, "links", var id, "revisions", var rev, "verification"]) => Verification(id, rev),
            ("POST", ["drive", "blocks"]) => PrepareBlocks(json!),
            ("PUT", ["drive", "v2", "volumes", VolumeId, "files", var id, "revisions", var rev]) => Commit(id, rev, json!),
            ("GET", ["drive", "v2", "volumes", VolumeId, "files", var id, "revisions", var rev]) => RevisionAnswer(id, rev, query),
            ("DELETE", ["drive", "v2", "volumes", VolumeId, "files", var id, "revisions", var rev]) => DeleteDraftRevision(id, rev),
            ("POST", ["drive", "v2", "volumes", VolumeId, "delete_multiple"]) => DeleteDrafts(json!),

            // The trash, as Proton's own apps ask for it.
            // Only the volume's listing (v2): the one by share is deprecated, and nothing of DA Drive's may send it.
            ("GET", ["drive", "v2", "volumes", VolumeId, "trash"]) => TrashList(query),
            ("PUT", ["drive", "v2", "volumes", VolumeId, "trash", "restore_multiple"]) => RestoreFromTrash(json!),
            ("POST", ["drive", "v2", "volumes", VolumeId, "trash", "delete_multiple"]) => DeleteFromTrash(json!),

            _ => null,
        };
    }

    /// <summary>The volume as the volume list shows it.</summary>
    public JsonObject VolumeAnswer() => new()
    {
        ["VolumeID"] = VolumeId,
        ["State"] = 1,
        ["Type"] = 1,
        ["UsedSpace"] = 0,
        ["Share"] = new JsonObject { ["ShareID"] = ShareId, ["LinkID"] = RootId },
    };

    /// <summary>The changes after a place in the feed, as the Windows client reads them.</summary>
    public JsonArray EventsAfter(int place)
    {
        List<(int Place, int Type, string LinkId)> after;
        lock (_feed)
        {
            after = [.. _events.Where(e => e.Place > place)];
        }

        return [.. after.Select(e => (JsonNode)new JsonObject
        {
            ["EventID"] = $"event-{e.Place}",
            ["EventType"] = e.Type,
            ["CreateTime"] = (int)Now(),
            ["Link"] = LegacyLink(_nodes.GetValueOrDefault(e.LinkId) ?? _goneForGood[e.LinkId]),

            // The share the item is in, as Proton names it, through which alone it can be read.
            ["ContextShareID"] = InComputer(e.LinkId) ? ComputerShare : ShareId,
        })];
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>A query's parameters, the first value of each (a list, "Types[]=1&amp;Types[]=2", gives its first).</summary>
    private static Dictionary<string, string> Query(Uri uri) =>
        uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .GroupBy(p => Uri.UnescapeDataString(p[0]), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First() is var p && p.Length > 1 ? Uri.UnescapeDataString(p[1]) : string.Empty, StringComparer.Ordinal);

    private static HttpResponseMessage Ok(JsonObject body)
    {
        body["Code"] ??= 1000;

        return Respond(body, HttpStatusCode.OK);
    }

    private static HttpResponseMessage Refuse(int code, string error, JsonObject? details = null, HttpStatusCode status = HttpStatusCode.UnprocessableEntity) =>
        Respond(new JsonObject { ["Code"] = code, ["Error"] = error, ["Details"] = details ?? new JsonObject() }, status);

    private static HttpResponseMessage Respond(JsonNode body, HttpStatusCode status)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8) };

        // Exactly this: the SDK reads an error's body only for "application/json" with nothing after it.
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        // The one time the stand-in gives, whichever part of it answers (a test moves it: FakeProton.DateOffset). With the
        // Drive's answers left at this computer's time, the time DA Drive took for Proton's went to and fro between the two.
        response.Headers.Date = DateTimeOffset.UtcNow + FakeProton.DateOffset;

        return response;
    }

    private static string? Text(JsonObject json, string name) => json[name]?.GetValue<string>();

    private string NewId(string kind) => $"{kind}-{_next++}";

    private HttpResponseMessage Get(string id, Func<Node, HttpResponseMessage> answer) =>
        _nodes.TryGetValue(id, out var node) && !SaidGone.Contains(id) ? answer(node) : Refuse(2501, "File or folder not found");

    private Node Add(Node node)
    {
        if (node.ParentId is { } parent && _friendNodes.Contains(parent)) _friendNodes.Add(node.Id);
        _nodes[node.Id] = node;
        _order.Add(node);

        return node;
    }

    /// <summary>Which of the name hashes asked about are free in the folder: Proton's question before a new file is named.</summary>
    private HttpResponseMessage AvailableHashes(string folderId, JsonObject json)
    {
        var free = new JsonArray();
        foreach (var hash in json["Hashes"]!.AsArray().Select(h => h!.GetValue<string>()).Where(h => !NameTaken(folderId, h)))
        {
            free.Add(hash);
        }

        return Ok(new JsonObject { ["AvailableHashes"] = free, ["PendingHashes"] = new JsonArray() });
    }

    private bool NameTaken(string parentId, string? hash, string? except = null) =>
        hash is not null && _order.Any(n => n.ParentId == parentId && n.Id != except && n.Hash == hash && n.State is LinkState.Active or LinkState.Draft);

    private HttpResponseMessage CreateVolume(JsonObject json)
    {
        if (HasVolume)
        {
            return Refuse(2500, "A volume already exists");
        }

        var email = _ownerEmail();
        Share = new ShareRecord
        {
            Key = Text(json, "ShareKey")!,
            Passphrase = Text(json, "SharePassphrase")!,
            PassphraseSignature = Text(json, "SharePassphraseSignature")!,
            AddressId = Text(json, "AddressID")!,
            AddressKeyId = Text(json, "AddressKeyID")!,
            CreatorEmail = email,
        };

        var root = Add(new Node
        {
            Id = "root-1",
            ParentId = null,
            Type = LinkType.Folder,
            State = LinkState.Active,
            Name = Text(json, "FolderName")!,
            NodeKey = Text(json, "FolderKey")!,
            NodePassphrase = Text(json, "FolderPassphrase")!,
            NodePassphraseSignature = Text(json, "FolderPassphraseSignature"),
            NodeHashKey = Text(json, "FolderHashKey"),

            // The client sends no signature emails for the root; the server fills in the creating address.
            SignatureEmail = email,
            NameSignatureEmail = email,
        });
        RootId = root.Id;

        return Ok(new JsonObject { ["Volume"] = VolumeAnswer() });
    }

    private JsonObject ShareAnswer(string shareId, ShareRecord share)
    {
        var now = Now();

        return new JsonObject
        {
            ["ShareID"] = shareId,
            ["VolumeID"] = VolumeId,
            ["Type"] = 1,
            ["State"] = 1,
            ["Creator"] = share.CreatorEmail,
            ["Locked"] = false,
            ["CreateTime"] = now,
            ["ModifyTime"] = now,
            ["LinkID"] = shareId == ComputerShare ? ComputerRoot : RootId,
            ["LinkType"] = 1,
            ["Key"] = share.Key,
            ["Passphrase"] = share.Passphrase,
            ["PassphraseSignature"] = share.PassphraseSignature,
            ["AddressID"] = share.AddressId,
            ["AddressKeyID"] = share.AddressKeyId,
            ["Memberships"] = new JsonArray(new JsonObject
            {
                ["MemberID"] = "member-1",
                ["ShareID"] = shareId,
                ["AddressID"] = share.AddressId,
                ["AddressKeyID"] = share.AddressKeyId,
                ["Inviter"] = share.CreatorEmail,
                ["Permissions"] = 6,
                ["KeyPacket"] = string.Empty,
                ["State"] = 1,
                ["CreateTime"] = now,
                ["ModifyTime"] = now,
                ["Unlockable"] = true,
            }),
        };
    }

    private const string ComputerShare = "computer-share";
    private const string ComputerRoot = "computer-root";

    /// <summary>Whether an item is in the Computer, by its folders up to the top.</summary>
    private bool InComputer(string id)
    {
        for (var (at, steps) = (_nodes.GetValueOrDefault(id), 0); at is not null && steps < 10_000; (at, steps) = (at.ParentId is { } up ? _nodes.GetValueOrDefault(up) : null, steps + 1))
        {
            if (at.Id == ComputerRoot)
            {
                return true;
            }
        }

        return false;
    }
    private HttpResponseMessage Computers(string method, JsonObject? json)
    {
        if (method == "GET")
        {
            var devices = new JsonArray();
            if (_nodes.ContainsKey(ComputerRoot)) devices.Add(new JsonObject
            {
                ["Device"] = new JsonObject { ["DeviceID"] = "pc", ["VolumeID"] = VolumeId, ["Type"] = 3, ["CreateTime"] = Now() },
                ["Share"] = new JsonObject { ["ShareID"] = ComputerShare, ["LinkID"] = ComputerRoot },
            });
            return Ok(new JsonObject { ["Devices"] = devices });
        }
        var share = json!["Share"]!.AsObject();
        var link = json["Link"]!.AsObject();
        if (json["Device"]!["Type"]!.GetValue<int>() != 3) throw new InvalidOperationException();
        OtherShares[ComputerShare] = new ShareRecord
        {
            Key = Text(share, "Key")!, Passphrase = Text(share, "Passphrase")!, PassphraseSignature = Text(share, "PassphraseSignature")!,
            AddressId = Text(share, "AddressID")!, AddressKeyId = Text(share, "AddressKeyID")!, CreatorEmail = _ownerEmail(),
        };
        Add(new Node
        {
            Id = ComputerRoot, ParentId = null, Type = LinkType.Folder, State = LinkState.Active, SharedAs = ComputerShare,
            Name = Text(link, "Name")!, NodeKey = Text(link, "NodeKey")!, NodePassphrase = Text(link, "NodePassphrase")!,
            NodePassphraseSignature = Text(link, "NodePassphraseSignature"), NodeHashKey = Text(link, "NodeHashKey"),
            SignatureEmail = _ownerEmail(), NameSignatureEmail = _ownerEmail(),
        });
        return Ok(new JsonObject { ["Device"] = new JsonObject { ["DeviceID"] = "pc", ["ShareID"] = ComputerShare, ["LinkID"] = ComputerRoot } });
    }

    private HttpResponseMessage MyFiles()
    {
        var share = Share ?? throw new InvalidOperationException("No volume yet");

        return Ok(new JsonObject
        {
            ["Volume"] = new JsonObject { ["VolumeID"] = VolumeId, ["UsedSpace"] = 0 },
            ["Share"] = new JsonObject
            {
                ["ShareID"] = ShareId,
                ["CreatorEmail"] = share.CreatorEmail,
                ["Key"] = share.Key,
                ["Passphrase"] = share.Passphrase,
                ["PassphraseSignature"] = share.PassphraseSignature,
                ["AddressID"] = share.AddressId,
            },
            ["Link"] = SdkLink(_nodes[RootId!]),
        });
    }

    // ---- The Windows client's shape.

    /// <summary>The object with the item's <see cref="Node.Extra"/> fields added (those it has already are kept).</summary>
    private static JsonObject WithExtra(JsonObject json, Node n)
    {
        foreach (var (name, value) in n.Extra ?? [])
        {
            json.TryAdd(name, value?.DeepClone());
        }

        // Fields the item is given in place of its own, where the item has them (a null takes one away).
        foreach (var (name, value) in n.Replaced ?? [])
        {
            if (!json.ContainsKey(name))
            {
                continue;
            }

            if (value is null)
            {
                json.Remove(name);
            }
            else
            {
                json[name] = value.DeepClone();
            }
        }

        return json;
    }

    private JsonObject LegacyLink(Node n)
    {
        var active = n.Active;
        var link = new JsonObject
        {
            ["LinkID"] = n.Id,
            ["ParentLinkID"] = n.ParentId,
            ["Type"] = (int)n.Type,
            ["Name"] = n.Name,
            ["NameSignatureEmail"] = n.NameSignatureEmail,
            ["Hash"] = n.Hash,
            ["State"] = (int)n.State,
            ["MIMEType"] = n.MediaType,
            ["Attributes"] = 0,
            ["NodeKey"] = n.NodeKey,
            ["NodePassphrase"] = n.NodePassphrase,
            ["NodePassphraseSignature"] = n.NodePassphraseSignature,
            ["SignatureEmail"] = n.SignatureEmail,
            ["CreateTime"] = n.CreateTime,
            ["ModifyTime"] = n.ModifyTime,
            ["Trashed"] = n.TrashTime,
            ["SharingDetails"] = n.Id == RootId ? new JsonObject { ["ShareID"] = ShareId } : null,
            ["XAttr"] = n.Type == LinkType.File ? active?.XAttr : n.FolderXAttr,
        };

        if (n.Type == LinkType.Folder)
        {
            link["FolderProperties"] = WithExtra(new JsonObject { ["NodeHashKey"] = n.NodeHashKey }, n);
        }
        else
        {
            var file = new JsonObject
            {
                ["ContentKeyPacket"] = n.ContentKeyPacket,
                ["ContentKeyPacketSignature"] = n.ContentKeyPacketSignature,
                ["ActiveRevision"] = active is null ? null : new JsonObject
                {
                    ["ID"] = active.Id,
                    ["CreateTime"] = active.CreateTime,
                    ["Size"] = active.EncryptedSize,
                    ["SignatureEmail"] = active.SignatureEmail,
                    ["ChecksumVerified"] = active.ChecksumVerified,
                    ["ManifestSignature"] = ListingsWithoutManifestSignature ? null : active.ManifestSignature,
                    ["State"] = (int)active.State,
                    ["Thumbnails"] = new JsonArray([.. active.Thumbnails.Values.Select(t => (JsonNode)new JsonObject
                    {
                        ["ThumbnailID"] = t.Id,
                        ["Type"] = t.Type,
                        ["Size"] = t.EncryptedSize,
                    })]),
                },
            };
            link["FileProperties"] = file;
        }

        return WithExtra(link, n);
    }

    private HttpResponseMessage LegacyChildren(string id, Dictionary<string, string> query)
    {
        if (!_nodes.TryGetValue(id, out var folder) || folder.Type != LinkType.Folder || SaidGone.Contains(id))
        {
            return Refuse(2501, "Folder not found");
        }

        var page = int.Parse(query.GetValueOrDefault("Page", "0"), CultureInfo.InvariantCulture);
        var size = int.Parse(query.GetValueOrDefault("PageSize", "150"), CultureInfo.InvariantCulture);
        var drafts = query.GetValueOrDefault("ShowAll") is "1" or "true";
        var children = _order
            .Where(n => n.ParentId == id && !NotListed.Contains(n.Id) && (n.State == LinkState.Active || (drafts && n.State == LinkState.Draft)))
            .Concat(AlsoListed.GetValueOrDefault(id) ?? [])
            .Skip(page * size)
            .Take(size);

        return Ok(new JsonObject { ["Links"] = new JsonArray([.. children.Select(n => (JsonNode)LegacyLink(n))]) });
    }

    /// <summary>
    /// The most items one folder holds, as Proton's servers keep it: one more is refused with their code for "too many
    /// children" (200300) and their words. How many that is on a real account, Proton says nowhere (others report
    /// about 30,000 files; the test account took more than 32,000 folders in one folder, 15 December 2026). What is
    /// in the trash counts, as Proton's own code says it does. None if null.
    /// </summary>
    public int? MostChildren { get; set; }

    /// <summary>Proton's answer to an item too many in a folder, or null if the folder has room.</summary>
    /// <param name="moving">The item that is to go into the folder, if it is one that exists: not counted if it is there already.</param>
    private HttpResponseMessage? FullAnswer(string parentId, string? moving = null) =>
        MostChildren is { } most && _nodes.Values.Count(n => n.ParentId == parentId && n.Id != moving) >= most
            ? Refuse(200300, "Folder limit reached. To continue adding more files, create a subfolder.")
            : null;

    private HttpResponseMessage CreateFolder(JsonObject json)
    {
        var parentId = Text(json, "ParentLinkID")!;
        if (!_nodes.TryGetValue(parentId, out var parent) || parent.Type != LinkType.Folder || parent.State != LinkState.Active)
        {
            return Refuse(2501, "Parent folder not found");
        }

        if (FullAnswer(parentId) is { } full)
        {
            return full;
        }

        if (NameTaken(parentId, Text(json, "Hash")))
        {
            return Refuse(2500, "A file or folder with that name already exists");
        }

        var email = Text(json, "SignatureAddress") ?? Text(json, "SignatureEmail");
        var folder = Add(new Node
        {
            Id = NewId("link"),
            ParentId = parentId,
            Type = LinkType.Folder,
            State = LinkState.Active,
            Name = Text(json, "Name")!,
            Hash = Text(json, "Hash"),
            NodeKey = Text(json, "NodeKey")!,
            NodePassphrase = Text(json, "NodePassphrase")!,
            NodePassphraseSignature = Text(json, "NodePassphraseSignature"),
            NodeHashKey = Text(json, "NodeHashKey"),
            SignatureEmail = email,
            NameSignatureEmail = email,
        });
        Changed(folder, EventType.Create);

        return Ok(new JsonObject { ["Folder"] = new JsonObject { ["ID"] = folder.Id } });
    }

    private HttpResponseMessage Rename(string id, JsonObject json) => Get(id, node =>
    {
        if (Text(json, "OriginalHash") is { } original && original != node.Hash && original != Text(json, "Hash"))
        {
            return Refuse(2000, "The item has changed since it was read");
        }

        if (NameTaken(node.ParentId!, Text(json, "Hash"), node.Id))
        {
            return Refuse(2500, "A file or folder with that name already exists");
        }

        node.Name = Text(json, "Name")!;
        node.Hash = Text(json, "Hash");
        node.NameSignatureEmail = Text(json, "NameSignatureEmail");
        if (json.ContainsKey("MIMEType") && Text(json, "MIMEType") is { } media)
        {
            node.MediaType = media;
        }

        Changed(node, EventType.UpdateMetadata);

        return Ok([]);
    });

    private HttpResponseMessage Move(string id, JsonObject json) => Get(id, node =>
    {
        var parentId = Text(json, "ParentLinkID")!;
        if (Text(json, "OriginalHash") is { } original && original != node.Hash)
        {
            return Refuse(2000, "The item has changed since it was read");
        }

        if (!_nodes.TryGetValue(parentId, out var parent) || parent.Type != LinkType.Folder)
        {
            return Refuse(2501, "Destination folder not found");
        }

        if (NameTaken(parentId, Text(json, "Hash"), node.Id))
        {
            return Refuse(2500, "A file or folder with that name already exists");
        }

        if (node.ParentId != parentId && FullAnswer(parentId, node.Id) is { } full)
        {
            return full;
        }

        node.ParentId = parentId;
        node.NodePassphrase = Text(json, "NodePassphrase")!;
        node.Name = Text(json, "Name")!;
        node.Hash = Text(json, "Hash");
        node.NameSignatureEmail = Text(json, "NameSignatureEmail");

        // Sent only for an item signed anonymously; otherwise the old signature still signs the same passphrase.
        if (Text(json, "NodePassphraseSignature") is { } signature)
        {
            node.NodePassphraseSignature = signature;
        }

        if (Text(json, "SignatureEmail") is { } email)
        {
            node.SignatureEmail = email;
        }

        Changed(node, EventType.UpdateMetadata);

        return Ok([]);
    });

    private HttpResponseMessage Trash(JsonObject json)
    {
        var responses = new JsonArray();
        foreach (var id in json["LinkIDs"]!.AsArray().Select(i => i!.GetValue<string>()))
        {
            if (_nodes.TryGetValue(id, out var node))
            {
                node.State = LinkState.Trashed;
                node.TrashTime = Now();
                Changed(node, EventType.UpdateMetadata);
                responses.Add(new JsonObject { ["LinkID"] = id, ["Response"] = new JsonObject { ["Code"] = 1000 } });
            }
            else
            {
                responses.Add(new JsonObject { ["LinkID"] = id, ["Response"] = new JsonObject { ["Code"] = 2501, ["Error"] = "Not found" } });
            }
        }

        return Ok(new JsonObject { ["Code"] = 1001, ["Responses"] = responses });
    }

    /// <summary>How many items one page of the trash's listing holds.</summary>
    public int TrashPageSize { get; set; } = 500;

    /// <summary>As a server can: every page of the trash's listing is answered with the first, whatever page is asked for.</summary>
    public bool TrashNeverPages { get; set; }

    /// <summary>
    /// As a hostile server can: a version's thumbnails listed as its first blocks, and no thumbnails. The manifest the
    /// uploader signed (the thumbnails' digests, then the blocks') is the same run of bytes either way (sync-failure
    /// review of 6 December, item 106).
    /// </summary>
    public bool ThumbnailsAsBlocks { get; set; }

    /// <summary>
    /// As a hostile server can: a version's blocks listed in the first answer for it only, and none in the answers after
    /// (the answer a download's blocks are fetched from comes after the one its layout is looked at in: review of
    /// 01a6a8d, finding 2).
    /// </summary>
    public bool BlocksOnlyInFirstAnswer { get; set; }

    /// <summary>
    /// As a hostile server can: a version asked for by its ID answered with another's blocks, manifest signature and
    /// signed details, under the ID asked for (review of 01a6a8d, finding 11). By the ID asked for, the one answered with.
    /// </summary>
    public Dictionary<string, string> RevisionsAnsweredAs { get; } = new(StringComparer.Ordinal);

    private readonly Dictionary<string, int> _revisionAnswers = new(StringComparer.Ordinal);

    /// <summary>
    /// File listings without their active version's manifest signature, which Proton's API marks optional there (the
    /// version's own answer still has it). A stream reads it from the listing (showstopper review of 17 December).
    /// </summary>
    public bool ListingsWithoutManifestSignature { get; set; }

    /// <summary>Each page of a version's blocks listed last first: Proton's API does not promise their order.</summary>
    public bool BlocksOutOfOrder { get; set; }

    /// <summary>The most blocks a page of a version may be asked for; more is refused, as a server with a lower limit would. Null: any.</summary>
    public int? BlockPageRefusedAbove { get; set; }

    /// <summary>As a server can: each item of a page of the trash's listing said this many times over, past the page size asked for.</summary>
    public int TrashSaidTimes { get; set; } = 1;

    /// <summary>As a server can: items listed as being in the trash that are not (they are there, in use).</summary>
    public HashSet<string> SaidTrashed { get; } = [];

    /// <summary>The items in the trash that were moved there themselves: what is in a trashed folder goes with it.</summary>
    private HttpResponseMessage TrashList(Dictionary<string, string> query)
    {
        // As the real servers page: by "Page" and "PageSize", written so (a page size bigger than the server's is not
        // given more than it).
        var page = int.Parse(query.GetValueOrDefault("Page", "0"), CultureInfo.InvariantCulture);
        var size = Math.Min(TrashPageSize, int.Parse(query.GetValueOrDefault("PageSize", "50"), CultureInfo.InvariantCulture));
        var trashed = _order
            .Where(n => (n.State == LinkState.Trashed || SaidTrashed.Contains(n.Id)) && n.ParentId is not null)
            .Skip(TrashNeverPages ? 0 : page * size)
            .Take(size)
            .ToList();

        return Ok(new JsonObject { ["TrashedLinkIDs"] = new JsonArray([.. trashed.SelectMany(n => Enumerable.Repeat(n.Id, TrashSaidTimes)).Select(id => (JsonNode)id)]) });
    }

    private HttpResponseMessage RestoreFromTrash(JsonObject json) => EachLink(json, node =>
    {
        if (node.State != LinkState.Trashed)
        {
            return (2501, "Not in the trash");
        }

        if (node.ParentId is null || !_nodes.TryGetValue(node.ParentId, out var parent) || parent.State != LinkState.Active)
        {
            return (2501, "The parent folder is not there");
        }

        if (NameTaken(node.ParentId, node.Hash, node.Id))
        {
            return (2500, "A file or folder with that name already exists");
        }

        node.State = LinkState.Active;
        node.TrashTime = null;
        Changed(node, EventType.UpdateMetadata);

        return null;
    });

    /// <summary>Deleted for good: the item and all that is in it are gone from the Drive, with what was stored for them.</summary>
    private HttpResponseMessage DeleteFromTrash(JsonObject json) => EachLink(json, node =>
    {
        if (node.State != LinkState.Trashed)
        {
            return (2501, "Not in the trash");
        }

        var gone = new List<Node> { node };
        for (var i = 0; i < gone.Count; i++)
        {
            gone.AddRange(_order.Where(n => n.ParentId == gone[i].Id));
        }

        foreach (var each in gone)
        {
            _nodes.Remove(each.Id);
            _order.Remove(each);
            DeletedForGood.Add(each.Id);
            _goneForGood[each.Id] = each;
        }

        // The change feed speaks of what is on the Drive: of an item that is gone for good it says that, and nothing
        // it said of it before.
        lock (_feed)
        {
            _events.RemoveAll(e => e.Type != EventType.Delete && _goneForGood.ContainsKey(e.LinkId));
        }
        foreach (var each in gone)
        {
            Changed(each, EventType.Delete);
        }

        return null;
    });

    private readonly Dictionary<string, Node> _goneForGood = [];

    /// <summary>The items deleted for good, in the order they went.</summary>
    public List<string> DeletedForGood { get; } = [];

    private HttpResponseMessage EachLink(JsonObject json, Func<Node, (int Code, string Error)?> act)
    {
        var responses = new JsonArray();
        foreach (var id in json["LinkIDs"]!.AsArray().Select(i => i!.GetValue<string>()))
        {
            var refusal = _nodes.TryGetValue(id, out var node) ? act(node) : (2501, "Not found");
            responses.Add(new JsonObject
            {
                ["LinkID"] = id,
                ["Response"] = refusal is { } refused ? new JsonObject { ["Code"] = refused.Code, ["Error"] = refused.Error } : new JsonObject { ["Code"] = 1000 },
            });
        }

        return Ok(new JsonObject { ["Code"] = 1001, ["Responses"] = responses });
    }

    // ---- The SDK's shape.

    private JsonObject SdkLink(Node n)
    {
        n = _sdkView.GetValueOrDefault(n.Id) ?? n;
        var active = n.Active;

        return new JsonObject
        {
            ["Link"] = WithExtra(new JsonObject
            {
                ["LinkID"] = n.Id,
                ["Type"] = (int)n.Type,
                ["ParentLinkID"] = n.ParentId,
                ["State"] = (int)n.State,
                ["CreateTime"] = n.CreateTime,
                ["ModifyTime"] = n.ModifyTime,
                ["TrashTime"] = n.TrashTime,
                ["Name"] = n.Name,
                ["NameHash"] = n.Hash,
                ["NodeKey"] = n.NodeKey,
                ["NodePassphrase"] = n.NodePassphrase,
                ["NodePassphraseSignature"] = n.NodePassphraseSignature,
                ["SignatureEmail"] = n.SignatureEmail,
                ["NameSignatureEmail"] = n.NameSignatureEmail,
                ["OwnedBy"] = null,
                ["ThirdParty"] = false,
                ["Sdk"] = true,
            }, n),
            ["File"] = n.Type != LinkType.File || n.Photo is not null ? null : FileDetails(n, active),
            ["Photo"] = n.Photo is null ? null : PhotoDetails(n, FileDetails(n, active)),
            ["Album"] = n.Type != LinkType.Album ? null : AlbumDetails(n),
            ["Folder"] = n.Type != LinkType.Folder ? null : WithExtra(new JsonObject { ["NodeHashKey"] = n.NodeHashKey, ["XAttr"] = n.FolderXAttr }, n),
            ["Sharing"] = SharingOf(n.Id) ?? ((n.SharedAs ?? (n.Id == RootId ? ShareId : n.Id == PhotosRootId ? PhotosShareId : null)) is { } sharedAs ? new JsonObject { ["ShareID"] = sharedAs, ["ShareURLID"] = null } : null),
            ["Membership"] = null,
        };
    }

    private JsonObject FileDetails(Node n, Revision? active) => new JsonObject
            {
                ["MediaType"] = n.MediaType ?? "application/octet-stream",
                ["TotalEncryptedSize"] = n.Revisions.Where(r => r.State != RevisionState.Draft).Sum(r => r.EncryptedSize),
                ["ContentKeyPacket"] = n.ContentKeyPacket,
                ["ContentKeyPacketSignature"] = n.ContentKeyPacketSignature,
                ["ActiveRevision"] = active is null ? null : new JsonObject
                {
                    ["RevisionID"] = active.Id,
                    ["CreateTime"] = active.CreateTime,
                    ["EncryptedSize"] = active.EncryptedSize,
                    ["ChecksumVerified"] = active.ChecksumVerified,
                    ["ManifestSignature"] = ListingsWithoutManifestSignature ? null : active.ManifestSignature,
                    ["XAttr"] = active.XAttr,
                    ["SignatureEmail"] = active.SignatureEmail,
                    ["ThirdParty"] = false,
                    ["Sdk"] = true,
                    ["Thumbnails"] = new JsonArray([.. active.Thumbnails.Values.Select(t => (JsonNode)new JsonObject
                    {
                        ["ThumbnailID"] = t.Id,
                        ["Type"] = t.Type,
                        ["Hash"] = Convert.ToBase64String(_blobs.Hash(t.BlobId!)),
                        ["EncryptedSize"] = t.EncryptedSize,
                    })]),
                },
            };

    private HttpResponseMessage LinkDetails(JsonObject json)
    {
        // A file not yet committed is never shown (the SDK refuses drafts outright).
        var links = json["LinkIDs"]!.AsArray()
            .Select(i => _nodes.GetValueOrDefault(i!.GetValue<string>()))
            .Where(n => n is not null && !(n.Type == LinkType.File && n.State == LinkState.Draft))
            .Select(n => (JsonNode)SdkLink(n!));

        return Ok(new JsonObject { ["Links"] = new JsonArray([.. links]) });
    }

    private HttpResponseMessage CreateFile(JsonObject json)
    {
        var parentId = Text(json, "ParentLinkID")!;
        if (!_nodes.TryGetValue(parentId, out var parent) || parent.Type != LinkType.Folder || parent.State != LinkState.Active)
        {
            return Refuse(2501, "Parent folder not found");
        }

        if (FullAnswer(parentId) is { } full)
        {
            return full;
        }

        var hash = Text(json, "Hash");
        // Photos may share a name (two cameras' IMG_0001.JPG): Proton tells them apart by their content.
        if (parentId != PhotosRootId && _order.FirstOrDefault(n => n.ParentId == parentId && n.Hash == hash && n.State is LinkState.Active or LinkState.Draft) is { } existing)
        {
            var draft = existing.Revisions.FirstOrDefault(r => r.State == RevisionState.Draft);

            return Refuse(2500, "A file or folder with that name already exists", new JsonObject
            {
                ["ConflictLinkID"] = existing.Id,
                ["ConflictRevisionID"] = existing.Active?.Id,
                ["ConflictDraftRevisionID"] = existing.State == LinkState.Draft ? draft?.Id : null,
                ["ConflictDraftClientUID"] = existing.State == LinkState.Draft ? draft?.ClientUid : null,
            });
        }

        var email = Text(json, "SignatureAddress");
        var file = Add(new Node
        {
            Id = NewId("link"),
            ParentId = parentId,
            Type = LinkType.File,
            State = LinkState.Draft,
            Name = Text(json, "Name")!,
            Hash = hash,
            NodeKey = Text(json, "NodeKey")!,
            NodePassphrase = Text(json, "NodePassphrase")!,
            NodePassphraseSignature = Text(json, "NodePassphraseSignature"),
            SignatureEmail = email,
            NameSignatureEmail = email,
            MediaType = Text(json, "MIMEType"),
            ContentKeyPacket = Text(json, "ContentKeyPacket"),
            ContentKeyPacketSignature = Text(json, "ContentKeyPacketSignature"),
        });
        var revision = NewRevision(file, Text(json, "ClientUID"));

        return Ok(new JsonObject { ["File"] = new JsonObject { ["ID"] = file.Id, ["RevisionID"] = revision.Id } });
    }

    private Revision NewRevision(Node file, string? clientUid)
    {
        var revision = new Revision
        {
            Id = NewId("revision"),
            State = RevisionState.Draft,
            ClientUid = clientUid,
            VerificationCode = RandomNumberGenerator.GetBytes(32),
        };
        file.Revisions.Add(revision);

        return revision;
    }

    private HttpResponseMessage CreateRevision(string id, JsonObject json) => Get(id, file =>
    {
        if (file.Revisions.FirstOrDefault(r => r.State == RevisionState.Draft) is { } draft)
        {
            return Refuse(2500, "A draft revision is already open", new JsonObject
            {
                ["ConflictLinkID"] = file.Id,
                ["ConflictRevisionID"] = null,
                ["ConflictDraftRevisionID"] = draft.Id,
                ["ConflictDraftClientUID"] = draft.ClientUid,
            }, HttpStatusCode.Conflict);
        }

        if (Text(json, "CurrentRevisionID") != file.Active?.Id)
        {
            return Refuse(2500, "The revision is no longer up to date", new JsonObject
            {
                ["ConflictLinkID"] = file.Id,
                ["ConflictRevisionID"] = file.Active?.Id,
                ["ConflictDraftRevisionID"] = null,
                ["ConflictDraftClientUID"] = null,
            }, HttpStatusCode.Conflict);
        }

        var revision = NewRevision(file, Text(json, "ClientUID"));

        return Ok(new JsonObject { ["Revision"] = new JsonObject { ["ID"] = revision.Id } });
    });

    private HttpResponseMessage Verification(string id, string revisionId) => Get(id, file =>
        file.Revisions.FirstOrDefault(r => r.Id == revisionId) is { } revision
            ? Ok(new JsonObject
            {
                ["VerificationCode"] = Convert.ToBase64String(revision.VerificationCode),
                ["ContentKeyPacket"] = (_sdkView.GetValueOrDefault(id) ?? file).ContentKeyPacket,
            })
            : Refuse(2501, "Revision not found"));

    private HttpResponseMessage PrepareBlocks(JsonObject json)
    {
        var file = _nodes.GetValueOrDefault(Text(json, "LinkID")!);
        var revision = file?.Revisions.FirstOrDefault(r => r.Id == Text(json, "RevisionID") && r.State == RevisionState.Draft);
        if (revision is null)
        {
            return Refuse(2501, "Draft revision not found");
        }

        var uploads = new JsonArray();
        foreach (var block in json["BlockList"]?.AsArray() ?? [])
        {
            var token = NewId("upload");
            _uploads[token] = new PendingUpload(revision, block!["Index"]!.GetValue<int>(), null,
                block["Hash"]?.GetValue<string>(), block["Verifier"]?["Token"]?.GetValue<string>(), block["EncSignature"]?.GetValue<string>());
            uploads.Add(new JsonObject { ["BareURL"] = $"https://{StorageHost}/storage/blocks", ["Token"] = token });
        }

        var thumbnails = new JsonArray();
        foreach (var thumbnail in json["ThumbnailList"]?.AsArray() ?? [])
        {
            var token = NewId("upload");
            var type = thumbnail!["Type"]!.GetValue<int>();
            _uploads[token] = new PendingUpload(revision, null, type, thumbnail["Hash"]?.GetValue<string>(), null, null);
            thumbnails.Add(new JsonObject { ["BareURL"] = $"https://{StorageHost}/storage/blocks", ["Token"] = token, ["ThumbnailType"] = type });
        }

        return Ok(new JsonObject { ["UploadLinks"] = uploads, ["ThumbnailLinks"] = thumbnails });
    }

    private HttpResponseMessage StoreBlock(string? token, byte[] body, string? contentType)
    {
        if (token is null || !_uploads.Remove(token, out var upload))
        {
            return Respond(new JsonObject { ["Code"] = 2501, ["Error"] = "Unknown upload token" }, HttpStatusCode.NotFound);
        }

        var bytes = Multipart.FirstPart(body, contentType);
        if (upload.Hash is { } hash && hash != Convert.ToBase64String(SHA256.HashData(bytes)))
        {
            return Refuse(2000, "The block does not match its hash");
        }

        var blobId = NewId("blob");
        _blobs[blobId] = bytes;
        if (upload.Index is { } index)
        {
            upload.Revision.Blocks[index] = new Block { Index = index, BlobId = blobId, EncSignature = upload.EncSignature };
        }
        else
        {
            upload.Revision.Thumbnails[upload.ThumbnailType!.Value] = new Thumbnail { Id = NewId("thumbnail"), Type = upload.ThumbnailType.Value, BlobId = blobId, EncryptedSize = bytes.Length };
        }

        return Ok([]);
    }

    private HttpResponseMessage ReadBlob(string blobId, string? token)
    {
        if (!_blobs.TryGetValue(blobId, out var bytes) || token != $"download-{blobId}")
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
    }

    private HttpResponseMessage Commit(string id, string revisionId, JsonObject json) => Get(id, file =>
    {
        var revision = file.Revisions.FirstOrDefault(r => r.Id == revisionId);
        if (revision is null)
        {
            return Refuse(2501, "Revision not found");
        }

        if (revision.State != RevisionState.Draft)
        {
            return Refuse(2511, "The revision is not a draft");
        }

        var indexes = revision.Blocks.Keys.Order().ToList();
        if (!indexes.SequenceEqual(Enumerable.Range(1, indexes.Count)))
        {
            return Refuse(2000, "Blocks are missing");
        }

        var first = file.State == LinkState.Draft;
        if (file.Active is { } previous)
        {
            previous.State = RevisionState.Obsolete;
        }

        revision.State = RevisionState.Active;
        revision.CreateTime = Now();
        revision.ManifestSignature = Text(json, "ManifestSignature");
        revision.SignatureEmail = Text(json, "SignatureAddress");
        revision.XAttr = Text(json, "XAttr");
        revision.ChecksumVerified = json["ChecksumVerified"]?.GetValue<bool>() ?? false;
        if (json["Photo"] is JsonObject photo)
        {
            file.Photo = (JsonObject)photo.DeepClone();
            foreach (var tag in photo["Tags"]?.AsArray() ?? [])
            {
                file.Tags.Add(tag!.GetValue<int>());
            }
        }
        revision.EncryptedSize = revision.Blocks.Values.Sum(b => _blobs.Length(b.BlobId)) + revision.Thumbnails.Values.Sum(t => (long)t.EncryptedSize);
        file.ActiveRevisionId = revision.Id;
        file.State = LinkState.Active;
        file.ModifyTime = Now();

        // As Proton does: at most so many old versions of a file are kept besides its current one, and the oldest go.
        while (file.Revisions.Count(r => r.State == RevisionState.Obsolete) > MaxRevisionCount)
        {
            file.Revisions.Remove(file.Revisions.First(r => r.State == RevisionState.Obsolete));
        }

        Changed(file, first ? EventType.Create : EventType.Update);

        return Ok([]);
    });

    /// <summary>The versions kept of a file: the one it has now and those before it; not one still being uploaded.</summary>
    /// <summary>
    /// As Proton does (seen on a real account, 12 December 2026): no list of the versions of a file in the trash, by
    /// itself or in a folder there. Its versions are still given out one by one, by their IDs.
    /// </summary>
    private HttpResponseMessage RevisionList(string id) => InTrash(id)
        ? Refuse(2501, "The file is in the trash")
        : Get(id, file => Ok(new JsonObject
    {
        ["Revisions"] = new JsonArray([.. file.Revisions.Where(r => r.State != RevisionState.Draft).Select(r => (JsonNode)new JsonObject
        {
            ["ID"] = r.Id,
            ["CreateTime"] = r.CreateTime == 0 ? Now() : r.CreateTime,
            ["Size"] = r.EncryptedSize,
            ["State"] = (int)r.State,
            ["ManifestSignature"] = r.ManifestSignature,
            ["SignatureEmail"] = r.SignatureEmail,
        })]),
    }));

    /// <summary>Whether an item is in the trash, by itself or in a folder there.</summary>
    private bool InTrash(string id)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var node = Find(id); node is not null && seen.Add(node.Id); node = node.ParentId is { } parent ? Find(parent) : null)
        {
            if (node.State == LinkState.Trashed)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The thumbnails of revisions, by revision ID and type, as Proton's API gives them: one answer or one error each.</summary>
    private HttpResponseMessage RevisionThumbnailTargets(JsonObject body)
    {
        var type = body["Type"]!.GetValue<int>();
        var found = new JsonArray();
        var errors = new JsonArray();
        foreach (var revisionId in body["RevisionIDs"]!.AsArray().Select(id => id!.GetValue<string>()).Distinct())
        {
            var revision = All.SelectMany(node => node.Revisions).FirstOrDefault(r => r.Id == revisionId && r.State != RevisionState.Draft);
            if (revision?.Thumbnails.Values.FirstOrDefault(t => t.Type == type && t.BlobId is not null) is { } thumbnail)
            {
                found.Add(new JsonObject { ["RevisionID"] = revisionId, ["BareURL"] = $"https://{StorageHost}/storage/blobs/{thumbnail.BlobId}", ["Token"] = $"download-{thumbnail.BlobId}" });
            }
            else
            {
                errors.Add(new JsonObject { ["RevisionID"] = revisionId, ["Error"] = "Thumbnail not found", ["Code"] = 2501 });
            }
        }

        return Ok(new JsonObject { ["Thumbnails"] = found, ["Errors"] = errors });
    }

    private HttpResponseMessage RevisionAnswer(string id, string revisionId, Dictionary<string, string> query) => Get(id, file =>
    {
        var answeredAs = RevisionsAnsweredAs.GetValueOrDefault(revisionId) ?? revisionId;
        var revision = file.Revisions.FirstOrDefault(r => r.Id == answeredAs);
        if (revision is null)
        {
            return Refuse(2501, "Revision not found");
        }

        var from = int.Parse(query.GetValueOrDefault("FromBlockIndex", "1"), CultureInfo.InvariantCulture);
        var size = int.Parse(query.GetValueOrDefault("PageSize", BlockPageLimit.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
        if (BlockPageRefusedAbove is { } most && size > most)
        {
            return Refuse(2001, "Invalid input");
        }

        var thumbnails = revision.Thumbnails.Values.OrderBy(t => t.Type).ToList();
        var listed = ThumbnailsAsBlocks
            ? [.. thumbnails.Select((t, i) => (Index: i + 1, BlobId: t.BlobId!, EncSignature: (string?)null)), .. revision.Blocks.Values.OrderBy(b => b.Index).Select(b => (Index: b.Index + thumbnails.Count, b.BlobId, b.EncSignature))]
            : revision.Blocks.Values.OrderBy(b => b.Index).Select(b => (b.Index, b.BlobId, b.EncSignature)).ToList();
        var blocks = listed.Where(b => b.Index >= from).Take(size);
        if (BlocksOnlyInFirstAnswer && (_revisionAnswers[revision.Id] = _revisionAnswers.GetValueOrDefault(revision.Id) + 1) > 1)
        {
            blocks = [];
        }

        if (BlocksOutOfOrder)
        {
            blocks = blocks.Reverse();
        }
        if (ThumbnailsAsBlocks)
        {
            thumbnails = [];
        }

        return Ok(new JsonObject
        {
            ["Revision"] = new JsonObject
            {
                ["ID"] = revisionId,
                ["ClientUID"] = revision.ClientUid,
                ["CreateTime"] = revision.CreateTime == 0 ? Now() : revision.CreateTime,
                ["Size"] = revision.EncryptedSize,
                ["State"] = (int)revision.State,
                ["ManifestSignature"] = revision.ManifestSignature,
                ["SignatureEmail"] = revision.SignatureEmail,
                ["XAttr"] = revision.XAttr,
                ["Thumbnails"] = new JsonArray([.. thumbnails.Select(t => (JsonNode)new JsonObject
                {
                    ["ThumbnailID"] = t.Id,
                    ["Type"] = t.Type,
                    ["Hash"] = Convert.ToBase64String(_blobs.Hash(t.BlobId!)),
                    ["Size"] = t.EncryptedSize,
                })]),
                ["Blocks"] = new JsonArray([.. blocks.Select(b => (JsonNode)new JsonObject
                {
                    ["Index"] = b.Index,
                    ["BareURL"] = $"https://{StorageHost}/storage/blobs/{b.BlobId}",
                    ["Token"] = $"download-{b.BlobId}",
                    ["Hash"] = Convert.ToBase64String(_blobs.Hash(b.BlobId)),
                    ["EncSignature"] = b.EncSignature,
                })]),
            },
        });
    });

    private HttpResponseMessage DeleteDraftRevision(string id, string revisionId) => Get(id, file =>
    {
        var removed = file.Revisions.RemoveAll(r => r.Id == revisionId && r.State == RevisionState.Draft);

        return removed > 0 ? Ok([]) : Refuse(2501, "Draft revision not found");
    });

    private HttpResponseMessage DeleteDrafts(JsonObject json)
    {
        var responses = new JsonArray();
        foreach (var id in json["LinkIDs"]!.AsArray().Select(i => i!.GetValue<string>()))
        {
            var found = _nodes.TryGetValue(id, out var node) && node.State == LinkState.Draft;
            if (found)
            {
                _nodes.Remove(id);
                _order.Remove(node!);
            }

            responses.Add(new JsonObject
            {
                ["LinkID"] = id,
                ["Response"] = found ? new JsonObject { ["Code"] = 1000 } : new JsonObject { ["Code"] = 2501, ["Error"] = "Not found" },
            });
        }

        return Ok(new JsonObject { ["Code"] = 1001, ["Responses"] = responses });
    }

    /// <summary>Proton's numbers for an item's kind.</summary>
    public enum LinkType
    {
        Folder = 1,
        File = 2,
        Album = 3,
    }

    /// <summary>Proton's numbers for an item's state.</summary>
    public enum LinkState
    {
        Draft = 0,
        Active = 1,
        Trashed = 2,
    }

    /// <summary>Proton's numbers for a version's state.</summary>
    public enum RevisionState
    {
        Draft = 0,
        Active = 1,
        Obsolete = 2,
    }

    /// <summary>Proton's numbers for a change in the feed.</summary>
    public static class EventType
    {
        public const int Delete = 0;
        public const int Create = 1;
        public const int Update = 2;
        public const int UpdateMetadata = 3;
    }

    /// <summary>The share as the client made it, with the creating address filled in as the server does.</summary>
    public sealed class ShareRecord
    {
        public required string Key { get; set; }

        public required string Passphrase { get; set; }

        public required string PassphraseSignature { get; set; }

        public required string AddressId { get; set; }

        public required string AddressKeyId { get; set; }

        public required string CreatorEmail { get; set; }
    }

    /// <summary>A file or folder, every field as the client sent it (and as a test may change it).</summary>
    public sealed class Node
    {
        public required string Id { get; init; }

        /// <summary>A photo's attributes, as its upload's commit gave them (capture time, content hash); null for any other item.</summary>
        public JsonObject? Photo { get; set; }

        /// <summary>A photo's tags (0: favourite).</summary>
        public SortedSet<int> Tags { get; } = [];

        /// <summary>An album's photos, by their IDs, in the order they were added.</summary>
        public List<string> AlbumPhotos { get; } = [];

        public string? ParentId { get; set; }

        public LinkType Type { get; init; }

        public LinkState State { get; set; }

        public required string Name { get; set; }

        public string? Hash { get; set; }

        public required string NodeKey { get; set; }

        public required string NodePassphrase { get; set; }

        public string? NodePassphraseSignature { get; set; }

        public string? SignatureEmail { get; set; }

        public string? NameSignatureEmail { get; set; }

        public long CreateTime { get; set; } = Now();

        public long ModifyTime { get; set; } = Now();

        public long? TrashTime { get; set; }

        public string? NodeHashKey { get; set; }

        /// <summary>
        /// Fields of the item beyond what this client knows of, as Proton's API may give them (its new encryption: a
        /// folder's hybrid key, an item's crypto version): sent with the item, in each shape of it, and in its folder's part.
        /// </summary>
        public JsonObject? Extra { get; set; }

        /// <summary>Fields of the item given otherwise than it has them, or (null) left out: a server's doing, or an API not known yet.</summary>
        public JsonObject? Replaced { get; set; }

        public string? FolderXAttr { get; set; }

        public string? MediaType { get; set; }

        /// <summary>Base64, as Proton's APIs carry it.</summary>
        public string? ContentKeyPacket { get; set; }

        public string? ContentKeyPacketSignature { get; set; }

        public List<Revision> Revisions { get; private set; } = [];

        public string? ActiveRevisionId { get; set; }

        /// <summary>The share the item is the root of, if a test says so (the volume's root is its share's anyway).</summary>
        public string? SharedAs { get; set; }

        public Revision? Active => Revisions.FirstOrDefault(r => r.Id == ActiveRevisionId && r.State == RevisionState.Active);

        /// <summary>A copy of every field; the versions are the same ones.</summary>
        public Node Copy()
        {
            var copy = (Node)MemberwiseClone();
            copy.Revisions = [.. Revisions];

            return copy;
        }
    }

    /// <summary>A version of a file: its blocks (in order), thumbnails and what was signed at the commit.</summary>
    public sealed class Revision
    {
        public required string Id { get; init; }

        public RevisionState State { get; set; }

        public string? ClientUid { get; init; }

        public long CreateTime { get; set; }

        public required byte[] VerificationCode { get; init; }

        public SortedDictionary<int, Block> Blocks { get; } = [];

        public SortedDictionary<int, Thumbnail> Thumbnails { get; } = [];

        public string? ManifestSignature { get; set; }

        public string? SignatureEmail { get; set; }

        public string? XAttr { get; set; }

        public bool ChecksumVerified { get; set; }

        public long EncryptedSize { get; set; }
    }

    public sealed class Block
    {
        public int Index { get; set; }

        public required string BlobId { get; set; }

        public string? EncSignature { get; set; }
    }

    public sealed class Thumbnail
    {
        public required string Id { get; init; }

        public int Type { get; init; }

        public string? BlobId { get; set; }

        public int EncryptedSize { get; set; }
    }

    private sealed record PendingUpload(Revision Revision, int? Index, int? ThumbnailType, string? Hash, string? VerifierToken, string? EncSignature);

    /// <summary>Reads the one part of a storage upload, from the raw request body.</summary>
    private static class Multipart
    {
        public static byte[] FirstPart(byte[] body, string? contentType)
        {
            var boundary = contentType?.Split(';').Select(p => p.Trim())
                .FirstOrDefault(p => p.StartsWith("boundary=", StringComparison.OrdinalIgnoreCase))?["boundary=".Length..].Trim('"')
                ?? throw new InvalidOperationException("A storage upload without a multipart boundary");

            var delimiter = Encoding.ASCII.GetBytes("--" + boundary);
            var start = IndexOf(body, delimiter, 0);
            var headersEnd = IndexOf(body, "\r\n\r\n"u8.ToArray(), start) + 4;
            var end = IndexOf(body, [.. "\r\n"u8.ToArray(), .. delimiter], headersEnd);

            return body[headersEnd..end];
        }

        private static int IndexOf(byte[] haystack, byte[] needle, int from)
        {
            var index = haystack.AsSpan(from).IndexOf(needle);

            return index < 0 ? throw new InvalidOperationException("Malformed multipart body") : from + index;
        }
    }
}

/// <summary>The stand-in Drive's stored blocks: in memory, or in files in a folder; each one's length and hash kept on the side.</summary>
internal sealed class BlobStore
{
    private readonly Dictionary<string, byte[]> _inMemory = [];
    private readonly Dictionary<string, (long Length, byte[] Hash)> _known = [];

    public string? Directory { get; set; }

    public byte[] this[string blobId]
    {
        get => Directory is null ? _inMemory[blobId] : File.ReadAllBytes(PathOf(blobId));
        set
        {
            if (Directory is null)
            {
                _inMemory[blobId] = value;
            }
            else
            {
                System.IO.Directory.CreateDirectory(Directory);
                File.WriteAllBytes(PathOf(blobId), value);
            }

            _known[blobId] = (value.Length, SHA256.HashData(value));
        }
    }

    public bool TryGetValue(string blobId, out byte[] bytes)
    {
        if (!_known.ContainsKey(blobId))
        {
            bytes = [];

            return false;
        }

        bytes = this[blobId];

        return true;
    }

    public long Length(string blobId) => _known[blobId].Length;

    public byte[] Hash(string blobId) => _known[blobId].Hash;

    private string PathOf(string blobId) => Path.Combine(Directory!, blobId);
}
