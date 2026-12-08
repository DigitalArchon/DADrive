// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Security.Cryptography;
using DADrive.Ipc;
using DADrive.Encryption;
using DADrive.Sync.Linux.FileSystem.Client;
using Microsoft.Extensions.DependencyInjection;
using Proton.Drive.Sdk.Nodes;
using Proton.Drive.Sdk.Nodes.Move;
using Proton.Drive.Sdk.Sync.Client.MediaTypes;
using Proton.Drive.Sdk.Sync.Client.FileUploading;
using Proton.Sdk;

namespace DADrive.Core.Backend.ProtonAccount;

internal sealed partial class ProtonDriveSharing
{
    // A viewer action on a listed item can be refused locally. Positive decisions are always checked afresh.
    private readonly ConcurrentDictionary<string, byte> _listedViewers = new();
    private const string ReadOnlyShare = "This item is shared with you as a viewer. Editing needs the editor role.";

    private static bool MayEdit(Node node, bool inherited) =>
        node.Name.IsSuccess && node.KeyAuthor.IsSuccess && node.NameAuthor.IsSuccess && node.TrashTime is null &&
        (node.DirectRole == MemberRole.Inherited ? inherited :
            node.Membership is { Role: MemberRole.Editor or MemberRole.Admin, SharedBy.IsSuccess: true });

    private async Task<(Node Node, bool Editor)> AccessAsync(string id, CancellationToken ct, List<NodeUid>? folders = null)
    {
        var client = Client();
        var uid = SharedUid(id);
        var volume = id[..id.IndexOf('~')];
        var seen = new HashSet<NodeUid>();
        Node? target = null;
        while (seen.Count < 256 && seen.Add(uid))
        {
            var node = await client.GetNodeAsync(uid, ct).ConfigureAwait(false);
            if (node is null || node.Uid != uid || !node.Name.IsSuccess || !node.NameAuthor.IsSuccess ||
                !node.KeyAuthor.IsSuccess || node.TrashTime is not null)
                throw new ServiceException("The shared item's name or keys could not be verified.");
            target ??= node;
            if (node is FolderNode) folders?.Add(node.Uid);
            if (node.DirectRole != MemberRole.Inherited)
            {
                if (MayEdit(node, false) && node.Membership!.SharedBy.TryGetValue(out var author) && author.TryGetIdentity(out var email))
                {
                    // A key change since this item was listed or cached must hold the write too.
                    if ((await Keys().OthersKeysAsync(email, ct).ConfigureAwait(false)).Count == 0 ||
                        api.Pins.WithChangedKeys.Contains(email, StringComparer.OrdinalIgnoreCase))
                        throw new ServiceException("The sharer's key needs to be checked before editing.");
                    return (target, true);
                }
                return (target, false);
            }
            if (node.ParentUid is not { } parent || !parent.ToString().StartsWith(volume + "~", StringComparison.Ordinal)) break;
            uid = parent;
        }
        throw new ServiceException("The membership of this shared item could not be verified.");
    }

    private async Task<Node> EditorAsync(string id, CancellationToken ct, List<NodeUid>? folders = null)
    {
        if (_listedViewers.ContainsKey(id)) throw new ServiceException(ReadOnlyShare);
        var access = await AccessAsync(id, ct, folders).ConfigureAwait(false);
        return access.Editor ? access.Node : throw new ServiceException(ReadOnlyShare);
    }

    public async Task<string> MakeSharedFolderAsync(string parent, string name, CancellationToken ct)
    {
        using var shared = TrustedAddressKeys.ForSharedContent();
        if (await EditorAsync(parent, ct).ConfigureAwait(false) is not FolderNode folder)
            throw new ServiceException("Choose a shared folder.");
        return (await Client().CreateFolderAsync(folder.Uid, name, null, ct).ConfigureAwait(false)).Uid.ToString();
    }

    public async Task RenameSharedAsync(string id, string name, CancellationToken ct)
    {
        using var shared = TrustedAddressKeys.ForSharedContent();
        var item = await EditorAsync(id, ct).ConfigureAwait(false);
        if (item.ParentUid is not { } parent || !item.Name.TryGetValue(out var current))
            throw new ServiceException("Only an item inside a shared folder can be renamed.");
        await EditorAsync(parent.ToString(), ct).ConfigureAwait(false);
        var request = new NodeMoveItem(item.Uid, parent, current, name);
        await foreach (var result in Client().MoveNodesAsync([request], parent, ct).ConfigureAwait(false))
        {
            if (result.NodeUid != item.Uid) continue;
            if (result.Result.TryGetError(out var error)) throw error;
            return;
        }
        throw new ServiceException("The Drive did not confirm the rename.");
    }

    public async Task<string> UploadSharedAsync(string destination, string path, string name, bool replace, IProgress<double>? progress, CancellationToken ct)
    {
        using var shared = TrustedAddressKeys.ForSharedContent();
        var folders = DesktopThumbnailer.Supports(path) ? new List<NodeUid>() : null;
        var node = await EditorAsync(destination, ct, folders).ConfigureAwait(false);
        if (replace ? node is not FileNode : node is not FolderNode)
            throw new ServiceException("Choose a shared file for a new version, or a folder for a new file.");
        if (!DADriveService.IsRegularFile(path)) throw new ServiceException("Only a regular file can be uploaded.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        var sha1 = await SHA1.HashDataAsync(stream, ct).ConfigureAwait(false);
        stream.Position = 0;
        var metadata = new FileUploadMetadata { LastModificationTime = File.GetLastWriteTimeUtc(path) };
        var client = Client();
        var type = api.Services.GetRequiredService<IFileContentTypeProvider>().GetContentType(name);
        IReadOnlyCollection<Thumbnail> thumbnails = [];
        if (folders is { Count: > 0 })
        {
            // A share may have been made outside DA Drive. Check every accessible ancestor for the
            // encrypted-folder marker before giving an image to a decoder. A directly shared file has no folder here.
            var plain = true;
            foreach (var folder in folders)
            {
                if (await client.GetAvailableNameAsync(folder, FolderHeader.FileName, AvailableNameTarget.File, ct).ConfigureAwait(false) == FolderHeader.FileName)
                    continue;
                plain = false;
                break;
            }
            if (plain) thumbnails = await new ProtonDriveBrowser.PlainFile(new FileInfo(path), stream).GetThumbnailsAsync(ct).ConfigureAwait(false);
        }
        using var uploader = node is FileNode file
            ? await client.GetFileRevisionUploaderAsync(file.ActiveRevision.Uid, stream.Length, metadata, ct).ConfigureAwait(false)
            : await client.GetFileUploaderAsync(node.Uid, name, type, stream.Length, metadata, false, ct).ConfigureAwait(false);
        await using var control = uploader.UploadFromStream(stream, thumbnails, (done, total) => progress?.Report(total > 0 ? (double)done / total : 0), () => sha1, ct);
        var made = await control.Completion.ConfigureAwait(false);
        progress?.Report(1);
        return made.RevisionUid.ToString();
    }
}
