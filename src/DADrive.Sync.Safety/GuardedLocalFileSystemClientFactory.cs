// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;
using Proton.Drive.Shared.IO;

namespace DADrive.Sync.Safety;

/// <summary>
/// Wraps the factory of local clients so that every removal from a local sync folder, and every file replaced by a
/// download, goes through the <see cref="RemovalGate"/> first, and a file held back from uploading (found damaged on
/// disk) is not read for an upload. Everything else passes straight through.
/// </summary>
public sealed class GuardedLocalFileSystemClientFactory : ILocalFileSystemClientFactory
{
    private readonly ILocalFileSystemClientFactory _inner;
    private readonly RemovalGate _gate;
    private readonly Func<string, int, CancellationToken, int> _countContents;
    private readonly Func<long, string, string?>? _uploadRefusal;
    private readonly int _folderId;

    /// <param name="folderId">The sync folder whose engine these clients serve.</param>
    /// <param name="countContents">Counts the files and folders inside the local folder at a path, stopping at the number given.</param>
    /// <param name="uploadRefusal">Why a file (by ID and path) must not be uploaded now, or null if it may be.</param>
    public GuardedLocalFileSystemClientFactory(
        ILocalFileSystemClientFactory inner,
        RemovalGate gate,
        int folderId,
        Func<string, int, CancellationToken, int> countContents,
        Func<long, string, string?>? uploadRefusal = null)
    {
        _inner = inner;
        _gate = gate;
        _folderId = folderId;
        _countContents = countContents;
        _uploadRefusal = uploadRefusal;
    }

    public IFileSystemClient<long> CreateClassicClient() => new GuardedClient(_inner.CreateClassicClient(), _gate, _folderId, _countContents, _uploadRefusal);

    /// <summary>A folder with files on demand is guarded as any other: removals held, damaged files not read for an upload.</summary>
    public IFileSystemClient<long> CreateOnDemandHydrationClient() => new GuardedClient(_inner.CreateOnDemandHydrationClient(), _gate, _folderId, _countContents, _uploadRefusal);

    public IPhotoFileSystemClient<long> CreatePhotoClient() => _inner.CreatePhotoClient();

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
