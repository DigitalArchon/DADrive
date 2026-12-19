// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;
using Proton.Drive.Shared.Extensions;
using Proton.Drive.Shared.IO;
using Proton.Drive.Shared.Repository;

namespace DADrive.Sync.TestDrive;

/// <summary>What the engine uses in place of Proton's remote client: the same interface, served by a <see cref="FakeDrive"/>.</summary>
public sealed class FakeRemoteFileSystemClient : IFileSystemClient<string>
{
    private readonly FakeDrive _drive;

    public FakeRemoteFileSystemClient(FakeDrive drive)
    {
        _drive = drive;
    }

    public void Connect(string syncRootPath, IFileHydrationDemandHandler<string> fileHydrationDemandHandler)
    {
    }

    public Task DisconnectAsync() => Task.CompletedTask;

    public Task<NodeInfo<string>> GetInfoAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        return Task.FromResult(_drive.GetInfo(RequireId(info.Id)));
    }

    public async IAsyncEnumerable<NodeInfo<string>> EnumerateAsync(NodeInfo<string> info, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var child in _drive.List(RequireId(info.Id)))
        {
            cancellationToken.ThrowIfCancellationRequested();

            yield return child;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    public Task<NodeInfo<string>> CreateDirectoryAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        RequireId(info.ParentId);

        return Task.FromResult(_drive.EngineCreateFolder(info));
    }

    public Task<IDestinationRevision<string>> CreateFileAsync(
        NodeInfo<string> info,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Progress>? progressCallback,
        CancellationToken cancellationToken)
    {
        RequireId(info.ParentId);

        return Task.FromResult<IDestinationRevision<string>>(new Upload(_drive, info, isNewFile: true));
    }

    public Task<IDestinationRevision<string>> CreateRevisionAsync(
        NodeInfo<string> info,
        long size,
        DateTime lastWriteTime,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Progress>? progressCallback,
        CancellationToken cancellationToken)
    {
        RequireId(info.Id);

        if (string.IsNullOrEmpty(info.RevisionId))
        {
            throw new FileSystemClientException<string>("File active revision is unknown", FileSystemErrorCode.MetadataMismatch, info.Id);
        }

        _drive.EngineCheckBeforeUpload(info);

        return Task.FromResult<IDestinationRevision<string>>(
            new Upload(_drive, info.Copy().WithSize(size).WithLastWriteTimeUtc(lastWriteTime), isNewFile: false));
    }

    public Task<ISourceRevision> OpenFileForReadingAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        RequireId(info.Id);
        var (content, lastWriteTimeUtc) = _drive.EngineRead(info);

        return Task.FromResult<ISourceRevision>(new Download(content, lastWriteTimeUtc, _drive.DownloadGate, info.Name));
    }

    public Task MoveAsync(NodeInfo<string> info, NodeInfo<string> destinationInfo, CancellationToken cancellationToken)
    {
        RequireId(info.Id);
        _drive.EngineMove(info, destinationInfo);

        return Task.CompletedTask;
    }

    public Task MoveAsync(IReadOnlyList<NodeInfo<string>> sourceNodes, NodeInfo<string> destinationInfo, CancellationToken cancellationToken)
    {
        throw new NotSupportedException();
    }

    public Task DeleteAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        RequireId(info.Id);
        _drive.EngineTrash(info);

        return Task.CompletedTask;
    }

    public Task DeletePermanentlyAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        // Proton's client does not offer this either.
        throw new NotSupportedException();
    }

    public Task DeleteRevisionAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        throw new NotSupportedException();
    }

    public void SetInSyncState(NodeInfo<string> info)
    {
    }

    public Task HydrateFileAsync(NodeInfo<string> info, CancellationToken cancellationToken) => Task.CompletedTask;

    private static string RequireId(string? id)
    {
        if (string.IsNullOrEmpty(id))
        {
            throw new FileSystemClientException<string>("Node Id value is not specified", FileSystemErrorCode.PathBasedAccessNotSupported, objectId: null);
        }

        return id;
    }

    /// <summary>A file being uploaded. As with Proton's client, it takes a stream to read from and exists remotely once the content is in.</summary>
    private sealed class Upload : IDestinationRevision<string>
    {
        private readonly FakeDrive _drive;
        private readonly bool _isNewFile;

        public Upload(FakeDrive drive, NodeInfo<string> info, bool isNewFile)
        {
            _drive = drive;
            _isNewFile = isNewFile;
            FileInfo = info;
        }

        public NodeInfo<string> FileInfo { get; private set; }

        public NodeInfo<string> BackupInfo { get; set; } = NodeInfo<string>.Empty();

        public bool ImmediateHydrationRequired => true;

        public bool ChecksumVerificationEnabled => true;

        public bool CanGetContentStream => false;

        public Stream GetContentStream() => throw new NotSupportedException();

        public async Task WriteContentAsync(Stream source, FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            await source.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            var content = buffer.ToArray();

            if (expectedChecksum.Sha1 is { } expected && !expected.Span.SequenceEqual(SHA1.HashData(content)))
            {
                throw new FileSystemClientException<string>("Uploaded content does not match its checksum", FileSystemErrorCode.IntegrityFailure, FileInfo.Id);
            }

            if (_isNewFile)
            {
                var (id, revisionId) = _drive.EngineCreateFile(FileInfo, content);
                FileInfo = FileInfo.Copy().WithId(id).WithRevisionId(revisionId);
            }
            else
            {
                var revisionId = _drive.EngineCreateRevision(FileInfo, content, FileInfo.LastWriteTimeUtc);
                FileInfo = FileInfo.Copy().WithRevisionId(revisionId);
            }
        }

        public Task<NodeInfo<string>> FinishAsync(FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
        {
            return Task.FromResult(FileInfo);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>A remote file being downloaded. As with Proton's client, it has no stream to read; it writes itself into the one it is given.</summary>
    private sealed class Download : ISourceRevision
    {
        private readonly byte[] _content;
        private readonly Func<string, Task>? _gate;
        private readonly string _name;

        public Download(byte[] content, DateTime lastWriteTimeUtc, Func<string, Task>? gate = null, string name = "")
        {
            _content = content;
            LastWriteTimeUtc = lastWriteTimeUtc;
            _gate = gate;
            _name = name;
        }

        public long Size => _content.Length;

        public bool CanGetContentStream => false;

        public CancellationToken AbortionToken => CancellationToken.None;

        public DateTime CreationTimeUtc => LastWriteTimeUtc;

        public DateTime LastWriteTimeUtc { get; }

        public Task<FileContentChecksum> GetContentChecksumAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult(new FileContentChecksum { Sha1 = SHA1.HashData(_content), Sha1Verified = true });
        }

        public Stream GetContentStream() => throw new NotSupportedException();

        public Task CheckReadabilityAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task CopyContentToAsync(Stream destination, CancellationToken cancellationToken)
        {
            if (_gate is not null)
            {
                await _gate(_name).ConfigureAwait(false);
            }

            await destination.WriteAsync(_content, cancellationToken).ConfigureAwait(false);
        }

        public bool TryGetFileHasChanged(out bool hasChanged)
        {
            hasChanged = false;

            return false;
        }

        public Task<ReadOnlyMemory<byte>?> TryGetThumbnailAsync(int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken)
        {
            return Task.FromResult<ReadOnlyMemory<byte>?>(null);
        }

        public Task<FileMetadata?> GetMetadataAsync() => Task.FromResult<FileMetadata?>(null);

        public Task<IReadOnlySet<PhotoTag>> GetPhotoTagsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>
/// Hands the engine the Drive's change events. Like Proton's client it looks for new events on a timer
/// of its own (theirs polls the server), and also whenever the engine asks.
/// </summary>
public sealed class FakeRemoteEventLogClient : IEventLogClient<string>, IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(300);

    private readonly FakeDrive.EventReader _events;
    private readonly Lock _deliveryLock = new();
    private Timer? _timer;

    public FakeRemoteEventLogClient(FakeDrive drive)
    {
        _events = drive.OpenEvents();
    }

    public event EventHandler<EventLogEntriesReceivedEventArgs<string>>? LogEntriesReceived;

    public void Enable()
    {
        _timer ??= new Timer(_ => Deliver(), state: null, PollInterval, PollInterval);
    }

    public void Disable()
    {
        Dispose();
    }

    public Task GetEventsAsync()
    {
        if (_timer is not null)
        {
            // Asked by the engine: answered even with nothing, as Proton's client answers every look that worked.
            Deliver(evenIfNothing: true);
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _timer, null)?.Dispose();
    }

    private void Deliver(bool evenIfNothing = false)
    {
        // One delivery at a time, so events reach the engine in the order they happened.
        lock (_deliveryLock)
        {
            var events = _events.Take();
            if (events.Count > 0 || evenIfNothing)
            {
                LogEntriesReceived?.Invoke(this, new EventLogEntriesReceivedEventArgs<string>(events));
            }
        }
    }
}

public sealed class FakeRemoteFactories : IRemoteFileSystemClientFactory, IRemoteEventLogClientFactory
{
    private readonly FakeDrive _drive;

    public FakeRemoteFactories(FakeDrive drive)
    {
        _drive = drive;
    }

    public IFileSystemClient<string> CreateClient(FileSystemClientParameters parameters) => new FakeRemoteFileSystemClient(_drive);

    public IEventLogClient<string> CreateClientForShare(string shareId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) => new FakeRemoteEventLogClient(_drive);

    public IEventLogClient<string> CreateClientForVolume(string volumeId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) => new FakeRemoteEventLogClient(_drive);
}
