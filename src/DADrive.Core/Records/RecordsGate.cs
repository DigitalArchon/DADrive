// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.CompilerServices;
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
internal sealed class RecordsGate(Func<ChangeRecords?> records, int folderId, string syncRootId, Action recordsChanged)
{
    private readonly Func<ChangeRecords?> _records = records;
    private readonly int _folderId = folderId;
    private readonly Action _recordsChanged = recordsChanged;
    private readonly UInt128 _root = IdKey.Of(syncRootId);

    public IRemoteFileSystemClientFactory Wrap(IRemoteFileSystemClientFactory inner) => new GatedFiles(inner, this);

    public IRemoteEventLogClientFactory Wrap(IRemoteEventLogClientFactory inner) => new GatedEvents(inner, this);

    private static bool IsFolder(FileAttributes attributes) => attributes.HasFlag(FileAttributes.Directory);

    private static NodeInfo<string> Placeholder(bool isFolder, string id, string parentId) =>
        (isFolder ? NodeInfo<string>.Directory() : NodeInfo<string>.File()).WithId(id).WithParentId(parentId).AsHeld();

    /// <summary>A folder's listing, with what no DA Drive recorded held, and what was recorded here but is missing held too.</summary>
    private async IAsyncEnumerable<NodeInfo<string>> GateListing(NodeInfo<string> folder, IAsyncEnumerable<NodeInfo<string>> listing, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var target = _records();
        if (target is null || folder.Id is not { Length: > 0 } folderDriveId)
        {
            await foreach (var child in listing.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                yield return child;
            }

            yield break;
        }

        var listed = new HashSet<UInt128>();
        await foreach (var child in listing.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (child.Id is not { Length: > 0 } id)
            {
                yield return child;
                continue;
            }

            // The record files are DA Drive's own business, never a sync folder's (a sync folder may be the Drive's top).
            if (id == target.RecordsFolderId)
            {
                continue;
            }

            listed.Add(IdKey.Of(id));
            if (child.IsHeld)
            {
                yield return child;
                continue;
            }

            var seen = Observe(id, child.ParentId ?? folderDriveId, child.Name, IsFolder(child.Attributes), child.RevisionId);
            target.Remember(id);
            if (target.Vouches(seen))
            {
                target.Passed(seen);
                yield return child;
            }
            else
            {
                target.Hold(id, _folderId, seen, child.Name);
                yield return Placeholder(seen.IsFolder, id, folderDriveId);
            }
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

            target.Hold(id, _folderId, gone, name);
            yield return Placeholder(isFolder, id, folderDriveId);
        }
    }

    /// <summary>Whether a change from the feed goes on to the engine; one that does not is held.</summary>
    private bool Passes(ChangeRecords target, EventLogEntry<string> entry)
    {
        if (entry.Id is not { Length: > 0 } id)
        {
            return true;
        }

        if (target.RecordsFolderId is { } recordsFolder && (id == recordsFolder || entry.ParentId == recordsFolder))
        {
            if (entry.ParentId == recordsFolder)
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
                if (!target.IsRecordedInside(item, _root))
                {
                    return true;
                }

                var gone = ObservedItem.Gone(item, IsFolder(entry.Attributes));
                if (target.Vouches(gone))
                {
                    target.Passed(gone);

                    return true;
                }

                target.Hold(id, _folderId, gone, entry.Name ?? string.Empty);

                return false;
            }

            case EventLogChangeType.Created or EventLogChangeType.CreatedOrMovedTo or EventLogChangeType.Changed
                or EventLogChangeType.ChangedOrMoved or EventLogChangeType.Moved:
            {
                if (entry.ParentId is not { Length: > 0 } parent
                    || !(target.IsInside(IdKey.Of(parent), _root) || target.IsRecordedInside(item, _root)))
                {
                    // Not in this sync folder, by the records: the engine decides what it is to it.
                    return true;
                }

                var seen = Observe(id, parent, entry.Name ?? string.Empty, IsFolder(entry.Attributes), entry.RevisionId);
                target.Remember(id);
                if (target.Vouches(seen))
                {
                    target.Passed(seen);

                    return true;
                }

                target.Hold(id, _folderId, seen, entry.Name ?? string.Empty);

                return false;
            }

            default:
                return true;
        }
    }

    private static ObservedItem Observe(string id, string parentId, string name, bool isFolder, string? revisionId) =>
        new(IdKey.Of(id), IdKey.Of(parentId), name, isFolder, isFolder ? UInt128.Zero : IdKey.Of(revisionId), false);

    private sealed class GatedFiles(IRemoteFileSystemClientFactory inner, RecordsGate gate) : IRemoteFileSystemClientFactory
    {
        public IFileSystemClient<string> CreateClient(FileSystemClientParameters parameters) => new GatedClient(inner.CreateClient(parameters), gate);
    }

    private sealed class GatedClient(IFileSystemClient<string> inner, RecordsGate gate) : FileSystemClientDecoratorBase<string>(inner)
    {
        public override IAsyncEnumerable<NodeInfo<string>> EnumerateAsync(NodeInfo<string> info, CancellationToken cancellationToken) =>
            gate.GateListing(info, base.EnumerateAsync(info, cancellationToken), cancellationToken);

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
                    target.AcceptedContentArrived(id, sha256);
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
                await inner.CopyContentToAsync(hashing, cancellationToken).ConfigureAwait(false);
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
            if (_gate._records() is not { } target)
            {
                LogEntriesReceived?.Invoke(this, args);

                return;
            }

            var kept = args.Entries.Where(entry => _gate.Passes(target, entry)).ToList();
            if (kept.Count == args.Entries.Count)
            {
                LogEntriesReceived?.Invoke(this, args);

                return;
            }

            // The engine's acknowledgement still reaches the source, so the feed's position moves on past what was held.
            LogEntriesReceived?.Invoke(this, new EventLogEntriesReceivedEventArgs<string>(kept, args.ConsiderEventsProcessed)
            {
                VolumeId = args.VolumeId,
                Scope = args.Scope,
            });
        }
    }
}
