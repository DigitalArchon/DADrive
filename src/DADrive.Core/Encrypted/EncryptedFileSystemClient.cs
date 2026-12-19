// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.CompilerServices;
using DADrive.Encryption;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;
using Proton.Drive.Shared.Extensions;
using Proton.Drive.Shared.IO;

namespace DADrive.Core.Encrypted;

/// <summary>
/// Says which encrypted folder an item is in, for reading something of the item that the layers on a Drive client do
/// not read themselves (an older version of a file). Every layer above the one that knows passes the question down.
/// </summary>
internal interface IEncryptedPlaces
{
    /// <returns>The folder (its key null if this computer cannot open it), or null if the item is in no encrypted folder.</returns>
    ValueTask<EncryptedFolder?> FolderOfAsync(NodeInfo<string> info, CancellationToken cancellationToken);
}

/// <summary>Gives clients whose view of an encrypted folder is in plain (see <see cref="EncryptedFileSystemClient"/>).</summary>
internal sealed class EncryptedFileSystemClientFactory(IRemoteFileSystemClientFactory inner, IEncryptedFolders folders, IEncryptionWitness? witness) : IRemoteFileSystemClientFactory
{
    public IFileSystemClient<string> CreateClient(FileSystemClientParameters parameters) =>
        new EncryptedFileSystemClient(inner.CreateClient(parameters), folders, witness);
}

/// <summary>
/// The second layer of encryption, for encrypted folders: it sits right on Proton's client, below everything else DA
/// Drive has (the change journal, change records, the removal gate, the sync engine), so that all of those see plain
/// names and content, and Proton's client and servers see only what was encrypted with the folder's key.
/// </summary>
/// <remarks>
/// <para>Going to the Drive: names are encrypted, sizes turned into encrypted sizes, content encrypted as it is read.
/// Thumbnails, photo details and the plain content's SHA-1 are not passed on at all.</para>
/// <para>Coming from the Drive: names are decrypted, sizes turned back, content decrypted as it is written. An item
/// whose name does not decrypt, or whose size no encrypted file has, was not made by DA Drive for the folder: it is
/// shown as held (not synced, never taken as removed) and the witness is told. Content that does not open fails the
/// download with "try again later", before the engine gives the file its name.</para>
/// <para>The header file at the folder's top is left out of every listing. The folder's own name is plain.</para>
/// </remarks>
/// <param name="showsForeign">
/// For the Drive page: an item not made by DA Drive is listed held as ever, but with what the Drive has for it (its
/// name, size and time), so that the user can be shown what it is. The sync engine is never given that.
/// </param>
internal sealed class EncryptedFileSystemClient(IFileSystemClient<string> inner, IEncryptedFolders folders, IEncryptionWitness? witness, bool showsForeign = false)
    : FileSystemClientDecoratorBase<string>(inner), IEncryptedPlaces
{
    public override async IAsyncEnumerable<NodeInfo<string>> EnumerateAsync(NodeInfo<string> info, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var folder = info.Id is { Length: > 0 } id ? await folders.OfChildrenAsync(id, toChange: false, cancellationToken).ConfigureAwait(false) : folders.WhenUnknown;

        // The folder to list is named by its ID; its plain name and path stay here.
        var asked = folder is null ? info : info.Copy().WithName(string.Empty).WithPath(string.Empty);
        await foreach (var child in base.EnumerateAsync(asked, cancellationToken).ConfigureAwait(false))
        {
            if (folder is null || child.IsHeld)
            {
                yield return child;
                continue;
            }

            // An item inside the folder that gives the ID of an encrypted folder itself (this one, or another) is no
            // item of the folder's: an ID is the server's to choose, and everything asked about a folder's own ID is
            // answered as for the folder, whose name is plain and which has no content to decrypt. Not passed on at
            // all, not even held: nothing above this layer is to know an item by that ID.
            if (child.Id is { Length: > 0 } claimed && (claimed == folder.RootId || claimed == info.Id || folders.IsRoot(claimed)))
            {
                continue;
            }

            var isFolder = child.Attributes.HasFlag(FileAttributes.Directory);
            if (info.Id == folder.RootId && !isFolder && child.Name == FolderHeader.FileName)
            {
                if (child.Id is { Length: > 0 } headerId)
                {
                    Tell(w => w.Header(folder.RootId, headerId, listed: true));
                }

                continue;
            }

            if (ToPlain(child, folder, out var reason) is { } plain)
            {
                if (child.Id is { Length: > 0 } passed)
                {
                    Tell(w =>
                    {
                        w.Passed(folder.RootId, passed, content: false);
                        if (isFolder)
                        {
                            w.Inside(folder.RootId, passed);
                        }
                    });
                }

                yield return plain;
                continue;
            }

            if (child.Id is { Length: > 0 } foreign)
            {
                Tell(w => w.Foreign(folder.RootId, foreign, info.Id, reason, inFolderForSure: true));
            }

            // In a folder this computer cannot open, nothing can be told apart: all of it is held, and nameless.
            yield return showsForeign && !folder.Locked ? Shown(child, info.Id, folder, reason) : Held(child.Id, info.Id, isFolder);
        }
    }

    /// <summary>
    /// An item not made by DA Drive, held, with what the Drive has for it. Its name is in plain if it is one DA Drive
    /// encrypted (then it is the item's size or content that is not ours), else as it is on the Drive.
    /// </summary>
    private static NodeInfo<string> Shown(NodeInfo<string> onDrive, string? parentId, EncryptedFolder folder, ForeignReason reason) =>
        onDrive.Copy()
            .WithParentId(parentId)
            .WithName(ForeignItems.NameOf(onDrive, folder))
            .WithPath(reason == ForeignReason.Name ? string.Empty : ForeignItems.ContentNotOursMark)
            .WithSha1Digest(null)
            .AsHeld();

    public override async Task<NodeInfo<string>> GetInfoAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        if (info.Id is not { Length: > 0 } id)
        {
            return await base.GetInfoAsync(info, cancellationToken).ConfigureAwait(false);
        }

        if (folders.IsRoot(id))
        {
            // The encrypted folder itself: its own name is plain. It is a folder: anything else answered for its ID is
            // not it, and is not handed up as an item that needs no decrypting.
            var root = await base.GetInfoAsync(info, cancellationToken).ConfigureAwait(false);

            return root.IsHeld || root.Attributes.HasFlag(FileAttributes.Directory) ? root : throw NotMadeHere(id);
        }

        // With the parent at hand, the name asked about can be said as the Drive has it. Without, the answer's own
        // parent says where the item is; the name is then left out of the question (it is only a cross-check there).
        var asked = info.ParentId is { Length: > 0 } parent ? await folders.OfChildrenAsync(parent, toChange: false, cancellationToken).ConfigureAwait(false) : null;
        var fresh = await base.GetInfoAsync(asked is not null ? ToDrive(info, asked) : info.Copy().WithName(string.Empty), cancellationToken).ConfigureAwait(false);
        if (fresh.IsHeld)
        {
            return fresh;
        }

        var folder = asked ?? await folders.OfItemAsync(id, fresh.ParentId, toChange: false, cancellationToken).ConfigureAwait(false);
        if (folder is null)
        {
            return fresh;
        }

        if (folder.Locked)
        {
            // Not "an item DA Drive did not make": nothing in the folder can be told from here.
            throw LockedHere(id);
        }

        if (ToPlain(fresh, folder, out var reason) is { } plain)
        {
            Tell(w => w.Passed(folder.RootId, id, content: false));

            return plain;
        }

        Tell(w => w.Foreign(folder.RootId, id, fresh.ParentId ?? info.ParentId, reason, inFolderForSure: true));

        throw NotMadeHere(id);
    }

    public override async Task<NodeInfo<string>> CreateDirectoryAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        if (await OfNewChildAsync(info, cancellationToken).ConfigureAwait(false) is not { } folder)
        {
            return await base.CreateDirectoryAsync(info, cancellationToken).ConfigureAwait(false);
        }

        var made = await base.CreateDirectoryAsync(ToDrive(info, folder), cancellationToken).ConfigureAwait(false);
        ThrowIfNotANewItem(made.Id, info.ParentId, folder);
        if (made.Id is { Length: > 0 } madeId)
        {
            // Made in the folder, by this computer: in it, whatever is said of it later.
            Tell(w => w.Inside(folder.RootId, madeId));
        }

        return made.Copy().WithName(info.Name);
    }

    public override async Task<IDestinationRevision<string>> CreateFileAsync(
        NodeInfo<string> info,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Progress>? progressCallback,
        CancellationToken cancellationToken)
    {
        if (await OfNewChildAsync(info, cancellationToken).ConfigureAwait(false) is not { } folder)
        {
            return await base.CreateFileAsync(info, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken).ConfigureAwait(false);
        }

        if (info.Size < 0)
        {
            throw new FileSystemClientException<string>("The size of a file to encrypt must be known before it is uploaded", FileSystemErrorCode.Unknown, info.Id);
        }

        // Nothing of the file but its encrypted name, encrypted size and times goes down: no thumbnail, no photo details.
        var times = new TimesOnly(fileMetadataProvider);
        var upload = await base.CreateFileAsync(ToDrive(info, folder), tempFileName: null, times, times, progressCallback, cancellationToken).ConfigureAwait(false);

        return new EncryptingRevision(upload, folder, info.Name, info.Size, made => ThrowIfNotANewItem(made, info.ParentId, folder));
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
        ThrowIfAFoldersOwnId(info.Id);
        if (await OfItemAsync(info, toChange: true, cancellationToken).ConfigureAwait(false) is not { } folder)
        {
            return await base.CreateRevisionAsync(info, size, lastWriteTime, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken).ConfigureAwait(false);
        }

        if (size < 0)
        {
            throw new FileSystemClientException<string>("The size of a file to encrypt must be known before it is uploaded", FileSystemErrorCode.Unknown, info.Id);
        }

        ThrowIfTooLarge(size, info.Id);
        var times = new TimesOnly(fileMetadataProvider);
        var upload = await base.CreateRevisionAsync(ToDrive(info, folder), ContentFormat.EncryptedSize(size), lastWriteTime, tempFileName: null, times, times, progressCallback, cancellationToken).ConfigureAwait(false);

        return new EncryptingRevision(upload, folder, info.Name, size, _ => { });
    }

    public override async Task<ISourceRevision> OpenFileForReadingAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        ThrowIfAFoldersOwnId(info.Id);
        if (await OfItemAsync(info, toChange: false, cancellationToken).ConfigureAwait(false) is not { } folder)
        {
            return await base.OpenFileForReadingAsync(info, cancellationToken).ConfigureAwait(false);
        }

        var source = await base.OpenFileForReadingAsync(ToDrive(info, folder), cancellationToken).ConfigureAwait(false);
        if (!ContentFormat.TryPlainSize(source.Size, out var plainSize))
        {
            await source.DisposeAsync().ConfigureAwait(false);
            if (info.Id is { Length: > 0 } id)
            {
                Tell(w => w.Foreign(folder.RootId, id, info.ParentId, ForeignReason.Size, inFolderForSure: true));
            }

            throw NotMadeHere(info.Id);
        }

        return new DecryptingSource(source, folder, plainSize, opened =>
        {
            if (info.Id is { Length: > 0 } id)
            {
                Tell(w =>
                {
                    if (opened)
                    {
                        w.Passed(folder.RootId, id, content: true);
                    }
                    else
                    {
                        w.Foreign(folder.RootId, id, info.ParentId, ForeignReason.Content, inFolderForSure: true);
                    }
                });
            }
        });
    }

    public override async Task MoveAsync(NodeInfo<string> info, NodeInfo<string> destinationInfo, CancellationToken cancellationToken)
    {
        var (from, to) = await OfMoveAsync(info, destinationInfo, cancellationToken).ConfigureAwait(false);
        await base.MoveAsync(from is null ? info : ToDrive(info, from), to is null ? destinationInfo : ToDrive(destinationInfo, to), cancellationToken).ConfigureAwait(false);
    }

    public override async Task MoveAsync(IReadOnlyList<NodeInfo<string>> sourceNodes, NodeInfo<string> destinationInfo, CancellationToken cancellationToken)
    {
        // Several items to one folder: each keeps its name, so only the items' own details need saying as the Drive has them.
        var sources = new List<NodeInfo<string>>(sourceNodes.Count);
        EncryptedFolder? to = null;
        foreach (var source in sourceNodes)
        {
            (var from, to) = await OfMoveAsync(source, destinationInfo, cancellationToken).ConfigureAwait(false);
            sources.Add(from is null ? source : ToDrive(source, from));
        }

        await base.MoveAsync(sources, to is null ? destinationInfo : ToDrive(destinationInfo, to), cancellationToken).ConfigureAwait(false);
    }

    public override void SetInSyncState(NodeInfo<string> info)
    {
        // Nothing to say to the Drive (Proton's client does nothing with it); an item's plain details are not handed over.
    }

    public override async Task HydrateFileAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        ThrowIfAFoldersOwnId(info.Id);
        await base.HydrateFileAsync(await AsOnDriveAsync(info, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    public override async Task DeleteAsync(NodeInfo<string> info, CancellationToken cancellationToken) =>
        await base.DeleteAsync(await AsOnDriveAsync(info, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

    public override async Task DeletePermanentlyAsync(NodeInfo<string> info, CancellationToken cancellationToken) =>
        await base.DeletePermanentlyAsync(await AsOnDriveAsync(info, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);

    public override async Task DeleteRevisionAsync(NodeInfo<string> info, CancellationToken cancellationToken)
    {
        ThrowIfAFoldersOwnId(info.Id);
        await base.DeleteRevisionAsync(await AsOnDriveAsync(info, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// An encrypted folder has no content and no versions: only a file has. What is asked of a file under an encrypted
    /// folder's own ID is refused, where it would otherwise be done as for an item that is in no encrypted folder:
    /// its content read as it is, or written in plain.
    /// </summary>
    private void ThrowIfAFoldersOwnId(string? id)
    {
        if (id is { Length: > 0 } && folders.IsRoot(id))
        {
            throw NotMadeHere(id);
        }
    }

    /// <summary>
    /// What was just made in an encrypted folder is a new item: the ID the Drive answers with is not the folder's own,
    /// not that of the folder it was made in, and not another encrypted folder's. Such an answer is refused, not
    /// handed up as the new item's ID.
    /// </summary>
    private void ThrowIfNotANewItem(string? madeId, string? parentId, EncryptedFolder folder)
    {
        if (madeId is { Length: > 0 } id && (id == folder.RootId || id == parentId || folders.IsRoot(id)))
        {
            throw NotMadeHere(id);
        }
    }

    /// <summary>An item's details as the Drive has them: its name encrypted, a file's size the encrypted size.</summary>
    /// <exception cref="FileSystemClientException{TId}">The name is not one an encrypted folder can hold.</exception>
    internal static NodeInfo<string> ToDrive(NodeInfo<string> info, EncryptedFolder folder)
    {
        if (folder.Locked)
        {
            // Nothing is said to the Drive about an item in a folder whose key is not here: whatever went there from
            // this computer would be a plain item in an encrypted folder.
            throw LockedHere(info.Id);
        }

        // The path is where the item is on this computer, in plain: no part of what the Drive's client is told.
        var onDrive = info.Copy().WithSha1Digest(null).WithPath(string.Empty);
        if (info.Name.Length > 0)
        {
            if (!NameCipher.CanEncrypt(info.Name))
            {
                throw DADrive.Sync.Safety.Refusal.Of("The name is longer than an encrypted folder can hold, or is not a name", FileSystemErrorCode.InvalidName, info.Id);
            }

            onDrive = onDrive.WithName(folder.Names.Encrypt(info.Name));
        }

        if (info.Attributes.HasFlag(FileAttributes.Directory) || info.Size < 0)
        {
            return onDrive;
        }

        ThrowIfTooLarge(info.Size, info.Id);

        return onDrive.WithSize(ContentFormat.EncryptedSize(info.Size));
    }

    /// <summary>A file larger than the format holds (4 EiB) is refused as a file, in the way the engine expects a refusal.</summary>
    private static void ThrowIfTooLarge(long size, string? id)
    {
        if (size > ContentFormat.LargestPlainSize)
        {
            throw DADrive.Sync.Safety.Refusal.Of("The file is larger than an encrypted folder can hold", FileSystemErrorCode.Unknown, id);
        }
    }

    /// <summary>An item's details in plain, or null if the item is not one DA Drive made for the folder.</summary>
    internal static NodeInfo<string>? ToPlain(NodeInfo<string> onDrive, EncryptedFolder folder, out ForeignReason reason)
    {
        reason = ForeignReason.Name;
        if (!folder.Names.TryDecrypt(onDrive.Name, out var name))
        {
            return null;
        }

        // The SHA-1 the Drive holds is of the encrypted content: of no use above. The encryption checks the content itself.
        var plain = onDrive.Copy().WithName(name).WithSha1Digest(null);
        if (onDrive.Attributes.HasFlag(FileAttributes.Directory) || onDrive.Size < 0)
        {
            return plain;
        }

        reason = ForeignReason.Size;

        return ContentFormat.TryPlainSize(onDrive.Size, out var size) ? plain.WithSize(size) : null;
    }

    /// <summary>What is said of anything asked of a folder this computer cannot open.</summary>
    internal const string LockedText = "This is an encrypted folder that this computer cannot open (it has no DA Drive code, or not the code the folder was made with): nothing in it can be read or changed from here";

    internal static FileSystemClientException<string> LockedHere(string? id) => DADrive.Sync.Safety.Refusal.Of(LockedText, FileSystemErrorCode.UnauthorizedAccess, id);

    internal static NodeInfo<string> Held(string? id, string? parentId, bool isFolder) =>
        (isFolder ? NodeInfo<string>.Directory() : NodeInfo<string>.File()).WithId(id).WithParentId(parentId).AsHeld();

    /// <summary>"Try again later": the engine leaves its own records as they are, and nothing is written or removed.</summary>
    internal static FileSystemClientException<string> NotMadeHere(string? id) =>
        DADrive.Sync.Safety.Refusal.Of("The item was not made by DA Drive for this encrypted folder, or was changed since", FileSystemErrorCode.IntegrityFailure, id);

    private async ValueTask<EncryptedFolder?> OfNewChildAsync(NodeInfo<string> info, CancellationToken cancellationToken) =>
        info.ParentId is { Length: > 0 } parent ? await folders.OfChildrenAsync(parent, toChange: true, cancellationToken).ConfigureAwait(false) : folders.WhenUnknown;

    /// <summary>
    /// The encrypted folder an item is in, or null in none: for reading something of the item that this layer does
    /// not read itself (an older version of a file). As for any read, where the item is cannot be made out for sure
    /// only by refusing.
    /// </summary>
    public ValueTask<EncryptedFolder?> FolderOfAsync(NodeInfo<string> info, CancellationToken cancellationToken) => OfItemAsync(info, toChange: false, cancellationToken);

    private async ValueTask<EncryptedFolder?> OfItemAsync(NodeInfo<string> info, bool toChange, CancellationToken cancellationToken)
    {
        if (info.Id is { Length: > 0 } id && folders.IsRoot(id))
        {
            return null;
        }

        if (info.Id is { Length: > 0 } known)
        {
            return await folders.OfItemAsync(known, info.ParentId, toChange, cancellationToken).ConfigureAwait(false);
        }

        return info.ParentId is { Length: > 0 } parent ? await folders.OfChildrenAsync(parent, toChange, cancellationToken).ConfigureAwait(false) : folders.WhenUnknown;
    }

    /// <summary>Tells the witness, whose trouble is never the engine's: a listing or a download does not fail for it.</summary>
    private void Tell(Action<IEncryptionWitness> what)
    {
        if (witness is null)
        {
            return;
        }

        try
        {
            what(witness);
        }
        catch (Exception)
        {
            // Nothing to do about it here, and nothing of the call depends on it.
        }
    }

    private async ValueTask<NodeInfo<string>> AsOnDriveAsync(NodeInfo<string> info, CancellationToken cancellationToken) =>
        await OfItemAsync(info, toChange: true, cancellationToken).ConfigureAwait(false) is { } folder ? ToDrive(info, folder) : info;

    /// <summary>
    /// The encrypted folder an item is in and the one it is to go to. They must be the same (or none): an item moved
    /// across an encrypted folder's edge would be a plain one inside, an encrypted one outside, or one under another
    /// folder's key. Downloading and uploading is the way across.
    /// </summary>
    private async ValueTask<(EncryptedFolder? From, EncryptedFolder? To)> OfMoveAsync(NodeInfo<string> info, NodeInfo<string> destinationInfo, CancellationToken cancellationToken)
    {
        var from = await OfItemAsync(info, toChange: true, cancellationToken).ConfigureAwait(false);
        var to = destinationInfo.ParentId is { Length: > 0 } parent
            ? await folders.OfChildrenAsync(parent, toChange: true, cancellationToken).ConfigureAwait(false)
            : from;
        if (from?.RootId != to?.RootId)
        {
            throw DADrive.Sync.Safety.Refusal.Of(
                "An item cannot be moved into or out of an encrypted folder: it would be left in the wrong form there",
                FileSystemErrorCode.UnauthorizedAccess,
                info.Id);
        }

        return (from, to);
    }

    /// <summary>Passes on a file's times and nothing else of it: an encrypted folder's files have no thumbnails and no photo details.</summary>
    private sealed class TimesOnly(IFileMetadataProvider times) : IThumbnailProvider, IFileMetadataProvider
    {
        public DateTime CreationTimeUtc => times.CreationTimeUtc;

        public DateTime LastWriteTimeUtc => times.LastWriteTimeUtc;

        public Task<ReadOnlyMemory<byte>?> TryGetThumbnailAsync(int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);

        public Task<FileMetadata?> GetMetadataAsync() => Task.FromResult<FileMetadata?>(null);

        public Task<IReadOnlySet<PhotoTag>> GetPhotoTagsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlySet<PhotoTag>>(new HashSet<PhotoTag>());
    }

    /// <summary>An upload whose content is encrypted as the uploader reads it.</summary>
    /// <param name="checkMade">Given the ID the Drive answers with for what was uploaded; throws if it is not one a new item can have.</param>
    private sealed class EncryptingRevision(IDestinationRevision<string> upload, EncryptedFolder folder, string plainName, long plainSize, Action<string?> checkMade) : IDestinationRevision<string>
    {
        private readonly byte[] _encryptedSha1 = new byte[System.Security.Cryptography.SHA1.HashSizeInBytes];
        private FileContentChecksum EncryptedChecksum => new() { Sha1 = _encryptedSha1 };

        public NodeInfo<string> FileInfo => InPlain(upload.FileInfo);

        public NodeInfo<string> BackupInfo
        {
            get => upload.BackupInfo;
            set => upload.BackupInfo = value;
        }

        public bool ImmediateHydrationRequired => upload.ImmediateHydrationRequired;

        // The SHA-1 the engine could hand over is of the plain content: not passed on, so not worth working out.
        public bool ChecksumVerificationEnabled => false;

        public bool CanGetContentStream => false;

        public Stream GetContentStream() => throw new NotSupportedException("An encrypted upload is read from the file, not written to");

        public async Task WriteContentAsync(Stream source, FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
        {
            // The plain content's SHA-1, when the uploader worked it out before reading (the Drive page does): what is
            // read is held against it. Proton's client compares an upload with it, but here it is given the encrypted
            // content, which has no such SHA-1 to compare: only the size was left, and a rewrite of the same size during
            // the read went up as a file that never existed (sync-failure review of 6 December, item 95).
            using var hashing = expectedChecksum.Sha1 is null ? null : new HashingReadStream(source);

            // The source is the engine's to close. The plain SHA-1 is held against the file once it has been read whole,
            // before its last segment goes to the uploader: Proton's client makes the version inside the write, so a
            // look after it found the Drive already holding a version of a file that never was (review of 01a6a8d,
            // finding 3).
            var encrypting = new EncryptingReadStream(hashing ?? source, folder.Key, plainSize, leaveOpen: true)
            {
                WholeAsExpected = hashing is null ? null : () => hashing.Matches(expectedChecksum.Sha1!.Value.Span),
            };
            await using (encrypting.ConfigureAwait(false))
            {
                try
                {
                    // Proton asks for the digest after the last block. Hash the bytes passing
                    // into its uploader, including the header and tags, once across any retries.
                    using var encrypted = new HashingReadStream(encrypting, _encryptedSha1);
                    await upload.WriteContentAsync(encrypted, EncryptedChecksum, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (encrypting.HasFailed && ex is not OperationCanceledException)
                {
                    // The file changed under the upload (whatever the uploader made of the failed read): the engine takes
                    // it up again, as a new upload with a new salt.
                    throw Changed();
                }
            }

            if (hashing is not null && !hashing.Matches(expectedChecksum.Sha1!.Value.Span))
            {
                // Already seen before the last segment went (WholeAsExpected): kept as a second look.
                throw Changed();
            }

            FileSystemClientException<string> Changed() =>
                new("The file changed while it was being encrypted for upload", FileSystemErrorCode.TransferAbortedDueToFileChange, upload.FileInfo.Id);
        }

        public async Task<NodeInfo<string>> FinishAsync(FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
        {
            var finished = await upload.FinishAsync(EncryptedChecksum, cancellationToken).ConfigureAwait(false);
            checkMade(finished.Id);

            return InPlain(finished);
        }

        public ValueTask DisposeAsync() => upload.DisposeAsync();

        private NodeInfo<string> InPlain(NodeInfo<string> onDrive) => onDrive.Copy().WithName(plainName).WithSize(plainSize).WithSha1Digest(null);
    }

    /// <summary>A download whose content is decrypted as it is written, and counts as arrived only once it opened to its end.</summary>
    /// <param name="ended">Told how a download ended: opened to its end, or not opened.</param>
    private sealed class DecryptingSource(ISourceRevision source, EncryptedFolder folder, long plainSize, Action<bool> ended) : ISourceRevision
    {
        public long Size => plainSize;

        public bool CanGetContentStream => source.CanGetContentStream;

        public CancellationToken AbortionToken => source.AbortionToken;

        public DateTime CreationTimeUtc => source.CreationTimeUtc;

        public DateTime LastWriteTimeUtc => source.LastWriteTimeUtc;

        // The Drive's SHA-1 is of the encrypted content. The engine is given none: the encryption checks every byte,
        // and the encrypted content is held against that SHA-1 here, as it comes (CopyContentToAsync).
        public Task<FileContentChecksum> GetContentChecksumAsync(CancellationToken cancellationToken) => Task.FromResult(FileContentChecksum.Empty);

        public Stream GetContentStream() => new DecryptingReadStream(source.GetContentStream(), folder.Key, source.Size);

        public Task CheckReadabilityAsync(CancellationToken cancellationToken) => source.CheckReadabilityAsync(cancellationToken);

        public async Task CopyContentToAsync(Stream destination, CancellationToken cancellationToken)
        {
            // The destination is the engine's to close.
            var decrypting = new DecryptingWriteStream(destination, folder.Key);
            await using (decrypting.ConfigureAwait(false))
            {
                try
                {
                    // That it opens with the folder's key to its end says it is a whole file of this folder's. It
                    // does not say it is this version of this file: an earlier version opens as well, and a server
                    // can hand out its blocks for the current one. What came is therefore also held against the SHA-1
                    // of the encrypted content in the version's signed details, as a plain download is against its own.
                    var signed = await source.GetContentChecksumAsync(cancellationToken).ConfigureAwait(false);
                    using var came = new Backend.Sha1WriteStream(decrypting, Backend.Sha1WriteStream.AtMostFor(source.Size));
                    await source.CopyContentToAsync(came, cancellationToken).ConfigureAwait(false);
                    await decrypting.CompleteAsync(cancellationToken).ConfigureAwait(false);
                    if (!came.Matches(signed.Sha1))
                    {
                        // It opened with the folder's key, so DA Drive made it: another version of the file, handed out
                        // for this one. Refused as a plain download's is, and not called content DA Drive did not make,
                        // which offered "move to the trash": that removes a genuine file on every computer.
                        throw new FileSystemClientException("The content that came is not what was signed for this version of the file", FileSystemErrorCode.IntegrityFailure);
                    }

                    ended(true);
                }
                catch (Exception ex) when (decrypting.HasRefused && ex is not OperationCanceledException)
                {
                    // Whatever the downloader made of the failed write: the content is not this folder's, or not whole.
                    ended(false);

                    throw new FileSystemClientException("The content on the Drive does not open with this encrypted folder's key", FileSystemErrorCode.IntegrityFailure);
                }
            }
        }

        public bool TryGetFileHasChanged(out bool hasChanged) => source.TryGetFileHasChanged(out hasChanged);

        // Whatever the Drive holds beside the content was not put there by DA Drive: none of it is passed up.
        public Task<ReadOnlyMemory<byte>?> TryGetThumbnailAsync(int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken) =>
            Task.FromResult<ReadOnlyMemory<byte>?>(null);

        public Task<FileMetadata?> GetMetadataAsync() => Task.FromResult<FileMetadata?>(null);

        public Task<IReadOnlySet<PhotoTag>> GetPhotoTagsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlySet<PhotoTag>>(new HashSet<PhotoTag>());

        public void Dispose() => source.Dispose();

        public ValueTask DisposeAsync() => source.DisposeAsync();
    }
}

/// <summary>
/// Passes a stream's content on as it is read, and works out its SHA-1 on the way: each byte once, the first time it is
/// read, from the start on (a reader may go back to the start and read again; what it reads then is not counted twice).
/// </summary>
internal sealed class HashingReadStream(Stream inner, byte[]? completedSha1 = null) : Stream
{
    private readonly System.Security.Cryptography.IncrementalHash _sha1 = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA1);

    // From where the content stands when it is handed over.
    private long _position = inner.CanSeek ? inner.Position : 0;
    private long _hashed = inner.CanSeek ? inner.Position : 0;
    private bool _gap;

    /// <summary>Whether what was read, from the start to the end, has this SHA-1. Not if part of it was never read in turn.</summary>
    public bool Matches(ReadOnlySpan<byte> sha1) => !_gap && _hashed == _position && _sha1.GetCurrentHash().AsSpan().SequenceEqual(sha1);

    public override bool CanRead => true;

    public override bool CanSeek => inner.CanSeek;

    public override bool CanWrite => false;

    public override long Length => inner.Length;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var read = inner.Read(buffer);
        Take(buffer[..read]);

        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Take(buffer.Span[..read]);

        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override long Seek(long offset, SeekOrigin origin)
    {
        _position = inner.Seek(offset, origin);

        return _position;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _sha1.Dispose();
        }

        base.Dispose(disposing);
    }

    private void Take(ReadOnlySpan<byte> read)
    {
        var start = _position;
        _position += read.Length;
        if (start > _hashed)
        {
            // Read past what was hashed: what lies between was never seen.
            _gap = true;

            return;
        }

        if (_position > _hashed)
        {
            _sha1.AppendData(read[(int)(_hashed - start)..]);
            _hashed = _position;
            if (completedSha1 is not null && !_gap && _hashed == inner.Length)
            {
                _sha1.GetCurrentHash(completedSha1);
            }
        }
    }
}
