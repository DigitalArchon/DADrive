// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers;
using DADrive.Ipc;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;
using Proton.Drive.Shared.IO;
using Proton.Sdk;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// The in-app Drive browser on Proton's remote file system client, the same one the sync engine uses. Every change
/// is made against what the Drive holds at that moment: the item is looked up first, and Proton's client refuses
/// to act if it changed in between.
/// </summary>
/// <param name="clientAsync">Gives the client once there is a started session to use it with.</param>
/// <param name="hasNameAsync">Asks whether a folder holds something of a name, without reading the folder.</param>
/// <param name="versions">Lists and fetches the versions the Drive keeps of a file.</param>
internal sealed partial class ProtonDriveBrowser(
    Func<CancellationToken, Task<IFileSystemClient<string>>> clientAsync,
    Func<string, string, CancellationToken, Task<bool>>? hasNameAsync = null,
    IDriveVersions? versions = null,
    IDriveTrash? trash = null,
    Func<string, CancellationToken, Task<string?>>? documentKindAsync = null,
    ProtonDriveSharing? sharing = null,
    ProtonDocsReader? docs = null,
    ProtonPhotos? photos = null,
    Func<string, IFileSystemClient<string>>? computerClient = null,
    string? myShare = null, string? myRoot = null) : IDriveBrowser
{
    /// <summary>Proton Photos, for the IDs that are its (see <see cref="ProtonPhotos.Owns"/>).</summary>
    internal ProtonPhotos Photos => photos ?? throw new NotSupportedException("This Drive has no Photos");

    public async Task<DocumentContent> ReadDocumentAsync(string id, CancellationToken cancellationToken)
    {
        if (docs is null || IsSharedWithMe(id))
        {
            throw new NotSupportedException("Only Proton Docs of your own Drive are read here");
        }

        await clientAsync(cancellationToken).ConfigureAwait(false);
        return await docs.ReadAsync(id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<DriveLink?> GetLinkAsync(string id, CancellationToken cancellationToken)
    {
        await clientAsync(cancellationToken).ConfigureAwait(false);

        return sharing is null ? null : await sharing.GetLinkAsync(id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<DriveLink> CreateLinkAsync(string id, DateTime? expiresUtc, string? password, CancellationToken cancellationToken)
    {
        await clientAsync(cancellationToken).ConfigureAwait(false);

        return await Sharing().CreateLinkAsync(id, expiresUtc, password, cancellationToken).ConfigureAwait(false);
    }

    public async Task<DriveLink> UpdateLinkAsync(string id, DateTime? expiresUtc, string? password, bool keepExpiry, bool keepPassword, CancellationToken cancellationToken)
    {
        await clientAsync(cancellationToken).ConfigureAwait(false);

        return await Sharing().UpdateLinkAsync(id, expiresUtc, password, keepExpiry, keepPassword, cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveLinkAsync(string id, CancellationToken cancellationToken)
    {
        await clientAsync(cancellationToken).ConfigureAwait(false);
        await Sharing().RemoveLinkAsync(id, cancellationToken).ConfigureAwait(false);
    }

    public async Task StopSharingAsync(string id, CancellationToken cancellationToken)
    {
        await clientAsync(cancellationToken).ConfigureAwait(false);
        await Sharing().StopSharingAsync(id, cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<string> EnumerateSharedAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (sharing is null)
        {
            yield break;
        }

        await clientAsync(cancellationToken).ConfigureAwait(false);
        await foreach (var id in sharing.EnumerateSharedAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return id;
        }
    }

    public async Task<DrivePerson> InviteAsync(string id, string email, bool editor, CancellationToken cancellationToken)
    {
        await clientAsync(cancellationToken).ConfigureAwait(false);

        return await Sharing().InviteAsync(id, email, editor, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DrivePerson>> PeopleAsync(string id, CancellationToken cancellationToken)
    {
        await clientAsync(cancellationToken).ConfigureAwait(false);

        return sharing is null ? [] : await sharing.PeopleAsync(id, cancellationToken).ConfigureAwait(false);
    }

    public async Task RemovePersonAsync(string id, DrivePerson person, CancellationToken cancellationToken)
    {
        await clientAsync(cancellationToken).ConfigureAwait(false);
        await Sharing().RemovePersonAsync(id, person, cancellationToken).ConfigureAwait(false);
    }

    public async Task ChangeRoleAsync(string id, DrivePerson person, bool editor, CancellationToken cancellationToken)
    {
        await clientAsync(cancellationToken).ConfigureAwait(false);
        await Sharing().ChangeRoleAsync(id, person, editor, cancellationToken).ConfigureAwait(false);
    }

    public async Task ResendInvitationAsync(string id, string invitationId, CancellationToken cancellationToken)
    {
        await clientAsync(cancellationToken).ConfigureAwait(false);
        await Sharing().ResendInvitationAsync(id, invitationId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DriveInvitation>> InvitationsAsync(CancellationToken cancellationToken)
    {
        await clientAsync(cancellationToken).ConfigureAwait(false);

        return sharing is null ? [] : await sharing.InvitationsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DriveInvitation>> InvitationsAsync(IReadOnlyDictionary<string, DriveInvitation> known, CancellationToken cancellationToken)
    {
        await clientAsync(cancellationToken).ConfigureAwait(false);

        return sharing is null ? [] : await sharing.InvitationsAsync(cancellationToken, known).ConfigureAwait(false);
    }

    public async Task AcceptInvitationAsync(string invitationId, string token, CancellationToken cancellationToken)
    {
        await clientAsync(cancellationToken).ConfigureAwait(false);
        await Sharing().AcceptInvitationAsync(invitationId, token, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeclineInvitationAsync(string invitationId, CancellationToken cancellationToken)
    {
        await clientAsync(cancellationToken).ConfigureAwait(false);
        await Sharing().DeclineInvitationAsync(invitationId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DriveItem>> SharedWithMeAsync(CancellationToken cancellationToken)
    {
        await clientAsync(cancellationToken).ConfigureAwait(false);

        return sharing is null ? [] : await sharing.SharedWithMeItemsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task LeaveSharedAsync(string id, CancellationToken cancellationToken)
    {
        await clientAsync(cancellationToken).ConfigureAwait(false);
        await Sharing().LeaveAsync(id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// An item of another's Drive, shared with the user: its ID is "volume~item", where the user's own are an item's ID
    /// alone (Proton's IDs never hold "~"). Read through Proton's own client, which opens it with the share's key.
    /// </summary>
    internal static bool IsSharedWithMe(string id) => id.Contains('~', StringComparison.Ordinal);

    private ProtonDriveSharing Sharing() => sharing ?? throw new NotSupportedException("This Drive cannot share");

    public Task<string?> DocumentKindAsync(string id, CancellationToken cancellationToken) =>
        documentKindAsync is null || ProtonPhotos.Owns(id) ? Task.FromResult<string?>(null) : documentKindAsync(id, cancellationToken);

    /// <summary>Deeper than any real Drive; the server could otherwise describe a loop.</summary>
    private const int MaxDepth = 256;

    /// <summary>
    /// What is in the trash, as Proton has it: nothing is asked of the Drive for an item beyond its own details, so a
    /// trash of thousands is listed in the time its details take. Where an item was is asked when it is wanted (its
    /// parent is given), and a name from an encrypted folder is opened by whoever holds the folders' keys.
    /// </summary>
    public async IAsyncEnumerable<DriveItem> EnumerateTrashAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (trash is null)
        {
            yield break;
        }

        await clientAsync(cancellationToken).ConfigureAwait(false);
        await foreach (var node in trash.EnumerateAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return node.Name is { } name
                ? new DriveItem(node.Id, node.ParentId ?? string.Empty, name, node.IsFolder, node.IsFolder ? null : node.Size, node.ModifiedUtc, TrashedUtc: node.TrashedUtc)
                : new DriveItem(node.Id, node.ParentId ?? string.Empty, "Unreadable item", node.IsFolder, null, null, Held: true, TrashedUtc: node.TrashedUtc);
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
                    await noting.RestoredAsync(await CurrentAsync(client, id, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is FileSystemClientException or HeldItemException or CryptographicException)
                {
                }
            }
        }

        return [.. failed.Select(f => new TrashFailure(f.Id, Failures.DescribeRestore(f.Error)))];
    }

    public async Task MadeHereAsync(DriveItem folder, CancellationToken cancellationToken)
    {
        if (await clientAsync(cancellationToken).ConfigureAwait(false) is IRestoredItems noting)
        {
            await noting.MadeHereAsync(NodeInfo<string>.Directory().WithId(folder.Id).WithParentId(folder.ParentId).WithName(folder.Name), cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyDictionary<string, DateTime?>?> TrashedNowAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        if (trash is null)
        {
            return null;
        }

        await clientAsync(cancellationToken).ConfigureAwait(false);
        var read = await trash.ReadAsync(ids, cancellationToken).ConfigureAwait(false);
        var now = new Dictionary<string, DateTime?>(StringComparer.Ordinal);
        foreach (var node in read)
        {
            now.TryAdd(node.Id, node.TrashedUtc);
        }

        return now;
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

    public async Task<IReadOnlyDictionary<string, DriveItemTimes>?> ItemTimesAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        if (versions is null)
        {
            return null;
        }

        await clientAsync(cancellationToken).ConfigureAwait(false);

        return await versions.TimesAsync(ids, cancellationToken).ConfigureAwait(false);
    }

    public async Task<VersionLimits?> VersionLimitsAsync(CancellationToken cancellationToken)
    {
        if (versions is null)
        {
            return null;
        }

        await clientAsync(cancellationToken).ConfigureAwait(false);

        return await versions.LimitsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<DriveVersionList?> ListVersionsAsync(string fileId, CancellationToken cancellationToken)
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

    public async Task DownloadVersionAsync(string fileId, string versionId, string localFilePath, IProgress<double>? progress, CancellationToken cancellationToken, Action<string, long>? named = null, DateTime? lastWriteTimeUtc = null, long? expectedSize = null)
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

        await DownloadRevisionAsync(versions, fileId, versionId, key, localFilePath, progress, cancellationToken, named, lastWriteTimeUtc, expectedSize).ConfigureAwait(false);
    }

    /// <summary>
    /// The versions of a file that is in the Drive's trash now, by itself or in a folder there. Proton's sync client takes
    /// such an item for one that is not there, so <see cref="ListVersionsAsync"/> cannot list them; the Drive's own
    /// request for a file's versions is made all the same, once Proton's SDK says the file is in the trash.
    /// </summary>
    public async Task<DriveVersionList?> ListTrashedVersionsAsync(string fileId, CancellationToken cancellationToken)
    {
        if (versions is null || !await IsTrashedFileAsync(fileId, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return await versions.ListAsync(fileId, currentVersionId: null, cancellationToken).ConfigureAwait(false);
    }

    public async Task DownloadTrashedVersionAsync(string fileId, string versionId, DADrive.Encryption.FolderKey? key, string localFilePath, IProgress<double>? progress, CancellationToken cancellationToken, Action<string, long>? named = null, DateTime? lastWriteTimeUtc = null, long? expectedSize = null)
    {
        if (versions is null)
        {
            throw new NotSupportedException("This Drive keeps no versions");
        }

        if (!await IsTrashedFileAsync(fileId, cancellationToken).ConfigureAwait(false))
        {
            throw new DADrive.Ipc.ServiceException("The file is no longer in the trash. Its location must be checked again.");
        }

        await DownloadRevisionAsync(versions, fileId, versionId, key, localFilePath, progress, cancellationToken, named, lastWriteTimeUtc, expectedSize).ConfigureAwait(false);
    }

    /// <summary>Whether a file is in the trash now, by itself or in a folder there (read and checked as any item in it is).</summary>
    private async Task<bool> IsTrashedFileAsync(string fileId, CancellationToken cancellationToken)
    {
        if (trash is null || IsSharedWithMe(fileId))
        {
            return false;
        }

        await clientAsync(cancellationToken).ConfigureAwait(false);

        return await trash.HoldsFileAsync(fileId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// One version of a file, by the Drive's name for it, to a local path that does not exist yet: checked as it comes,
    /// decrypted with <paramref name="key"/> where the file is in an encrypted folder, and given its name only once whole.
    /// </summary>
    private static async Task DownloadRevisionAsync(IDriveVersions versions, string fileId, string versionId, DADrive.Encryption.FolderKey? key, string localFilePath, IProgress<double>? progress, CancellationToken cancellationToken, Action<string, long>? named, DateTime? lastWriteTimeUtc, long? expectedSize = null)
    {
        var temporary = DownloadTemporary.For(localFilePath);
        var created = false;
        var hasName = false;
        string digest;
        long length;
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

                // Never more than the disk has room for, as for the file itself: a version has no size said here.
                using var guarded = new Sha1WriteStream(destination, atMost: null, DiskRoom.For(temporary));
                if (key is null)
                {
                    await versions.DownloadAsync(fileId, versionId, guarded, progress, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    try
                    {
                        using var decrypting = new DADrive.Encryption.DecryptingWriteStream(guarded, key);
                        await versions.DownloadAsync(fileId, versionId, decrypting, progress, cancellationToken).ConfigureAwait(false);

                        // Only now is it whole: what came before the end is this file's content, but perhaps not all of it.
                        await decrypting.CompleteAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (DADrive.Encryption.ContentNotOpenedException)
                    {
                        throw Encrypted.EncryptedFileSystemClient.NotMadeHere(fileId);
                    }
                }

                // What was written, in plain: what a folder download knows the file by when it is resumed.
                digest = Convert.ToHexStringLower(guarded.Digest());
                length = guarded.Written;
                if (expectedSize is { } recorded && length != recorded)
                {
                    throw new VersionNotAsRecordedException(length, recorded);
                }
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                destination.Flush(flushToDisk: true);
            }

            if (lastWriteTimeUtc is { } time)
            {
                File.SetLastWriteTimeUtc(temporary, time);
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Never over an existing file: the name must still be free when the download is complete.
            DownloadTemporary.GiveName(temporary, localFilePath, () =>
            {
                hasName = true;
                named?.Invoke(digest, length);
            });
        }
        finally
        {
            // Only while it is still the temporary: once named, whatever has that name by now is not this download's.
            if (created && !hasName)
            {
                File.Delete(temporary);
            }
        }

        progress?.Report(1);
    }

    public async Task<string?> UploadNewVersionAsync(string fileId, string localFilePath, IProgress<double>? progress, CancellationToken cancellationToken, string? over = null)
    {
        // Not checked against over: that is for putting a sync folder back, and sync folders are on the user's own Drive.
        if (IsSharedWithMe(fileId)) return await Sharing().UploadSharedAsync(fileId, localFilePath, Path.GetFileName(localFilePath), true, progress, cancellationToken).ConfigureAwait(false);
        var client = await clientAsync(cancellationToken).ConfigureAwait(false);
        var current = await CurrentAsync(client, fileId, cancellationToken).ConfigureAwait(false);

        // Checked against the file as it is read here; Proton's client refuses if it changes after that.
        if (over is not null && current.RevisionId != over)
        {
            throw new DADrive.Ipc.ServiceException(IDriveBrowser.ChangedSince);
        }
        var file = new FileInfo(localFilePath);
        var checksum = new FileContentChecksum { Sha1 = await Sha1Async(localFilePath, progress as IFileProgress, cancellationToken).ConfigureAwait(false) };
        await using var content = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        var plain = new PlainFile(file, content);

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

        await revision.WriteContentAsync(TransferPause.For(content, content.Length, progress), checksum, cancellationToken).ConfigureAwait(false);

        var made = await revision.FinishAsync(checksum, cancellationToken).ConfigureAwait(false);
        progress?.Report(1);

        return made.RevisionId is { Length: > 0 } id ? id : null;
    }

    private readonly Lock _videoLock = new();
    private readonly List<VideoReader> _videos = [];

    internal async Task<byte[]?> PreviewAsync(string id, CancellationToken token)
    {
        await clientAsync(token).ConfigureAwait(false);
        if (IsSharedWithMe(id)) return null;
        var uid = ProtonPhotos.Owns(id) ? await Photos.PhotoUidAsync(id, token).ConfigureAwait(false) : Sharing().OwnUid(id);
        return await Sharing().PreviewAsync(uid, token).ConfigureAwait(false);
    }

    internal async Task<VideoReader?> OpenMountedVideoAsync(string id, string revision, long size, CancellationToken token)
    {
        var client = await clientAsync(token).ConfigureAwait(false);
        if (IsSharedWithMe(id) || ProtonPhotos.Owns(id)
            || (await CurrentAsync(client, id, token).ConfigureAwait(false)).RevisionId != revision)
        {
            throw new ServiceException("The file has changed. Wait for the folder to sync and open it again.");
        }

        var uid = Sharing().OwnUid(id);
        var sdk = Sharing().Client();
        if (await sdk.GetNodeAsync(uid, token).ConfigureAwait(false) is not Proton.Drive.Sdk.Nodes.FileNode file ||
            file.ActiveRevision.Uid.ToString() != $"{uid}~{revision}")
            throw new ServiceException("The file has changed. Wait for the folder to sync and open it again.");
        // Without signed attributes the placeholder can contain the storage size. Only a
        // verified full download can establish the plaintext size and correct that placeholder.
        // Whenever the uploader signed a SHA-1, not only where the server's unsigned flag says it checked one.
        if (file.ActiveRevision.ClaimedSize != size || file.ActiveRevision.ClaimedDigests is not
            { Sha1: { Length: 20 } }) return null;
        return await VideoReader.OpenAsync(sdk, file, token).ConfigureAwait(false);
    }

    internal async Task<string> PhotoNameAsync(string id, CancellationToken token)
    {
        var uid = await Photos.PhotoUidAsync(id, token).ConfigureAwait(false);
        var node = await Sharing().Client().GetNodeAsync(uid, token).ConfigureAwait(false);
        return node is not null && node.Name.TryGetValue(out var name) && name.Length is > 0 and <= 255 ? name : throw new ServiceException("Cannot verify the photo name.");
    }

    internal async Task<VideoReader> OriginalAsync(string id, CancellationToken token)
    {
        var client = await clientAsync(token).ConfigureAwait(false);
        if (IsSharedWithMe(id)) throw new ServiceException("Download shared videos to play them.");
        var photo = ProtonPhotos.Owns(id);
        var uid = photo ? await Photos.PhotoUidAsync(id, token).ConfigureAwait(false) : Sharing().OwnUid(id);
        var version = photo ? await Photos.VideoRevisionAsync(uid, token).ConfigureAwait(false)
            : $"{uid}~{(await CurrentAsync(client, id, token).ConfigureAwait(false)).RevisionId}";
        return await Sharing().VideoAsync(uid, version, token).ConfigureAwait(false);
    }

    internal async Task<VideoBlock> OpenVideoAsync(string id, CancellationToken token)
    {
        var video = await OriginalAsync(id, token).ConfigureAwait(false);
        try
        {
            var first = await video.ReadAsync(0, token).ConfigureAwait(false);
            lock (_videoLock)
            {
                token.ThrowIfCancellationRequested();
                // One from Drive and one from Photos. Discard the oldest abandoned session first.
                if (_videos.Count >= 2)
                {
                    _videos[0].Close();
                    _videos.RemoveAt(0);
                }
                _videos.Add(video);
            }
            return first;
        }
        catch
        {
            video.Close();
            throw;
        }
    }

    internal Task<VideoBlock> ReadVideoAsync(VideoRead read, CancellationToken token)
    {
        VideoReader? video;
        lock (_videoLock) video = _videos.Find(v => v.Session == read.Session);
        return (video ?? throw new ServiceException("This playback has ended.")).ReadAsync(read.Position, token);
    }

    internal void CloseVideo(Guid id)
    {
        lock (_videoLock)
        {
            if (_videos.Find(v => v.Session == id) is not { } video) return;
            _videos.Remove(video);
            video.Close();
        }
    }

    public async Task<byte[]?> ThumbnailAsync(string id, CancellationToken cancellationToken)
    {
        await clientAsync(cancellationToken).ConfigureAwait(false);
        if (ProtonPhotos.Owns(id))
        {
            return id.StartsWith(ProtonPhotos.PhotoPrefix, StringComparison.Ordinal) ? await Photos.ThumbnailAsync(id, cancellationToken).ConfigureAwait(false) : null;
        }

        return sharing is null ? null : await sharing.ThumbnailAsync(id, cancellationToken).ConfigureAwait(false);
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
        if (folderId == Methods.Computers)
        {
            await foreach (var device in DevicesAsync(cancellationToken).ConfigureAwait(false)) yield return device;
            yield break;
        }

        if (ProtonPhotos.Owns(folderId))
        {
            await foreach (var photo in Photos.EnumerateAsync(folderId, cancellationToken).ConfigureAwait(false))
            {
                yield return photo;
            }

            yield break;
        }

        if (IsSharedWithMe(folderId))
        {
            foreach (var shared in await Sharing().SharedFolderItemsAsync(folderId, cancellationToken).ConfigureAwait(false))
            {
                yield return shared;
            }

            yield break;
        }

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

    public async Task<bool?> IsFolderAsync(string id, CancellationToken cancellationToken)
    {
        if (ProtonPhotos.Owns(id))
        {
            return !id.StartsWith(ProtonPhotos.PhotoPrefix, StringComparison.Ordinal);
        }

        var client = await clientAsync(cancellationToken).ConfigureAwait(false);

        return (await CurrentAsync(client, id, cancellationToken).ConfigureAwait(false)).Attributes.HasFlag(FileAttributes.Directory);
    }

    public Task<IReadOnlyList<string>> AncestryAsync(string id, CancellationToken cancellationToken) =>
        ReadAncestryAsync(id, null, cancellationToken);

    public async Task<IReadOnlyList<string>> AncestryThroughTrashAsync(string id, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadAncestryAsync(id, null, cancellationToken).ConfigureAwait(false);
        }
        catch (FileSystemClientException ex) when (trash is not null && IsNotFound(ex))
        {
            // It, or a folder above it, is not in use: the trash is asked too, about each.
            return await ReadAncestryAsync(id, trash, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsNotFound(FileSystemClientException exception) =>
        exception.ErrorCode is FileSystemErrorCode.ObjectNotFound or FileSystemErrorCode.PathNotFound or FileSystemErrorCode.DirectoryNotFound;

    /// <remarks>
    /// Each folder is read as it is now, with the sync client's own request, which answers "not found" for one in the
    /// trash (or deleted for good): not from the SDK's store of what it read before, which went on saying a folder put back
    /// from the trash was there.
    /// </remarks>
    public async Task<bool> InTrashOrBelowAsync(string id, CancellationToken cancellationToken)
    {
        var client = await clientAsync(cancellationToken).ConfigureAwait(false);
        var chain = new List<string>();
        for (var current = id; current is { Length: > 0 };)
        {
            if (chain.Count == MaxDepth)
            {
                throw new InvalidDataException("There are too many folders above this item to check them all");
            }

            if (chain.Contains(current))
            {
                throw new InvalidDataException("The folders above an item lead round in a circle");
            }

            chain.Add(current);
            try
            {
                current = (await CurrentAsync(client, current, cancellationToken).ConfigureAwait(false)).ParentId;
            }
            catch (FileSystemClientException ex) when (IsNotFound(ex))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<IReadOnlyList<string>> ReadAncestryAsync(string id, IDriveTrash? throughTrash, CancellationToken cancellationToken)
    {
        var client = await clientAsync(cancellationToken).ConfigureAwait(false);
        var chain = new List<string>();
        for (var current = id; current is { Length: > 0 };)
        {
            // Moves and permanent deletions rely on having checked every folder up to the root.
            if (chain.Count == MaxDepth)
            {
                throw new InvalidDataException("There are too many folders above this item to check them all");
            }

            if (chain.Contains(current))
            {
                throw new InvalidDataException("The folders above an item lead round in a circle");
            }

            chain.Add(current);

            // A folder in the trash is not one the sync client reads: where it was is read with the trash's own request.
            if (throughTrash is not null && (await throughTrash.ReadAsync([current], cancellationToken).ConfigureAwait(false)).FirstOrDefault(n => n.Id == current) is { } trashed)
            {
                current = trashed.ParentId ?? throw new InvalidDataException("A folder in the trash does not say where it was");
                continue;
            }

            try
            {
                current = (await CurrentAsync(client, current, cancellationToken).ConfigureAwait(false)).ParentId;
            }
            catch (FileSystemClientException ex) when (throughTrash is not null && chain.Count == 1 && IsNotFound(ex))
            {
                // The item itself: not in use, and not in the trash. Not taken for gone on that: things are thrown away
                // and deleted for good on the strength of it. A folder above that is not found is never gone while what is
                // in it is there: that is an answer to be asked for again.
                if (await throughTrash.GoneForGoodAsync(id, cancellationToken).ConfigureAwait(false))
                {
                    return [];
                }

                throw;
            }
        }

        return chain;
    }

    public async Task<string> CreateFolderAsync(string parentId, string name, CancellationToken cancellationToken)
    {
        if (IsSharedWithMe(parentId)) return await Sharing().MakeSharedFolderAsync(parentId, name, cancellationToken).ConfigureAwait(false);
        var client = await clientAsync(cancellationToken).ConfigureAwait(false);
        var created = await client.CreateDirectoryAsync(NodeInfo<string>.Directory().WithParentId(parentId).WithName(name), cancellationToken).ConfigureAwait(false);

        return created.Id ?? throw new InvalidOperationException("The new folder has no ID");
    }

    public async Task RenameAsync(string id, string newName, CancellationToken cancellationToken)
    {
        if (IsSharedWithMe(id)) { await Sharing().RenameSharedAsync(id, newName, cancellationToken).ConfigureAwait(false); return; }
        var client = await clientAsync(cancellationToken).ConfigureAwait(false);
        var current = await CurrentAsync(client, id, cancellationToken).ConfigureAwait(false);

        await client.MoveAsync(current, NodeInfo<string>.Empty().WithParentId(current.ParentId).WithName(newName), cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> NameOfAsync(string id, CancellationToken cancellationToken)
    {
        var client = await clientAsync(cancellationToken).ConfigureAwait(false);

        return (await CurrentAsync(client, id, cancellationToken).ConfigureAwait(false)).Name;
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
        if (IsSharedWithMe(parentId)) { await Sharing().UploadSharedAsync(parentId, localFilePath, name, false, progress, cancellationToken).ConfigureAwait(false); return; }

        // Chosen through a link (a file dialog gives the link's path): the file it leads to is what is opened, and its
        // size and time are taken from there.
        await using var content = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await UploadOpenFileAsync(content, localFilePath, name, parentId, progress, cancellationToken).ConfigureAwait(false);
    }

    public async Task<UploadedFile> UploadOpenFileAsync(FileStream content, string localFilePath, string name, string parentId, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (IsSharedWithMe(parentId))
        {
            return await Sharing().UploadSharedAsync(parentId, content, localFilePath, name, false, progress, cancellationToken).ConfigureAwait(false);
        }

        var client = await clientAsync(cancellationToken).ConfigureAwait(false);

        // The SHA-1 lets Proton's client check that what reached the Drive is what was read here. If the file
        // changes in the meantime, the check fails and the upload with it, rather than storing a mix. The file is the
        // one that is open from here to the end: its path may lead to another by the time it is sent.
        var size = content.Length;
        var modified = File.GetLastWriteTimeUtc(content.SafeFileHandle);
        content.Position = 0;
        var checksum = new FileContentChecksum { Sha1 = await Sha1Async(content, progress as IFileProgress, cancellationToken).ConfigureAwait(false) };
        content.Position = 0;

        var info = NodeInfo<string>.File()
            .WithParentId(parentId)
            .WithName(name)
            .WithSize(size)
            .WithLastWriteTimeUtc(modified);
        var plain = new PlainFile(new FileInfo(localFilePath), content);

        await using var revision = await client.CreateFileAsync(
            info,
            tempFileName: null,
            plain,
            plain,
            p => progress?.Report(p.Maximum > 0 ? Math.Clamp(p.Ratio, 0, 1) : 0),
            cancellationToken).ConfigureAwait(false);

        await revision.WriteContentAsync(TransferPause.For(content, content.Length, progress), checksum, cancellationToken).ConfigureAwait(false);

        var made = await revision.FinishAsync(checksum, cancellationToken).ConfigureAwait(false);
        progress?.Report(1);

        return new UploadedFile(made.Id, made.RevisionId, Convert.ToHexStringLower(checksum.Sha1.Value.Span));
    }

    public async Task<string?> ContentSha1Async(string id, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (ProtonPhotos.Owns(id) || IsSharedWithMe(id))
        {
            return null;
        }

        var client = await clientAsync(cancellationToken).ConfigureAwait(false);
        var current = await CurrentAsync(client, id, cancellationToken).ConfigureAwait(false);
        await using var source = await client.OpenFileForReadingAsync(current, cancellationToken).ConfigureAwait(false);

        // Held against what was signed for this version, as a download is (in an encrypted folder the layer below does).
        var signed = await source.GetContentChecksumAsync(cancellationToken).ConfigureAwait(false);
        (progress as IFileProgress)?.StartFile(source.Size, checking: true);
        using var read = new Sha1WriteStream(new ProgressStream(Stream.Null, source.Size, progress), Sha1WriteStream.AtMostFor(source.Size));
        await source.CopyContentToAsync(read, cancellationToken).ConfigureAwait(false);
        var sha1 = read.Digest();

        return Sha1WriteStream.Matches(sha1, signed.Sha1)
            ? Convert.ToHexStringLower(sha1)
            : throw new FileSystemClientException<string>("The content that came is not what was signed for this version of the file", FileSystemErrorCode.IntegrityFailure, id);
    }

    public async Task<string> DownloadAsync(string id, string localFilePath, IProgress<double>? progress, CancellationToken cancellationToken, Action<string>? named = null)
    {
        var client = await clientAsync(cancellationToken).ConfigureAwait(false);
        if (ProtonPhotos.Owns(id))
        {
            return await Photos.DownloadAsync(id, localFilePath, progress, cancellationToken, named).ConfigureAwait(false);
        }

        if (IsSharedWithMe(id))
        {
            return await Sharing().DownloadSharedAsync(id, localFilePath, progress, cancellationToken, named).ConfigureAwait(false);
        }

        var current = await CurrentAsync(client, id, cancellationToken).ConfigureAwait(false);

        return await DownloadToAsync(client, current, localFilePath, progress, cancellationToken, named).ConfigureAwait(false);
    }

    /// <summary>
    /// A file's content, read through a client, to a local path that does not exist yet: it appears there only once
    /// complete, and never over something that is there. Returns the SHA-1 of what was written (lowercase hex).
    /// </summary>
    /// <param name="onNamed">Called with the SHA-1 the moment the file has its name (see <see cref="IDriveBrowser.DownloadAsync"/>).</param>
    internal static async Task<string> DownloadToAsync(IFileSystemClient<string> client, NodeInfo<string> current, string localFilePath, IProgress<double>? progress, CancellationToken cancellationToken, Action<string>? onNamed = null)
    {
        var temporary = DownloadTemporary.For(localFilePath);
        var created = false;
        var named = false;
        string digest;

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

                // Proton's client checks each block against the list of blocks signed for the version it was sent as
                // it goes. That says the blocks belong together, not that they are this version's: a server can
                // answer for the current version with another's list and signature, and an earlier version of the
                // file then comes out whole under the current name. So what was written is also held against the
                // SHA-1 in the current version's signed details, as a download by sync is, before the file gets its
                // name. (In an encrypted folder the layer below does it, on the encrypted content: this one is given
                // no digest there.)
                var signed = await source.GetContentChecksumAsync(cancellationToken).ConfigureAwait(false);
                var room = DiskRoom.For(temporary);
                Sha1WriteStream.ThrowIfNoRoomFor(source.Size, room);
                (progress as IFileProgress)?.StartFile(source.Size);
                using var written = new Sha1WriteStream(new ProgressStream(destination, source.Size, progress), Sha1WriteStream.AtMostFor(source.Size), room);
                await source.CopyContentToAsync(TransferPause.For(written, source.Size, progress), cancellationToken).ConfigureAwait(false);

                // All of it has come (said only now: the size it was said to have is the server's word where the file
                // has no signed details, and may be more or less than what comes): what is left is the disk's part.
                progress?.Report(1);
                var sha1 = written.Digest();
                digest = Convert.ToHexStringLower(sha1);
                if (!Sha1WriteStream.Matches(sha1, signed.Sha1))
                {
                    throw new FileSystemClientException<string>("The content that came is not what was signed for this version of the file", FileSystemErrorCode.IntegrityFailure, current.Id);
                }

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
            DownloadTemporary.GiveName(temporary, localFilePath, () =>
            {
                named = true;
                onNamed?.Invoke(digest);
            });
        }
        finally
        {
            // Only ever the file this download made, and only while it is still the temporary: a file of that name that
            // was there before is not touched, nor one that has the name once this download gave its file away.
            if (created && !named)
            {
                File.Delete(temporary);
            }
        }

        progress?.Report(1);

        return digest;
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
            info.LastWriteTimeUtc == default ? null : info.LastWriteTimeUtc,
            RevisionId: isFolder ? null : info.RevisionId,
            Sha1: isFolder ? null : info.Sha1Digest);
    }

    internal static async Task<ReadOnlyMemory<byte>> Sha1Async(string path, IFileProgress? progress, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);

        return await Sha1Async(stream, progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The same, of a file open already, read from where it is to its end.</summary>
    internal static async Task<ReadOnlyMemory<byte>> Sha1Async(FileStream stream, IFileProgress? progress, CancellationToken cancellationToken)
    {
        var size = stream.Length;
        const int bufferSize = 256 * 1024;
        // SHA-1 is the checksum Proton's upload checks again against the bytes actually sent.
        if (size < bufferSize)
        {
            return await SHA1.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        }

        progress?.StartFile(size, checking: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            long done = 0;
            while (done < size)
            {
                var wanted = (int)Math.Min(size - done, bufferSize);
                var read = await stream.ReadAsync(buffer.AsMemory(0, wanted), cancellationToken).ConfigureAwait(false);
                if (read == 0) throw new IOException("The file shrank while it was being checked.");
                hash.AppendData(buffer, 0, read);
                done += read;
                progress?.Report((double)done / size);
            }

            if (stream.Length != size) throw new IOException("The file changed size while it was being checked.");
            progress?.StartFile(size);
            return hash.GetHashAndReset();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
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

    /// <summary>A local file as the upload sees it: its times and optional desktop thumbnail.</summary>
    internal sealed class PlainFile(FileInfo file, FileStream content) : IThumbnailProvider, IFileMetadataProvider
    {
        // Of the file that is open, not of what has its path now.
        public DateTime CreationTimeUtc { get; } = File.GetCreationTimeUtc(content.SafeFileHandle);

        public DateTime LastWriteTimeUtc { get; } = File.GetLastWriteTimeUtc(content.SafeFileHandle);

        public Task<ReadOnlyMemory<byte>?> TryGetThumbnailAsync(int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken) =>
            DADrive.Sync.Linux.FileSystem.Client.DesktopThumbnailer.Instance.FromHandleAsync(content.SafeFileHandle, file.FullName, numberOfPixelsOnLargestSide, maxNumberOfBytes, cancellationToken);

        public Task<FileMetadata?> GetMetadataAsync() => Task.FromResult<FileMetadata?>(null);

        public Task<IReadOnlySet<PhotoTag>> GetPhotoTagsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlySet<PhotoTag>>(new HashSet<PhotoTag>());
    }

    /// <summary>Reports how much of a known total has been written through it.</summary>
    private sealed class ProgressStream(Stream inner, long total, IProgress<double>? progress) : Stream
    {
        /// <summary>The most a download is said to be done before its content has ended.</summary>
        private const double AllButDone = 0.999;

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
                // Never all of it from here: whether all of it has come is said once the content has ended.
                progress?.Report(Math.Min(AllButDone, (double)_written / total));
            }
        }
    }
}

/// <summary>An item on the Drive that could not be read or verified: DA Drive leaves it as it is.</summary>
/// <summary>
/// Told of an item put back from the Drive's trash by this computer, or of a folder made by it where the answer to that
/// was not heard, as it is on the Drive now: implemented by the layer on the Drive page's client that keeps note of what this
/// computer does (change records).
/// </summary>
internal interface IRestoredItems
{
    ValueTask RestoredAsync(NodeInfo<string> now, CancellationToken cancellationToken);

    ValueTask MadeHereAsync(NodeInfo<string> now, CancellationToken cancellationToken);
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
