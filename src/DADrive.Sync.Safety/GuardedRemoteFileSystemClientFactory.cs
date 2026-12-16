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
    // The service recognises these exact messages in the engine's activity reports.
    public const string ExcludedContents = "This folder contains excluded or unreadable items. It stays on Drive.";
    public const string ExcludedItem = "This item stays on Drive because your rules exclude it from sync.";
    public const string ExclusionCheckTooLarge = "Too many items to check for excluded files. The folder stays on Drive.";
    public const string ExclusionCheckTimedOut = "Checking this folder for excluded files took too long. It stays on Drive.";

    /// <summary>The folder's own rules, by an item's path from the sync folder's top and whether it is a folder.</summary>
    public Func<string, bool, bool>? Exclude { get; init; }

    /// <summary>How long a removal waits for the look through the folder for items its rules leave out (30 seconds).</summary>
    public TimeSpan ExclusionCheckLimit { get; init; } = TimeSpan.FromSeconds(30);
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
        return new GuardedClient(_inner.CreateClient(parameters), _gate, _folderId) { Exclude = Exclude, ExclusionCheckLimit = ExclusionCheckLimit };
    }

    private sealed class GuardedClient : FileSystemClientDecoratorBase<string>
    {
        private readonly RemovalGate _gate;
        private readonly int _folderId;

        public Func<string, bool, bool>? Exclude { get; init; }

        /// <summary>How long a removal waits for the look through the folder for items its rules leave out.</summary>
        public TimeSpan ExclusionCheckLimit { get; init; } = TimeSpan.FromSeconds(30);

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
                throw Refusal.Of(refusal, FileSystemErrorCode.UnauthorizedAccess, info.Id);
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

            // A parent move can put an existing item outside sync before both adapters have
            // finished listing the new location. Never turn that change into a Drive deletion.
            if (Exclude != null)
            {
                var path = info.Path.Trim('/');
                var directory = info.Attributes.HasFlag(FileAttributes.Directory);
                while (path.Length > 0)
                {
                    if (Exclude(path, directory))
                        throw Refusal.Of(ExcludedItem, FileSystemErrorCode.UnauthorizedAccess, info.Id);
                    var slash = path.LastIndexOf('/');
                    if (slash < 0) break;
                    path = path[..slash];
                    directory = true;
                }
            }

            // A removal of the parent must not take remote-only excluded children with it.
            // A partial scan cannot establish that the tree is safe to remove.
            if (Exclude != null && info.Attributes.HasFlag(FileAttributes.Directory))
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(ExclusionCheckLimit);
                const int maximum = 100000;
                try
                {
                    if (await CountContentsAsync(info.Id, maximum, limit.Token, checkExclusions: true, info.Path.Trim('/')).ConfigureAwait(false) >= maximum)
                        throw Refusal.Of(ExclusionCheckTooLarge, FileSystemErrorCode.UnauthorizedAccess, info.Id);
                }
                catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    // Not all of it could be looked through in time: not known to hold nothing left out, so it stays, as
                    // for a folder too large to look through. It left as a cancellation the engine had not asked for
                    // (review of 15 December).
                    throw Refusal.Of(ExclusionCheckTimedOut, FileSystemErrorCode.UnauthorizedAccess, info.Id);
                }
            }

            var refusal = await _gate.GetRemoteRemovalRefusalAsync(
                    _folderId,
                    info.Id,
                    info.Name,
                    info.Attributes.HasFlag(FileAttributes.Directory),
                    (cap, ct) => CountContentsAsync(info.Id, cap, ct),
                    cancellationToken,
                    info.ParentId)
                .ConfigureAwait(false);

            if (refusal is not null)
            {
                // This error code makes the engine leave its own records alone and try the operation again later.
                throw Refusal.Of(refusal, FileSystemErrorCode.UnauthorizedAccess, info.Id);
            }
        }

        /// <summary>Counts what is in a Drive folder, folder by folder, and stops as soon as the count reaches <paramref name="cap"/>.</summary>
        /// <param name="path">Where the folder is, from the sync folder's top: what the rules go by.</param>
        private async Task<int> CountContentsAsync(string folderId, int cap, CancellationToken cancellationToken, bool checkExclusions = false, string path = "")
        {
            var count = 0;
            var pending = new Queue<(string Id, string Path)>();
            pending.Enqueue((folderId, path));

            while (pending.TryDequeue(out var folder) && count < cap)
            {
                await foreach (var child in base.EnumerateAsync(NodeInfo<string>.Directory().WithId(folder.Id), cancellationToken).ConfigureAwait(false))
                {
                    var childPath = folder.Path.Length == 0 ? child.Name : folder.Path + "/" + child.Name;
                    if (checkExclusions && (child.IsHeld || string.IsNullOrEmpty(child.Id) ||
                        Exclude!(childPath, child.Attributes.HasFlag(FileAttributes.Directory))))
                        throw Refusal.Of(ExcludedContents, FileSystemErrorCode.UnauthorizedAccess, folderId);
                    if (++count >= cap)
                    {
                        break;
                    }

                    if (child.Attributes.HasFlag(FileAttributes.Directory) && !string.IsNullOrEmpty(child.Id))
                    {
                        pending.Enqueue((child.Id, childPath));
                    }
                }
            }

            return count;
        }
    }
}
