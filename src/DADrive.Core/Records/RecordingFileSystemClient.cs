// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Extensions;
using Proton.Drive.Shared.IO;

namespace DADrive.Core.Records;

/// <summary>Gives clients that record what they change (see <see cref="RecordingFileSystemClient"/>).</summary>
internal sealed class RecordingFileSystemClientFactory(IRemoteFileSystemClientFactory inner, Func<ChangeRecords?> records, LateAnswers? late) : IRemoteFileSystemClientFactory
{
    public IFileSystemClient<string> CreateClient(FileSystemClientParameters parameters) => new RecordingFileSystemClient(inner.CreateClient(parameters), records, late);
}

/// <summary>
/// Sits on every Drive client DA Drive uses to change the Drive (each sync engine's and the Drive page's) and records
/// each change once the Drive has taken it: a folder or file made, a new version (with the SHA-256 of the content that
/// was uploaded, as it was read), a rename or move, a removal. Nothing it does can make an operation fail.
/// </summary>
/// <param name="records">The records to write to, or null while change records are off (looked up at each change).</param>
/// <param name="late">For a change stopped before the Drive's answer to it was back; null where that is not looked into (tests).</param>
internal sealed class RecordingFileSystemClient(IFileSystemClient<string> inner, Func<ChangeRecords?> records, LateAnswers? late, IFileSystemClient<string>? ciphertext = null) : FileSystemClientDecoratorBase<string>(inner), Encrypted.IEncryptedPlaces, Backend.ProtonAccount.IRestoredItems
{
    /// <summary>Put back from the Drive's trash by this computer (the Drive page): recorded as it is now, so that no computer holds it as a change nobody made.</summary>
    public async ValueTask RestoredAsync(NodeInfo<string> now, CancellationToken cancellationToken)
    {
        if (ciphertext is not null && await FolderOfAsync(now, cancellationToken).ConfigureAwait(false) is { PrivateRecords: true } folder)
        {
            now = Encrypted.EncryptedFileSystemClient.ToDrive(now, folder);
        }

        if (records() is { } target && now.Id is { Length: > 0 } id && now.ParentId is { Length: > 0 } parent && !string.IsNullOrEmpty(now.Name))
        {
            var isFolder = now.Attributes.HasFlag(FileAttributes.Directory);
            target.RecordRestored(id, parent, now.Name, isFolder, isFolder || string.IsNullOrEmpty(now.RevisionId) ? null : now.RevisionId);
        }
    }

    /// <summary>
    /// A folder found where this computer asked for one of its name, the answer to that not heard. Recorded only where no
    /// DA Drive knows of it: one they do is another, there or removed before, and that it is here (back from the trash,
    /// say) is a change to be held as any other. The server chooses what is found, and could offer such a one.
    /// </summary>
    public async ValueTask MadeHereAsync(NodeInfo<string> now, CancellationToken cancellationToken)
    {
        if (records() is { } target && now.Id is { Length: > 0 } id && !target.Knows(IdKey.Of(id)))
        {
            await RestoredAsync(now, cancellationToken).ConfigureAwait(false);
        }
    }

    private readonly Encrypted.IEncryptedPlaces? _places = inner as Encrypted.IEncryptedPlaces;

    /// <summary>Passed down to the layer that knows the encrypted folders; without one, nothing is in an encrypted folder.</summary>
    public ValueTask<Encrypted.EncryptedFolder?> FolderOfAsync(NodeInfo<string> info, CancellationToken cancellationToken) =>
        _places is null ? default : _places.FolderOfAsync(info, cancellationToken);

    private async ValueTask<bool> RecordBelowEncryptionAsync(NodeInfo<string> info, CancellationToken cancellationToken) =>
        ciphertext is not null && await FolderOfAsync(info, cancellationToken).ConfigureAwait(false) is { PrivateRecords: true };

    public override async Task<NodeInfo<string>> CreateDirectoryAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        if (await RecordBelowEncryptionAsync(info, cancellationToken).ConfigureAwait(false))
        {
            return await ciphertext!.CreateDirectoryAsync(info, cancellationToken).ConfigureAwait(false);
        }

        var made = await HearOutAsync(token => base.CreateDirectoryAsync(info, token), cancellationToken).ConfigureAwait(false);
        if (records() is { } target && made.Id is { Length: > 0 } id && (made.ParentId ?? info.ParentId) is { Length: > 0 } parent)
        {
            target.RecordPresent(id, parent, NameOf(made, info), isFolder: true, null, null);
        }

        return made;
    }

    public override async Task<IDestinationRevision<string>> CreateFileAsync(
        NodeInfo<string> info,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Progress>? progressCallback,
        CancellationToken cancellationToken)
    {
        if (await RecordBelowEncryptionAsync(info, cancellationToken).ConfigureAwait(false))
        {
            return await ciphertext!.CreateFileAsync(info, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken).ConfigureAwait(false);
        }

        var revision = await base.CreateFileAsync(info, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken).ConfigureAwait(false);

        return new RecordingRevision(revision, Finished, (id, revisionId, sha256) => NotHeard(id, revisionId, before: 0, () => Finished(info.Copy().WithId(id).WithRevisionId(revisionId), sha256)));

        void Finished(NodeInfo<string> done, byte[]? sha256)
        {
            if (records() is { } target && done.Id is { Length: > 0 } id && (done.ParentId ?? info.ParentId) is { Length: > 0 } parent && done.RevisionId is { Length: > 0 } revisionId)
            {
                target.RecordPresent(id, parent, NameOf(done, info), isFolder: false, revisionId, sha256);
            }
        }
    }

    public override async Task<IDestinationRevision<string>> CreateRevisionAsync(
        NodeInfo<string> info,
        long size,
        DateTime lastWriteTime,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Progress>? progressCallback,
        CancellationToken cancellationToken)
    {
        if (await RecordBelowEncryptionAsync(info, cancellationToken).ConfigureAwait(false))
        {
            return await ciphertext!.CreateRevisionAsync(info, size, lastWriteTime, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken).ConfigureAwait(false);
        }

        var before = info.Id is { Length: > 0 } known ? records()?.VersionOf(known) ?? 0 : 0;
        var revision = await base.CreateRevisionAsync(info, size, lastWriteTime, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken)
            .ConfigureAwait(false);

        return new RecordingRevision(revision, Finished, (id, revisionId, sha256) => NotHeard(id, revisionId, before, () => Finished(info.Copy().WithId(id).WithRevisionId(revisionId), sha256)));

        void Finished(NodeInfo<string> done, byte[]? sha256)
        {
            if (records() is { } target && (done.Id ?? info.Id) is { Length: > 0 } id && done.RevisionId is { Length: > 0 } revisionId)
            {
                var name = string.IsNullOrEmpty(done.Name) ? info.Name : done.Name;
                target.RecordRevision(id, done.ParentId ?? info.ParentId, string.IsNullOrEmpty(name) ? null : name, revisionId, sha256);
            }
        }
    }

    /// <summary>
    /// An upload whose last request was sent and whose answer did not get here: whether the Drive has the version is
    /// asked, and it is recorded as it would have been. Not once anything was recorded of the file since: that is newer.
    /// </summary>
    /// <param name="before">The version of the file's record as the upload began (0: none).</param>
    private void NotHeard(string id, string revisionId, long before, Action record)
    {
        if (late is not null && records() is { } target)
        {
            late.Ask(id, revisionId, () => ReferenceEquals(records(), target) && target.VersionOf(id) == before, record);
        }
    }

    /// <summary>A short request that is to be recorded: its answer is waited for a moment longer than a stop would.</summary>
    private Task<T> HearOutAsync<T>(Func<CancellationToken, Task<T>> request, CancellationToken cancellationToken) =>
        late is null || records() is null ? request(cancellationToken) : late.HearOutAsync(request, cancellationToken);

    private Task HearOutAsync(Func<CancellationToken, Task> request, CancellationToken cancellationToken) =>
        HearOutAsync(
            async token =>
            {
                await request(token).ConfigureAwait(false);

                return true;
            },
            cancellationToken);

    public override async Task MoveAsync(NodeInfo<string> info, NodeInfo<string> destinationInfo, CancellationToken cancellationToken)
    {
        if (await RecordBelowEncryptionAsync(info, cancellationToken).ConfigureAwait(false))
        {
            await ciphertext!.MoveAsync(info, destinationInfo, cancellationToken).ConfigureAwait(false);
            return;
        }

        await HearOutAsync(token => base.MoveAsync(info, destinationInfo, token), cancellationToken).ConfigureAwait(false);
        RecordMove(info, destinationInfo);
    }

    public override async Task MoveAsync(IReadOnlyList<NodeInfo<string>> sourceNodes, NodeInfo<string> destinationInfo, CancellationToken cancellationToken)
    {
        if (sourceNodes.Count > 0 && await RecordBelowEncryptionAsync(sourceNodes[0], cancellationToken).ConfigureAwait(false))
        {
            await ciphertext!.MoveAsync(sourceNodes, destinationInfo, cancellationToken).ConfigureAwait(false);
            return;
        }

        await HearOutAsync(token => base.MoveAsync(sourceNodes, destinationInfo, token), cancellationToken).ConfigureAwait(false);
        foreach (var source in sourceNodes)
        {
            RecordMove(source, NodeInfo<string>.Empty().WithParentId(destinationInfo.Id ?? destinationInfo.ParentId).WithName(source.Name));
        }
    }

    public override async Task DeleteAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        await HearOutAsync(token => base.DeleteAsync(info, token), cancellationToken).ConfigureAwait(false);
        RecordRemoved(info);
    }

    public override async Task DeletePermanentlyAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        await HearOutAsync(token => base.DeletePermanentlyAsync(info, token), cancellationToken).ConfigureAwait(false);
        RecordRemoved(info);
    }

    private static string NameOf(NodeInfo<string> done, NodeInfo<string> asked) => string.IsNullOrEmpty(done.Name) ? asked.Name : done.Name;

    private void RecordMove(NodeInfo<string> info, NodeInfo<string> destination)
    {
        var parent = destination.ParentId ?? info.ParentId;
        var name = string.IsNullOrEmpty(destination.Name) ? info.Name : destination.Name;
        if (records() is { } target && info.Id is { Length: > 0 } id && parent is { Length: > 0 } && !string.IsNullOrEmpty(name))
        {
            var isFolder = info.Attributes == default ? (bool?)null : info.Attributes.HasFlag(FileAttributes.Directory);
            target.RecordMoved(id, parent, name, isFolder, string.IsNullOrEmpty(info.RevisionId) ? null : info.RevisionId);
        }
    }

    private void RecordRemoved(NodeInfo<string> info)
    {
        if (records() is { } target && info.Id is { Length: > 0 } id)
        {
            target.RecordRemoved(id);
        }
    }

    /// <summary>An upload: the SHA-256 of what it read is taken as it reads, and recorded once the Drive has the version.</summary>
    /// <param name="finished">Told of the version the Drive has now.</param>
    /// <param name="notHeard">Told of the file and version that the Drive may have, where the upload ended before its answer was here.</param>
    private sealed class RecordingRevision(IDestinationRevision<string> inner, Action<NodeInfo<string>, byte[]?> finished, Action<string, string, byte[]?> notHeard) : IDestinationRevision<string>
    {
        private HashingStream? _hashing;
        private LastRequest? _last;
        private bool _told;

        public NodeInfo<string> FileInfo => inner.FileInfo;

        public NodeInfo<string> BackupInfo
        {
            get => inner.BackupInfo;
            set => inner.BackupInfo = value;
        }

        public bool ImmediateHydrationRequired => inner.ImmediateHydrationRequired;

        public bool ChecksumVerificationEnabled => inner.ChecksumVerificationEnabled;

        public bool CanGetContentStream => inner.CanGetContentStream;

        public Stream GetContentStream()
        {
            _hashing = new HashingStream(inner.GetContentStream(), writing: true);

            return _hashing;
        }

        public async Task WriteContentAsync(Stream source, FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
        {
            var hashing = _hashing = new HashingStream(source, writing: false);
            _last = LastRequest.Follow();
            try
            {
                await inner.WriteContentAsync(Backend.TransferPause.Through(source, hashing), expectedChecksum, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                TellIfNotHeard();
                throw;
            }
        }

        public async Task<NodeInfo<string>> FinishAsync(FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
        {
            var done = await inner.FinishAsync(expectedChecksum, cancellationToken).ConfigureAwait(false);
            _told = true;
            finished(done, _hashing?.Finish());

            return done;
        }

        public ValueTask DisposeAsync()
        {
            // Given up between Proton's answer to its last request and its end here (stopped, or its file saved again, at
            // just that moment).
            TellIfNotHeard();
            _hashing?.DisposeHashOnly();

            return inner.DisposeAsync();
        }

        private void TellIfNotHeard()
        {
            if (!_told && _last?.PerhapsTaken is { } sent)
            {
                _told = true;
                notHeard(sent.Id, sent.RevisionId, _hashing?.Finish());
            }
        }
    }
}

/// <summary>
/// Passes a stream through, taking the SHA-256 of what is read from it (or written to it). A reader may seek back and
/// read again (Proton's uploader checks each block it encrypted): each byte is hashed once, in order. The hash is given
/// only if the whole content went through in order: a read that ended early, or skipped ahead, gives none.
/// </summary>
internal sealed class HashingStream(Stream inner, bool writing) : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private long _position;
    private long _hashedUpTo;
    private bool _skipped;
    private bool _reachedEnd;
    private byte[]? _result;

    public override bool CanRead => !writing && inner.CanRead;

    public override bool CanSeek => !writing && inner.CanSeek;

    public override bool CanWrite => writing && inner.CanWrite;

    public override long Length => inner.Length;

    public override long Position
    {
        get => inner.Position;
        set
        {
            if (writing)
            {
                throw new NotSupportedException();
            }

            inner.Position = value;
            _position = value;
        }
    }

    /// <summary>The SHA-256 of all that went through, or null if it was not all of it, in order.</summary>
    public byte[]? Finish()
    {
        if (_result is null && !_skipped && (writing || _reachedEnd))
        {
            _result = _hash.GetHashAndReset();
        }

        return _result;
    }

    public void DisposeHashOnly() => _hash.Dispose();

    public override void Flush() => inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var read = inner.Read(buffer);
        Took(buffer[..read]);

        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Took(buffer.Span[..read]);

        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        inner.Write(buffer);
        _hash.AppendData(buffer);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        _hash.AppendData(buffer.Span);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override long Seek(long offset, SeekOrigin origin)
    {
        if (writing)
        {
            throw new NotSupportedException();
        }

        _position = inner.Seek(offset, origin);

        return _position;
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    private void Took(ReadOnlySpan<byte> data)
    {
        var start = _position;
        _position += data.Length;
        if (data.Length == 0)
        {
            _reachedEnd |= start == _hashedUpTo;

            return;
        }

        if (start > _hashedUpTo)
        {
            // Skipped ahead: what was skipped was never seen here.
            _skipped = true;

            return;
        }

        if (_position > _hashedUpTo)
        {
            _hash.AppendData(data[(int)(_hashedUpTo - start)..]);
            _hashedUpTo = _position;
        }

        // A reader that knows the length may stop at it without asking for more.
        if (inner.CanSeek && _hashedUpTo >= inner.Length)
        {
            _reachedEnd = true;
        }
    }
}
