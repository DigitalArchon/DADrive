// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using DADrive.Ipc;
using Proton.Drive.Sdk.Devices;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Sdk;
using Proton.Drive.Shared.IO;

namespace DADrive.Core.Backend.ProtonAccount;

internal sealed partial class ProtonDriveBrowser
{
    // One account volume, a different cryptographic share per device. A share is never supplied by IPC.
    private readonly ConcurrentDictionary<string, string> _routes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IFileSystemClient<string>> _clients = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _roots = new(StringComparer.Ordinal);
    internal string? ComputerRoot(string id) => ComputerShare(id) is { } share ? _roots.GetValueOrDefault(share) : null;

    internal string? ComputerShare(string id) => _routes.GetValueOrDefault(id);

    /// <summary>Whether any Computer is known here (a sync folder's, or one the Drive page has shown): an item may be in one.</summary>
    internal bool KnowsComputers => !_routes.IsEmpty;

    /// <summary>Whether a share is a Computer's known here (a sync folder saved without its Computer's top still knows its share).</summary>
    internal bool IsComputerShare(string share) => _roots.ContainsKey(share) || _routes.Values.Contains(share, StringComparer.Ordinal);

    internal void RememberComputer(string id, string? share, string? root = null)
    {
        if (share is null) return;
        if (root is not null && root != id) RememberComputer(root, share);
        if (root is not null && _roots.GetOrAdd(share, root) != root) throw new ServiceException("Inconsistent computer root.");
        if (id == myRoot || share == myShare || string.IsNullOrWhiteSpace(share) || share.Length > 256 || share.IndexOfAny(['/', '?', '#', '~']) >= 0 ||
            id.Length is 0 or > 256 || id.Contains('~') || id.Contains(':') || _routes.GetOrAdd(id, share) != share)
            throw new ServiceException("The computer folder has an inconsistent identity.");
    }

    internal IFileSystemClient<string> Route(IFileSystemClient<string> regular) => new Routed(regular, this);

    private IFileSystemClient<string> For(string? id, IFileSystemClient<string> regular) =>
        id is not null && computerClient is not null && ComputerShare(id) is { } share ? _clients.GetOrAdd(share, computerClient) : regular;

    // Route below the existing encryption, change-record and integrity layers. Keep one view of all roots.
    private sealed class Routed(IFileSystemClient<string> regular, ProtonDriveBrowser owner) : FileSystemClientDecoratorBase<string>(regular)
    {
        private readonly IFileSystemClient<string> _regular = regular;
        private IFileSystemClient<string> Pick(NodeInfo<string> info) => owner.For(info.Id ?? info.ParentId, _regular);

        public override async Task<NodeInfo<string>> GetInfoAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            var found = await Pick(info).GetInfoAsync(info, cancellationToken).ConfigureAwait(false);
            if (!found.IsHeld && info.Id is { } id && found.ParentId is { Length: > 0 } parent)
                owner.RememberComputer(parent, owner.ComputerShare(id));
            return found;
        }

        public override async IAsyncEnumerable<NodeInfo<string>> EnumerateAsync(NodeInfo<string> info, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var share = info.Id is { } id ? owner.ComputerShare(id) : null;
            await foreach (var child in Pick(info).EnumerateAsync(info, cancellationToken).ConfigureAwait(false))
            {
                if (!child.IsHeld && child.Id is { } key) owner.RememberComputer(key, share);
                yield return child;
            }
        }

        public override async Task<NodeInfo<string>> CreateDirectoryAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            var created = await Pick(info).CreateDirectoryAsync(info, cancellationToken).ConfigureAwait(false);
            if (created.Id is { } id && info.ParentId is { } parent) owner.RememberComputer(id, owner.ComputerShare(parent));
            return created;
        }

        public override Task<IDestinationRevision<string>> CreateFileAsync(
            NodeInfo<string> info,
            string? tempFileName,
            IThumbnailProvider thumbnailProvider,
            IFileMetadataProvider fileMetadataProvider,
            Action<Progress>? progressCallback,
            CancellationToken cancellationToken)
        {
            return Pick(info).CreateFileAsync(info, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken);
        }

        public override Task<ISourceRevision> OpenFileForReadingAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            return Pick(info).OpenFileForReadingAsync(info, cancellationToken);
        }

        public override Task<IDestinationRevision<string>> CreateRevisionAsync(
            NodeInfo<string> info,
            long size,
            DateTime lastWriteTime,
            string? tempFileName,
            IThumbnailProvider thumbnailProvider,
            IFileMetadataProvider fileMetadataProvider,
            Action<Progress>? progressCallback,
            CancellationToken cancellationToken)
        {
            return Pick(info).CreateRevisionAsync(
                info,
                size,
                lastWriteTime,
                tempFileName,
                thumbnailProvider,
                fileMetadataProvider,
                progressCallback,
                cancellationToken);
        }

        public override Task MoveAsync(IReadOnlyList<NodeInfo<string>> sourceNodes, NodeInfo<string> destinationInfo, CancellationToken cancellationToken)
        {
            return Pick(destinationInfo).MoveAsync(sourceNodes, destinationInfo, cancellationToken);
        }

        public override Task MoveAsync(NodeInfo<string> info, NodeInfo<string> destinationInfo, CancellationToken cancellationToken)
        {
            return Pick(info).MoveAsync(info, destinationInfo, cancellationToken);
        }

        public override Task DeleteAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            return Pick(info).DeleteAsync(info, cancellationToken);
        }

        public override Task DeletePermanentlyAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            return Pick(info).DeletePermanentlyAsync(info, cancellationToken);
        }

        public override Task DeleteRevisionAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            return Pick(info).DeleteRevisionAsync(info, cancellationToken);
        }

        public override void SetInSyncState(NodeInfo<string> info)
        {
            Pick(info).SetInSyncState(info);
        }

        public override Task HydrateFileAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            return Pick(info).HydrateFileAsync(info, cancellationToken);
        }
    }

    internal async Task<string> RegisterAsync(string name, CancellationToken token)
    {
        await ReadyAsync(token).ConfigureAwait(false);
        var sdk = Sharing().Client();

        // One of the same name on the Drive already: perhaps this computer, made by a try whose answer did not come in
        // time (the window gave up waiting; the Drive had made it), and a second try made a second (showstopper review
        // of 17 December); or another of the user's. Refused, not taken for this one: another computer's folders are
        // not this one's to sync into.
        await foreach (var known in sdk.EnumerateDevicesAsync(token).ConfigureAwait(false))
        {
            if (known.Name.TryGetValue(out var existing) && string.Equals(existing.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new ServiceException($"A computer named \"{name.Trim()}\" is on your Drive already (it may be this one, if registering it seemed to fail). Open it under Computers, or choose another name.");
            }
        }

        var device = await sdk.CreateDeviceAsync(name, DeviceType.Linux, token).ConfigureAwait(false);
        return OfDevice(device).Id;
    }

    private async IAsyncEnumerable<DriveItem> DevicesAsync([EnumeratorCancellation] CancellationToken token)
    {
        var sdk = Sharing().Client();
        await foreach (var device in sdk.EnumerateDevicesAsync(token).ConfigureAwait(false))
        {
            if (await sdk.GetNodeAsync(device.RootFolderUid, token).ConfigureAwait(false) is not
                Proton.Drive.Sdk.Nodes.FolderNode { ParentUid: null, TrashTime: null })
                throw new ServiceException("The computer entry does not point to an active root folder.");
            yield return OfDevice(device);
        }
    }

    private DriveItem OfDevice(Device device)
    {
        var uid = device.RootFolderUid;
        var id = uid.ToString().Split('~')[^1];
        if (Sharing().OwnUid(id) != uid) throw new ServiceException("The computer is outside your Drive.");
        var readable = device.Name.TryGetValue(out var name) && !string.IsNullOrWhiteSpace(name);
#pragma warning disable CS0618 // The sync engine still uses share-based navigation.
        if (readable) RememberComputer(id, device.ShareId, id);
#pragma warning restore CS0618
        return new DriveItem(id, Methods.Computers, readable ? name! : "Unreadable computer", true, null,
            device.LastSyncTime ?? device.CreationTime, Held: !readable, Location: device.Type.ToString());
    }
}
