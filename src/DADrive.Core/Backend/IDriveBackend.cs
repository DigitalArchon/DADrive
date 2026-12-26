// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core.Backend;

/// <summary>How much of the account's storage is used.</summary>
public sealed record StorageUse(long UsedBytes, long TotalBytes);

/// <summary>An item in the Drive, as the Drive browser shows it.</summary>
/// <param name="Held">The item could not be read (decrypted, or verified): its name is unknown and it is not synced.</param>
/// <param name="NotEncrypted">In an encrypted folder, and not made by DA Drive for it: shown as Proton has it, and not synced.</param>
/// <param name="ContentNotOurs">In an encrypted folder, under a name DA Drive made, with something else under it than DA Drive put there: shown by that name, and not synced.</param>
/// <param name="TrashedUtc">For an item in the Drive's trash: when it was moved there, as the Drive says (for show).</param>
/// <param name="Location">For an item in the Drive's trash, where the Drive gives it with the listing: the folder it was in and goes back to, as a path from "My files". Null where it has to be asked for (by <see cref="ParentId"/>), as with Proton.</param>
/// <param name="NameInPlain">The name is one DA Drive encrypted, shown in plain: on the Drive it is another.</param>
/// <param name="RevisionId">A file's current version on the Drive, as the Drive names it; null if it does not say.</param>
/// <param name="Sha1">The SHA-1 of a file's content (hex), as its uploader signed it; null where there is none to go by (an old upload, a file in an encrypted folder: there it is of the encrypted content).</param>
public sealed record DriveItem(string Id, string ParentId, string Name, bool IsFolder, long? Size, DateTime? ModifiedUtc, bool Held = false, bool NotEncrypted = false, bool ContentNotOurs = false, DateTime? TrashedUtc = null, string? Location = null, bool NameInPlain = false, string? RevisionId = null, bool SharedEditor = false, bool Favourite = false, string? PhotoMatch = null, string? Sha1 = null);

/// <summary>A file just uploaded: what it is on the Drive, and the SHA-1 (hex) of the content that was read here and sent.</summary>
public sealed record UploadedFile(string? Id, string? RevisionId, string Sha1);

/// <summary>An item in the Drive's trash that could not be restored, or deleted, and why (in words for the user).</summary>
public sealed record TrashFailure(string Id, string Problem);

/// <summary>An item on the Drive that could not be read and is held: kept as it was, not synced.</summary>
/// <param name="SaidGoneUtc">When the Drive answered, as it was read again, that it is not there (it stays held: see <see cref="ProtonAccount.HeldDriveItems.SaidGone"/>).</param>
/// <param name="Acceptable">
/// For an item held because signatures on it do not check out: those parts, which the user may accept as they are
/// (<see cref="IDriveBackend.AcceptUnverified"/>). None when what is wrong cannot be accepted.
/// </param>
public sealed record HeldDriveItem(string Id, string? ParentId, string Reason, DateTime SinceUtc, DateTime? SaidGoneUtc = null, IReadOnlyList<Proton.Drive.Sdk.Nodes.UnverifiedPart>? Acceptable = null);

/// <summary>
/// A file or folder has its name, and the folder it is in could not be written through to disk (or was not asked to in
/// time): it is there, and whether it would be after a power cut is not known. Not a failure to save: what was named
/// stays, is counted, and is not saved again.
/// </summary>
internal sealed class NamedNotWrittenThroughException(Exception? inner = null)
    : IOException("It has its name, but the disk did not say it was written through", inner)
{
    /// <summary>What is said of it, in words that fit after the item's name or stand alone.</summary>
    public const string Text = "It is saved under its name, but the disk did not say it was written through: after a power cut it could be missing.";
}

/// <summary>The file a download from the Drive page is written to until it is complete and has its name.</summary>
internal static class DownloadTemporary
{
    /// <summary>
    /// Beside the file to be, under a name the sync leaves out (".~", ".tmp"), with a random part of its own: no other
    /// file has it, so nothing that was there is ever written over or taken away. A name may be 255 bytes: where the
    /// file's own is too long to carry the additions, a short name made from it stands in. Seen on a real account: a
    /// file with a name of 250 bytes could not be downloaded at all.
    /// </summary>
    /// <remarks>
    /// The name was the same for every download of a file into a folder, and a file of that name left from before this
    /// run of the service was removed as a killed download's (it stopped every later download of the name: third review,
    /// U23). That also took a file of the same name that was not DA Drive's, or another computer's download under way on
    /// a shared disk (review of rc.12). With a name of its own, a killed download's file stops nothing; it stays, as the
    /// hidden partial file it is, for the user to delete. Two downloads to one name still meet where the file gets its
    /// name, which is never over something there (<see cref="GiveName"/>).
    /// </remarks>
    public static string For(string localFilePath)
    {
        var name = Path.GetFileName(localFilePath);
        var own = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6));
        var temporary = $".~{name}-{own}-download.tmp";
        if (System.Text.Encoding.UTF8.GetByteCount(temporary) > 255)
        {
            var digest = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name));
            temporary = $".~{Convert.ToHexString(digest, 0, 16)}-{own}-download.tmp";
        }

        return Path.Combine(Path.GetDirectoryName(localFilePath)!, temporary);
    }

    /// <summary>
    /// Gives a finished download its name, in one step and never over something there. It was "look, then rename":
    /// what appeared at the name in between was replaced. Where the file system has no such step, as before.
    /// </summary>
    /// <param name="named">
    /// Called the moment the file has its name, before its folder is written through: from then on it is this
    /// download's file under that name, whatever the disk says next. Told only after the folder was written through,
    /// a download whose file had its name counted as failed when the disk did not confirm it (or took too long): the
    /// file was there and nothing knew of it, and a resume took it for a stranger's (review of the changes since
    /// 1.0.0-beta.3, finding 3).
    /// </param>
    /// <exception cref="NamedNotWrittenThroughException">It has its name, and its folder could not be written through.</exception>
    /// <exception cref="IOException">Something has that name, or the rename failed.</exception>
    public static void GiveName(string temporary, string localFilePath, Action? named = null)
    {
        if (DADrive.Sync.Linux.Interop.Libc.RenameAt2(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, temporary, DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, localFilePath, DADrive.Sync.Linux.Interop.Libc.RENAME_NOREPLACE) != 0)
        {
            var errno = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
            if (errno is not (DADrive.Sync.Linux.Interop.Libc.EINVAL or DADrive.Sync.Linux.Interop.Libc.ENOSYS))
            {
                throw new DADrive.Sync.Linux.FileSystem.LinuxIoException(errno, "rename");
            }

            File.Move(temporary, localFilePath, overwrite: false);
        }

        named?.Invoke();
        try
        {
            WriteThrough(localFilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new NamedNotWrittenThroughException(ex);
        }
    }

    /// <summary>
    /// Writes the folder an item was just named in through to disk, so that the name is there after a power cut: until
    /// then a download said "Done" that a power cut could undo (sync-failure review of 6 December, items 115 and 125;
    /// sync's own downloads did it already). Throws if the disk says it could not.
    /// </summary>
    public static void WriteThrough(string namedPath)
    {
        var folder = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(namedPath));
        if (string.IsNullOrEmpty(folder))
        {
            return;
        }

        using var fd = DADrive.Sync.Linux.FileSystem.LinuxFs.Open(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, folder, DADrive.Sync.Linux.Interop.Libc.O_RDONLY | DADrive.Sync.Linux.Interop.Libc.O_DIRECTORY | DADrive.Sync.Linux.Interop.Libc.O_CLOEXEC, "open");
        if (DADrive.Sync.Linux.Interop.Libc.FSync(fd.Value) != 0)
        {
            throw new DADrive.Sync.Linux.FileSystem.LinuxIoException(System.Runtime.InteropServices.Marshal.GetLastPInvokeError(), "fsync");
        }
    }
}

/// <summary>What the Drive browser can do. Everything is by ID: the Drive has no paths.</summary>
/// <summary>One of the versions the Drive keeps of a file.</summary>
/// <param name="Id">The version's ID on the Drive.</param>
/// <param name="CreatedUtc">When the Drive says it was made. The Drive's word, not signed: for show.</param>
/// <param name="StoredBytes">Its size as stored on the Drive, a little more than the file's own.</param>
/// <param name="Current">Whether it is the file as it is now.</param>
public sealed record DriveVersion(string Id, DateTime? CreatedUtc, long? StoredBytes, bool Current);

/// <summary>
/// The versions the Drive lists of a file, the newest first, and whether that is all it keeps as far as can be told.
/// A type of its own, so that a list cannot be handed on without that: one cut short, or with entries left out, was
/// taken for all there is, and a version missing from it for one the Drive no longer keeps (review of the changes
/// since 1.0.0-beta.3, finding 4).
/// </summary>
/// <param name="versions">What was listed.</param>
/// <param name="complete">
/// False where more were sent than are taken, an entry could not be read and was left out, or the version the file is
/// known to have now is not among them: a version that is not listed may be kept all the same.
/// </param>
public sealed class DriveVersionList(IReadOnlyList<DriveVersion> versions, bool complete = true) : IReadOnlyList<DriveVersion>
{
    /// <summary>Whether a version that is not listed is not kept. False: that cannot be told from this list.</summary>
    public bool Complete { get; } = complete;

    public int Count => versions.Count;

    public DriveVersion this[int index] => versions[index];

    public IEnumerator<DriveVersion> GetEnumerator() => versions.GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => versions.GetEnumerator();
}

/// <summary>
/// When an item was made on the Drive, and for a file which version it has now and when that was made. The Drive's
/// word, unsigned: used to tell what a folder held at a moment for a copy on this computer, never to change the Drive.
/// </summary>
/// <param name="CreatedUtc">When the item itself was made (not its current version); null if the Drive does not say.</param>
/// <param name="RevisionId">A file's current version; null for a folder.</param>
/// <param name="RevisionCreatedUtc">When that version was made; null for a folder, or if the Drive does not say.</param>
public sealed record DriveItemTimes(string Id, DateTime? CreatedUtc, string? RevisionId = null, DateTime? RevisionCreatedUtc = null);

/// <summary>How long, and how many, old versions of a file the Drive keeps for the account; null where it does not say.</summary>
/// <param name="Days">Old versions are kept this many days (the account's setting, within what its plan allows); 0 keeps none.</param>
/// <param name="MaxVersions">At most this many old versions of one file are kept, besides its current one.</param>
public sealed record VersionLimits(int? Days, int? MaxVersions);

public interface IDriveBrowser
{
    /// <summary>Why a new version was not put up over a file that has another than the one it was to have (see <see cref="UploadNewVersionAsync"/>).</summary>
    const string ChangedSince = "it changed on the Drive since it was looked at (saved from elsewhere), so it was left as it is";

    /// <summary>How long, and how many, old versions the Drive keeps for this account; null where it cannot say.</summary>
    Task<VersionLimits?> VersionLimitsAsync(CancellationToken cancellationToken) => Task.FromResult<VersionLimits?>(null);

    /// <summary>
    /// When each of the items was made, and each file's current version: in the Drive or in its trash. An item that
    /// cannot be read is not among the answers. Null where this Drive does not say such things.
    /// </summary>
    Task<IReadOnlyDictionary<string, DriveItemTimes>?> ItemTimesAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, DriveItemTimes>?>(null);

    /// <summary>The versions the Drive keeps of a file, the newest first; null where the Drive has none to list.</summary>
    Task<DriveVersionList?> ListVersionsAsync(string fileId, CancellationToken cancellationToken) => Task.FromResult<DriveVersionList?>(null);

    /// <summary>
    /// Downloads one version of a file to a local path that does not exist yet; it appears there only once complete
    /// and checked. A version in an encrypted folder comes out decrypted, or not at all.
    /// </summary>
    /// <param name="named">Called with the SHA-1 (lowercase hex) and byte count of the plaintext once the file has its name.</param>
    /// <param name="lastWriteTimeUtc">The time the file is given as last changed, before it has its name; none, the time it was written here.</param>
    /// <param name="expectedSize">
    /// The version's size as this computer recorded it (the Drive history), if known: content of another size is refused
    /// before the file has its name (<see cref="VersionNotAsRecordedException"/>). The signed details that come with a
    /// version are of whatever version the server sends, not bound to the ID asked for (review of 01a6a8d, finding 11).
    /// </param>
    Task DownloadVersionAsync(string fileId, string versionId, string localFilePath, IProgress<double>? progress, CancellationToken cancellationToken, Action<string, long>? named = null, DateTime? lastWriteTimeUtc = null, long? expectedSize = null) =>
        throw new NotSupportedException("This Drive keeps no versions");

    /// <summary>
    /// For a file in the Drive's trash now (by itself, or in a folder there), which <see cref="ListVersionsAsync"/> takes
    /// for one that is not there: the
    /// versions the Drive keeps of it, none marked as its current one. Null if it is not a file in the trash, or the Drive
    /// has no versions to list.
    /// </summary>
    Task<DriveVersionList?> ListTrashedVersionsAsync(string fileId, CancellationToken cancellationToken) => Task.FromResult<DriveVersionList?>(null);

    /// <summary>
    /// For a file in the Drive's trash now (by itself, or in a folder there): one version of it downloaded, as
    /// <see cref="DownloadVersionAsync"/> does. Where
    /// it is now is not asked: <paramref name="key"/> is the key of the encrypted folder the caller knows it was in (it is
    /// read with that key, or not at all), or null for a folder that is not encrypted.
    /// </summary>
    Task DownloadTrashedVersionAsync(string fileId, string versionId, DADrive.Encryption.FolderKey? key, string localFilePath, IProgress<double>? progress, CancellationToken cancellationToken, Action<string, long>? named = null, DateTime? lastWriteTimeUtc = null, long? expectedSize = null) =>
        throw new NotSupportedException("This Drive keeps no versions");

    /// <summary>Makes a local file's content the file's newest version on the Drive (a new version: the ones before stay).</summary>
    /// <param name="over">
    /// The version the file is to have now: if it has another (saved since from elsewhere), nothing is uploaded, and a
    /// <see cref="DADrive.Ipc.ServiceException"/> says so. Null to upload over whatever it has.
    /// </param>
    /// <returns>The ID of the version made, as the upload's own answer gives it; null if this Drive does not say.</returns>
    Task<string?> UploadNewVersionAsync(string fileId, string localFilePath, IProgress<double>? progress, CancellationToken cancellationToken, string? over = null) =>
        throw new NotSupportedException("This Drive keeps no versions");

    /// <summary>The authenticated preview of a file, when its uploader supplied one.</summary>
    Task<byte[]?> ThumbnailAsync(string id, CancellationToken cancellationToken) => Task.FromResult<byte[]?>(null);

    /// <summary>Completes once the browser has what it works with (it is made when first asked for).</summary>
    Task ReadyAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task<IReadOnlyList<DriveItem>> ListAsync(string folderId, CancellationToken cancellationToken);

    /// <summary>A folder's items one by one, as they are read (a large folder takes a while).</summary>
    async IAsyncEnumerable<DriveItem> EnumerateAsync(string folderId, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var item in await ListAsync(folderId, cancellationToken).ConfigureAwait(false))
        {
            yield return item;
        }
    }

    /// <summary>
    /// Whether the folder holds something of this name, asked of the Drive in one small request, without reading the
    /// folder through. Null where that cannot be asked.
    /// </summary>
    Task<bool?> HasNameAsync(string folderId, string name, CancellationToken cancellationToken) => Task.FromResult<bool?>(null);

    Task<string> CreateFolderAsync(string parentId, string name, CancellationToken cancellationToken);

    /// <summary>The item's ID and those of the folders above it, up to "My files": the item first.</summary>
    Task<IReadOnlyList<string>> AncestryAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// As <see cref="AncestryAsync"/>, also where the item or a folder above is in the trash (it is then followed up from
    /// there). Empty for an item that is gone for good, which is in nothing; only where the Drive says that it is.
    /// </summary>
    Task<IReadOnlyList<string>> AncestryThroughTrashAsync(string id, CancellationToken cancellationToken) => AncestryAsync(id, cancellationToken);

    /// <summary>Whether the item, or a folder above it, is in the Drive's trash; false where this Drive does not say.</summary>
    Task<bool> InTrashOrBelowAsync(string id, CancellationToken cancellationToken) => Task.FromResult(false);

    /// <summary>
    /// A folder found on the Drive that this computer asked to have made, and whose making it did not hear the answer to:
    /// noted as made by it (change records), as it would have been.
    /// </summary>
    Task MadeHereAsync(DriveItem folder, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Whether an item is a folder, as the Drive has it now; null if this Drive does not say.</summary>
    Task<bool?> IsFolderAsync(string id, CancellationToken cancellationToken) => Task.FromResult<bool?>(null);

    /// <summary>The item's name as this view of the Drive has it; null where that cannot be asked.</summary>
    Task<string?> NameOfAsync(string id, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    /// <summary>
    /// Whether the item is a Proton Doc ("doc") or Sheet ("sheet"), by the type the Drive gives it; null for anything
    /// else, and where that cannot be asked. The type is the server's word, not signed: it decides only whether
    /// Proton's own Docs page is opened for the item.
    /// </summary>
    Task<string?> DocumentKindAsync(string id, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    /// <summary>
    /// A Proton Doc of the user's Drive, read here and written as Markdown (see <c>ProtonAccount.ProtonDocsReader</c>):
    /// its changes fetched from Proton's Docs service, opened with the document's key and checked against their
    /// authors' signatures. Refused for anything the Drive does not call a document.
    /// </summary>
    Task<ProtonAccount.DocumentContent> ReadDocumentAsync(string id, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This Drive has no Proton Docs");

    Task RenameAsync(string id, string newName, CancellationToken cancellationToken);

    Task MoveAsync(string id, string newParentId, CancellationToken cancellationToken);

    /// <summary>Moves the item to the Drive's trash, from where it can be restored.</summary>
    Task TrashAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// What is in the Drive's trash, one by one as it is read: the items that were moved there themselves (what was in
    /// a folder that was moved there is in the trash with it, and not listed). Names are as the Drive has them: one
    /// from an encrypted folder is opened by the service, which holds the folders' keys.
    /// </summary>
    IAsyncEnumerable<DriveItem> EnumerateTrashAsync(CancellationToken cancellationToken) => AsyncEnumerable.Empty<DriveItem>();

    /// <summary>
    /// Puts items in the Drive's trash back where they were. Those that could not be put back are returned with the
    /// reason (something of the name is there now, the folder they were in is gone); the rest were.
    /// </summary>
    Task<IReadOnlyList<TrashFailure>> RestoreFromTrashAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This Drive has no trash to restore from");

    /// <summary>
    /// Deletes items in the Drive's trash for good: the one thing done to the Drive that cannot be undone. Only ever
    /// asked for by the user, item by item or for what the trash was shown to hold. Those that could not be deleted
    /// are returned with the reason.
    /// </summary>
    Task<IReadOnlyList<TrashFailure>> DeleteFromTrashAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This Drive has no trash to delete from");

    /// <summary>
    /// Of the items asked about, those in the trash now, each with when it went there, read afresh: checked just before
    /// deleting for good, so that an item put back and trashed again since it was shown (perhaps holding more by then)
    /// is not deleted on the strength of the older look. Null if this Drive cannot say.
    /// </summary>
    Task<IReadOnlyDictionary<string, DateTime?>?> TrashedNowAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, DateTime?>?>(null);

    // --- Sharing: public links (see ProtonAccount.ProtonDriveSharing)

    /// <summary>The public link to an item, or null if it has none.</summary>
    Task<ProtonAccount.DriveLink?> GetLinkAsync(string id, CancellationToken cancellationToken) => Task.FromResult<ProtonAccount.DriveLink?>(null);

    /// <summary>Makes a read-only public link to an item.</summary>
    Task<ProtonAccount.DriveLink> CreateLinkAsync(string id, DateTime? expiresUtc, string? password, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This Drive cannot share");

    /// <summary>Changes a link's expiry, or the password asked for besides it; either is kept as it is where it is to be.</summary>
    Task<ProtonAccount.DriveLink> UpdateLinkAsync(string id, DateTime? expiresUtc, string? password, bool keepExpiry, bool keepPassword, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This Drive cannot share");

    /// <summary>Removes an item's public link.</summary>
    Task RemoveLinkAsync(string id, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Stops sharing an item: its link and everyone invited.</summary>
    Task StopSharingAsync(string id, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>The items the user shares, by ID.</summary>
    IAsyncEnumerable<string> EnumerateSharedAsync(CancellationToken cancellationToken) => AsyncEnumerable.Empty<string>();

    // --- Sharing with people (see ProtonAccount.ProtonDriveSharing)

    /// <summary>Invites a Proton user to an item, as a viewer or an editor.</summary>
    Task<ProtonAccount.DrivePerson> InviteAsync(string id, string email, bool editor, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This Drive cannot share");

    /// <summary>The people an item is shared with, and those invited to it.</summary>
    Task<IReadOnlyList<ProtonAccount.DrivePerson>> PeopleAsync(string id, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ProtonAccount.DrivePerson>>([]);

    /// <summary>Takes someone off an item: an invitation withdrawn, or a member removed.</summary>
    Task RemovePersonAsync(string id, ProtonAccount.DrivePerson person, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Makes someone a viewer or an editor of an item.</summary>
    Task ChangeRoleAsync(string id, ProtonAccount.DrivePerson person, bool editor, CancellationToken cancellationToken) => throw new NotSupportedException("This Drive cannot share");

    /// <summary>Has Proton send an invitation's email once more.</summary>
    Task ResendInvitationAsync(string id, string invitationId, CancellationToken cancellationToken) => throw new NotSupportedException("This Drive cannot share");

    /// <summary>The invitations to items others share with the user.</summary>
    Task<IReadOnlyList<ProtonAccount.DriveInvitation>> InvitationsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ProtonAccount.DriveInvitation>>([]);

    /// <summary>The invitations to items others share with the user, those in <paramref name="known"/> as they were read before, not read again.</summary>
    Task<IReadOnlyList<ProtonAccount.DriveInvitation>> InvitationsAsync(IReadOnlyDictionary<string, ProtonAccount.DriveInvitation> known, CancellationToken cancellationToken) =>
        InvitationsAsync(cancellationToken);

    Task AcceptInvitationAsync(string invitationId, string token, CancellationToken cancellationToken) => throw new NotSupportedException("This Drive cannot share");

    Task DeclineInvitationAsync(string invitationId, CancellationToken cancellationToken) => throw new NotSupportedException("This Drive cannot share");

    /// <summary>The items others share with the user, as the Drive page shows items; their IDs are "volume~item".</summary>
    Task<IReadOnlyList<DriveItem>> SharedWithMeAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<DriveItem>>([]);

    /// <summary>Leaves an item another shares with the user.</summary>
    Task LeaveSharedAsync(string id, CancellationToken cancellationToken) => throw new NotSupportedException("This Drive cannot share");

    Task UploadAsync(string localFilePath, string parentId, IProgress<double>? progress, CancellationToken cancellationToken);

    /// <summary>Uploads a local file under a name that is not the local file's own.</summary>
    Task UploadAsAsync(string localFilePath, string name, string parentId, IProgress<double>? progress, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This Drive takes a file only under its own name");

    /// <summary>
    /// Uploads a file that is open, from its start: what is read to check it and what is sent are that very file,
    /// whatever has its path by then.
    /// </summary>
    /// <param name="localFilePath">Where it was opened, for its thumbnail: nothing else is taken from there.</param>
    Task<UploadedFile> UploadOpenFileAsync(FileStream content, string localFilePath, string name, string parentId, IProgress<double>? progress, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This Drive takes a file only by its path");

    /// <summary>
    /// The SHA-1 (hex) of a file's content as a download would bring it: read from the Drive, checked as a download is,
    /// and kept nowhere. Null where this Drive does not read a file so.
    /// </summary>
    Task<string?> ContentSha1Async(string id, IProgress<double>? progress, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    /// <summary>
    /// Downloads a file to a local path that does not exist yet; it appears there only once complete. Returns the
    /// SHA-1 of what was written there (lowercase hex), for a folder download to know it by when it is resumed.
    /// </summary>
    /// <param name="named">
    /// Called with that SHA-1 the moment the file has its name, before anything else can come between: a download
    /// stopped as it ends has its file named still, and whoever counts what arrived must know of it (a folder
    /// download's record, for one, which a stop that came first kept from hearing of a file it then found unrecorded).
    /// </param>
    Task<string> DownloadAsync(string id, string localFilePath, IProgress<double>? progress, CancellationToken cancellationToken, Action<string>? named = null);
}

/// <summary>The Drive account the app works with: Proton, or the in-memory stand-in used for development and tests.</summary>
/// <summary>A public link someone else made, opened: a browser of what it gives, that can only read.</summary>
public interface IPublicLink : IDriveBrowser, IDisposable
{
    /// <summary>The shared item itself: a file, or the folder whose content the link gives.</summary>
    Task<DriveItem> RootAsync(CancellationToken cancellationToken);
}

public interface IDriveBackend : IAsyncDisposable
{
    /// <summary>
    /// Before a sync folder's engine is stopped: no upload takes its last step from now on, and one that is taking it
    /// is waited for, briefly, with a moment more for the engine to record it. A stop that lands in between leaves the
    /// file on the Drive without the engine knowing, and it is then there twice after the next start. Disposing what
    /// comes back lets uploads finish again.
    /// </summary>
    Task<IDisposable> QuietUploadsAsync() => Task.FromResult<IDisposable>(NothingHeld.Instance);

    private sealed class NothingHeld : IDisposable
    {
        public static readonly NothingHeld Instance = new();

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// A public link someone else made, opened as a visitor opens it (<see cref="ProtonAccount.ProtonPublicLink"/>): a
    /// browser of the shared item that can only read. Disposed when done with.
    /// </summary>
    Task<IPublicLink> OpenPublicLinkAsync(ProtonAccount.PublicLinkAddress address, string? password, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Public links open only with a Proton account");

    /// <summary>Whether a public link needs its owner's password besides its address.</summary>
    Task<bool> PublicLinkNeedsPasswordAsync(ProtonAccount.PublicLinkAddress address, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Public links open only with a Proton account");

    /// <summary>"proton", or "test" for the stand-in.</summary>
    string Kind { get; }

    /// <summary>Tells accounts apart; not shown.</summary>
    string AccountId { get; }

    /// <summary>The account as shown to the user.</summary>
    string AccountName { get; }

    string VolumeId { get; }

    string ShareId { get; }

    /// <summary>The top folder of "My files".</summary>
    string RootFolderId { get; }

    IRemoteFileSystemClientFactory FileSystemClients { get; }

    IRemoteEventLogClientFactory EventLogClients { get; }

    IDriveBrowser Browser { get; }

    /// <summary>Why the Drive cannot be reached just now, or null.</summary>
    string? ConnectionProblem { get; }

    /// <summary><see cref="ConnectionProblem"/> changed.</summary>
    event EventHandler? ConnectionChanged;

    /// <summary>The account's session ended on the server's side: the user has to sign in again.</summary>
    event EventHandler<string>? Ended;

    Task<StorageUse> GetStorageUseAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Completes when the Drive can be used: at once for the stand-in; for Proton once the stored session has
    /// been resumed, which waits while Proton cannot be reached. Fails if the session has ended.
    /// </summary>
    Task WaitUntilReadyAsync(CancellationToken cancellationToken);

    /// <summary>Items that could not be read (decrypted, or verified) and are held: kept as they were, not synced.</summary>
    IReadOnlyList<HeldDriveItem> HeldItems => [];

    /// <summary>
    /// Other people's addresses whose keys, as the server lists them, changed since DA Drive first saw them: what is
    /// signed with the new ones is not taken for theirs until the user says so (<see cref="TrustChangedKeys"/>).
    /// </summary>
    IReadOnlyList<string> ChangedKeys => [];

    /// <summary>The user's word that an address's changed keys are the person's. False if none had changed.</summary>
    bool TrustChangedKeys(string email) => false;

    /// <summary>
    /// The user's setting: someone proven an editor of one of the user's shares counts as one only where DA Drive made
    /// them one, or the user says so (<see cref="EditorsToConfirm"/>).
    /// </summary>
    bool CheckEditorRoles
    {
        get => false;
        set { }
    }

    /// <summary>Addresses Proton says are editors of the user's shares, though DA Drive did not make them so: waiting for the user's word.</summary>
    IReadOnlyList<string> EditorsToConfirm => [];

    /// <summary>The user's answer about one of <see cref="EditorsToConfirm"/>; false if it was not asked about.</summary>
    bool AnswerAboutEditor(string email, bool editor) => false;

    /// <summary>
    /// The user asked for the held items to be checked again: someone not proven an editor so far is looked for anew
    /// when their item is read, not only after the wait since the last look that did not prove them.
    /// </summary>
    void LookForEditorsAgain()
    {
    }

    /// <summary>DA Drive itself changed the Drive: what the engines read of its change feed from now on is read anew, not shared from before.</summary>
    void ChangedHere()
    {
    }

    /// <summary><see cref="ChangedKeys"/> changed.</summary>
    event EventHandler? ChangedKeysChanged
    {
        add { }
        remove { }
    }

    /// <summary>
    /// Someone was newly proven an editor of one of the user's shares: items in the user's Drive they signed, held
    /// until now, may read once they are read again.
    /// </summary>
    event EventHandler? EditorsProven
    {
        add { }
        remove { }
    }

    /// <summary><see cref="HeldItems"/> changed.</summary>
    event EventHandler? HeldItemsChanged
    {
        add { }
        remove { }
    }

    /// <summary>
    /// How far the Drive's servers' time is from this computer's, when that is more than signatures may be moved by; null
    /// when it is within that, or not known.
    /// </summary>
    TimeSpan? ClockSkew => null;

    /// <summary>
    /// How far the Drive's servers' time was from this computer's at their latest answer, however little (later than
    /// this computer's: more than zero); null while no answer has given it. Zero for a Drive that keeps no time of its
    /// own. What the Drive dates (when an item went to its trash) is measured against this.
    /// </summary>
    TimeSpan? TimeAheadOfHere => TimeSpan.Zero;

    /// <summary>
    /// The strongest sign standing that Proton changed something this build cannot follow (its encryption model, above
    /// all), or null: Proton refusing this app, else the first other sign. <see cref="ConnectionChanged"/> is raised
    /// when it changes, and when <see cref="ProtonTakesThisApp"/> does.
    /// </summary>
    ProtonAccount.ProtonChangeSignal? ProtonChange => null;

    /// <summary>
    /// Proton answered, as it answers an app it takes, a request sent after it last refused this app (or, when it has
    /// not refused it since this backend was made, any request): what lets go of a hold for its refusal.
    /// </summary>
    bool ProtonTakesThisApp => false;

    /// <summary>Has the held items read again, with every check, in case what held them has passed.</summary>
    Task RecheckHeldItemsAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Has one held item read again, with every check, as <see cref="RecheckHeldItemsAsync"/> does.</summary>
    Task RecheckHeldItemAsync(string linkId, CancellationToken cancellationToken) => RecheckHeldItemsAsync(cancellationToken);

    /// <summary>
    /// Takes a held file's version for its current one, on the user's word that they put it back themselves (a version
    /// restored on the web): only for a file held because its version is older than one seen before for it. The file
    /// passes when it is next read (<see cref="RecheckHeldItemAsync"/>), if nothing else holds it.
    /// </summary>
    /// <returns>False if the item is not held for that.</returns>
    bool AcceptEarlierVersion(string linkId) => false;

    /// <summary>
    /// Takes a held item as it is, on the user's word, although signatures on it do not check out (an old upload of theirs,
    /// or one signed with a key they no longer have): exactly the parts that failed, as they are now. The item passes when
    /// it is next read (<see cref="RecheckHeldItemAsync"/>); anything the server changes in those parts holds it again.
    /// </summary>
    /// <returns>False if the item is not held for signatures the user may accept.</returns>
    bool AcceptUnverified(string linkId) => false;

    /// <summary>Every part of an item the user accepted, for saving.</summary>
    IReadOnlyList<(string LinkId, Proton.Drive.Sdk.Nodes.UnverifiedPart Part)> AcceptedParts => [];

    /// <summary>Takes back the parts the user accepted when the service last ran, for this account.</summary>
    void RestoreAcceptedParts(IReadOnlyList<(string LinkId, Proton.Drive.Sdk.Nodes.UnverifiedPart Part)> accepted)
    {
    }

    /// <summary>Lists again the items held when the service last ran (they are still not synced). Raises no event.</summary>
    void RestoreHeldItems(IReadOnlyList<HeldDriveItem> items)
    {
    }

    /// <summary>Puts a layer over the client the Drive page changes the Drive with (change records note what it does).</summary>
    void UseBrowserLayer(Func<IFileSystemClient<string>, IFileSystemClient<string>> layer)
    {
    }

    /// <summary>
    /// The uploads an earlier run sent the last request of and may not have recorded (it was killed, or the computer
    /// lost power): the Drive's file and version of each (see <see cref="ProtonAccount.CommitNotes"/>).
    /// </summary>
    IReadOnlySet<(string LinkId, string RevisionId)> UnrecordedUploads => new HashSet<(string, string)>();

    /// <summary>
    /// Has the sync engines take these items up again, each as it is on the Drive now (or as gone, for one removed): for
    /// changes that were held and have since been recorded by a DA Drive, or accepted by the user.
    /// </summary>
    Task<ReleaseResult> ReleaseAsync(IReadOnlyList<(string Id, bool Removed)> items, CancellationToken cancellationToken) =>
        Task.FromResult(new ReleaseResult([.. items.Select(item => item.Id)], [.. items.Select(item => item.Id)], [], CutShort: false) { Passed = [.. items.Select(item => item.Id)] });
}

/// <summary>What came of one go at passing held items on to the engines.</summary>
/// <param name="Asked">The items the Drive was asked about in this go (a removed one needs no asking, and is among them).</param>
/// <param name="Tried">The items the Drive answered for: put before the engines, or answered with something that could not be used.</param>
/// <param name="Gone">Items that are not on the Drive any more: nothing to pass on. (Not passed on as removed: whether they are removed is for the change feed to say, where removals are held like any other.)</param>
/// <param name="CutShort">The go's time ran out before every item was asked about.</param>
public sealed record ReleaseResult(IReadOnlyList<string> Asked, IReadOnlyList<string> Tried, IReadOnlyList<string> Gone, bool CutShort)
{
    public static readonly ReleaseResult Nothing = new([], [], [], CutShort: false);

    /// <summary>Of <see cref="Tried"/>, the items put before the engines: answered with the item itself, or removed.</summary>
    public IReadOnlyList<string> Passed { get; init; } = [];
}

/// <summary>
/// A version came with content of another size than this computer recorded for it: the server may have sent another
/// version's content (and its signed details) for the one asked for. Nothing of it is kept.
/// </summary>
public sealed class VersionNotAsRecordedException(long came, long recorded)
    : Exception($"the Drive sent {came:N0} bytes for it where this computer recorded {recorded:N0} for that version, so another version's content may have been sent in its place, and nothing of it was taken");

