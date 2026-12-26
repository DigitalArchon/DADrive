// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Repository;

namespace DADrive.Core.Records;

/// <summary>
/// What one sync engine is shown of the Drive, while change records are on: each item in its sync folder only as some
/// DA Drive of the user's left it. A change none recorded (an item made, changed, renamed, moved or removed on the web,
/// on a phone, in another app, or by the server itself) is held: the engine keeps the item as it was, exactly as for an
/// item that fails Proton's checks, and the change is listed for the user. A download must hold what was recorded for
/// that version, or it is refused.
/// </summary>
/// <param name="records">The records, or null while change records are off (looked up each time, so turning them off takes effect at once).</param>
/// <param name="folderId">The sync folder, for the list of held changes.</param>
/// <param name="syncRootId">The sync folder's Drive folder: only what is inside it is the engine's concern.</param>
/// <param name="recordsChanged">Told when the change feed shows a change in the records folder: another computer wrote.</param>
/// <param name="driveRootId">The top folder of the Drive, where the folder of record files is; null if not known.</param>
/// <param name="saveHolds">
/// Saves what is held, now; false if it could not be saved. Asked before the change feed is told that a batch from
/// which something was held has been dealt with: the feed's position then moves past the held change, and from that
/// moment the hold is the only trace of it. Saved minutes later, as it was, a service killed in between left a change
/// that was neither held nor applied nor shown. Null where nothing is kept (tests).
/// </param>
/// <param name="logger">
/// Where holds are said: how many in each batch from the change feed or folder listing (no names, no IDs), and each one
/// with its ID and name at the detailed level. Held changes said nothing in the log before, and a change that reached
/// one computer only at its restart, sixteen minutes late, could not be traced (2026-12-05).
/// </param>
internal sealed class RecordsGate(Func<ChangeRecords?> records, int folderId, string syncRootId, Action recordsChanged, string? driveRootId = null, Func<bool>? saveHolds = null, ILogger? logger = null)
{
    private readonly ILogger? _logger = logger;
    private readonly Func<bool>? _saveHolds = saveHolds;
    private readonly Func<ChangeRecords?> _records = records;
    private readonly int _folderId = folderId;
    private readonly Action _recordsChanged = recordsChanged;
    private readonly UInt128 _root = IdKey.Of(syncRootId);
    private readonly string? _driveRootId = driveRootId;
    private volatile string? _recordsFolderSeen;

    /// <summary>Set for reads that DA Drive makes itself through the engine's clients (see <see cref="OnlyLooking"/>).</summary>
    private static readonly AsyncLocal<bool> Looking = new();

    /// <summary>
    /// What is read until the result is disposed is read by DA Drive itself, to compare or check, and is not shown to the
    /// engine: in this flow of work and what it starts. It is judged as every read is (an item no DA Drive recorded is
    /// held), but an item found as recorded is not taken for passed on: only the engine's own reads, and the change feed,
    /// show it the item. A comparison of a new file here with the Drive's of its name listed the folder while accepted
    /// changes waited to be passed on, and took them all for passed on: one never reached the engine, and the folder
    /// said it was up to date without it (14 December 2026).
    /// </summary>
    public static IDisposable OnlyLooking()
    {
        var was = Looking.Value;
        Looking.Value = true;

        return new Restore(was);
    }

    private sealed class Restore(bool was) : IDisposable
    {
        public void Dispose() => Looking.Value = was;
    }

    /// <summary>The engine has been shown the item as recorded, unless DA Drive is only looking.</summary>
    private void Shown(ChangeRecords target, ObservedItem seen)
    {
        if (!Looking.Value)
        {
            target.Passed(seen, _folderId);
        }
    }

    public IRemoteFileSystemClientFactory Wrap(IRemoteFileSystemClientFactory inner) => new GatedFiles(inner, this);

    public IRemoteEventLogClientFactory Wrap(IRemoteEventLogClientFactory inner) => new GatedEvents(inner, this);

    private static bool IsFolder(FileAttributes attributes) => attributes.HasFlag(FileAttributes.Directory);

    private static NodeInfo<string> Placeholder(bool isFolder, string id, string parentId) =>
        (isFolder ? NodeInfo<string>.Directory() : NodeInfo<string>.File()).WithId(id).WithParentId(parentId).AsHeld();

    /// <summary>
    /// A folder's listing, with what no DA Drive recorded held, and what was recorded here but is missing held too. Each
    /// child is judged as being in the folder that was listed, which is where the engine puts it, whatever parent the
    /// Drive names for it: an item shown in one folder while it says it is in another has been moved, as far as this
    /// computer goes.
    /// </summary>
    private async IAsyncEnumerable<NodeInfo<string>> GateListing(NodeInfo<string> folder, IAsyncEnumerable<NodeInfo<string>> listing, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var target = _records();
        var folderDriveId = folder.Id is { Length: > 0 } ? folder.Id : null;
        var listed = new HashSet<UInt128>();
        var held = 0;
        var enumerator = listing.GetAsyncEnumerator(cancellationToken);
        await using (enumerator.ConfigureAwait(false))
        {
            while (true)
            {
                NodeInfo<string> child;
                try
                {
                    if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                    {
                        break;
                    }

                    child = enumerator.Current;
                }
                catch (FileSystemClientException<string> ex) when (target is not null && HoldsMissing(target, ex))
                {
                    throw Unrecorded(ex.ObjectId);
                }

                if (child.Id is not { Length: > 0 } id)
                {
                    yield return child;
                    continue;
                }

                // The record files are DA Drive's own business, never a sync folder's (a sync folder may be the Drive's
                // top): left out whether change records are on here or not, so they are never synced as files.
                if (id == target?.RecordsFolderId)
                {
                    continue;
                }

                if (IsRecordsFolder(folderDriveId, child))
                {
                    _recordsFolderSeen = id;
                    continue;
                }

                if (target is null || folderDriveId is null)
                {
                    yield return child;
                    continue;
                }

                listed.Add(IdKey.Of(id));
                if (child.IsHeld)
                {
                    yield return child;
                    continue;
                }

                var seen = Observe(id, folderDriveId, child.Name, IsFolder(child.Attributes), child.RevisionId);
                target.Remember(id);
                if (target.Vouches(seen))
                {
                    Shown(target, seen);
                    yield return child;
                }
                else
                {
                    Hold(target, id, seen, child.Name, "folder listing");
                    held++;
                    yield return Placeholder(seen.IsFolder, id, folderDriveId);
                }
            }
        }

        if (target is null || folderDriveId is null)
        {
            yield break;
        }

        // Only a listing read to the end says what is missing. An item recorded as here that the Drive no longer shows
        // here was removed or moved away without any DA Drive recording it: the engine keeps it, and the user is asked.
        foreach (var (id, isFolder, name) in target.RecordedChildren(IdKey.Of(folderDriveId)))
        {
            var item = IdKey.Of(id);
            if (listed.Contains(item))
            {
                continue;
            }

            var gone = ObservedItem.Gone(item, isFolder);
            if (target.Vouches(gone))
            {
                continue;
            }

            Hold(target, id, gone, name, "folder listing, recorded here but missing");
            held++;
            yield return Placeholder(isFolder, id, folderDriveId);
        }

        if (held > 0)
        {
            _logger?.LogInformation("Change records: {Held} items held in a listing of a folder of sync folder {FolderId} ({Listed} listed)", held, _folderId, listed.Count);
        }
    }

    /// <summary>
    /// One item read again on its own (the engine does this for an item it is unsure of): the engine keeps the item
    /// where it has it and takes its name and version from the answer, so that is what is judged. An answer no DA Drive
    /// recorded is held, and the engine is told to try again later, which leaves the item as it was.
    /// </summary>
    private NodeInfo<string> GateInfo(ChangeRecords target, NodeInfo<string> asked, NodeInfo<string> fresh)
    {
        // An answer about another item than the one asked for is not judged by the item it names: a server answering a
        // read of one item with another, vouched for, from the same folder, passed. (The releases check the same.)
        if (asked.Id is { Length: > 0 } askedId && fresh.Id is { Length: > 0 } answeredId && !string.Equals(askedId, answeredId, StringComparison.Ordinal))
        {
            throw Unrecorded(askedId);
        }

        var id = fresh.Id is { Length: > 0 } ? fresh.Id : asked.Id;
        if (id is not { Length: > 0 } || fresh.IsHeld)
        {
            return fresh;
        }

        var item = IdKey.Of(id);
        if (item == _root)
        {
            // The sync folder's own Drive folder: the engine takes no change to it from here.
            return fresh;
        }

        var parent = asked.ParentId is { Length: > 0 } ? asked.ParentId : fresh.ParentId;
        if (parent is not { Length: > 0 } || !(target.IsInside(IdKey.Of(parent), _root) || target.IsRecordedInside(item, _root)))
        {
            return fresh;
        }

        var seen = Observe(id, parent, fresh.Name, IsFolder(fresh.Attributes), fresh.RevisionId);
        target.Remember(id);
        if (target.Vouches(seen))
        {
            Shown(target, seen);

            return fresh;
        }

        Hold(target, id, seen, fresh.Name, "read of one item");

        throw Unrecorded(id);
    }

    /// <summary>
    /// Whether an answer that an item does not exist (which the engine takes as the item removed, with all inside it) is
    /// held: it is, for an item recorded as inside this sync folder that no DA Drive recorded as removed.
    /// </summary>
    private bool HoldsMissing(ChangeRecords target, FileSystemClientException<string> ex)
    {
        if (ex.ErrorCode != FileSystemErrorCode.ObjectNotFound || ex.ObjectId is not { Length: > 0 } id)
        {
            return false;
        }

        var item = IdKey.Of(id);
        if (item == _root || !target.IsRecordedInside(item, _root))
        {
            return false;
        }

        var gone = ObservedItem.Gone(item, target.IsFolder(item) ?? false);
        if (target.Vouches(gone))
        {
            Shown(target, gone);

            return false;
        }

        Hold(target, id, gone, string.Empty, "answer that it does not exist");

        return true;
    }

    /// <summary>The folder DA Drive keeps its record files in: a folder of that name (or its name before 1.3.0-beta.1) at the top of the Drive.</summary>
    private bool IsRecordsFolder(string? listedFolderId, NodeInfo<string> child) =>
        _driveRootId is not null && listedFolderId == _driveRootId && IsFolder(child.Attributes)
        && DADriveService.IsRecordsFolderName(child.Name);

    /// <summary>
    /// Whether a change in the feed is the folder of record files itself, or something in it, as known by its name at
    /// the top of the Drive: never the engine's business, with change records on here or off.
    /// </summary>
    private bool IsOfRecordsFolder(EventLogEntry<string> entry)
    {
        if (_driveRootId is null)
        {
            return false;
        }

        if (entry.ParentId == _driveRootId && IsFolder(entry.Attributes) && DADriveService.IsRecordsFolderName(entry.Name)
            && entry.Id is { Length: > 0 } id)
        {
            _recordsFolderSeen = id;

            return true;
        }

        if (_recordsFolderSeen is not { } seen)
        {
            return false;
        }

        if (entry.ParentId == seen)
        {
            // A record file written: read, if change records are on here.
            _recordsChanged();
        }

        return entry.Id == seen || entry.ParentId == seen;
    }

    /// <summary>What the engine is told in place of an answer no DA Drive recorded: it leaves its own records as they are and tries again later.</summary>
    private static FileSystemClientException<string> Unrecorded(string? id) =>
        new("The Drive's answer is not what a DA Drive recorded for this item", FileSystemErrorCode.IntegrityFailure, id);

    /// <summary>Whether a change from the feed is to the folder of record files, or a file in it: left out, never held.</summary>
    private static bool IsInRecordsFolder(ChangeRecords target, EventLogEntry<string> entry) =>
        target.RecordsFolderId is { } recordsFolder && entry.Id is { Length: > 0 } id && (id == recordsFolder || entry.ParentId == recordsFolder);

    /// <summary>Whether a change from the feed goes on to the engine; one that does not is held.</summary>
    private bool Passes(ChangeRecords target, EventLogEntry<string> entry)
    {
        if (entry.Id is not { Length: > 0 } id)
        {
            return true;
        }

        if (IsInRecordsFolder(target, entry))
        {
            if (entry.ParentId == target.RecordsFolderId)
            {
                _recordsChanged();
            }

            return false;
        }

        var item = IdKey.Of(id);
        switch (entry.ChangeType)
        {
            case EventLogChangeType.Deleted or EventLogChangeType.DeletedOrMovedFrom:
            {
                var gone = ObservedItem.Gone(item, IsFolder(entry.Attributes));
                if (!target.IsRecordedInside(item, _root))
                {
                    // Recorded as removed already (a removal accepted here, say): the engine is shown what the records
                    // hold, and that is noted. It was not, and an accepted removal stayed on the list to pass on: sent
                    // to every engine for an hour, and held as "removed" if the item came back meanwhile. One no DA
                    // Drive knows of, held here as new, is not held any more once it is gone.
                    if (target.Vouches(gone))
                    {
                        target.Passed(gone, _folderId);
                    }

                    return true;
                }

                if (target.Vouches(gone))
                {
                    target.Passed(gone, _folderId);

                    return true;
                }

                Hold(target, id, gone, entry.Name ?? string.Empty, $"change feed ({entry.ChangeType})");

                return false;
            }

            case EventLogChangeType.Created or EventLogChangeType.CreatedOrMovedTo or EventLogChangeType.Changed
                or EventLogChangeType.ChangedOrMoved or EventLogChangeType.Moved:
            {
                if (entry.ParentId is not { Length: > 0 } parent
                    || !(target.IsInside(IdKey.Of(parent), _root) || target.IsRecordedInside(item, _root)))
                {
                    // Not in this sync folder, by the records: the engine decides what it is to it.
                    target.SeenOutside(item, _folderId);

                    return true;
                }

                var seen = Observe(id, parent, entry.Name ?? string.Empty, IsFolder(entry.Attributes), entry.RevisionId);
                target.Remember(id);
                if (target.Vouches(seen))
                {
                    target.Passed(seen, _folderId);

                    return true;
                }

                Hold(target, id, seen, entry.Name ?? string.Empty, $"change feed ({entry.ChangeType})");

                return false;
            }

            default:
                return true;
        }
    }

    /// <summary>Holds a change, and says so at the detailed level: the item, its name, and where the change was seen.</summary>
    private void Hold(ChangeRecords target, string id, ObservedItem seen, string name, string where)
    {
        _logger?.LogDebug(
            "Change records: held in sync folder {FolderId}, from the {Where}: {Change} of {ItemKind} {Id} \"{Name}\" in {Parent}",
            _folderId, where, seen.Removed ? "the removal" : "a change", seen.IsFolder ? "folder" : "file", id, name, seen.Parent.ToString("x"));
        target.Hold(id, _folderId, seen, name, root: _root);
    }

    private static ObservedItem Observe(string id, string parentId, string name, bool isFolder, string? revisionId) =>
        new(IdKey.Of(id), IdKey.Of(parentId), name, isFolder, isFolder ? UInt128.Zero : IdKey.Of(revisionId), false);

    /// <summary>What is said of a removal that waits for the user's answer on a held change of the item.</summary>
    internal const string HeldChangeRemovalText = "A change of this item on the Drive that no DA Drive recorded is held for you to look at; it is not removed from the Drive until you have answered";

    private sealed class GatedFiles(IRemoteFileSystemClientFactory inner, RecordsGate gate) : IRemoteFileSystemClientFactory
    {
        public IFileSystemClient<string> CreateClient(FileSystemClientParameters parameters) => new GatedClient(inner.CreateClient(parameters), gate);
    }

    private sealed class GatedClient(IFileSystemClient<string> inner, RecordsGate gate) : FileSystemClientDecoratorBase<string>(inner)
    {
        public override IAsyncEnumerable<NodeInfo<string>> EnumerateAsync(NodeInfo<string> info, CancellationToken cancellationToken) =>
            gate.GateListing(info, base.EnumerateAsync(info, cancellationToken), cancellationToken);

        public override async Task<NodeInfo<string>> GetInfoAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            if (gate._records() is not { } target)
            {
                return await base.GetInfoAsync(info, cancellationToken).ConfigureAwait(false);
            }

            NodeInfo<string> fresh;
            try
            {
                fresh = await base.GetInfoAsync(info, cancellationToken).ConfigureAwait(false);
            }
            catch (FileSystemClientException<string> ex) when (gate.HoldsMissing(target, ex))
            {
                throw Unrecorded(ex.ObjectId);
            }

            return gate.GateInfo(target, info, fresh);
        }

        /// <remarks>
        /// An item removed here whose change on the Drive is held for the user's answer (a version, name or place no DA
        /// Drive recorded) went to the Drive's trash with that change, unseen, and its hold was cleared (third review,
        /// R6). The removal now waits until the user has answered; the engine tries again later.
        /// </remarks>
        public override Task DeleteAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            if (gate._records() is { } target && info.Id is { Length: > 0 } id && target.HoldsChangeOf(IdKey.Of(id)))
            {
                throw DADrive.Sync.Safety.Refusal.Of(HeldChangeRemovalText, FileSystemErrorCode.IntegrityFailure, id);
            }

            return base.DeleteAsync(info, cancellationToken);
        }

        public override async Task<ISourceRevision> OpenFileForReadingAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            if (gate._records() is not { } target || info.Id is not { Length: > 0 } id)
            {
                return await base.OpenFileForReadingAsync(info, cancellationToken).ConfigureAwait(false);
            }

            var item = IdKey.Of(id);
            var expected = target.ExpectedContent(item, string.IsNullOrEmpty(info.RevisionId) ? null : IdKey.Of(info.RevisionId));
            if (!expected.Allowed)
            {
                // The engine leaves its records as they are and tries again later; nothing is written.
                throw new FileSystemClientException<string>("No DA Drive recorded this version of the file, or its content did not match", FileSystemErrorCode.IntegrityFailure, id);
            }

            var source = await base.OpenFileForReadingAsync(info, cancellationToken).ConfigureAwait(false);
            var seen = new ObservedItem(item, IdKey.Of(info.ParentId), info.Name, false, IdKey.Of(info.RevisionId), false);

            return new CheckedSource(source, sha256 =>
            {
                if (expected.Sha256 is { } recorded && !recorded.AsSpan().SequenceEqual(sha256))
                {
                    target.ContentDiffers(id, gate._folderId, seen, info.Name);

                    return false;
                }

                if (expected.RecordAfter)
                {
                    target.AcceptedContentArrived(id, seen.Revision, sha256);
                }

                return true;
            });
        }
    }

    /// <summary>
    /// A download whose content is checked, as it is written, against what was recorded for it: one that differs fails at
    /// its end, before the engine gives the file its name, so the engine discards it and nothing of it is kept.
    /// </summary>
    private sealed class CheckedSource(ISourceRevision inner, Func<byte[], bool> arrived) : ISourceRevision
    {
        public long Size => inner.Size;

        public bool CanGetContentStream => inner.CanGetContentStream;

        public CancellationToken AbortionToken => inner.AbortionToken;

        public DateTime CreationTimeUtc => inner.CreationTimeUtc;

        public DateTime LastWriteTimeUtc => inner.LastWriteTimeUtc;

        public Task<FileContentChecksum> GetContentChecksumAsync(CancellationToken cancellationToken) => inner.GetContentChecksumAsync(cancellationToken);

        public Stream GetContentStream() => new CheckingReadStream(inner.GetContentStream(), arrived);

        public Task CheckReadabilityAsync(CancellationToken cancellationToken) => inner.CheckReadabilityAsync(cancellationToken);

        public async Task CopyContentToAsync(Stream destination, CancellationToken cancellationToken)
        {
            var hashing = new HashingStream(destination, writing: true);
            try
            {
                await inner.CopyContentToAsync(Backend.TransferPause.Through(destination, hashing), cancellationToken).ConfigureAwait(false);
                if (!arrived(hashing.Finish()!))
                {
                    throw Differs();
                }
            }
            finally
            {
                // Not the destination: that is the engine's.
                hashing.DisposeHashOnly();
            }
        }

        public bool TryGetFileHasChanged(out bool hasChanged) => inner.TryGetFileHasChanged(out hasChanged);

        public Task<ReadOnlyMemory<byte>?> TryGetThumbnailAsync(int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken) =>
            inner.TryGetThumbnailAsync(numberOfPixelsOnLargestSide, maxNumberOfBytes, cancellationToken);

        public Task<FileMetadata?> GetMetadataAsync() => inner.GetMetadataAsync();

        public Task<IReadOnlySet<Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos.PhotoTag>> GetPhotoTagsAsync(CancellationToken cancellationToken) =>
            inner.GetPhotoTagsAsync(cancellationToken);

        public void Dispose() => inner.Dispose();

        public ValueTask DisposeAsync() => inner.DisposeAsync();

        internal static FileSystemClientException Differs() =>
            new("The content on the Drive is not what a DA Drive recorded for this version", FileSystemErrorCode.IntegrityFailure);

        /// <summary>Gives the content as read, and fails at its end if it differs.</summary>
        private sealed class CheckingReadStream(Stream source, Func<byte[], bool> arrived) : Stream
        {
            private readonly HashingStream _hashing = new(source, writing: false);
            private bool _checked;

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => source.Length;

            public override long Position
            {
                get => source.Position;
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count) => Check(_hashing.Read(buffer, offset, count));

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
                Check(await _hashing.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _hashing.Dispose();
                }

                base.Dispose(disposing);
            }

            private int Check(int read)
            {
                if (read == 0 && !_checked)
                {
                    _checked = true;
                    if (_hashing.Finish() is { } sha256 && !arrived(sha256))
                    {
                        throw Differs();
                    }
                }

                return read;
            }
        }
    }

    private sealed class GatedEvents(IRemoteEventLogClientFactory inner, RecordsGate gate) : IRemoteEventLogClientFactory
    {
        public IEventLogClient<string> CreateClientForShare(string shareId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) =>
            new GatedEventLog(inner.CreateClientForShare(shareId, anchorIdRepository, pollInterval), gate);

        public IEventLogClient<string> CreateClientForVolume(string volumeId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) =>
            new GatedEventLog(inner.CreateClientForVolume(volumeId, anchorIdRepository, pollInterval), gate);
    }

    private sealed class GatedEventLog : IEventLogClient<string>, IDisposable
    {
        private readonly IEventLogClient<string> _inner;
        private readonly RecordsGate _gate;

        public GatedEventLog(IEventLogClient<string> inner, RecordsGate gate)
        {
            _inner = inner;
            _gate = gate;
            _inner.LogEntriesReceived += OnEntries;
        }

        public event EventHandler<EventLogEntriesReceivedEventArgs<string>>? LogEntriesReceived;

        public void Enable() => _inner.Enable();

        public void Disable() => _inner.Disable();

        public Task GetEventsAsync() => _inner.GetEventsAsync();

        public void Dispose()
        {
            _inner.LogEntriesReceived -= OnEntries;
            (_inner as IDisposable)?.Dispose();
        }

        private void OnEntries(object? sender, EventLogEntriesReceivedEventArgs<string> args)
        {
            var target = _gate._records();
            // The records' own check comes first: it is what notices another computer writing its record files.
            var held = 0;
            var kept = args.Entries.Where(entry =>
            {
                if (target is not null && !_gate.Passes(target, entry))
                {
                    // A record file written is left out, not held: nothing to save for it. Counted, every write of any
                    // computer's record files ran a save (up to ten seconds) in each engine's acknowledgement.
                    held += IsInRecordsFolder(target, entry) ? 0 : 1;

                    return false;
                }

                return !_gate.IsOfRecordsFolder(entry);
            }).ToList();
            var heldSomething = held > 0;
            if (heldSomething)
            {
                _gate._logger?.LogInformation(
                    "Change records: {Held} of {Count} changes from the Drive's change feed held in sync folder {FolderId}; {Passed} passed on",
                    held, args.Entries.Count, _gate._folderId, kept.Count);
            }
            // The engine's acknowledgement reaches the source, so the feed's position moves on past what was held: only
            // once the hold is saved. If it cannot be saved, the batch is not acknowledged, and comes again at the next
            // start. Nor is any batch after it, until a save goes through (tried again at each): Proton's client keeps
            // its own place in memory, and each acknowledgement stores the place of its batch, so the next batch's
            // stored a place past the hold that was not saved, and a stop then lost it.
            LogEntriesReceived?.Invoke(this, new EventLogEntriesReceivedEventArgs<string>(kept.Count == args.Entries.Count ? args.Entries : kept, () =>
            {
                // (A batch that only lost entries of the records' own folder, or record files, has nothing to save.)
                if ((heldSomething || _unsaved) && _gate._saveHolds?.Invoke() == false)
                {
                    _unsaved = true;

                    return;
                }

                _unsaved = false;
                args.ConsiderEventsProcessed();
            })
            {
                VolumeId = args.VolumeId,
                Scope = args.Scope,
            });
        }

        /// <summary>A hold from this feed could not be saved: no batch of it is acknowledged until one is.</summary>
        private volatile bool _unsaved;
    }
}
