// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Sync.TestDrive;

/// <summary>
/// An in-memory stand-in for a Proton Drive account, so the real sync engine can be run end to end
/// without Proton's servers.
/// </summary>
/// <remarks>
/// <para>
/// It behaves the way Proton's own remote client presents the Drive to the engine: items are
/// addressed by ID, never by path; each file has a current revision; removing means moving to the
/// trash; and every change, whoever made it, is reported afterwards as an event.
/// </para>
/// <para>
/// A test uses the public methods to act as "another device" (or the web app) changing the Drive,
/// and <see cref="Snapshot"/> to see what the Drive holds.
/// </para>
/// </remarks>
public sealed class FakeDrive
{
    public const string VolumeId = "fake-volume";
    public const string ShareId = "fake-share";

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Node> _nodes = [];
    // Every change, in order, until every reader of the events has taken it: each engine on this Drive (each of the
    // user's computers, in a test with two) reads all of them, at its own pace.
    private readonly List<EventLogEntry<string>> _events = [];
    private readonly List<WeakReference<EventReader>> _readers = [];
    private int _nextId;

    public FakeDrive()
    {
        RootId = NewId("folder");
        _nodes[RootId] = new Node(RootId, ParentId: null, "root", IsFolder: true, Truncate(DateTime.UtcNow));
    }

    private FakeDrive(string rootId)
    {
        RootId = rootId;
    }

    /// <summary>Goes up by one with every change, whoever makes it; for knowing when to save.</summary>
    public long Version { get; private set; }

    /// <summary>Everything in the Drive, trash included, as JSON: so the development stand-in survives a restart.</summary>
    public string Save()
    {
        lock (_lock)
        {
            return System.Text.Json.JsonSerializer.Serialize(new SavedDrive(RootId, _nextId, [.. _nodes.Values]));
        }
    }

    public static FakeDrive Load(string json)
    {
        var saved = System.Text.Json.JsonSerializer.Deserialize<SavedDrive>(json) ?? throw new InvalidDataException("Not a saved test Drive");
        var drive = new FakeDrive(saved.RootId) { _nextId = saved.NextId };
        foreach (var node in saved.Nodes)
        {
            drive._nodes[node.Id] = node;
        }

        return drive;
    }

    /// <summary>The ID of the remote folder a local folder is synced with.</summary>
    public string RootId { get; }

    /// <summary>Every change made through the engine, in order, for tests that assert on what was (or was not) done remotely.</summary>
    public List<string> EngineActions { get; } = [];

    /// <summary>For tests: awaited before a download writes its content, with the file's name (to hold a sync cycle open).</summary>
    public Func<string, Task>? DownloadGate { get; set; }

    /// <summary>When set, every engine operation that changes the Drive fails with this error. Simulates being offline or rejected.</summary>
    public FileSystemErrorCode? FailWritesWith { get; set; }

    public string CreateFolder(string path)
    {
        lock (_lock)
        {
            var (parent, name) = Locate(path);

            return AddFolder(parent.Id, name).Id;
        }
    }

    public string PutFile(string path, string content, DateTime? lastWriteTimeUtc = null)
    {
        return PutFile(path, System.Text.Encoding.UTF8.GetBytes(content), lastWriteTimeUtc);
    }

    /// <summary>Creates a file, or gives an existing one a new revision.</summary>
    public string PutFile(string path, byte[] content, DateTime? lastWriteTimeUtc = null)
    {
        lock (_lock)
        {
            var (parent, name) = Locate(path);
            var existing = FindChild(parent.Id, name);
            var time = lastWriteTimeUtc ?? Truncate(DateTime.UtcNow);

            return existing is null
                ? AddFile(parent.Id, name, content, time).Id
                : Revise(existing.Id, content, time).Id;
        }
    }

    public void Move(string path, string newPath)
    {
        lock (_lock)
        {
            var node = Find(path) ?? throw new InvalidOperationException($"No remote item at {path}");
            var (newParent, newName) = Locate(newPath);
            Relocate(node.Id, newParent.Id, newName);
        }
    }

    public void Trash(string path)
    {
        lock (_lock)
        {
            var node = Find(path) ?? throw new InvalidOperationException($"No remote item at {path}");
            MoveToTrash(node.Id);
        }
    }

    /// <summary>How many bytes the files on the Drive hold, the trashed ones included.</summary>
    public long UsedBytes()
    {
        lock (_lock)
        {
            return _nodes.Values.Sum(node => (long)(node.Content?.Length ?? 0));
        }
    }

    /// <summary>What is in the synced remote folder: relative path to file content, or null for a folder. Trashed items are not included.</summary>
    public SortedDictionary<string, string?> Snapshot()
    {
        lock (_lock)
        {
            var result = new SortedDictionary<string, string?>(StringComparer.Ordinal);
            Collect(RootId, string.Empty, result);

            return result;
        }
    }

    /// <summary>What is in the synced remote folder: relative path to whether it is a folder and, for a file, its current revision.</summary>
    public SortedDictionary<string, (bool IsFolder, string? RevisionId)> TreeWithRevisions()
    {
        lock (_lock)
        {
            var result = new SortedDictionary<string, (bool IsFolder, string? RevisionId)>(StringComparer.Ordinal);
            var pending = new Stack<(string Id, string Prefix)>();
            pending.Push((RootId, string.Empty));

            while (pending.TryPop(out var folder))
            {
                foreach (var node in _nodes.Values.Where(n => n.ParentId == folder.Id && !n.Trashed))
                {
                    result[folder.Prefix + node.Name] = (node.IsFolder, node.IsFolder ? null : node.RevisionId);
                    if (node.IsFolder)
                    {
                        pending.Push((node.Id, folder.Prefix + node.Name + "/"));
                    }
                }
            }

            return result;
        }
    }

    /// <summary>Names of items in the trash, with their content (null for folders).</summary>
    public SortedDictionary<string, string?> TrashSnapshot()
    {
        lock (_lock)
        {
            var result = new SortedDictionary<string, string?>(StringComparer.Ordinal);
            foreach (var node in _nodes.Values.Where(n => n.Trashed))
            {
                result[node.Name] = node.IsFolder ? null : System.Text.Encoding.UTF8.GetString(node.Content!);
            }

            return result;
        }
    }

    public string? IdOf(string path)
    {
        lock (_lock)
        {
            return Find(path)?.Id;
        }
    }

    public int RevisionCountOf(string path)
    {
        lock (_lock)
        {
            return Find(path)?.RevisionCount ?? 0;
        }
    }

    // What follows is what the app's Drive browser calls: everything by ID, as with the real Drive.

    /// <summary>The item's ID and those of the folders above it, up to the root: the item first.</summary>
    public IReadOnlyList<string> AncestryOf(string id)
    {
        lock (_lock)
        {
            var chain = new List<string>();
            for (var node = GetActive(id); ; node = GetActive(node.ParentId!))
            {
                chain.Add(node.Id);
                if (node.ParentId is null || chain.Count > _nodes.Count)
                {
                    return chain;
                }
            }
        }
    }

    /// <summary>As <see cref="AncestryOf"/>, whether any of them is in the trash or not; none for an item that is gone for good.</summary>
    public IReadOnlyList<string> AncestryThroughTrashOf(string id)
    {
        lock (_lock)
        {
            var chain = new List<string>();
            for (var next = _nodes.GetValueOrDefault(id); next is not null && chain.Count <= _nodes.Count; next = next.ParentId is { } parent ? _nodes.GetValueOrDefault(parent) : null)
            {
                chain.Add(next.Id);
            }

            return chain;
        }
    }

    /// <summary>The items in a folder, without those in the trash.</summary>
    public IReadOnlyList<(string Id, string ParentId, string Name, bool IsFolder, long? Size, DateTime Modified)> ListFolder(string folderId)
    {
        lock (_lock)
        {
            ThrowIfNotFolder(GetActive(folderId));

            return _nodes.Values
                .Where(n => n.ParentId == folderId && !n.Trashed)
                .Select(n => (n.Id, folderId, n.Name, n.IsFolder, n.IsFolder ? (long?)null : n.Content!.Length, n.ModificationTime))
                .ToList();
        }
    }

    public string CreateFolderIn(string parentId, string name)
    {
        lock (_lock)
        {
            ThrowIfNotFolder(GetActive(parentId));
            ThrowIfNameTaken(parentId, name, exceptId: null);

            return AddFolder(parentId, name).Id;
        }
    }

    public string UploadInto(string parentId, string name, byte[] content, DateTime lastWriteTimeUtc)
    {
        lock (_lock)
        {
            ThrowIfNotFolder(GetActive(parentId));
            var existing = FindChild(parentId, name);

            return existing is null || existing.IsFolder
                ? AddFile(parentId, ThrowIfFolderNamed(existing, name), content, Truncate(lastWriteTimeUtc)).Id
                : Revise(existing.Id, content, Truncate(lastWriteTimeUtc)).Id;
        }
    }

    public byte[] ReadContent(string id)
    {
        lock (_lock)
        {
            var node = GetActive(id);

            return node.IsFolder ? throw new InvalidOperationException("A folder has no content") : node.Content!;
        }
    }

    public void RenameItem(string id, string newName)
    {
        lock (_lock)
        {
            var node = GetActive(id);
            ThrowIfNameTaken(node.ParentId!, newName, exceptId: id);
            Relocate(id, node.ParentId!, newName);
        }
    }

    public void MoveItem(string id, string newParentId)
    {
        lock (_lock)
        {
            var node = GetActive(id);
            ThrowIfNotFolder(GetActive(newParentId));
            ThrowIfNameTaken(newParentId, node.Name, exceptId: id);

            for (var ancestor = (string?)newParentId; ancestor is not null; ancestor = _nodes[ancestor].ParentId)
            {
                if (ancestor == id)
                {
                    throw new InvalidOperationException("A folder cannot be moved into itself");
                }
            }

            Relocate(id, newParentId, node.Name);
        }
    }

    public void TrashItem(string id)
    {
        lock (_lock)
        {
            GetActive(id);
            MoveToTrash(id);
        }
    }

    /// <summary>The items in the trash that were moved there themselves, with when, and the folder each was in.</summary>
    public IReadOnlyList<(string Id, string ParentId, string Name, bool IsFolder, long? Size, DateTime Modified, DateTime? Trashed)> ListTrash()
    {
        lock (_lock)
        {
            return _nodes.Values
                .Where(n => n.Trashed && n.ParentId is not null)
                .Select(n => (n.Id, n.ParentId!, n.Name, n.IsFolder, n.IsFolder ? (long?)null : n.Content!.Length, n.ModificationTime, n.TrashedAt))
                .ToList();
        }
    }

    /// <summary>The names of the folders from the top down to a folder, without the top's own; null if one of them is gone or in the trash.</summary>
    public IReadOnlyList<string>? NamesDownTo(string folderId)
    {
        lock (_lock)
        {
            var names = new List<string>();
            for (var id = folderId; id != RootId;)
            {
                if (!_nodes.TryGetValue(id, out var node) || node.Trashed || node.ParentId is null || names.Count > _nodes.Count)
                {
                    return null;
                }

                names.Insert(0, node.Name);
                id = node.ParentId;
            }

            return names;
        }
    }

    /// <summary>Puts an item in the trash back where it was.</summary>
    public void RestoreItem(string id)
    {
        lock (_lock)
        {
            if (!_nodes.TryGetValue(id, out var node) || !node.Trashed || node.ParentId is null)
            {
                throw new FileSystemClientException<string>("Not in the trash", FileSystemErrorCode.ObjectNotFound, id);
            }

            ThrowIfNotFolder(GetActive(node.ParentId));
            ThrowIfNameTaken(node.ParentId, node.Name, exceptId: id);
            node = node with { Trashed = false, TrashedAt = null };
            _nodes[id] = node;
            Report(EventLogChangeType.CreatedOrMovedTo, node);
        }
    }

    /// <summary>Deletes an item in the trash for good, with all that is in it.</summary>
    public void DeleteTrashedItem(string id)
    {
        lock (_lock)
        {
            if (!_nodes.TryGetValue(id, out var node) || !node.Trashed)
            {
                throw new FileSystemClientException<string>("Not in the trash", FileSystemErrorCode.ObjectNotFound, id);
            }

            var gone = new List<string> { id };
            for (var i = 0; i < gone.Count; i++)
            {
                gone.AddRange(_nodes.Values.Where(n => n.ParentId == gone[i]).Select(n => n.Id));
            }

            foreach (var each in gone)
            {
                _nodes.Remove(each);
            }

            Version++;
        }
    }

    // What follows is what the engine's remote client calls.

    internal NodeInfo<string> GetInfo(string id)
    {
        lock (_lock)
        {
            return ToNodeInfo(GetActive(id));
        }
    }

    internal List<NodeInfo<string>> List(string folderId)
    {
        lock (_lock)
        {
            var folder = GetActive(folderId);
            ThrowIfNotFolder(folder);

            return _nodes.Values.Where(n => n.ParentId == folderId && !n.Trashed).Select(ToNodeInfo).ToList();
        }
    }

    internal NodeInfo<string> EngineCreateFolder(NodeInfo<string> info)
    {
        lock (_lock)
        {
            ThrowIfWritesFail(info.Id);
            ThrowIfNotFolder(GetActive(info.ParentId!));
            ThrowIfNameTaken(info.ParentId!, info.Name, exceptId: null);

            var node = AddFolder(info.ParentId!, info.Name);
            EngineActions.Add($"create folder {PathOf(node)}");

            return info.WithId(node.Id);
        }
    }

    internal (string Id, string RevisionId) EngineCreateFile(NodeInfo<string> info, byte[] content)
    {
        lock (_lock)
        {
            ThrowIfWritesFail(info.Id);
            ThrowIfNotFolder(GetActive(info.ParentId!));
            ThrowIfNameTaken(info.ParentId!, info.Name, exceptId: null);

            var node = AddFile(info.ParentId!, info.Name, content, info.LastWriteTimeUtc);
            EngineActions.Add($"upload {PathOf(node)}");

            return (node.Id, node.RevisionId!);
        }
    }

    internal string EngineCreateRevision(NodeInfo<string> info, byte[] content, DateTime lastWriteTimeUtc)
    {
        lock (_lock)
        {
            ThrowIfWritesFail(info.Id);
            CheckExpected(info);

            var node = Revise(info.Id!, content, lastWriteTimeUtc);
            EngineActions.Add($"upload new version of {PathOf(node)}");

            return node.RevisionId!;
        }
    }

    internal void EngineCheckBeforeUpload(NodeInfo<string> info)
    {
        lock (_lock)
        {
            ThrowIfWritesFail(info.Id);
            CheckExpected(info);
        }
    }

    internal void EngineMove(NodeInfo<string> info, NodeInfo<string> destination)
    {
        lock (_lock)
        {
            ThrowIfWritesFail(info.Id);
            var node = CheckExpected(info);

            var newName = !string.IsNullOrEmpty(destination.Name) ? destination.Name : node.Name;
            var newParentId = !string.IsNullOrEmpty(destination.ParentId) ? destination.ParentId : node.ParentId!;
            ThrowIfNotFolder(GetActive(newParentId));
            ThrowIfNameTaken(newParentId, newName, exceptId: node.Id);

            var from = PathOf(node);
            Relocate(node.Id, newParentId, newName);
            EngineActions.Add($"move {from} to {PathOf(_nodes[node.Id])}");
        }
    }

    internal void EngineTrash(NodeInfo<string> info)
    {
        lock (_lock)
        {
            ThrowIfWritesFail(info.Id);
            var node = CheckExpected(info);

            EngineActions.Add($"trash {PathOf(node)}");
            MoveToTrash(node.Id);
        }
    }

    internal (byte[] Content, DateTime LastWriteTimeUtc) EngineRead(NodeInfo<string> info)
    {
        lock (_lock)
        {
            var node = CheckExpected(info);
            if (node.IsFolder)
            {
                throw new FileSystemClientException<string>("Not a file", FileSystemErrorCode.MetadataMismatch, info.Id);
            }

            return (node.Content!, node.ModificationTime);
        }
    }

    /// <summary>A reader of the Drive's change events with a place of its own in them, starting at the oldest still kept.</summary>
    internal EventReader OpenEvents()
    {
        lock (_lock)
        {
            var reader = new EventReader(this);
            _readers.Add(new WeakReference<EventReader>(reader));

            return reader;
        }
    }

    private List<EventLogEntry<string>> TakeEvents(EventReader reader)
    {
        lock (_lock)
        {
            var events = _events.Skip(reader.Position).ToList();
            reader.Position = _events.Count;

            // What every reader still there has taken is dropped.
            _readers.RemoveAll(r => !r.TryGetTarget(out _));
            var taken = _readers.Min(r => r.TryGetTarget(out var other) ? other.Position : int.MaxValue);
            if (taken is > 0 and < int.MaxValue)
            {
                _events.RemoveRange(0, taken);
                foreach (var r in _readers)
                {
                    if (r.TryGetTarget(out var other))
                    {
                        other.Position -= taken;
                    }
                }
            }

            return events;
        }
    }

    internal sealed class EventReader(FakeDrive drive)
    {
        internal int Position { get; set; }

        /// <summary>The events since this reader last took any.</summary>
        public List<EventLogEntry<string>> Take() => drive.TakeEvents(this);
    }

    private static string ThrowIfFolderNamed(Node? existing, string name)
    {
        return existing is { IsFolder: true }
            ? throw new FileSystemClientException<string>("A folder with that name already exists", FileSystemErrorCode.DuplicateName, existing.Id)
            : name;
    }

    private static DateTime Truncate(DateTime time)
    {
        // The Drive keeps times to the second.
        return new DateTime(time.Ticks - (time.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);
    }

    private static void ThrowIfNotFolder(Node node)
    {
        if (!node.IsFolder)
        {
            throw new FileSystemClientException<string>($"The link with ID={node.Id} is not a folder", FileSystemErrorCode.MetadataMismatch, node.Id);
        }
    }

    private static NodeInfo<string> ToNodeInfo(Node node)
    {
        var info = (node.IsFolder ? NodeInfo<string>.Directory() : NodeInfo<string>.File())
            .WithId(node.Id)
            .WithParentId(node.ParentId)
            .WithName(node.Name)
            .WithLastWriteTimeUtc(node.ModificationTime);

        return node.IsFolder
            ? info
            : info.WithRevisionId(node.RevisionId)
                .WithSize(node.Content!.Length)
                .WithSizeOnStorage(node.Content.Length)
                .WithSha1Digest(Convert.ToHexStringLower(SHA1.HashData(node.Content)));
    }

    private void ThrowIfWritesFail(string? id)
    {
        if (FailWritesWith is { } code)
        {
            throw new FileSystemClientException<string>($"{code}", code, id);
        }
    }

    private void ThrowIfNameTaken(string parentId, string name, string? exceptId)
    {
        var existing = FindChild(parentId, name);
        if (existing is not null && existing.Id != exceptId)
        {
            throw new FileSystemClientException<string>("A file or folder with that name already exists", FileSystemErrorCode.DuplicateName, exceptId);
        }
    }

    /// <summary>The checks Proton's client makes before acting: the item is still the revision, parent and name the engine believes.</summary>
    private Node CheckExpected(NodeInfo<string> info)
    {
        if (string.IsNullOrEmpty(info.Id))
        {
            throw new FileSystemClientException<string>("Node Id value is not specified", FileSystemErrorCode.PathBasedAccessNotSupported, objectId: null);
        }

        var node = GetActive(info.Id);

        if (!node.IsFolder && info.RevisionId is not null && node.RevisionId != info.RevisionId)
        {
            throw new FileSystemClientException<string>("File revision has diverged", FileSystemErrorCode.MetadataMismatch, info.Id);
        }

        if (node.IsFolder && info.LastWriteTimeUtc != default && node.ModificationTime != info.LastWriteTimeUtc)
        {
            throw new FileSystemClientException<string>("Last write time has diverged", FileSystemErrorCode.MetadataMismatch, info.Id);
        }

        if (!string.IsNullOrEmpty(info.ParentId) && node.ParentId != info.ParentId)
        {
            throw new FileSystemClientException<string>("Parent link has diverged", FileSystemErrorCode.MetadataMismatch, info.Id);
        }

        if (!string.IsNullOrEmpty(info.Name) && node.Name != info.Name)
        {
            throw new FileSystemClientException<string>("Node name has diverged", FileSystemErrorCode.MetadataMismatch, info.Id);
        }

        return node;
    }

    private Node GetActive(string id)
    {
        if (!_nodes.TryGetValue(id, out var node) || node.Trashed)
        {
            throw new FileSystemClientException<string>("File system object not found", FileSystemErrorCode.ObjectNotFound, id);
        }

        return node;
    }

    private Node? FindChild(string parentId, string name)
    {
        return _nodes.Values.FirstOrDefault(n => n.ParentId == parentId && !n.Trashed && n.Name == name);
    }

    private Node? Find(string path)
    {
        var node = _nodes[RootId];
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var child = FindChild(node.Id, part);
            if (child is null)
            {
                return null;
            }

            node = child;
        }

        return node;
    }

    private (Node Parent, string Name) Locate(string path)
    {
        var separator = path.LastIndexOf('/');
        var parent = separator < 0 ? _nodes[RootId] : Find(path[..separator]) ?? throw new InvalidOperationException($"No remote folder at {path[..separator]}");

        return (parent, path[(separator + 1)..]);
    }

    private string PathOf(Node node)
    {
        var parts = new List<string>();
        for (var current = node; current.Id != RootId && current.ParentId is not null; current = _nodes[current.ParentId])
        {
            parts.Add(current.Name);
        }

        parts.Reverse();

        return string.Join('/', parts);
    }

    private void Collect(string folderId, string prefix, SortedDictionary<string, string?> result)
    {
        foreach (var node in _nodes.Values.Where(n => n.ParentId == folderId && !n.Trashed))
        {
            var path = prefix + node.Name;
            result[path] = node.IsFolder ? null : System.Text.Encoding.UTF8.GetString(node.Content!);

            if (node.IsFolder)
            {
                Collect(node.Id, path + "/", result);
            }
        }
    }

    private string NewId(string kind) => $"{kind}-{++_nextId:D4}";

    private Node AddFolder(string parentId, string name)
    {
        var node = new Node(NewId("folder"), parentId, name, IsFolder: true, Truncate(DateTime.UtcNow));
        _nodes[node.Id] = node;
        Report(EventLogChangeType.CreatedOrMovedTo, node);

        return node;
    }

    private Node AddFile(string parentId, string name, byte[] content, DateTime lastWriteTimeUtc)
    {
        var node = new Node(NewId("file"), parentId, name, IsFolder: false, lastWriteTimeUtc)
        {
            Content = content,
            RevisionId = NewId("revision"),
            RevisionCount = 1,
        };

        _nodes[node.Id] = node;
        Report(EventLogChangeType.CreatedOrMovedTo, node);

        return node;
    }

    private Node Revise(string id, byte[] content, DateTime lastWriteTimeUtc)
    {
        var node = _nodes[id] with
        {
            Content = content,
            ModificationTime = lastWriteTimeUtc,
            RevisionId = NewId("revision"),
            RevisionCount = _nodes[id].RevisionCount + 1,
        };

        _nodes[id] = node;
        Report(EventLogChangeType.Changed, node);

        return node;
    }

    private void Relocate(string id, string newParentId, string newName)
    {
        var node = _nodes[id] with { ParentId = newParentId, Name = newName };
        _nodes[id] = node;
        Report(EventLogChangeType.ChangedOrMoved, node);
    }

    private void MoveToTrash(string id)
    {
        var node = _nodes[id] with { Trashed = true, TrashedAt = Truncate(DateTime.UtcNow) };
        _nodes[id] = node;
        Report(EventLogChangeType.Deleted, node);
    }

    private void Report(EventLogChangeType changeType, Node node)
    {
        Version++;

        _events.Add(new EventLogEntry<string>(changeType)
        {
            Name = node.Name,
            Path = node.Name,
            Id = node.Id,
            ParentId = node.ParentId,
            RevisionId = node.RevisionId,
            Attributes = node.IsFolder ? FileAttributes.Directory : default,
            LastWriteTimeUtc = node.ModificationTime,
            Size = node.IsFolder ? null : node.Content!.Length,
            SizeOnStorage = node.IsFolder ? null : node.Content!.Length,
        });
    }

    private sealed record SavedDrive(string RootId, int NextId, List<Node> Nodes);

    private sealed record Node(string Id, string? ParentId, string Name, bool IsFolder, DateTime ModificationTime)
    {
        public byte[]? Content { get; init; }

        public string? RevisionId { get; init; }

        public int RevisionCount { get; init; }

        public bool Trashed { get; init; }

        public DateTime? TrashedAt { get; init; }
    }
}
