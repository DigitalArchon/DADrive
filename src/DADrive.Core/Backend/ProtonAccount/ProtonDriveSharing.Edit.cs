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

    private const string InEncryptedFolder =
        "This shared folder is, or is inside, a DA Drive encrypted folder. DA Drive does not write into it from the Drive page: what it wrote would not be encrypted with the folder's key.";

    /// <summary>
    /// What the user may do with an item shared with them: the item, whether they may edit it, and if not as an editor,
    /// why not; with the folders on the way from the item up to the share, item included.
    /// </summary>
    private sealed record Access(Node? Node, bool Editor, string? Refusal, IReadOnlyList<NodeUid> Folders);

    /// <summary>
    /// Walks from the item up to the share that gives the user access to it. Whatever on the way cannot be verified, and
    /// any reason not to write (<see cref="EditRefusalAsync"/>), only takes the editing away: the folder still opens, and
    /// what in it cannot be checked is shown as such.
    /// </summary>
    private async Task<Access> AccessAsync(string id, CancellationToken ct)
    {
        var client = SharedClient();
        var uid = SharedUid(id);
        var volume = id[..id.IndexOf('~')];
        var seen = new HashSet<NodeUid>();
        var folders = new List<NodeUid>();
        var keyAuthors = new List<string?>();
        var encryptedName = false;
        Node? target = null;
        while (seen.Count < 256 && seen.Add(uid))
        {
            Node? node;
            try
            {
                node = await client.GetNodeAsync(uid, ct).ConfigureAwait(false);
            }
            catch (UnverifiedNodeException)
            {
                node = null;
            }

            if (node is null || node.Uid != uid || !node.Name.TryGetValue(out var name) || !node.NameAuthor.IsSuccess ||
                !node.KeyAuthor.TryGetValue(out var keyAuthor) || node.TrashTime is not null)
                return new(target, false, "The shared item's name or keys could not be verified, so nothing is written there.", folders);
            target ??= node;
            keyAuthors.Add(keyAuthor.TryGetIdentity(out var email) ? email : null);
            if (node is FolderNode)
            {
                folders.Add(node.Uid);
            }

            // Every name inside an encrypted folder is encrypted: a share of a folder or a file inside one (made outside
            // DA Drive) shows no header, but its names give it away. A file shared on its own has no folder to look in
            // for a header: its own name is all there is to tell by. Nor is an encrypted folder's header file written.
            encryptedName |= NameCipher.HasEncryptedForm(name) || (node is FileNode && name == FolderHeader.FileName);

            if (node.DirectRole != MemberRole.Inherited)
            {
                if (!MayEdit(node, false) || !node.Membership!.SharedBy.TryGetValue(out var sharedBy) || !sharedBy.TryGetIdentity(out var sharer))
                    return new(target, false, ReadOnlyShare, folders);
                var refusal = await EditRefusalAsync(sharer, keyAuthors, folders, encryptedName, ct).ConfigureAwait(false);
                return new(target, refusal is null, refusal, folders);
            }

            if (node.ParentUid is not { } parent || !parent.ToString().StartsWith(volume + "~", StringComparison.Ordinal)) break;
            uid = parent;
        }
        return new(target, false, "The membership of this shared item could not be verified, so nothing is written there.", folders);
    }

    /// <summary>
    /// Why the user may not write where their role would let them; null if they may. What is written is encrypted to the
    /// keys of the folders above it, so every key on the way must be traceable to someone the user knows: their own
    /// addresses, the person who shared it, or people the user exchanged an invitation with, none of whose keys changed.
    /// A server could otherwise put in a folder of keys it made, in the name of an address it made up, and read what
    /// went into it. Nothing is written into a DA Drive encrypted folder either.
    /// </summary>
    private async Task<string?> EditRefusalAsync(string sharer, List<string?> keyAuthors, List<NodeUid> folders, bool encryptedName, CancellationToken ct)
    {
        if (encryptedName)
        {
            return InEncryptedFolder;
        }

        var keys = Keys();
        if ((await keys.OthersKeysAsync(sharer, ct).ConfigureAwait(false)).Count == 0 || keys.ChangedFor(sharer))
        {
            return $"The keys of {sharer}, who shared this, could not be checked or have changed. Nothing is written here until they are checked.";
        }

        foreach (var author in keyAuthors.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (author is null)
            {
                return "A folder on the way to this item has keys without an address to check them by. DA Drive writes only into folders whose keys it can trace to you or to someone you share with.";
            }

            if (string.Equals(author, sharer, StringComparison.OrdinalIgnoreCase) || await keys.OwnAddressAsync(author, ct).ConfigureAwait(false) is not null)
            {
                continue;
            }

            // Looked up first, as for the sharer: the lookup is what notes keys that changed since the address was met.
            if (!api.Pins.IsMet(author) || (await keys.OthersKeysAsync(author, ct).ConfigureAwait(false)).Count == 0 || keys.ChangedFor(author))
            {
                return $"A folder on the way to this item was made by {author}, whom you have not exchanged an invitation with. DA Drive writes only into folders made by you, by {sharer}, or by people you have shared with.";
            }
        }

        // The header is looked for only now that the user is an editor: a viewer's listing sends nothing more.
        var client = SharedClient();
        foreach (var folder in folders)
        {
            if (await client.GetAvailableNameAsync(folder, FolderHeader.FileName, AvailableNameTarget.File, ct).ConfigureAwait(false) != FolderHeader.FileName)
            {
                return InEncryptedFolder;
            }
        }

        return null;
    }

    private async Task<Access> EditorAsync(string id, CancellationToken ct)
    {
        if (_listedViewers.ContainsKey(id)) throw new ServiceException(ReadOnlyShare);
        var access = await AccessAsync(id, ct).ConfigureAwait(false);
        return access is { Refusal: null, Node: not null } ? access : throw new ServiceException(access.Refusal ?? ReadOnlyShare);
    }

    public async Task<string> MakeSharedFolderAsync(string parent, string name, CancellationToken ct)
    {
        using var shared = TrustedAddressKeys.ForSharedContent();
        if ((await EditorAsync(parent, ct).ConfigureAwait(false)).Node is not FolderNode folder)
            throw new ServiceException("Choose a shared folder.");
        return (await SharedClient().CreateFolderAsync(folder.Uid, name, null, ct).ConfigureAwait(false)).Uid.ToString();
    }

    public async Task RenameSharedAsync(string id, string name, CancellationToken ct)
    {
        using var shared = TrustedAddressKeys.ForSharedContent();
        var item = (await EditorAsync(id, ct).ConfigureAwait(false)).Node!;
        if (item.ParentUid is not { } parent || !item.Name.TryGetValue(out var current))
            throw new ServiceException("Only an item inside a shared folder can be renamed.");
        await EditorAsync(parent.ToString(), ct).ConfigureAwait(false);
        var request = new NodeMoveItem(item.Uid, parent, current, name);
        await foreach (var result in SharedClient().MoveNodesAsync([request], parent, ct).ConfigureAwait(false))
        {
            if (result.NodeUid != item.Uid) continue;
            if (result.Result.TryGetError(out var error)) throw error;
            return;
        }
        throw new ServiceException("The Drive did not confirm the rename.");
    }

    public async Task<string> UploadSharedAsync(string destination, string path, string name, bool replace, IProgress<double>? progress, CancellationToken ct)
    {
        if (!DADriveService.IsRegularFile(path)) throw new ServiceException("Only a regular file can be uploaded.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);

        return (await UploadSharedAsync(destination, stream, path, name, replace, progress, ct).ConfigureAwait(false)).RevisionId!;
    }

    /// <param name="stream">The file, open: what is read to check it and what is sent.</param>
    /// <param name="path">Where it was opened, for its thumbnail.</param>
    public async Task<UploadedFile> UploadSharedAsync(string destination, FileStream stream, string path, string name, bool replace, IProgress<double>? progress, CancellationToken ct)
    {
        using var shared = TrustedAddressKeys.ForSharedContent();
        var access = await EditorAsync(destination, ct).ConfigureAwait(false);
        var node = access.Node!;
        if (replace ? node is not FileNode : node is not FolderNode)
            throw new ServiceException("Choose a shared file for a new version, or a folder for a new file.");
        if (node is FileNode sharedFile && ProtonDocuments.KindOf(sharedFile.MediaType) is not null)
            throw new ServiceException("A Proton document or spreadsheet is edited in Proton's Docs, not replaced by a file.");
        var metadata = new FileUploadMetadata { LastModificationTime = File.GetLastWriteTimeUtc(stream.SafeFileHandle) };
        stream.Position = 0;
        var sha1 = await ProtonDriveBrowser.Sha1Async(stream, progress as IFileProgress, ct).ConfigureAwait(false);
        stream.Position = 0;
        var client = SharedClient();
        var type = api.Services.GetRequiredService<IFileContentTypeProvider>().GetContentType(name);

        // No folder is in an encrypted one (the access says so). A file shared on its own has no folder to look in,
        // and gets no preview.
        IReadOnlyCollection<Thumbnail> thumbnails = access.Folders.Count > 0 && DesktopThumbnailer.Supports(path)
            ? await new ProtonDriveBrowser.PlainFile(new FileInfo(path), stream).GetThumbnailsAsync(ct).ConfigureAwait(false)
            : [];
        using var uploader = node is FileNode file
            ? await client.GetFileRevisionUploaderAsync(file.ActiveRevision.Uid, stream.Length, metadata, ct).ConfigureAwait(false)
            : await client.GetFileUploaderAsync(node.Uid, name, type, stream.Length, metadata, false, ct).ConfigureAwait(false);
        await using var control = uploader.UploadFromStream(stream, thumbnails, (done, total) => progress?.Report(total > 0 ? (double)done / total : 0), () => sha1, ct);
        var made = await control.Completion.ConfigureAwait(false);
        progress?.Report(1);

        return new UploadedFile(made.NodeUid.ToString(), made.RevisionUid.ToString(), Convert.ToHexStringLower(sha1.Span));
    }
}
