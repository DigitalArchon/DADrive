// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.IO;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem.Client;

/// <summary>
/// Receives a downloaded file. The content always goes into a temporary file beside the destination,
/// and that file takes the destination's name only once it is complete, verified and on disk.
/// </summary>
/// <remarks>
/// <para>Order of the final steps, each chosen so that a failure or a crash loses nothing:</para>
/// <list type="number">
/// <item>The content is checked against the expected checksum.</item>
/// <item>The temporary file is written through to disk, so the destination never names an incomplete file.</item>
/// <item>
/// When replacing an existing file, the two are swapped in one atomic step, and only then is the old one
/// looked at: if it is not the file that was expected (it was edited or replaced in the meantime), the
/// swap is undone and the operation fails, leaving the newer local file in place.
/// </item>
/// <item>
/// The version replaced goes to the desktop Trash under its own name, as a removed file would: a download never
/// destroys what was here. If it cannot go to the Trash, the swap is undone and the operation fails.
/// </item>
/// <item>The folder is written through to disk before success is reported.</item>
/// </list>
/// </remarks>
internal sealed class LinuxRevisionCreationProcess : IDestinationRevision<long>
{
    private readonly SafeFd _parent;
    private readonly SafeFd _file;
    private readonly string _tempName;
    private readonly string _finalName;
    private readonly NodeInfo<long>? _initialInfo;
    private readonly NodeInfo<long> _finalInfo;
    private readonly Action<Progress>? _progressCallback;
    private readonly ILogger _logger;
    private readonly IContentWitness? _contentWitness;
    private readonly DesktopTrash _trash;
    private FdStream? _fileStream;
    private Stream? _contentStream;
    private bool _succeeded;
    private bool _disposed;

    /// <param name="parent">The open destination folder. Owned by this object from here on.</param>
    /// <param name="file">The open temporary file. Owned by this object from here on.</param>
    /// <param name="initialInfo">The existing file being replaced, as the engine knows it; null when creating a new file.</param>
    public LinuxRevisionCreationProcess(
        SafeFd parent,
        SafeFd file,
        string tempName,
        string finalName,
        NodeInfo<long>? initialInfo,
        NodeInfo<long> fileInfo,
        NodeInfo<long> finalInfo,
        Action<Progress>? progressCallback,
        ILogger logger,
        DesktopTrash trash,
        IContentWitness? contentWitness = null,
        bool replacesPlaceholder = false,
        OnDemand.OnDemandState? onDemandAfter = null)
    {
        _onDemandAfter = onDemandAfter;
        _replacesPlaceholder = replacesPlaceholder;
        _contentWitness = contentWitness;
        _trash = trash;
        _parent = parent;
        _file = file;
        _tempName = tempName;
        _finalName = finalName;
        _initialInfo = initialInfo;
        FileInfo = fileInfo;
        _finalInfo = finalInfo;
        _progressCallback = progressCallback;
        _logger = logger;
    }

    public NodeInfo<long> FileInfo { get; }

    public NodeInfo<long> BackupInfo { get; set; } = NodeInfo<long>.Empty();

    /// <summary>The sync folder's shared state: a file held for a program writing it is noted there (see Writers).</summary>
    public WatchingState? Watching { get; init; }

    /// <summary>Told when this computer's version is kept beside the download, as the engine asked (an edit conflict).</summary>
    public KeptCopies? Kept { get; init; }

    /// <summary>Where a replaced file is said to have been, in the Trash: in a folder with files on demand, its place on the mount.</summary>
    public Func<string, string>? TrashedPath { get; init; }

    public bool ImmediateHydrationRequired => true;

    public bool ChecksumVerificationEnabled => true;

    public bool CanGetContentStream => true;

    public Stream GetContentStream()
    {
        if (_contentStream is not null)
        {
            throw new InvalidOperationException("Content can be written only once");
        }

        // No more than the file is said to hold, and an allowance: the disk is not filled before the end's check fails.
        _fileStream = new FdStream(_file, writable: true, FileInfo.Id) { WriteLimit = FdStream.LimitFor(_finalInfo.Size), Room = DiskReserve.Spare };
        _contentStream = _progressCallback is not null ? new WriteOnlyProgressReportingStream(_fileStream, _progressCallback) : _fileStream;

        return _contentStream;
    }

    public async Task WriteContentAsync(Stream source, FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
    {
        var destination = GetContentStream();
        await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<NodeInfo<long>> FinishAsync(FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_contentStream is not null)
        {
            await _contentStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        return await Task.Run(() => Finish(expectedChecksum, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;

        if (!_succeeded)
        {
            DeleteTemporaryFile();
        }

        _contentStream?.Dispose();
        _file.Dispose();
        _parent.Dispose();

        return ValueTask.CompletedTask;
    }

    private NodeInfo<long> Finish(FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
    {
        if (_fileStream is not null)
        {
            // Cut off anything beyond what was written.
            Check(Libc.FTruncate(_file.Value, _fileStream.Position), "truncate");
        }

        var hashes = VerifyChecksum(expectedChecksum, cancellationToken);

        // No longer a download in progress, before it can change places with the file it replaces: whatever is found
        // under this name from here on may be the user's own file, and is not to be cleaned up (see StaleTemporaries).
        if (!StaleTemporaries.Unmark(_file))
        {
            throw new FileSystemClientException<long>("The downloaded file could not be made ready to take its name", FileSystemErrorCode.Unknown, FileInfo.Id);
        }

        // An empty file under a name the engine gives a Proton Doc or Sheet is its placeholder, whether it is new or
        // takes the place of the one before (the document's version on the Drive changed). It is given a
        // line that says what it is (see DocumentPlaceholders.Note for why it must not stay empty), and made
        // read-only, so that a program about to write into it is told by the file. (What it wrote would go nowhere:
        // nothing is uploaded onto a document.) The hashes kept of it are of the file as it now is.
        if (DocumentPlaceholders.HasEnding(_finalName) && (_fileStream?.Position ?? 0) == 0)
        {
            new FdStream(_file, writable: true, FileInfo.Id).Write(System.Text.Encoding.UTF8.GetBytes(DocumentPlaceholders.Note));

            hashes = LinuxFileRevision.ComputeHashes(_file, FileInfo.Id, cancellationToken);

            // The time it has (the document's, where the Drive gives one), to be put back should that alone change (see
            // DocumentPlaceholders.PutBackTime). Before the mode: a user attribute is set only on a file that may be written.
            SetLastWriteTime();
            DocumentPlaceholders.MarkTime(_file, Errors.Mapped(() => LinuxFs.Describe(_file), FileInfo.Id).LastWriteTimeUtc);

            Check(Libc.FChmod(_file.Value, DocumentPlaceholders.Mode), "chmod");
            _isPlaceholder = true;
        }

        SetLastWriteTime();

        // Content and times reach the disk before the file gets its real name.
        Check(Libc.FSync(_file.Value), "fsync");
        cancellationToken.ThrowIfCancellationRequested();

        // What the file holds, read back from it after it was written: recorded before it gets its real name (which
        // changes neither its ID nor its content), so that whoever hears of it under that name knows it as synced. Said
        // after, the watcher's word of the new name could come first, and the file was read again to be compared with
        // the Drive's copy (LateAdoption). A file whose rename then fails is gone; its record is dropped with the next pass.
        var stat = Errors.Mapped(() => LinuxFs.Describe(_file), FileInfo.Id);
        _contentWitness?.Saw(stat.Id, stat.Size, stat.LastWriteTimeUtc, hashes);
        if (_onDemandAfter is { } after)
        {
            after.InSyncAt(stat.Size, stat.LastWriteTimeUtc).Write(_file, FileInfo.Id);
            stat = OnDemand.OnDemandView.Of(_file, stat);
        }

        Promote(hashes, stat, cancellationToken);
        _succeeded = true;

        SyncParentDirectory();

        return new NodeInfo<long>()
            .WithId(stat.Id)
            .WithName(_finalName)
            .WithParentId(_finalInfo.ParentId)
            .WithAttributes(LinuxAttributes.Of(stat.Kind) | stat.Marks)
            .WithLastWriteTimeUtc(stat.LastWriteTimeUtc)
            .WithSize(stat.Size)
            .WithPlaceholderState(stat.Placeholder);
    }

    /// <summary>Reads the written file back, checks it against the expected SHA-1 (when there is one), and returns its hashes.</summary>
    private ContentHashes VerifyChecksum(FileContentChecksum expectedChecksum, CancellationToken cancellationToken)
    {
        var hashes = LinuxFileRevision.ComputeHashes(_file, FileInfo.Id, cancellationToken);
        if (expectedChecksum.Sha1 is null || hashes.Sha1.AsSpan().SequenceEqual(expectedChecksum.Sha1.Value.Span))
        {
            return hashes;
        }

        if (expectedChecksum.Sha1Verified)
        {
            throw new FileSystemClientException<long>("Downloaded file SHA1 differs from expected", FileSystemErrorCode.IntegrityFailure, 0);
        }

        // The expected value itself is not vouched for (it comes from unsigned data), so, like the Windows
        // client, this is noted and not treated as proof of a bad download.
        _logger.LogWarning("Downloaded file content differs from an unverified expected checksum");

        return hashes;
    }

    private unsafe void SetLastWriteTime()
    {
        if (_finalInfo.LastWriteTimeUtc == DateTime.MinValue)
        {
            return;
        }

        var times = stackalloc Libc.Timespec[2];
        times[0] = new Libc.Timespec { Seconds = 0, Nanoseconds = Libc.UTIME_OMIT };
        times[1] = LinuxFs.ToTimespec(_finalInfo.LastWriteTimeUtc);
        Check(Libc.FUtimeNs(_file.Value, times), "futimens");
    }

    /// <summary>
    /// In a folder with files on demand, the state the download gets (its content here, in sync at its size and time,
    /// the file's "keep" mark kept): null elsewhere. The file it replaces is then seen as the engine sees it, and is
    /// removed rather than kept in the Trash when its content was not here (it held nothing).
    /// </summary>
    private readonly OnDemand.OnDemandState? _onDemandAfter;

    /// <summary>Whether what is being finished is a document's placeholder.</summary>
    private bool _isPlaceholder;

    /// <summary>Whether the file this one replaces is a document's placeholder.</summary>
    private readonly bool _replacesPlaceholder;

    /// <summary>Gives the finished temporary file its real name.</summary>
    /// <param name="written">What the download holds, as written: on a failure after it had the file's name, it is removed only if it still holds just that.</param>
    /// <param name="download">The download, as it was when it was written.</param>
    private void Promote(ContentHashes written, NodeStat download, CancellationToken cancellationToken)
    {
        if (_initialInfo is null)
        {
            // A new file: it must not take the place of anything.
            Check(Libc.RenameAt2(_parent.Value, _tempName, _parent.Value, _finalName, Libc.RENAME_NOREPLACE), "rename");

            return;
        }

        var original = DescribeOriginal(_finalName);
        ThrowIfNotExpected(original, _initialInfo);

        // The new version gets the permissions the file had (a new file's are narrowed by the user's umask): a file
        // shared with the group, or made executable, stays so. A document's placeholder stays read-only, whatever the
        // one it replaces was (one made before placeholders were, or made writable by hand). A file with content that
        // takes a placeholder's place (an ordinary file named like one, which had arrived empty) keeps the mode it was
        // made with, as a new file: the placeholder's read-only mode was never the user's (fifth review, D10).
        if (_isPlaceholder)
        {
            Check(Libc.FChmod(_file.Value, DocumentPlaceholders.Mode), "chmod");
        }
        else if (!_replacesPlaceholder)
        {
            // No ACL but the file's: one the folder's default ACL gave the new version goes first, or it stays, open to
            // whom it names (review of c844157, finding 2).
            RemoveAccessAcl();

            // Its ACL, where it has one, before its mode: the mode's group bits are the ACL's mask, and given to a file
            // without the ACL, even for a moment, they grant the whole group what the mask allows (reviews of 2e7d00a,
            // finding 2, and of 01a6a8d, finding 31). The mode then sets the same entries the ACL gave.
            CopyAccessAcl(original);
            Check(Libc.FChmod(_file.Value, original.Mode & 0x1FF), "chmod");
        }

        if (!BackupInfo.IsEmpty)
        {
            // The engine wants the existing file kept under another name. Nothing is destroyed on this path.
            var backupName = NameValidator.ShortenToFit(!string.IsNullOrEmpty(BackupInfo.Name) ? BackupInfo.Name : Path.GetFileName(BackupInfo.Path));
            NameValidator.ThrowIfInvalid(backupName);

            Check(Libc.RenameAt2(_parent.Value, _finalName, _parent.Value, backupName, Libc.RENAME_NOREPLACE), "rename");
            if (Libc.RenameAt2(_parent.Value, _tempName, _parent.Value, _finalName, Libc.RENAME_NOREPLACE) != 0)
            {
                // The download could not take the name: the original goes back under it, rather than being left under the
                // backup name only, which the engine would take for a rename of the file.
                var errno = Marshal.GetLastPInvokeError();
                if (Libc.RenameAt2(_parent.Value, backupName, _parent.Value, _finalName, Libc.RENAME_NOREPLACE) != 0)
                {
                    _logger.LogError("A file kept under a backup name could not be put back under its own: error {ErrorCode}", Marshal.GetLastPInvokeError());
                }

                throw Errors.Map(new LinuxIoException(errno, "rename"), FileInfo.Id);
            }

            Kept?.KeptHere(Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(FileInfo.Path)) ?? string.Empty, backupName), _finalName);

            return;
        }

        LinuxFileSystemClient.CheckBeforeDiscard(_contentWitness, Watching, _parent, _finalName, original, _initialInfo.Path, cancellationToken);

        // Nor while a program has the file open for writing: it would go on writing into the version replaced, which
        // goes to the Trash, and nothing it saved from then on would reach the Drive (see Writers). Asked again here, as
        // the download took its time; and of what came out, below, for a program that opened it in between.
        Writers.ThrowIfAny(_parent, _finalName, _initialInfo.Id, _logger, Watching);

        // Swap, then look at what came out. Between the check above and this point the file may have been
        // edited or replaced; a plain replacing rename would silently destroy that.
        Check(Libc.RenameAt2(_parent.Value, _tempName, _parent.Value, _finalName, Libc.RENAME_EXCHANGE), "rename");

        try
        {
            var replaced = DescribeOriginal(_tempName);
            ThrowIfNotExpected(replaced, _initialInfo);
            // Even the last check can race a save. Verify the file that actually came out of the
            // exchange, using its original path for a damage hold. A refusal rolls the swap back.
            LinuxFileSystemClient.CheckBeforeDiscard(_contentWitness, Watching, _parent, _tempName, replaced, _initialInfo.Path, cancellationToken);
            Writers.ThrowIfAny(_parent, _tempName, _initialInfo.Id, _logger, Watching);

            if (_onDemandAfter is not null && LinuxFileSystemClient.IsEmptyPlaceholder(replaced))
            {
                // A placeholder held nothing of its own: there is nothing to keep.
                Check(Libc.UnlinkAt(_parent.Value, _tempName, 0), "unlink");

                return;
            }

            // The version replaced is kept in the Trash, under its own name and with its own place recorded.
            Errors.Mapped(() => _trash.MoveToTrash(_parent, _tempName, TrashedPath?.Invoke(_finalInfo.Path) ?? _finalInfo.Path, replaced.Device, trashedAs: _finalName, expectedId: replaced.Id), _initialInfo.Id);
        }
        catch
        {
            RollBack(written, download);

            throw;
        }
    }

    /// <summary>
    /// After the download had the file's name and the version it replaced could not be kept: the local file goes back
    /// under its name, and nothing anyone saved meanwhile is lost (public beta review of 7 December, second check). While
    /// the download had the name, a program may have saved into it (in place), or put a file of its own there (saving by
    /// renaming over it). The download is removed only if it still holds exactly what was downloaded, which the Drive has;
    /// anything else is kept beside the file, under a name that says so, and syncs like any file.
    /// </summary>
    private void RollBack(ContentHashes written, NodeStat download)
    {
        if (!(LinuxFs.TryDescribeAt(_parent.Value, _finalName, out var there) && there.Id == download.Id))
        {
            // Not the download under the name any more: what is there now is someone's save, and stays. The version that
            // was replaced is under the temporary name: kept beside it, rather than put back over that save.
            KeepVisible("A replaced file could not be put back under its name, as something else has it now");

            return;
        }

        if (Libc.RenameAt2(_parent.Value, _tempName, _parent.Value, _finalName, Libc.RENAME_EXCHANGE) != 0)
        {
            // Both are still there, each under one of the two names.
            _logger.LogError("A replaced file could not be put back under its name: error {ErrorCode}", Marshal.GetLastPInvokeError());
            _succeeded = true;

            return;
        }

        // The download, under the temporary name again: removed on disposal only if nothing was saved into it.
        if (!HoldsOnly(written, download))
        {
            KeepVisible("A downloaded file that was written to while it had the file's name could not be kept under it");
        }
    }

    /// <summary>Whether the download still holds exactly what was written to it (read through its own handle).</summary>
    private bool HoldsOnly(ContentHashes written, NodeStat download)
    {
        try
        {
            var now = LinuxFs.Describe(_file);
            if (now.Size != download.Size)
            {
                return false;
            }

            var read = LinuxFileRevision.ComputeHashes(_file, FileInfo.Id, CancellationToken.None);

            return read.Sha256.AsSpan().SequenceEqual(written.Sha256) && LinuxFs.Describe(_file).Size == download.Size;
        }
        catch (Exception ex) when (ex is LinuxIoException or IOException or FileSystemClientException<long>)
        {
            return false;
        }
    }

    /// <summary>
    /// Gives what is under the temporary name a visible name beside the file ("report (kept by DA Drive).odt"), so that it
    /// is neither removed on disposal nor hidden: it then syncs as a new file. Left under the temporary name if no name
    /// can be given (then not removed either).
    /// </summary>
    private void KeepVisible(string why)
    {
        _succeeded = true;
        var extension = Path.GetExtension(_finalName);
        if (extension.Length == 0 || extension.Length == _finalName.Length || extension.Length > 16)
        {
            extension = string.Empty;
        }

        var stem = _finalName[..^extension.Length];
        for (var n = 1; n <= 100; n++)
        {
            var name = NameValidator.ShortenToFit(n == 1 ? $"{stem} (kept by DA Drive){extension}" : $"{stem} (kept by DA Drive {n}){extension}");
            if (Libc.RenameAt2(_parent.Value, _tempName, _parent.Value, name, Libc.RENAME_NOREPLACE) == 0)
            {
                _logger.LogWarning("{Why}: kept beside it, under another name", why);

                return;
            }

            if (Marshal.GetLastPInvokeError() != Libc.EEXIST)
            {
                break;
            }
        }

        _logger.LogError("{Why}, nor given a name of its own: it is left under its temporary name", why);
    }

    private NodeStat DescribeOriginal(string name)
    {
        var id = _initialInfo!.Id;
        NodeStat stat = default;

        if (!Errors.Mapped(() => LinuxFs.TryDescribeAt(_parent.Value, name, out stat), id))
        {
            throw new FileSystemClientException<long>("The file to replace is no longer there", FileSystemErrorCode.PathNotFound, id);
        }

        return _onDemandAfter is not null ? OnDemand.OnDemandView.Of(_parent.Value, name, stat) : stat;
    }

    private static void ThrowIfNotExpected(NodeStat actual, NodeInfo<long> expected)
    {
        if (actual.Kind != NodeKind.File)
        {
            throw new FileSystemClientException<long>("The file to replace is no longer a file", FileSystemErrorCode.MetadataMismatch, expected.Id);
        }

        if (expected.Id != 0 && actual.Id != expected.Id)
        {
            throw new FileSystemClientException<long>("The file to replace has been replaced by another", FileSystemErrorCode.IdentityMismatch, expected.Id);
        }

        LinuxFileSystemClient.ThrowIfMetadataMismatch(actual, expected);
    }

    private void SyncParentDirectory()
    {
        // Makes the rename itself survive a crash, before the engine records the download as done.
        try
        {
            using var directory = LinuxFs.Open(_parent.Value, ".", Libc.O_RDONLY | Libc.O_DIRECTORY, "open");
            if (Libc.FSync(directory.Value) != 0)
            {
                _logger.LogWarning("Could not write a folder through to disk: error {ErrorCode}", Marshal.GetLastPInvokeError());
            }
        }
        catch (LinuxIoException ex)
        {
            _logger.LogWarning("Could not write a folder through to disk: error {ErrorCode}", ex.Errno);
        }
    }

    private void DeleteTemporaryFile()
    {
        try
        {
            // Only if the name still belongs to the file created here.
            if (LinuxFs.TryGetId(_file.Value, out var id, out _)
                && LinuxFs.TryDescribeAt(_parent.Value, _tempName, out var stat)
                && stat.Id == id)
            {
                _ = Libc.UnlinkAt(_parent.Value, _tempName, 0);
            }
        }
        catch (LinuxIoException)
        {
        }
    }

    private const string AccessAcl = "system.posix_acl_access";

    /// <summary>Takes away the new version's access ACL, if it has one (from its folder's default ACL).</summary>
    private void RemoveAccessAcl()
    {
        if (Libc.FRemoveXAttr(_file.Value, AccessAcl) != 0 && Marshal.GetLastPInvokeError() is var errno && errno is not (Libc.ENODATA or Libc.EOPNOTSUPP))
        {
            throw Errors.Map(new LinuxIoException(errno, "removexattr"), FileInfo.Id);
        }
    }

    /// <summary>
    /// Gives the new version the access ACL of the file it replaces, if that has one. One that cannot be read or given
    /// fails the new version (the engine tries again later), rather than leave it open to more than the file was.
    /// </summary>
    private unsafe void CopyAccessAcl(NodeStat original)
    {
        var fd = Libc.OpenAt(_parent.Value, _finalName, Libc.O_RDONLY | Libc.O_NOFOLLOW | Libc.O_NONBLOCK | Libc.O_NOCTTY | Libc.O_CLOEXEC, 0);
        if (fd < 0)
        {
            throw Errors.Map(new LinuxIoException(Marshal.GetLastPInvokeError(), "open"), FileInfo.Id);
        }

        using var file = new SafeFd(fd);
        if (LinuxFs.Describe(file).Id != original.Id)
        {
            throw new FileSystemClientException<long>("The file to replace is no longer the one it was", FileSystemErrorCode.Unknown, FileInfo.Id);
        }

        var size = Libc.FGetXAttr(file.Value, AccessAcl, null, 0);
        if (size < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno is Libc.ENODATA or Libc.EOPNOTSUPP)
            {
                // None: the mode says all there is.
                return;
            }

            throw Errors.Map(new LinuxIoException(errno, "getxattr"), FileInfo.Id);
        }

        var acl = new byte[size];
        fixed (byte* value = acl)
        {
            size = Libc.FGetXAttr(file.Value, AccessAcl, value, (nuint)acl.Length);
            if (size < 0)
            {
                throw Errors.Map(new LinuxIoException(Marshal.GetLastPInvokeError(), "getxattr"), FileInfo.Id);
            }

            Check(Libc.FSetXAttr(_file.Value, AccessAcl, value, (nuint)size, 0), "setxattr");
        }
    }

    private void Check(int result, string operation)
    {
        if (result != 0)
        {
            throw Errors.Map(new LinuxIoException(Marshal.GetLastPInvokeError(), operation), FileInfo.Id);
        }
    }
}
