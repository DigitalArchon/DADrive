// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;
using Proton.Drive.Shared.IO;

namespace DADrive.Sync.Safety;

/// <summary>
/// Wraps the factory of local clients so that every removal from a local sync folder, and every file replaced by a
/// download, goes through the <see cref="RemovalGate"/> first, and a file held back from uploading (found damaged on
/// disk) is not read for an upload. For an archive, nothing in the local folder is changed at all (see
/// <c>readOnly</c>). Everything else passes straight through.
/// </summary>
public sealed class GuardedLocalFileSystemClientFactory : ILocalFileSystemClientFactory
{
    private readonly ILocalFileSystemClientFactory _inner;
    private readonly RemovalGate _gate;
    private readonly Func<string, int, CancellationToken, int> _countContents;
    private readonly Func<long, string, string?>? _uploadRefusal;
    private readonly int _folderId;
    private readonly string? _readOnly;

    /// <summary>
    /// Why an archive's folder is not changed, said where the engine asks to change it. The engine takes the refusal as
    /// one to try again later, and the folder is not up to date meanwhile: the archive's run does not end as done.
    /// </summary>
    public const string ArchiveReadOnly =
        "This is an archive: DA Drive never changes the folder on this computer, so a change made to the archive's copy on the Drive meanwhile (in Proton's web app, or on another device) is not brought here.";

    /// <param name="folderId">The sync folder whose engine these clients serve.</param>
    /// <param name="countContents">Counts the files and folders inside the local folder at a path, stopping at the number given.</param>
    /// <param name="uploadRefusal">Why a file (by ID and path) must not be uploaded now, or null if it may be.</param>
    /// <param name="readOnly">
    /// For an archive, why nothing in the local folder may be changed: every change the engine asks for (a folder or a
    /// file made, a file written, moved or removed) is refused with these words. Null for a sync folder.
    /// </param>
    public GuardedLocalFileSystemClientFactory(
        ILocalFileSystemClientFactory inner,
        RemovalGate gate,
        int folderId,
        Func<string, int, CancellationToken, int> countContents,
        Func<long, string, string?>? uploadRefusal = null,
        string? readOnly = null)
    {
        _inner = inner;
        _gate = gate;
        _folderId = folderId;
        _countContents = countContents;
        _uploadRefusal = uploadRefusal;
        _readOnly = readOnly;
    }

    public IFileSystemClient<long> CreateClassicClient() => Wrap(_inner.CreateClassicClient());

    /// <summary>A folder with files on demand is guarded as any other: removals held, damaged files not read for an upload.</summary>
    public IFileSystemClient<long> CreateOnDemandHydrationClient() => Wrap(_inner.CreateOnDemandHydrationClient());

    private IFileSystemClient<long> Wrap(IFileSystemClient<long> client)
    {
        IFileSystemClient<long> guarded = new GuardedClient(client, _gate, _folderId, _countContents, _uploadRefusal);

        return _readOnly is { } why ? new ReadOnlyClient(guarded, why) : guarded;
    }

    public IPhotoFileSystemClient<long> CreatePhotoClient() => _inner.CreatePhotoClient();

    /// <summary>
    /// An archive's folder: read, never changed. What the engine would change here is refused before it reaches the
    /// disk; reading (listing, uploading) passes through.
    /// </summary>
    private sealed class ReadOnlyClient(IFileSystemClient<long> inner, string why) : FileSystemClientDecoratorBase<long>(inner)
    {
        public override Task<NodeInfo<long>> CreateDirectoryAsync(NodeInfo<long> info, CancellationToken cancellationToken) =>
            Task.FromException<NodeInfo<long>>(Refused(info));

        public override Task<IDestinationRevision<long>> CreateFileAsync(
            NodeInfo<long> info,
            string? tempFileName,
            IThumbnailProvider thumbnailProvider,
            IFileMetadataProvider fileMetadataProvider,
            Action<Progress>? progressCallback,
            CancellationToken cancellationToken) =>
            Task.FromException<IDestinationRevision<long>>(Refused(info));

        public override Task<IDestinationRevision<long>> CreateRevisionAsync(
            NodeInfo<long> info,
            long size,
            DateTime lastWriteTime,
            string? tempFileName,
            IThumbnailProvider thumbnailProvider,
            IFileMetadataProvider fileMetadataProvider,
            Action<Progress>? progressCallback,
            CancellationToken cancellationToken) =>
            Task.FromException<IDestinationRevision<long>>(Refused(info));

        public override Task MoveAsync(IReadOnlyList<NodeInfo<long>> sourceNodes, NodeInfo<long> destinationInfo, CancellationToken cancellationToken) =>
            Task.FromException(Refused(sourceNodes.Count > 0 ? sourceNodes[0] : destinationInfo));

        public override Task MoveAsync(NodeInfo<long> info, NodeInfo<long> destinationInfo, CancellationToken cancellationToken) =>
            Task.FromException(Refused(info));

        public override Task DeleteAsync(NodeInfo<long> info, CancellationToken cancellationToken) => Task.FromException(Refused(info));

        public override Task DeletePermanentlyAsync(NodeInfo<long> info, CancellationToken cancellationToken) => Task.FromException(Refused(info));

        public override Task DeleteRevisionAsync(NodeInfo<long> info, CancellationToken cancellationToken) => Task.FromException(Refused(info));

        public override Task HydrateFileAsync(NodeInfo<long> info, CancellationToken cancellationToken) => Task.FromException(Refused(info));

        // The engine leaves its records alone and tries again later, as for a held removal.
        private Exception Refused(NodeInfo<long> info) => Refusal.Of(why, FileSystemErrorCode.UnauthorizedAccess, info.Id);
    }

    private sealed class GuardedClient : FileSystemClientDecoratorBase<long>
    {
        private readonly RemovalGate _gate;
        private readonly int _folderId;
        private readonly Func<string, int, CancellationToken, int> _countContents;
        private readonly Func<long, string, string?>? _uploadRefusal;

        public GuardedClient(IFileSystemClient<long> inner, RemovalGate gate, int folderId, Func<string, int, CancellationToken, int> countContents, Func<long, string, string?>? uploadRefusal)
            : base(inner)
        {
            _gate = gate;
            _folderId = folderId;
            _countContents = countContents;
            _uploadRefusal = uploadRefusal;
        }

        public override Task<ISourceRevision> OpenFileForReadingAsync(NodeInfo<long> info, CancellationToken cancellationToken)
        {
            if (_uploadRefusal?.Invoke(info.Id, info.Path) is { } refusal)
            {
                // As for a held removal: the engine leaves its records alone and tries again later.
                throw Refusal.Of(refusal, FileSystemErrorCode.UnauthorizedAccess, info.Id);
            }

            return base.OpenFileForReadingAsync(info, cancellationToken);
        }

        public override async Task DeleteAsync(NodeInfo<long> info, CancellationToken cancellationToken)
        {
            await ThrowIfRefusedAsync(info, cancellationToken).ConfigureAwait(false);
            await base.DeleteAsync(info, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>A local file about to be replaced by the Drive's version counts toward the brake, as a removal does.</summary>
        public override async Task<IDestinationRevision<long>> CreateRevisionAsync(
            NodeInfo<long> info,
            long size,
            DateTime lastWriteTime,
            string? tempFileName,
            IThumbnailProvider thumbnailProvider,
            IFileMetadataProvider fileMetadataProvider,
            Action<Progress>? progressCallback,
            CancellationToken cancellationToken)
        {
            if (await _gate.GetLocalReplacementRefusalAsync(_folderId, info.Id, cancellationToken).ConfigureAwait(false) is { } refusal)
            {
                throw Refusal.Of(refusal, FileSystemErrorCode.UnauthorizedAccess, info.Id);
            }

            return await base.CreateRevisionAsync(info, size, lastWriteTime, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken)
                .ConfigureAwait(false);
        }

        public override async Task DeletePermanentlyAsync(NodeInfo<long> info, CancellationToken cancellationToken)
        {
            await ThrowIfRefusedAsync(info, cancellationToken).ConfigureAwait(false);
            await base.DeletePermanentlyAsync(info, cancellationToken).ConfigureAwait(false);
        }

        private async Task ThrowIfRefusedAsync(NodeInfo<long> info, CancellationToken cancellationToken)
        {
            var path = info.Path;

            var refusal = await _gate.GetLocalRemovalRefusalAsync(
                    _folderId,
                    info.Id,
                    info.Attributes.HasFlag(FileAttributes.Directory),
                    (cap, ct) => Task.Run(() => _countContents(path, cap, ct), ct),
                    cancellationToken)
                .ConfigureAwait(false);

            if (refusal is not null)
            {
                // This error code makes the engine leave its own records alone and try the operation again later.
                throw Refusal.Of(refusal, FileSystemErrorCode.UnauthorizedAccess, info.Id);
            }
        }
    }
}
