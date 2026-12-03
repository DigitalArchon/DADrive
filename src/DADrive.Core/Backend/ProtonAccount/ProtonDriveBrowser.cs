// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;
using Proton.Drive.Shared.IO;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// The in-app Drive browser on Proton's remote file system client, the same one the sync engine uses. Every change
/// is made against what the Drive holds at that moment: the item is looked up first, and Proton's client refuses
/// to act if it changed in between.
/// </summary>
/// <param name="clientAsync">Gives the client once there is a started session to use it with.</param>
/// <param name="hasNameAsync">Asks whether a folder holds something of a name, without reading the folder.</param>
/// <param name="versions">Lists and fetches the versions the Drive keeps of a file.</param>
internal sealed class ProtonDriveBrowser(
    Func<CancellationToken, Task<IFileSystemClient<string>>> clientAsync,
    Func<string, string, CancellationToken, Task<bool>>? hasNameAsync = null,
    IDriveVersions? versions = null,
    IDriveTrash? trash = null) : IDriveBrowser
{
    /// <summary>The most folders asked about to say where the items in the trash were: the rest are listed without it.</summary>
    private const int PlacesLookedUpAtMost = 500;

    /// <summary>Deeper than any real Drive; the server could otherwise describe a loop.</summary>
    private const int MaxDepth = 256;

    public async IAsyncEnumerable<DriveItem> EnumerateTrashAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (trash is null)
        {
            yield break;
        }

        var client = await clientAsync(cancellationToken).ConfigureAwait(false);
        var places = new Dictionary<string, string?>(StringComparer.Ordinal);
        var lookedUp = 0;
        await foreach (var node in trash.EnumerateAsync(cancellationToken).ConfigureAwait(false))
        {
            if (node.Name is not { } name)
            {
                yield return new DriveItem(node.Id, node.ParentId ?? string.Empty, "Unreadable item", node.IsFolder, null, null, Held: true, TrashedUtc: node.TrashedUtc);

                continue;
            }

            // From an encrypted folder: its name and size are DA Drive's, to be opened with the folder's key. Where the
            // item was cannot always be made out (the folder it was in may be gone too): it is then shown as Proton has it.
            var size = node.Size;
            var locked = false;
            if (node.ParentId is { Length: > 0 } && client is Encrypted.IEncryptedPlaces encrypted)
            {
                try
                {
                    var asked = (node.IsFolder ? NodeInfo<string>.Directory() : NodeInfo<string>.File()).WithId(node.Id).WithParentId(node.ParentId);
                    if (await encrypted.FolderOfAsync(asked, cancellationToken).ConfigureAwait(false) is { } folder)
                    {
                        if (folder.Locked)
                        {
                            locked = true;
                        }
                        else if (folder.Names.TryDecrypt(name, out var plain))
                        {
                            name = plain;
                            size = size is { } stored && DADrive.Encryption.ContentFormat.TryPlainSize(stored, out var plainSize) ? plainSize : size;
                        }
                    }
                }
                catch (Exception ex) when (ex is FileSystemClientException or HeldItemException or CryptographicException)
                {
                }
            }

            if (locked)
            {
                // In an encrypted folder this computer cannot open: nothing of it can be told from here.
                yield return new DriveItem(node.Id, node.ParentId ?? string.Empty, "Item of an encrypted folder this computer cannot open", node.IsFolder, null, null, Held: true, TrashedUtc: node.TrashedUtc);

                continue;
            }

            var place = node.ParentId is { Length: > 0 } parent ? await PlaceAsync(parent, 0).ConfigureAwait(false) : null;

            yield return new DriveItem(node.Id, node.ParentId ?? string.Empty, name, node.IsFolder, node.IsFolder ? null : size, node.ModifiedUtc, TrashedUtc: node.TrashedUtc, Location: place);
        }

        // The folder's path from "My files", read through the checked path (so in plain inside an encrypted folder);
        // null where a folder on the way cannot be read: it is gone, in the trash itself, or held.
        async Task<string?> PlaceAsync(string folderId, int depth)
        {
            if (places.TryGetValue(folderId, out var known))
            {
                return known;
            }

            string? path = null;
            if (depth < MaxDepth && lookedUp < PlacesLookedUpAtMost)
            {
                lookedUp++;
                try
                {
                    var info = await CurrentAsync(client, folderId, cancellationToken).ConfigureAwait(false);
                    if (info.Attributes.HasFlag(FileAttributes.Directory))
                    {
                        path = info.ParentId is { Length: > 0 } above
                            ? await PlaceAsync(above, depth + 1).ConfigureAwait(false) is { } upper ? upper + "/" + info.Name : null
                            : "My files";
                    }
                }
                catch (Exception ex) when (ex is FileSystemClientException or HeldItemException or CryptographicException)
                {
                }
            }

            places[folderId] = path;

            return path;
        }
    }

    public async Task<IReadOnlyList<TrashFailure>> RestoreFromTrashAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        if (trash is null)
        {
            throw new NotSupportedException("This Drive has no trash to restore from");
        }

        var client = await clientAsync(cancellationToken).ConfigureAwait(false);
        var failed = await trash.RestoreAsync(ids, cancellationToken).ConfigureAwait(false);
        var notRestored = failed.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);

        // Back on the Drive by this computer's doing: said to whatever keeps note of that (change records), as the
        // item is now. One that is back and cannot be read here is noted nowhere, and is held like any such item.
        if (client is IRestoredItems noting)
        {
            foreach (var id in ids.Where(id => !notRestored.Contains(id)))
            {
                try
                {
                    noting.Restored(await CurrentAsync(client, id, cancellationToken).ConfigureAwait(false));
                }
                catch (Exception ex) when (ex is FileSystemClientException or HeldItemException or CryptographicException)
                {
                }
            }
        }

        return [.. failed.Select(f => new TrashFailure(f.Id, Failures.DescribeRestore(f.Error)))];
    }

    public async Task<IReadOnlyList<TrashFailure>> DeleteFromTrashAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        if (trash is null)
        {
            throw new NotSupportedException("This Drive has no trash to delete from");
        }

        await clientAsync(cancellationToken).ConfigureAwait(false);
        var failed = await trash.DeleteAsync(ids, cancellationToken).ConfigureAwait(false);

        return [.. failed.Select(f => new TrashFailure(f.Id, Failures.DescribeTrashDelete(f.Error)))];
    }

    public async Task<IReadOnlyList<DriveVersion>?> ListVersionsAsync(string fileId, CancellationToken cancellationToken)
    {
        if (versions is null)
        {
            return null;
        }

        // The file as it is now first: an item that is held, or not a file, has no versions to offer.
        var client = await clientAsync(cancellationToken).ConfigureAwait(false);
        var current = await CurrentAsync(client, fileId, cancellationToken).ConfigureAwait(false);
        if (current.Attributes.HasFlag(FileAttributes.Directory))
        {
            throw new DADrive.Ipc.ServiceException("A folder has no versions: the Drive keeps them of files.");
        }

        return await versions.ListAsync(fileId, current.RevisionId, cancellationToken).ConfigureAwait(false);
    }

    public async Task DownloadVersionAsync(string fileId, string versionId, string localFilePath, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (versions is null)
        {
            throw new NotSupportedException("This Drive keeps no versions");
        }

        var client = await clientAsync(cancellationToken).ConfigureAwait(false);
        var current = await CurrentAsync(client, fileId, cancellationToken).ConfigureAwait(false);

        // In an encrypted folder every version is encrypted as the file is: with the folder's key, or not read at all.
        DADrive.Encryption.FolderKey? key = null;
        if (client is Encrypted.IEncryptedPlaces places && await places.FolderOfAsync(current, cancellationToken).ConfigureAwait(false) is { } folder)
        {
            key = folder.Key ?? throw Encrypted.EncryptedFileSystemClient.LockedHere(fileId);
        }

        var temporary = Path.Combine(Path.GetDirectoryName(localFilePath)!, $".~{Path.GetFileName(localFilePath)}-download.tmp");
        var created = false;
        try
        {
            await using (var destination = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
            }))
            {
                created = true;
                if (key is null)
                {
                    await versions.DownloadAsync(fileId, versionId, destination, progress, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    try
                    {
                        using var decrypting = new DADrive.Encryption.DecryptingWriteStream(destination, key);
                        await versions.DownloadAsync(fileId, versionId, decrypting, progress, cancellationToken).ConfigureAwait(false);

                        // Only now is it whole: what came before the end is this file's content, but perhaps not all of it.
                        await decrypting.CompleteAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (DADrive.Encryption.ContentNotOpenedException)
                    {
                        throw Encrypted.EncryptedFileSystemClient.NotMadeHere(fileId);
                    }
                }

                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                destination.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Never over an existing file: the name must still be free when the download is complete.
            File.Move(temporary, localFilePath, overwrite: false);
        }
        finally
        {
            if (created)
            {
                File.Delete(temporary);
            }
        }

        progress?.Report(1);
    }

    public async Task UploadNewVersionAsync(string fileId, string localFilePath, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var client = await clientAsync(cancellationToken).ConfigureAwait(false);
        var current = await CurrentAsync(client, fileId, cancellationToken).ConfigureAwait(false);
        var file = new FileInfo(localFilePath);
        var checksum = new FileContentChecksum { Sha1 = await Sha1Async(localFilePath, cancellationToken).ConfigureAwait(false) };
        var plain = new PlainFile(file);

        // Against the file as it was just looked at: Proton's client refuses if it changed in between.
        await using var revision = await client.CreateRevisionAsync(
            current,
            file.Length,
            file.LastWriteTimeUtc,
            tempFileName: null,
            plain,
            plain,
            p => progress?.Report(p.Maximum > 0 ? Math.Clamp(p.Ratio, 0, 1) : 0),
            cancellationToken).ConfigureAwait(false);

        await using (var content = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true))
        {
            await revision.WriteContentAsync(content, checksum, cancellationToken).ConfigureAwait(false);
        }

        await revision.FinishAsync(checksum, cancellationToken).ConfigureAwait(false);
        progress?.Report(1);
    }

    public async Task ReadyAsync(CancellationToken cancellationToken) => await clientAsync(cancellationToken).ConfigureAwait(false);

    public async Task<bool?> HasNameAsync(string folderId, string name, CancellationToken cancellationToken)
    {
        if (hasNameAsync is null)
        {
            return null;
        }

        // The browser's own client first, as for anything else asked here: it is made when first asked for, and what
        // looks at folders for the Drive page is made with it.
        await clientAsync(cancellationToken).ConfigureAwait(false);

        return await hasNameAsync(folderId, name, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DriveItem>> ListAsync(string folderId, CancellationToken cancellationToken)
    {
        var items = new List<DriveItem>();
        await foreach (var item in EnumerateAsync(folderId, cancellationToken).ConfigureAwait(false))
        {
            items.Add(item);
        }

        return items;
    }

    public async IAsyncEnumerable<DriveItem> EnumerateAsync(string folderId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var client = await clientAsync(cancellationToken).ConfigureAwait(false);
        await foreach (var info in client.EnumerateAsync(NodeInfo<string>.Directory().WithId(folderId), cancellationToken).ConfigureAwait(false))
        {
            if (info.Id is { Length: > 0 } id)
            {
                // Held (could not be read): shown, but with no name, size or time to show. Held with a name: in an
                // encrypted folder and not made by DA Drive for it, which the layer below shows as the Drive has it.
                yield return !info.IsHeld
                    ? ToItem(info, id, folderId)
                    : info.Name.Length > 0
                        ? info.Path == Encrypted.ForeignItems.ContentNotOursMark
                            ? ToItem(info, id, folderId) with { ContentNotOurs = true }
                            : ToItem(info, id, folderId) with { NotEncrypted = true }
                        : new DriveItem(id, folderId, "Unreadable item", info.Attributes.HasFlag(FileAttributes.Directory), null, null, Held: true);
            }
        }
    }

    public async Task<IReadOnlyList<string>> AncestryAsync(string id, CancellationToken cancellationToken)
    {
        var client = await clientAsync(cancellationToken).ConfigureAwait(false);
        var chain = new List<string>();
        for (var current = id; current is { Length: > 0 } && chain.Count < MaxDepth;)
        {
            chain.Add(current);
            var info = await CurrentAsync(client, current, cancellationToken).ConfigureAwait(false);
            current = info.ParentId;
        }

        return chain;
    }

    public async Task<string> CreateFolderAsync(string parentId, string name, CancellationToken cancellationToken)
    {
        var client = await clientAsync(cancellationToken).ConfigureAwait(false);
        var created = await client.CreateDirectoryAsync(NodeInfo<string>.Directory().WithParentId(parentId).WithName(name), cancellationToken).ConfigureAwait(false);

        return created.Id ?? throw new InvalidOperationException("The new folder has no ID");
    }

    public async Task RenameAsync(string id, string newName, CancellationToken cancellationToken)
    {
        var client = await clientAsync(cancellationToken).ConfigureAwait(false);
        var current = await CurrentAsync(client, id, cancellationToken).ConfigureAwait(false);

        await client.MoveAsync(current, NodeInfo<string>.Empty().WithParentId(current.ParentId).WithName(newName), cancellationToken).ConfigureAwait(false);
    }

    public async Task MoveAsync(string id, string newParentId, CancellationToken cancellationToken)
    {
        var client = await clientAsync(cancellationToken).ConfigureAwait(false);
        var current = await CurrentAsync(client, id, cancellationToken).ConfigureAwait(false);

        await client.MoveAsync(current, NodeInfo<string>.Empty().WithParentId(newParentId).WithName(current.Name), cancellationToken).ConfigureAwait(false);
    }

    public async Task TrashAsync(string id, CancellationToken cancellationToken)
    {
        var client = await clientAsync(cancellationToken).ConfigureAwait(false);
        var current = await CurrentAsync(client, id, cancellationToken).ConfigureAwait(false);

        // Proton's client moves to the Drive's trash; deleting for good is a different call, never made here.
        await client.DeleteAsync(current, cancellationToken).ConfigureAwait(false);
    }

    public Task UploadAsync(string localFilePath, string parentId, IProgress<double>? progress, CancellationToken cancellationToken) =>
        UploadAsAsync(localFilePath, Path.GetFileName(localFilePath), parentId, progress, cancellationToken);

    public async Task UploadAsAsync(string localFilePath, string name, string parentId, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var client = await clientAsync(cancellationToken).ConfigureAwait(false);
        var file = new FileInfo(localFilePath);

        // Chosen through a link (a file dialog gives the link's path): the file it leads to is what is uploaded, with
        // that file's size and time. A link's own are the link's, and the upload then failed its check of the content.
        if (file.LinkTarget is not null && file.ResolveLinkTarget(returnFinalTarget: true) is FileInfo target)
        {
            file = target;
        }

        // The SHA-1 lets Proton's client check that what reached the Drive is what was read here. If the file
        // changes in the meantime, the check fails and the upload with it, rather than storing a mix.
        var checksum = new FileContentChecksum { Sha1 = await Sha1Async(localFilePath, cancellationToken).ConfigureAwait(false) };

        var info = NodeInfo<string>.File()
            .WithParentId(parentId)
            .WithName(name)
            .WithSize(file.Length)
            .WithLastWriteTimeUtc(file.LastWriteTimeUtc);

        var plain = new PlainFile(file);

        await using var revision = await client.CreateFileAsync(
            info,
            tempFileName: null,
            plain,
            plain,
            p => progress?.Report(p.Maximum > 0 ? Math.Clamp(p.Ratio, 0, 1) : 0),
            cancellationToken).ConfigureAwait(false);

        await using (var content = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true))
        {
            await revision.WriteContentAsync(content, checksum, cancellationToken).ConfigureAwait(false);
        }

        await revision.FinishAsync(checksum, cancellationToken).ConfigureAwait(false);
        progress?.Report(1);
    }

    public async Task DownloadAsync(string id, string localFilePath, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var client = await clientAsync(cancellationToken).ConfigureAwait(false);
        var current = await CurrentAsync(client, id, cancellationToken).ConfigureAwait(false);
        await DownloadToAsync(client, current, localFilePath, progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A file's content, read through a client, to a local path that does not exist yet: it appears there only once
    /// complete, and never over something that is there.
    /// </summary>
    internal static async Task DownloadToAsync(IFileSystemClient<string> client, NodeInfo<string> current, string localFilePath, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(localFilePath)!, $".~{Path.GetFileName(localFilePath)}-download.tmp");
        var created = false;

        try
        {
            await using (var source = await client.OpenFileForReadingAsync(current, cancellationToken).ConfigureAwait(false))
            await using (var destination = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous,
            }))
            {
                created = true;

                // Proton's client checks the content against what the Drive says it should be as it goes.
                await source.CopyContentToAsync(new ProgressStream(destination, source.Size, progress), cancellationToken).ConfigureAwait(false);
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                destination.Flush(flushToDisk: true);
            }

            if (current.LastWriteTimeUtc != default)
            {
                File.SetLastWriteTimeUtc(temporary, current.LastWriteTimeUtc);
            }

            // Cancelled while the last of it was being written (the write itself cannot be interrupted): the user was
            // told it stopped, so the file does not turn up after all.
            cancellationToken.ThrowIfCancellationRequested();

            // Never over an existing file: the name must still be free when the download is complete.
            File.Move(temporary, localFilePath, overwrite: false);
        }
        finally
        {
            // Only ever the file this download made: a file of that name that was there before is not touched.
            if (created)
            {
                File.Delete(temporary);
            }
        }

        progress?.Report(1);
    }

    private static DriveItem ToItem(NodeInfo<string> info, string id, string folderId)
    {
        var isFolder = info.Attributes.HasFlag(FileAttributes.Directory);

        return new DriveItem(
            id,
            info.ParentId ?? folderId,
            info.Name,
            isFolder,
            isFolder || info.Size < 0 ? null : info.Size,
            info.LastWriteTimeUtc == default ? null : info.LastWriteTimeUtc);
    }

    private static async Task<ReadOnlyMemory<byte>> Sha1Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);

        // SHA-1 because that is the checksum Proton's Drive keeps; it guards against corruption, not tampering.
#pragma warning disable CA5350
        return await SHA1.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
#pragma warning restore CA5350
    }

    /// <summary>
    /// The item as it is now, read through the checked path: an item that cannot be decrypted or verified is refused,
    /// so nothing is moved, renamed, trashed or downloaded unless it checks out.
    /// </summary>
    internal static async Task<NodeInfo<string>> CurrentAsync(IFileSystemClient<string> client, string id, CancellationToken cancellationToken)
    {
        try
        {
            return await client.GetInfoAsync(NodeInfo<string>.Empty().WithId(id), cancellationToken).ConfigureAwait(false);
        }
        catch (FileSystemClientException<string> ex) when (ex.InnerException is CryptographicException)
        {
            // Proton's client says only "Unknown" here.
            throw new HeldItemException(ex.InnerException);
        }
    }

    /// <summary>A local file as the upload sees it: its times, and nothing extra (no thumbnail, no photo metadata).</summary>
    private sealed class PlainFile(FileInfo file) : IThumbnailProvider, IFileMetadataProvider
    {
        public DateTime CreationTimeUtc => file.CreationTimeUtc;

        public DateTime LastWriteTimeUtc => file.LastWriteTimeUtc;

        public Task<ReadOnlyMemory<byte>?> TryGetThumbnailAsync(int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);

        public Task<FileMetadata?> GetMetadataAsync() => Task.FromResult<FileMetadata?>(null);

        public Task<IReadOnlySet<PhotoTag>> GetPhotoTagsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlySet<PhotoTag>>(new HashSet<PhotoTag>());
    }

    /// <summary>Reports how much of a known total has been written through it.</summary>
    private sealed class ProgressStream(Stream inner, long total, IProgress<double>? progress) : Stream
    {
        private long _written;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            Advance(count);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            Advance(buffer.Length);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private void Advance(int count)
        {
            _written += count;
            if (total > 0)
            {
                progress?.Report(Math.Min(1, (double)_written / total));
            }
        }
    }
}

/// <summary>An item on the Drive that could not be read or verified: DA Drive leaves it as it is.</summary>
/// <summary>
/// Told of an item put back from the Drive's trash by this computer, as it is on the Drive now: implemented by the
/// layer on the Drive page's client that keeps note of what this computer does (change records).
/// </summary>
internal interface IRestoredItems
{
    void Restored(NodeInfo<string> now);
}

internal sealed class HeldItemException : Exception
{
    public HeldItemException()
        : base(Text)
    {
    }

    public HeldItemException(Exception innerException)
        : base(Text, innerException)
    {
    }

    public HeldItemException(string message)
        : base(message)
    {
    }

    public HeldItemException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    private static string Text => "This item could not be read or verified, so DA Drive leaves it as it is. It is listed on the Account page.";
}
