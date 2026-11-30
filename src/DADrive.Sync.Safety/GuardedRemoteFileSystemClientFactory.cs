// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.IO;

namespace DADrive.Sync.Safety;

/// <summary>
/// Wraps the factory of remote clients so that every removal from the Drive, and every new version of a file on it,
/// goes through the <see cref="RemovalGate"/> first. Everything else passes straight through.
/// </summary>
public sealed class GuardedRemoteFileSystemClientFactory : IRemoteFileSystemClientFactory
{
    private readonly IRemoteFileSystemClientFactory _inner;
    private readonly RemovalGate _gate;
    private readonly int _folderId;

    /// <param name="folderId">The sync folder whose engine these clients serve.</param>
    public GuardedRemoteFileSystemClientFactory(IRemoteFileSystemClientFactory inner, RemovalGate gate, int folderId)
    {
        _inner = inner;
        _gate = gate;
        _folderId = folderId;
    }

    public IFileSystemClient<string> CreateClient(FileSystemClientParameters parameters)
    {
        return new GuardedClient(_inner.CreateClient(parameters), _gate, _folderId);
    }

    private sealed class GuardedClient : FileSystemClientDecoratorBase<string>
    {
        private readonly RemovalGate _gate;
        private readonly int _folderId;

        public GuardedClient(IFileSystemClient<string> inner, RemovalGate gate, int folderId)
            : base(inner)
        {
            _gate = gate;
            _folderId = folderId;
        }

        public override async Task DeleteAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            await ThrowIfRefusedAsync(info, cancellationToken).ConfigureAwait(false);
            await base.DeleteAsync(info, cancellationToken).ConfigureAwait(false);
            RecordRemoved(info);
        }

        public override async Task DeletePermanentlyAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            await ThrowIfRefusedAsync(info, cancellationToken).ConfigureAwait(false);
            await base.DeletePermanentlyAsync(info, cancellationToken).ConfigureAwait(false);
            RecordRemoved(info);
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
            if (!string.IsNullOrEmpty(info.Id)
                && await _gate.GetRemoteReplacementRefusalAsync(_folderId, info.Id, cancellationToken).ConfigureAwait(false) is { } refusal)
            {
                throw new FileSystemClientException<string>(refusal, FileSystemErrorCode.UnauthorizedAccess, info.Id);
            }

            return await base.CreateRevisionAsync(info, size, lastWriteTime, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken)
                .ConfigureAwait(false);
        }

        private void RecordRemoved(NodeInfo<string> info)
        {
            if (!string.IsNullOrEmpty(info.Id))
            {
                _gate.RecordRemoved(info.Id);
            }
        }

        private async Task ThrowIfRefusedAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(info.Id))
            {
                return;
            }

            var refusal = await _gate.GetRemoteRemovalRefusalAsync(
                    _folderId,
                    info.Id,
                    info.Name,
                    info.Attributes.HasFlag(FileAttributes.Directory),
                    (cap, ct) => CountContentsAsync(info.Id, cap, ct),
                    cancellationToken)
                .ConfigureAwait(false);

            if (refusal is not null)
            {
                // This error code makes the engine leave its own records alone and try the operation again later.
                throw new FileSystemClientException<string>(refusal, FileSystemErrorCode.UnauthorizedAccess, info.Id);
            }
        }

        /// <summary>Counts what is in a Drive folder, folder by folder, and stops as soon as the count reaches <paramref name="cap"/>.</summary>
        private async Task<int> CountContentsAsync(string folderId, int cap, CancellationToken cancellationToken)
        {
            var count = 0;
            var pending = new Queue<string>();
            pending.Enqueue(folderId);

            while (pending.TryDequeue(out var id) && count < cap)
            {
                await foreach (var child in base.EnumerateAsync(NodeInfo<string>.Directory().WithId(id), cancellationToken).ConfigureAwait(false))
                {
                    if (++count >= cap)
                    {
                        break;
                    }

                    if (child.Attributes.HasFlag(FileAttributes.Directory) && !string.IsNullOrEmpty(child.Id))
                    {
                        pending.Enqueue(child.Id);
                    }
                }
            }

            return count;
        }
    }
}
