// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.CompilerServices;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core.Sync;

/// <summary>
/// Keeps a sync folder's engine out of another sync folder's Drive folder found inside its own: moved there on the web
/// or by another computer (sync-failure review of 6 December, item 9). Two engines would sync the same Drive items to
/// two places on this computer, a full second copy would come down, and a removal by one would reach the other as a
/// removal on the Drive. A listing that reaches such a folder fails, as any failure of the Drive's would (so nothing is
/// taken from it, and nothing is taken as gone), and the sync folder is told, which stops both folders.
/// </summary>
/// <param name="isOtherSyncFolder">Whether a Drive folder is the one another sync folder is synced with.</param>
/// <param name="found">Told of such a folder, by its link ID, each time a listing reaches it.</param>
internal sealed class OtherSyncFoldersGuard(IRemoteFileSystemClientFactory inner, Func<string, bool> isOtherSyncFolder, Action<string> found)
    : IRemoteFileSystemClientFactory
{
    internal const string Words = "This folder is synced as a sync folder of its own: it is not synced as part of this one";

    public IFileSystemClient<string> CreateClient(FileSystemClientParameters parameters) =>
        new Client(inner.CreateClient(parameters), this);

    private void ThrowIfOther(string? id)
    {
        if (id is { Length: > 0 } && isOtherSyncFolder(id))
        {
            found(id);

            throw DADrive.Sync.Safety.Refusal.Of(Words, FileSystemErrorCode.UnauthorizedAccess, id);
        }
    }

    private sealed class Client(IFileSystemClient<string> inner, OtherSyncFoldersGuard guard) : FileSystemClientDecoratorBase<string>(inner)
    {
        public override async IAsyncEnumerable<NodeInfo<string>> EnumerateAsync(NodeInfo<string> info, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            guard.ThrowIfOther(info.Id);

            // The whole listing first: none of it goes on if any of it is another sync folder's.
            var children = new List<NodeInfo<string>>();
            await foreach (var child in base.EnumerateAsync(info, cancellationToken).ConfigureAwait(false))
            {
                // A held item stands for what is kept out already (an encrypted folder, for one): left to what holds it.
                if (!child.IsHeld && child.Attributes.HasFlag(FileAttributes.Directory))
                {
                    guard.ThrowIfOther(child.Id);
                }

                children.Add(child);
            }

            foreach (var child in children)
            {
                yield return child;
            }
        }

        public override async Task<NodeInfo<string>> GetInfoAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            var got = await base.GetInfoAsync(info, cancellationToken).ConfigureAwait(false);
            if (!got.IsHeld && got.Attributes.HasFlag(FileAttributes.Directory))
            {
                guard.ThrowIfOther(got.Id);
            }

            return got;
        }
    }
}
