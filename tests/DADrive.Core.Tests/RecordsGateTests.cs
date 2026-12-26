// SPDX-License-Identifier: GPL-3.0-or-later

using System.Reflection;
using DADrive.Core.Records;
using DADrive.Encryption;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Repository;

namespace DADrive.Core.Tests;

/// <summary>
/// What a sync engine is shown through the change records' gate, for each way the engine learns of an item: a folder's
/// listing, one item read again on its own, an answer that an item does not exist, and the change feed. The Drive's
/// answers are scripted here; <see cref="ChangeRecordsSyncTests"/> has the same attacks against the whole service.
/// </summary>
public sealed class RecordsGateTests
{
    private const string Root = "sync-root";
    private const string DriveTop = "drive-top";

    private readonly ChangeRecords _records = new(DADriveCode.New(), Guid.NewGuid(), "this computer");
    private readonly Scripted _drive = new();
    private ChangeRecords? _inUse;

    public RecordsGateTests()
    {
        _inUse = _records;
        _records.AddStarting("papers", Root, "Papers", true, null);
        _records.AddStarting("other", Root, "Other", true, null);
        _records.AddStarting("will", "papers", "will.txt", false, "v1");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Attack", "Records")]
    public async Task A_listed_item_is_judged_as_in_the_folder_listed_whatever_folder_it_names()
    {
        // The server lists the file in another folder, while the item still says it is in the folder it was recorded in.
        _drive.Children["other"] = [File("will", parent: "papers", "will.txt", "v1")];

        var shown = Assert.Single(await ListAsync("other"));

        Assert.True(shown.IsHeld, "passed on as if it had not moved");
        Assert.Equal(("will", "other"), (shown.Id, shown.ParentId));
        var held = Assert.Single(_records.Held);
        Assert.Equal(("will", HeldChangeKind.Moved), (held.Id, held.Kind));

        // Where it was recorded, it passes as it is.
        _drive.Children["papers"] = [File("will", parent: "papers", "will.txt", "v1")];
        Assert.False(Assert.Single(await ListAsync("papers")).IsHeld);
    }

    [Fact]
    [Trait("Attack", "Records")]
    public async Task An_item_read_again_on_its_own_passes_only_as_recorded()
    {
        var client = Client();
        var asked = File("will", parent: "papers", "will.txt", "v1");

        _drive.Info["will"] = File("will", parent: "papers", "will.txt", "v1");
        Assert.Equal("will.txt", (await client.GetInfoAsync(asked, Ct)).Name);
        Assert.Empty(_records.Held);

        // A new name, and a new version: the engine would take either from this answer.
        _drive.Info["will"] = File("will", parent: "papers", "testament.txt", "v1");
        var renamed = await Assert.ThrowsAsync<FileSystemClientException<string>>(() => client.GetInfoAsync(asked, Ct));
        Assert.Equal(FileSystemErrorCode.IntegrityFailure, renamed.ErrorCode);
        Assert.Equal(("will", HeldChangeKind.Moved), Assert.Single(_records.Held) is var move ? (move.Id, move.Kind) : default);

        _drive.Info["will"] = File("will", parent: "papers", "will.txt", "v2");
        await Assert.ThrowsAsync<FileSystemClientException<string>>(() => client.GetInfoAsync(asked, Ct));
        Assert.Equal(HeldChangeKind.Changed, Assert.Single(_records.Held).Kind);

        // The item is judged where the engine has it: an answer naming the recorded folder does not vouch for the
        // item's name and version in another.
        _drive.Info["will"] = File("will", parent: "papers", "will.txt", "v1");
        await Assert.ThrowsAsync<FileSystemClientException<string>>(() => client.GetInfoAsync(File("will", parent: "other", "will.txt", "v1"), Ct));
    }

    [Fact]
    [Trait("Attack", "Records")]
    public async Task An_answer_that_an_item_does_not_exist_is_held_unless_a_DA_Drive_removed_it()
    {
        var client = Client();
        _drive.Gone.Add("papers");
        _drive.Gone.Add("will");

        // The engine takes "does not exist" as the item removed, with all in it: it is told to try again later instead.
        var listing = await Assert.ThrowsAsync<FileSystemClientException<string>>(() => ListAsync("papers"));
        Assert.Equal(FileSystemErrorCode.IntegrityFailure, listing.ErrorCode);
        var single = await Assert.ThrowsAsync<FileSystemClientException<string>>(() => client.GetInfoAsync(File("will", parent: "papers", "will.txt", "v1"), Ct));
        Assert.Equal(FileSystemErrorCode.IntegrityFailure, single.ErrorCode);
        Assert.Equal(
            [("papers", HeldChangeKind.Removed, "Papers"), ("will", HeldChangeKind.Removed, "will.txt")],
            _records.Held.Select(h => (h.Id, h.Kind, h.Name)).Order());

        // Removed by a DA Drive: the answer goes through as it is, and nothing is held for it.
        _records.RecordRemoved("will");
        var removed = await Assert.ThrowsAsync<FileSystemClientException<string>>(() => client.GetInfoAsync(File("will", parent: "papers", "will.txt", "v1"), Ct));
        Assert.Equal(FileSystemErrorCode.ObjectNotFound, removed.ErrorCode);
        Assert.Equal("papers", Assert.Single(_records.Held).Id);

        // An item no DA Drive knows of, and the sync folder's own Drive folder: the engine's business as before.
        _drive.Gone.Add("unknown");
        _drive.Gone.Add(Root);
        Assert.Equal(FileSystemErrorCode.ObjectNotFound, (await Assert.ThrowsAsync<FileSystemClientException<string>>(() => ListAsync("unknown"))).ErrorCode);
        Assert.Equal(FileSystemErrorCode.ObjectNotFound, (await Assert.ThrowsAsync<FileSystemClientException<string>>(() => ListAsync(Root))).ErrorCode);
    }

    [Theory]
    [InlineData(DADriveService.RecordsFolderName)]
    [InlineData(DADriveService.OldRecordsFolderName)]
    public async Task The_folder_of_record_files_is_never_an_engines_business_with_change_records_on_or_off(string recordsFolderName)
    {
        // A sync folder that is the top of the Drive, on a computer that keeps no change records.
        _inUse = null;
        var recordsWritten = 0;
        var gate = new RecordsGate(() => _inUse, 1, DriveTop, () => recordsWritten++, DriveTop);
        var client = gate.Wrap(new Factory(_drive)).CreateClient(default);
        _drive.Children[DriveTop] =
        [
            Folder("records", parent: DriveTop, recordsFolderName),
            Folder("mine", parent: DriveTop, "Documents"),
            File("note", parent: DriveTop, recordsFolderName, "v1"),
        ];

        var listed = new List<NodeInfo<string>>();
        await foreach (var child in client.EnumerateAsync(NodeInfo<string>.Directory().WithId(DriveTop), Ct))
        {
            listed.Add(child);
        }

        Assert.Equal(["mine", "note"], listed.Select(c => c.Id).Order());

        // Nor from the change feed: the folder itself, and the record files written in it.
        var feed = new Feed();
        var gated = gate.Wrap(feed).CreateClientForVolume("volume", null!, TimeSpan.FromSeconds(1));
        var passed = new List<string?>();
        gated.LogEntriesReceived += (_, e) => passed.AddRange(e.Entries.Select(entry => entry.Id));
        feed.Raise(
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "records", ParentId = DriveTop, Name = recordsFolderName, Attributes = FileAttributes.Directory },
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "a-record-file", ParentId = "records", Name = "0123.base" },
            new EventLogEntry<string>(EventLogChangeType.Created) { Id = "mine", ParentId = DriveTop, Name = "Documents", Attributes = FileAttributes.Directory });

        Assert.Equal(["mine"], passed);

        // A record file written is still noticed, so that it is read once change records are on here.
        Assert.Equal(1, recordsWritten);
    }

    [Fact]
    public void A_new_item_that_is_held_is_not_any_more_once_it_is_deleted_or_moved_out_with_no_record_of_it()
    {
        var gate = new RecordsGate(() => _inUse, 1, Root, () => { }, DriveTop);
        var feed = new Feed();
        var gated = gate.Wrap(feed).CreateClientForVolume("volume", null!, TimeSpan.FromSeconds(1));
        gated.LogEntriesReceived += (_, _) => { };
        EventLogEntry<string> Change(EventLogChangeType type, string id, string? parent) =>
            new(type) { Id = id, ParentId = parent, Name = $"{id}.txt", RevisionId = "v1" };

        // Two made in the web app: neither was ever here. And a file that is here.
        feed.Raise(Change(EventLogChangeType.Created, "deleted", "papers"), Change(EventLogChangeType.Created, "moved", "papers"));
        Assert.Equal(["deleted", "moved"], _records.Held.Select(h => h.Id).Order());

        // From one folder to another of this sync folder: held as it is now.
        feed.Raise(Change(EventLogChangeType.Moved, "moved", "other"));
        Assert.Equal(["deleted", "moved"], _records.Held.Select(h => h.Id).Order());

        feed.Raise(Change(EventLogChangeType.Deleted, "deleted", null), Change(EventLogChangeType.Moved, "moved", "outside"), Change(EventLogChangeType.Moved, "will", "outside"));

        // What is here is another matter: its going is what the user is asked about.
        Assert.Equal(("will", HeldChangeKind.Moved), Assert.Single(_records.Held) is var left ? (left.Id, left.Kind) : default);
    }

    [Fact]
    [Trait("Attack", "Records")]
    public void A_batch_of_the_change_feed_from_which_something_was_held_is_dealt_with_only_once_the_hold_is_saved()
    {
        var saves = new List<int>();
        var saved = true;
        var gate = new RecordsGate(() => _inUse, 1, Root, () => { }, DriveTop, () =>
        {
            saves.Add(_records.Held.Count);

            return saved;
        });
        var feed = new Feed();
        var gated = gate.Wrap(feed).CreateClientForVolume("volume", null!, TimeSpan.FromSeconds(1));
        var passed = new List<string?>();
        EventLogEntriesReceivedEventArgs<string>? given = null;
        gated.LogEntriesReceived += (_, e) =>
        {
            passed.AddRange(e.Entries.Select(entry => entry.Id));
            given = e;
        };

        // A file made in the web app, which no DA Drive recorded, beside a change that is as recorded.
        var acknowledged = 0;
        var batch = new EventLogEntry<string>[]
        {
            new(EventLogChangeType.Created) { Id = "planted", ParentId = "papers", Name = "Invoice.pdf", RevisionId = "v1" },
            new(EventLogChangeType.Created) { Id = "will", ParentId = "papers", Name = "will.txt", RevisionId = "v1" },
        };
        feed.Raise(() => acknowledged++, batch);
        Assert.Equal(["will"], passed);
        Assert.Equal("planted", Assert.Single(_records.Held).Id);

        // The engine has dealt with what it was given. The feed is told so (its position then moves past the held
        // change) only after the hold was saved: here the save fails, and the feed is not told.
        saved = false;
        given!.ConsiderEventsProcessed();
        Assert.Equal([1], saves);
        Assert.Equal(0, acknowledged);

        // Nor is it told of the batches after it, from which nothing is held, while the save keeps failing: each would
        // store a place past the hold, and a stop then lost it. The save is tried again at each.
        feed.Raise(() => acknowledged++, batch[1]);
        given!.ConsiderEventsProcessed();
        Assert.Equal([1, 1], saves);
        Assert.Equal(0, acknowledged);

        // The batch comes again; the save works; now the feed is told.
        saved = true;
        feed.Raise(() => acknowledged++, batch);
        given!.ConsiderEventsProcessed();
        Assert.Equal([1, 1, 1], saves);
        Assert.Equal(1, acknowledged);

        // A batch from which nothing is held is dealt with as before, with nothing saved for it: also one that only
        // lost an entry of the records' own folder, and also when nothing can be saved (change records are off).
        feed.Raise(() => acknowledged++, batch[1]);
        given!.ConsiderEventsProcessed();
        Assert.Equal(2, acknowledged);
        saved = false;
        feed.Raise(() => acknowledged++, new EventLogEntry<string>(EventLogChangeType.Created) { Id = "records", ParentId = DriveTop, Name = DADriveService.RecordsFolderName, Attributes = FileAttributes.Directory }, batch[1]);
        given!.ConsiderEventsProcessed();
        Assert.Equal(3, acknowledged);
        Assert.Equal(3, saves.Count);
    }

    private static NodeInfo<string> File(string id, string parent, string name, string revision) =>
        NodeInfo<string>.File().WithId(id).WithParentId(parent).WithName(name).WithRevisionId(revision);

    private static NodeInfo<string> Folder(string id, string parent, string name) =>
        NodeInfo<string>.Directory().WithId(id).WithParentId(parent).WithName(name);

    private IFileSystemClient<string> Client() =>
        new RecordsGate(() => _inUse, 1, Root, () => { }, DriveTop).Wrap(new Factory(_drive)).CreateClient(default);

    private async Task<List<NodeInfo<string>>> ListAsync(string folder)
    {
        var listed = new List<NodeInfo<string>>();
        await foreach (var child in Client().EnumerateAsync(NodeInfo<string>.Directory().WithId(folder), Ct))
        {
            listed.Add(child);
        }

        return listed;
    }

    /// <summary>The Drive's answers, as the test sets them.</summary>
    private sealed class Scripted() : FileSystemClientDecoratorBase<string>(DispatchProxy.Create<IFileSystemClient<string>, NotScripted>())
    {
        public Dictionary<string, List<NodeInfo<string>>> Children { get; } = [];

        public Dictionary<string, NodeInfo<string>> Info { get; } = [];

        /// <summary>Items answered as not existing.</summary>
        public HashSet<string> Gone { get; } = [];

        public override Task<NodeInfo<string>> GetInfoAsync(NodeInfo<string> info, CancellationToken cancellationToken) =>
            Gone.Contains(info.Id!)
                ? throw new FileSystemClientException<string>("Not found", FileSystemErrorCode.ObjectNotFound, info.Id)
                : Task.FromResult(Info[info.Id!]);

        public override async IAsyncEnumerable<NodeInfo<string>> EnumerateAsync(NodeInfo<string> info, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            if (Gone.Contains(info.Id!))
            {
                throw new FileSystemClientException<string>("Not found", FileSystemErrorCode.ObjectNotFound, info.Id);
            }

            foreach (var child in Children.GetValueOrDefault(info.Id!) ?? [])
            {
                yield return child;
            }
        }
    }

    private sealed class Factory(IFileSystemClient<string> client) : IRemoteFileSystemClientFactory
    {
        public IFileSystemClient<string> CreateClient(FileSystemClientParameters parameters) => client;
    }

    private sealed class Feed : IRemoteEventLogClientFactory, IEventLogClient<string>
    {
        public event EventHandler<EventLogEntriesReceivedEventArgs<string>>? LogEntriesReceived;

        public IEventLogClient<string> CreateClientForShare(string shareId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) => this;

        public IEventLogClient<string> CreateClientForVolume(string volumeId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) => this;

        public void Enable()
        {
        }

        public void Disable()
        {
        }

        public Task GetEventsAsync() => Task.CompletedTask;

        public void Raise(params EventLogEntry<string>[] entries) =>
            LogEntriesReceived?.Invoke(this, new EventLogEntriesReceivedEventArgs<string>(entries));

        /// <param name="acknowledged">Called when whoever was given the entries says they are dealt with.</param>
        public void Raise(Action acknowledged, params EventLogEntry<string>[] entries) =>
            LogEntriesReceived?.Invoke(this, new EventLogEntriesReceivedEventArgs<string>(entries, acknowledged));
    }

    /// <summary>Anything the tests do not script is not expected to be asked.</summary>
    private class NotScripted : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new NotSupportedException(targetMethod?.Name);
    }
}
