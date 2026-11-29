// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace Stowage.Sync.Safety;

/// <summary>
/// Wraps the factory of remote clients so that every removal from the Drive goes through the
/// <see cref="RemoteDeletionGate"/> first. Everything else passes straight through.
/// </summary>
public sealed class GuardedRemoteFileSystemClientFactory : IRemoteFileSystemClientFactory
{
    private readonly IRemoteFileSystemClientFactory _inner;
    private readonly RemoteDeletionGate _gate;

    public GuardedRemoteFileSystemClientFactory(IRemoteFileSystemClientFactory inner, RemoteDeletionGate gate)
    {
        _inner = inner;
        _gate = gate;
    }

    public IFileSystemClient<string> CreateClient(FileSystemClientParameters parameters)
    {
        return new GuardedClient(_inner.CreateClient(parameters), _gate);
    }

    private sealed class GuardedClient : FileSystemClientDecoratorBase<string>
    {
        private readonly RemoteDeletionGate _gate;

        public GuardedClient(IFileSystemClient<string> inner, RemoteDeletionGate gate)
            : base(inner)
        {
            _gate = gate;
        }

        public override Task DeleteAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            ThrowIfRefused(info);

            return base.DeleteAsync(info, cancellationToken);
        }

        public override Task DeletePermanentlyAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            ThrowIfRefused(info);

            return base.DeletePermanentlyAsync(info, cancellationToken);
        }

        private void ThrowIfRefused(NodeInfo<string> info)
        {
            if (string.IsNullOrEmpty(info.Id))
            {
                return;
            }

            var refusal = _gate.GetRefusal(info.Id, info.Name, info.Attributes.HasFlag(FileAttributes.Directory));
            if (refusal is not null)
            {
                // This error code makes the engine leave its own records alone and try the operation again later.
                throw new FileSystemClientException<string>(refusal, FileSystemErrorCode.UnauthorizedAccess, info.Id);
            }
        }
    }
}
