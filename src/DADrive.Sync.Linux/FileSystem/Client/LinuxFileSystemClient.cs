// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;
using Proton.Drive.Shared.Extensions;
using Proton.Drive.Shared.IO;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem.Client;

/// <summary>
/// The engine's hands on the local file system: it lists folders and creates, replaces, moves and
/// removes files and folders in a sync folder.
/// </summary>
/// <remarks>
/// <para>Rules every operation follows:</para>
/// <list type="bullet">
/// <item>
/// The folder containing the target is opened first and checked to be the folder the engine means
/// (by file ID). Everything after that is done relative to that open folder, by name, so a rename
/// higher up cannot redirect it.
/// </item>
/// <item>
/// The target itself is checked the same way, and against the size and time the engine last saw. If the
/// file has changed since, the operation fails and the engine looks again, instead of acting on old knowledge.
/// </item>
/// <item>Symbolic links are never followed and never synced; to the engine they do not exist.</item>
/// <item>Nothing is overwritten by accident: creating and moving refuse to replace an existing entry.</item>
/// <item>Removing means moving to the desktop Trash.</item>
/// <item>Names are checked before use, so a name from the remote side cannot point outside its folder.</item>
/// </list>
/// </remarks>
internal sealed partial class LinuxFileSystemClient : IFileSystemClient<long>
{
    /// <summary>How long a listing waits for the watcher to have looked through the whole folder.</summary>
    private static readonly TimeSpan FurtherNamesWait = TimeSpan.FromSeconds(30);

    private readonly IThumbnailGenerator _thumbnailGenerator;
    private readonly IFileMetadataGenerator _fileMetadataGenerator;
    private readonly IPhotoTagsGenerator _photoTagsGenerator;
    private readonly DesktopTrash _trash;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IContentWitness? _contentWitness;
    private readonly long _syncRootId;
    private readonly string? _syncRootPath;
    private readonly FurtherNames? _furtherNames;
    private readonly SkippedEntries? _skipped;
    private readonly WatchingState? _watchingState;
    private readonly ulong _syncRootFileSystemId;

    /// <param name="contentWitness">Told the hashes of every file read for an upload or written from a download.</param>
    /// <param name="syncRootId">The sync folder's file ID: the desktop Trash is left out there only. 0 if not known.</param>
    /// <param name="furtherNames">The sync folder's further names (hard links), kept by its watcher: left out of listings.</param>
    /// <param name="skipped">Told what each listing leaves out that the user would expect synced.</param>
    /// <param name="syncRootPath">The sync folder's path: every path is then followed from it down, never through a link.</param>
    /// <param name="watchingState">
    /// Whether the folder's changes are noticed just now: a folder is removed only while they are (see
    /// <see cref="WatchingState"/>). Null where nothing watches (tests of the client alone).
    /// </param>
    /// <param name="syncRootFileSystemId">
    /// The file system the sync folder was set up on (its f_fsid), 0 if not known. With the sync folder's file ID, what
    /// is at its path is checked to be the folder each time it is opened: see <see cref="OpenSyncRoot"/>.
    /// </param>
    /// <summary>Told of the copies the engine keeps here under names of its own (see <see cref="KeptCopies"/>).</summary>
    public KeptCopies? Kept { get; init; }

    public LinuxFileSystemClient(
        IThumbnailGenerator thumbnailGenerator,
        IFileMetadataGenerator fileMetadataGenerator,
        IPhotoTagsGenerator photoTagsGenerator,
        DesktopTrash trash,
        ILoggerFactory loggerFactory,
        IContentWitness? contentWitness = null,
        long syncRootId = 0,
        FurtherNames? furtherNames = null,
        SkippedEntries? skipped = null,
        string? syncRootPath = null,
        WatchingState? watchingState = null,
        ulong syncRootFileSystemId = 0,
        OnDemand.OnDemandStore? onDemand = null)
    {
        _onDemand = onDemand;
        _watchingState = watchingState;
        _syncRootFileSystemId = syncRootFileSystemId;
        _contentWitness = contentWitness;
        _syncRootId = syncRootId;
        _syncRootPath = syncRootPath is null ? null : Path.TrimEndingDirectorySeparator(syncRootPath);
        if (_syncRootPath is not null && (_syncRootPath.Length < 2 || !Path.IsPathRooted(_syncRootPath)))
        {
            throw new ArgumentException("A sync folder's path must be a full path below the file system root", nameof(syncRootPath));
        }

        _furtherNames = furtherNames;
        _skipped = skipped;
        _thumbnailGenerator = thumbnailGenerator;
        _fileMetadataGenerator = fileMetadataGenerator;
        _photoTagsGenerator = photoTagsGenerator;
        _trash = trash;
        _loggerFactory = loggerFactory;
    }

    public void Connect(string syncRootPath, IFileHydrationDemandHandler<long> fileHydrationDemandHandler)
    {
        // In a folder with files on demand, the store takes fetches from here on; elsewhere files are always whole.
        _onDemand?.Connect(fileHydrationDemandHandler);
    }

    public Task DisconnectAsync()
    {
        _onDemand?.Disconnect();

        return Task.CompletedTask;
    }

    public Task<NodeInfo<long>> GetInfoAsync(NodeInfo<long> info, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var name = Path.GetFileName(info.Path);
        if (string.IsNullOrEmpty(name))
        {
            // A root folder: it has no name of its own in the path.
            using var directory = OpenDirectory(info.Path, info.Id, Libc.O_PATH);
            var directoryStat = Describe(directory, info.Id);
            ThrowIfNot(NodeKind.Directory, directoryStat, info.Id);
            ThrowIfIdentityMismatch(directoryStat.Id, info.Id);
            if (_onDemand is not null)
            {
                // Folders are always in sync (see OnDemandView); the root's own state the engine never reads.
                directoryStat = directoryStat with { Placeholder = PlaceholderState.Placeholder | PlaceholderState.InSync };
            }

            return Task.FromResult(ToNodeInfo(directoryStat, string.Empty));
        }

        using var parent = OpenParent(info, out var parentStat);
        var stat = DescribeEntry(parent, parentStat, name, info.Id);
        ThrowIfIdentityMismatch(stat.Id, info.Id);

        return Task.FromResult(ToNodeInfo(stat, name).WithParentId(parentStat.Id));
    }

    public async IAsyncEnumerable<NodeInfo<long>> EnumerateAsync(NodeInfo<long> info, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfPathIsUnsafe(info.Path);

        using var directory = OpenDirectory(info.Path, info.Id, Libc.O_PATH);
        var directoryStat = Describe(directory, info.Id);
        ThrowIfNot(NodeKind.Directory, directoryStat, info.Id);
        ThrowIfIdentityMismatch(directoryStat.Id, info.Id);

        var badNames = 0;
        var names = Errors.Mapped(() => LinuxFs.ReadNames(directory, () => badNames++), info.Id);
        var unreadable = new List<string>();
        var elsewhere = new List<string>();
        var links = 0;
        var temporaries = 0;
        var excluded = 0;
        var inSyncRoot = IsSyncRoot(directoryStat.Id);

        foreach (var name in names)
        {
            cancellationToken.ThrowIfCancellationRequested();

            NodeStat stat = default;
            var cannotList = false;
            var onAnotherFileSystem = false;
            if (!Errors.Mapped(() => SyncExclusions.TryDescribeSyncable(directory.Value, name, directoryStat.Device, inSyncRoot, out stat, out cannotList, out onAnotherFileSystem, onDemand: _onDemand is not null, restoreTime: _watchingState?.ReadOnly != true), info.Id))
            {
                if (cannotList)
                {
                    unreadable.Add(name);
                }
                else if (onAnotherFileSystem)
                {
                    elsewhere.Add(name);
                }
                else if (SkippedEntries.IsLinkOrSpecial(stat))
                {
                    links++;
                }

                continue;
            }

            if (SkippedEntries.IsUsersTemporary(name, stat.Kind == NodeKind.Directory))
            {
                // Listed all the same: it is the engine that leaves these out, by their names.
                temporaries++;
            }
            else if (_skipped?.IsExcluded(info.Path, name, stat.Kind == NodeKind.Directory) == true)
            {
                excluded++;
            }

            if (stat.Kind == NodeKind.File && stat.LinkCount > 1 && await IsFurtherNameAsync(directoryStat.Id, name, stat.Id, cancellationToken).ConfigureAwait(false))
            {
                // The file is listed under its own name; under this one, the engine would take it to have moved here.
                continue;
            }

            yield return ToNodeInfo(stat, name).WithParentId(directoryStat.Id);
        }

        // Listed whole: what it left out is told, replacing what the last listing of it said.
        _skipped?.Listed(info.Path, unreadable, badNames, elsewhere, links, temporaries, excluded);
    }

    public Task<ISourceRevision> OpenFileForReadingAsync(NodeInfo<long> info, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var parent = OpenParent(info, out _);
        var name = Path.GetFileName(info.Path);

        // Non-blocking, so that opening something that turns out to be a pipe cannot hang; it has no effect on regular files.
        var file = Errors.Mapped(() => LinuxFs.Open(parent.Value, name, Libc.O_RDONLY | Libc.O_NOFOLLOW | Libc.O_NONBLOCK, "open"), info.Id);
        try
        {
            var stat = Describe(file, info.Id);
            ThrowIfNot(NodeKind.File, stat, info.Id);
            ThrowIfIdentityMismatch(stat.Id, info.Id);
            if (_onDemand is not null)
            {
                // A file whose content is not here is never read for an upload: the engine fetches it first.
                stat = OnDemand.OnDemandView.Of(file, stat);
                ThrowIfNotHere(stat, info.Id);

                // Nor one a program still writes into through the mount: it goes up once closed, never half written.
                // Its close has it tried again; meanwhile, after a while, the folder names it.
                if (_onDemand.HoldsUpload(stat.Id, info.Path is { Length: > 0 } path ? path : info.Name))
                {
                    throw DADrive.Sync.Safety.Refusal.Of(OnDemand.OnDemandStore.StillWrittenRefusal, FileSystemErrorCode.UnauthorizedAccess, info.Id);
                }
            }

            ThrowIfMetadataMismatch(stat, info);

            return Task.FromResult<ISourceRevision>(new LinuxFileRevision(file, stat, info.Path, _thumbnailGenerator, _fileMetadataGenerator, _photoTagsGenerator, _contentWitness));
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public Task<NodeInfo<long>> CreateDirectoryAsync(NodeInfo<long> info, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var name = GetValidatedName(info);
        using var parent = OpenParent(info, out var parentStat);

        // 0777 less the user's umask: the same permissions a folder made in the file manager gets.
        if (Libc.MkdirAt(parent.Value, name, 0x1FF) != 0)
        {
            throw Errors.Map(new LinuxIoException(Marshal.GetLastPInvokeError(), "mkdir"), 0);
        }

        WriteThrough(parent);
        if (_onDemand is not null)
        {
            InheritMarks(parent, name);
        }

        var stat = DescribeEntry(parent, parentStat, name, 0);
        Changed(parentStat.Id, name, stat.Id, gone: false);

        return Task.FromResult(ToNodeInfo(stat, name).WithParentId(parentStat.Id));
    }

    public Task<IDestinationRevision<long>> CreateFileAsync(
        NodeInfo<long> info,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Progress>? progressCallback,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var name = GetValidatedName(info);
        var tempName = GetTempName(tempFileName);
        if (_onDemand is not null)
        {
            return Task.FromResult(CreatePlaceholder(info, name, tempName));
        }

        var parent = OpenParent(info, out var parentStat);

        try
        {
            // An early, friendly check. What really guarantees that nothing is replaced is the final rename, which refuses to.
            if (Errors.Mapped(() => LinuxFs.TryDescribeAt(parent.Value, name, out _), 0))
            {
                throw new FileSystemClientException<long>("An entry with this name already exists", FileSystemErrorCode.DuplicateName, 0);
            }

            // 0666 less the user's umask: the same permissions any newly saved file gets.
            return Task.FromResult(CreateProcess(parent, parentStat, tempName, name, initialInfo: null, info, mode: 0x1B6, progressCallback));
        }
        catch
        {
            parent.Dispose();
            throw;
        }
    }

    public Task<IDestinationRevision<long>> CreateRevisionAsync(
        NodeInfo<long> info,
        long size,
        DateTime lastWriteTime,
        string? tempFileName,
        IThumbnailProvider thumbnailProvider,
        IFileMetadataProvider fileMetadataProvider,
        Action<Progress>? progressCallback,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var name = GetValidatedName(info);
        var tempName = GetTempName(tempFileName);

        // The Archive attribute is how the engine asks for the existing file to be backed up first; it is not a property of the file.
        var backingUp = info.Attributes.HasFlag(FileAttributes.Archive);
        info = info.Copy().WithAttributes(info.Attributes & ~FileAttributes.Archive);
        if (_onDemand is not null)
        {
            if (!backingUp) ThrowIfHeld(_watchingState, info.Id, info.Path);
            return Task.FromResult(CreateRevisionOnDemand(info, name, tempName, size, lastWriteTime, progressCallback));
        }

        var parent = OpenParent(info, out var parentStat);

        try
        {
            var original = DescribeEntry(parent, parentStat, name, info.Id);
            ThrowIfNot(NodeKind.File, original, info.Id);
            ThrowIfIdentityMismatch(original.Id, info.Id);
            ThrowIfMetadataMismatch(original, info);

            // Not fetched at all while a program has the file open for writing: it could not be put in place before the
            // program closes it (see Writers), and each try would fetch it whole again.
            Writers.ThrowIfAny(parent, name, original.Id, _loggerFactory.CreateLogger<LinuxFileSystemClient>(), _watchingState);
            if (!backingUp)
            {
                CheckBeforeDiscard(_contentWitness, _watchingState, parent, name, original, info.Path, cancellationToken);
            }

            var finalInfo = info.Copy().WithSize(size).WithLastWriteTimeUtc(lastWriteTime);

            // The new version keeps the permissions of the file it replaces; one that replaces a document's placeholder
            // is made as a new file (0666 less the user's umask), and is made a placeholder again if it is one.
            var replacesPlaceholder = DocumentPlaceholders.HasEnding(name) && IsPlaceholder(parent, name, original);

            // The new version is written for the owner alone: given the file's mode, its group bits are the mask of an
            // ACL it has, so the group could read the download meanwhile; and a folder's default ACL gave others what the
            // file never had. Its mode and ACL are the file's once it is whole (review of c844157, finding 2).
            return Task.FromResult(CreateProcess(parent, parentStat, tempName, name, initialInfo: info, finalInfo, replacesPlaceholder ? 0x1B6u : 0x180u, progressCallback, replacesPlaceholder));
        }
        catch
        {
            parent.Dispose();
            throw;
        }
    }

    public Task MoveAsync(NodeInfo<long> info, NodeInfo<long> destinationInfo, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (((info.Attributes ^ destinationInfo.Attributes) & FileAttributes.Directory) != 0)
        {
            throw new ArgumentException("Source and destination must both be folders or both be files", nameof(destinationInfo));
        }

        var isRename = string.IsNullOrEmpty(destinationInfo.Path);
        var newName = isRename ? destinationInfo.Name : Path.GetFileName(destinationInfo.Path);
        NameValidator.ThrowIfInvalid(newName);
        if (!string.IsNullOrEmpty(destinationInfo.Name))
        {
            NameValidator.ThrowIfInvalid(destinationInfo.Name);
        }

        using var parent = OpenParent(info, out var parentStat);
        var name = Path.GetFileName(info.Path);
        var stat = DescribeEntry(parent, parentStat, name, info.Id);

        ThrowIfNot(info.Attributes.HasFlag(FileAttributes.Directory) ? NodeKind.Directory : NodeKind.File, stat, info.Id);
        ThrowIfIdentityMismatch(stat.Id, info.Id);
        ThrowIfMetadataMismatch(stat, info);

        // A file here is never given a document's ending because the Drive now calls it one (the type is the server's
        // word, unsigned): under that name its edits would be refused as a placeholder's are. Whatever it holds: an
        // empty file is often rightly so (__init__.py, .gitkeep), and no real document ever comes to this, since a
        // document's placeholder arrives with its ending.
        if (stat.Kind == NodeKind.File && DocumentPlaceholders.HasEnding(newName) && !DocumentPlaceholders.HasEnding(name))
        {
            throw DADrive.Sync.Safety.Refusal.Of(DocumentPlaceholders.BecomesDocumentRefusal, FileSystemErrorCode.UnauthorizedAccess, info.Id);
        }

        using var newParent = isRename ? null : OpenParent(destinationInfo, out _);

        // A move arriving from Drive bypasses the mount. Apply its folder check here too,
        // before any online-only child can lose the mapping needed to download its contents.
        if (stat.Kind == NodeKind.Directory && _onDemand is { IsExcluded: not null, CheckMove: { } check })
        {
            var from = PathBelowSyncRoot(info.Path) ?? throw new IOException("Folder outside the sync root");
            var to = isRename ? Path.Combine(Path.GetDirectoryName(from) ?? string.Empty, newName)
                : PathBelowSyncRoot(destinationInfo.Path) ?? throw new IOException("Destination outside the sync root");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                check(new OnDemand.MoveCheck(from, to, Directory: true, Link: false, Leaving: false, FromDrive: true), limit.Token);
                limit.Token.ThrowIfCancellationRequested();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw DADrive.Sync.Safety.Refusal.Of(NeverSynced.MoveNeedsDownload, FileSystemErrorCode.UnauthorizedAccess, info.Id);
            }
        }

        if (Libc.RenameAt2(parent.Value, name, (newParent ?? parent).Value, newName, Libc.RENAME_NOREPLACE) != 0)
        {
            throw Errors.Map(new LinuxIoException(Marshal.GetLastPInvokeError(), "rename"), info.Id);
        }

        WriteThrough(parent);
        if (newParent is not null)
        {
            WriteThrough(newParent);
        }

        Changed(parentStat.Id, name, stat.Id, gone: true);
        Changed(newParent is null ? parentStat.Id : Describe(newParent, destinationInfo.ParentId).Id, newName, stat.Id, gone: false);

        return Task.CompletedTask;
    }

    /// <summary>
    /// Writes a folder's entries through to the disk, so that a new name, a move or a removal done for the engine
    /// survives a crash as the engine records it. A failure is logged: the change itself is done.
    /// </summary>
    internal void WriteThrough(SafeFd folder)
    {
        try
        {
            using var directory = LinuxFs.Open(folder.Value, ".", Libc.O_RDONLY | Libc.O_DIRECTORY, "open");
            if (Libc.FSync(directory.Value) != 0)
            {
                throw new LinuxIoException(Marshal.GetLastPInvokeError(), "fsync");
            }
        }
        catch (LinuxIoException ex)
        {
            _loggerFactory.CreateLogger<LinuxFileSystemClient>().LogWarning("Could not write a folder through to disk: error {ErrorCode}", ex.Errno);
        }
    }

    public Task MoveAsync(IReadOnlyList<NodeInfo<long>> sourceNodes, NodeInfo<long> destinationInfo, CancellationToken cancellationToken)
    {
        throw new NotSupportedException();
    }

    // Snapshot recovery has no watcher. It still needs the same check immediately before a removal.
    internal Func<string, bool, bool>? ExcludeFromRemoval { get; init; }

    public Task DeleteAsync(NodeInfo<long> info, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var parent = OpenParent(info, out var parentStat);
        var name = Path.GetFileName(info.Path);
        var stat = CheckBeforeRemoval(parent, parentStat, name, info);

        // Also check the target itself. A stale event must never delete a file (including
        // a placeholder) that has since moved outside this pair's rules.
        var exclude = _watchingState?.Exclude ?? ExcludeFromRemoval;
        var relative = _syncRootPath is null || exclude is null ? string.Empty
            : PathBelowSyncRoot(info.Path) ?? throw new IOException("Folder outside the sync root");
        if (exclude is not null)
        {
            for (var slash = relative.IndexOf('/'); slash >= 0; slash = relative.IndexOf('/', slash + 1))
            {
                if (exclude(relative[..slash], true))
                    throw DADrive.Sync.Safety.Refusal.Of(NeverSynced.Excluded, FileSystemErrorCode.UnauthorizedAccess, info.Id);
            }
            if (exclude(relative, stat.Kind == NodeKind.Directory))
                throw DADrive.Sync.Safety.Refusal.Of(NeverSynced.Excluded, FileSystemErrorCode.UnauthorizedAccess, info.Id);
        }

        // A file a program has open for writing stays until it is closed: taken to the Trash, the program would go on
        // writing into it there, and what it saved would never reach the Drive (see Writers).
        if (stat.Kind == NodeKind.File)
        {
            CheckBeforeDiscard(_contentWitness, _watchingState, parent, name, stat, info.Path, cancellationToken);
            Writers.ThrowIfAny(parent, name, stat.Id, _loggerFactory.CreateLogger<LinuxFileSystemClient>(), _watchingState);
        }

        if (_onDemand is not null && DeleteOnDemand(parent, parentStat, name, stat, info, cancellationToken))
        {
            return Task.CompletedTask;
        }

        // A folder goes to the Trash whole: nothing in it that was never on the Drive may go along unseen.
        if (stat.Kind == NodeKind.Directory)
        {
            if (_watchingState?.WhyFoldersStay(info.Path) is { } why)
            {
                _loggerFactory.CreateLogger<LinuxFileSystemClient>().LogWarning("A folder removed from the Drive is left here for now: {Why}", why);

                // As below: the engine leaves its records alone and tries again later.
                throw DADrive.Sync.Safety.Refusal.Of(why, FileSystemErrorCode.UnauthorizedAccess, info.Id);
            }

            using var folder = Errors.Mapped(() => LinuxFs.OpenDirectory(parent.Value, name), info.Id);
            Func<SafeFd, string, NodeStat, bool?>? asSynced = _contentWitness is { } witness
                ? (folderFd, fileName, entry) => AsSynced(witness, folderFd, fileName, entry, cancellationToken)
                : null;
            if (Errors.Mapped(() => NeverSynced.FindIn(folder, stat.Device, cancellationToken, asSynced,
                onDemand: _onDemand is not null, exclude: exclude, relative: relative, writing: id => _watchingState?.HeldForWriters(id)), info.Id) is { } found)
            {
                if (found == Writers.Found)
                {
                    // Gone to the Trash whole, the folder would take the file the program writes into with it (see Writers).
                    _loggerFactory.CreateLogger<LinuxFileSystemClient>().LogWarning(Writers.Logged);

                    throw DADrive.Sync.Safety.Refusal.Of(Writers.Refusal, FileSystemErrorCode.SharingViolation, info.Id);
                }

                _loggerFactory.CreateLogger<LinuxFileSystemClient>().LogWarning("A folder removed from the Drive is left here: it holds {Found}, which was never on the Drive as it is", found);

                // This error code makes the engine leave its records alone and try again later; a change found in it
                // meanwhile is detected, and goes up as its own.
                throw DADrive.Sync.Safety.Refusal.Of(found == NeverSynced.Changed ? NeverSynced.ChangedRefusal : NeverSynced.Refusal, FileSystemErrorCode.UnauthorizedAccess, info.Id);
            }

            // Asked again just before it goes: a file made while the folder was looked through, and reported since, stays.
            if (_watchingState?.WhyFoldersStay(info.Path) is { } stillWhy)
            {
                _loggerFactory.CreateLogger<LinuxFileSystemClient>().LogWarning("A folder removed from the Drive is left here for now: {Why}", stillWhy);
                throw DADrive.Sync.Safety.Refusal.Of(stillWhy, FileSystemErrorCode.UnauthorizedAccess, info.Id);
            }
        }

        if (_onDemand is not null && stat.Kind == NodeKind.Directory)
        {
            // What is in it of the Drive's and not here is in the Drive's trash already: only what was fetched goes on.
            using var folder = Errors.Mapped(() => LinuxFs.OpenDirectory(parent.Value, name), info.Id);
            if (RemoveAway(folder, stat.Device, cancellationToken))
            {
                Errors.Mapped(() => RemoveEmptyFolder(parent, name), info.Id);
                WriteThrough(parent);
                Changed(parentStat.Id, name, stat.Id, gone: true);

                return Task.CompletedTask;
            }
        }

        Errors.Mapped(() => _trash.MoveToTrash(parent, name, TrashedPath(info.Path), stat.Device, expectedId: stat.Id), info.Id);
        WriteThrough(parent);
        Changed(parentStat.Id, name, stat.Id, gone: true);

        return Task.CompletedTask;
    }

    /// <summary>
    /// Removes a file, or a folder that is empty, for good. The engine uses this for its own leftovers;
    /// what the user sees removed goes through <see cref="DeleteAsync"/> to the Trash.
    /// </summary>
    public Task DeletePermanentlyAsync(NodeInfo<long> info, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var parent = OpenParent(info, out var parentStat);
        var name = Path.GetFileName(info.Path);
        var stat = CheckBeforeRemoval(parent, parentStat, name, info);

        if (Libc.UnlinkAt(parent.Value, name, stat.Kind == NodeKind.Directory ? Libc.AT_REMOVEDIR : 0) != 0)
        {
            throw Errors.Map(new LinuxIoException(Marshal.GetLastPInvokeError(), "unlink"), info.Id);
        }

        return Task.CompletedTask;
    }

    public Task DeleteRevisionAsync(NodeInfo<long> info, CancellationToken cancellationToken)
    {
        throw new NotSupportedException();
    }

    public void SetInSyncState(NodeInfo<long> info)
    {
        // There is no per-file sync mark on Linux, but in a folder with files on demand (DA Drive's own, in the store).
        if (_onDemand is not null)
        {
            SetInSyncOnDemand(info);
        }
    }

    public Task HydrateFileAsync(NodeInfo<long> info, CancellationToken cancellationToken) =>
        _onDemand is not null ? _onDemand.FetchForEngineAsync(info.Path, info.Id, cancellationToken) : Task.CompletedTask;

    internal static void ThrowIfMetadataMismatch(NodeStat actual, NodeInfo<long> expected)
    {
        if (expected.LastWriteTimeUtc != DateTime.MinValue && actual.LastWriteTimeUtc != expected.LastWriteTimeUtc)
        {
            throw new FileSystemClientException<long>(
                "Local optimistic locking failure: Last write time has diverged",
                FileSystemErrorCode.MetadataMismatch,
                expected.Id);
        }

        if (actual.Kind == NodeKind.File && expected.Size >= 0 && actual.Size != expected.Size)
        {
            throw new FileSystemClientException<long>(
                "Local optimistic locking failure: File size has diverged",
                FileSystemErrorCode.MetadataMismatch,
                expected.Id);
        }
    }

    internal static NodeInfo<long> ToNodeInfo(NodeStat stat, string name)
    {
        return new NodeInfo<long>()
            .WithId(stat.Id)
            .WithName(name)
            .WithAttributes(LinuxAttributes.Of(stat.Kind) | stat.Marks)
            .WithLastWriteTimeUtc(stat.LastWriteTimeUtc)
            .WithSize(stat.Size)
            .WithPlaceholderState(stat.Placeholder);
    }

    private static string GetValidatedName(NodeInfo<long> info)
    {
        var name = Path.GetFileName(info.Path);
        NameValidator.ThrowIfInvalid(name);

        if (!string.IsNullOrEmpty(info.Name))
        {
            // The engine's own idea of the name is checked too: if it holds a path separator, the path
            // built from it leads somewhere it should not.
            NameValidator.ThrowIfInvalid(info.Name);
        }

        return name;
    }

    private static string GetTempName(string? tempFileName)
    {
        // The engine normally supplies one, made from the file's name and limited in characters, so a long name in a
        // script of two or three bytes a character makes one too long in bytes. Then this one is used: it follows the
        // engine's pattern, which its own filter recognises as temporary.
        return NameValidator.IsValid(tempFileName)
            ? tempFileName!
            : $".~dadrive-Temp-{RandomNumberGenerator.GetHexString(12, lowercase: true)}.tmp";
    }

    private static void ThrowIfPathIsUnsafe(string path)
    {
        // The engine has no reason to send "." or ".." as part of a path; a name from outside might try to.
        foreach (var segment in path.AsSpan().Split('/'))
        {
            if (path.AsSpan()[segment] is "." or "..")
            {
                throw new FileSystemClientException<long>("The path is not acceptable", FileSystemErrorCode.InvalidName, objectId: 0);
            }
        }
    }

    internal static void ThrowIfIdentityMismatch(long actualId, long expectedId)
    {
        if (expectedId != 0 && actualId != expectedId)
        {
            throw new FileSystemClientException<long>(
                $"Wrong file system object ID, expected {expectedId} but found {actualId}",
                FileSystemErrorCode.IdentityMismatch,
                expectedId);
        }
    }

    private static void ThrowIfNot(NodeKind expected, NodeStat actual, long id)
    {
        if (actual.Kind != expected)
        {
            throw new FileSystemClientException<long>(
                $"Wrong file system object type, expected {expected} but found {actual.Kind}",
                FileSystemErrorCode.MetadataMismatch,
                id);
        }
    }

    private static NodeStat Describe(SafeFd fd, long id)
    {
        return Errors.Mapped(() => LinuxFs.Describe(fd), id);
    }

    /// <summary>
    /// Opens a folder at a path the engine gave. Inside a sync folder whose path is known, the path is followed from the
    /// sync folder down, one folder at a time, and a symbolic link at any step fails the open: a link the user made
    /// inside a sync folder (to their Documents, say) can never lead a write or a removal out of it, whatever name or
    /// folder ID it comes with. A path outside the sync folder is refused.
    /// </summary>
    private SafeFd OpenDirectory(string path, long id, int accessFlags, Errors.Target target = Errors.Target.Object)
    {
        var flags = accessFlags | Libc.O_DIRECTORY | Libc.O_NOFOLLOW;
        if (_syncRootPath is null)
        {
            return Errors.Mapped(() => LinuxFs.Open(Libc.AT_FDCWD, path, flags, "open"), id, target);
        }

        var below = PathBelowSyncRoot(path);
        if (below is null)
        {
            throw new FileSystemClientException<long>("The path is not inside the sync folder", FileSystemErrorCode.InvalidName, id);
        }

        if (below.Length == 0)
        {
            return OpenSyncRoot(flags, id, target);
        }

        var current = OpenSyncRoot(Libc.O_PATH | Libc.O_DIRECTORY | Libc.O_NOFOLLOW, id, target);
        try
        {
            var names = below.Split('/');
            for (var i = 0; i < names.Length; i++)
            {
                var name = names[i];
                if (!NameValidator.IsValid(name))
                {
                    throw new FileSystemClientException<long>("The path is not acceptable", FileSystemErrorCode.InvalidName, id);
                }

                var stepFlags = i == names.Length - 1 ? flags : Libc.O_PATH | Libc.O_DIRECTORY | Libc.O_NOFOLLOW;
                var folder = current;
                var next = Errors.Mapped(() => LinuxFs.Open(folder.Value, name, stepFlags, "open"), id, target);
                current.Dispose();
                current = next;
            }

            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens the folder at the sync folder's path, and checks it is the one that was set up: by its file ID and by the
    /// file system it is on. The top of every disk has the same file ID (2 on ext4, 256 for every btrfs subvolume), so
    /// another disk mounted at the path, or a btrfs snapshot rolled back to in the folder's place, is told only by its
    /// file system: nothing is written there, or taken from there, for this sync folder (sync-failure review of
    /// 6 December, item 7). The watcher finds it within seconds and the folder stops; until then, every call fails.
    /// </summary>
    private SafeFd OpenSyncRoot(int flags, long id, Errors.Target target)
    {
        var root = Errors.Mapped(() => LinuxFs.Open(Libc.AT_FDCWD, _syncRootPath!, flags, "open"), id, target);
        try
        {
            if ((_syncRootId != 0 && !(LinuxFs.TryGetId(root.Value, out var rootId, out _) && rootId == _syncRootId))
                || (_syncRootFileSystemId != 0 && Errors.Mapped(() => LinuxFs.GetFileSystemId(root), id) != _syncRootFileSystemId))
            {
                throw new FileSystemClientException<long>("The sync folder's path does not lead to the folder that was set up", FileSystemErrorCode.IdentityMismatch, id);
            }

            return root;
        }
        catch
        {
            root.Dispose();
            throw;
        }
    }

    /// <summary>The part of <paramref name="path"/> below the sync folder ("" for the sync folder itself), or null if it is not inside it.</summary>
    private string? PathBelowSyncRoot(string path)
    {
        var root = _syncRootPath!;
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        if (trimmed == root)
        {
            return string.Empty;
        }

        return trimmed.Length > root.Length + 1 && trimmed.StartsWith(root, StringComparison.Ordinal) && trimmed[root.Length] == '/'
            ? trimmed[(root.Length + 1)..]
            : null;
    }

    /// <summary>Opens the folder that contains <paramref name="info"/> and checks it is the one the engine means.</summary>
    private SafeFd OpenParent(NodeInfo<long> info, out NodeStat parentStat)
    {
        ThrowIfPathIsUnsafe(info.Path);

        var parentPath = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(info.Path));
        if (string.IsNullOrEmpty(parentPath) || !Path.IsPathRooted(parentPath))
        {
            throw new FileSystemClientException<long>("The path has no containing folder", FileSystemErrorCode.DirectoryNotFound, info.ParentId);
        }

        var parent = OpenDirectory(parentPath, info.ParentId, Libc.O_PATH, Errors.Target.ParentDirectory);
        try
        {
            parentStat = Describe(parent, info.ParentId);
            ThrowIfNot(NodeKind.Directory, parentStat, info.ParentId);
            ThrowIfIdentityMismatch(parentStat.Id, info.ParentId);

            return parent;
        }
        catch
        {
            parent.Dispose();
            throw;
        }
    }

    private bool IsSyncRoot(long folderId) => _syncRootId != 0 && folderId == _syncRootId;

    /// <summary>The scan that was waited for its full time, and is not waited for again.</summary>
    private Task? _scanNotWaitedFor;

    /// <summary>
    /// Whether a name of a file with several is a further name. Which is which is known once the watcher has looked
    /// through the whole folder; that is waited for, for a while at most.
    /// </summary>
    private async Task<bool> IsFurtherNameAsync(long directoryId, string name, long id, CancellationToken cancellationToken)
    {
        if (_furtherNames is null)
        {
            return false;
        }

        // Waited for once: a scan that did not end in time is not waited for again for the next file with several names.
        var scanned = _furtherNames.Scanned;
        if (!ReferenceEquals(scanned, Volatile.Read(ref _scanNotWaitedFor)))
        {
            try
            {
                await scanned.WaitAsync(FurtherNamesWait, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Not known yet: listed. Should it be a further name, the engine takes it for a move, as before.
                Volatile.Write(ref _scanNotWaitedFor, scanned);
            }
        }

        return _furtherNames.Contains(directoryId, name, id);
    }

    /// <summary>Looks at an entry of an open folder. Anything that is not synced counts as not being there.</summary>
    private NodeStat DescribeEntry(SafeFd parent, NodeStat parentStat, string name, long id)
    {
        NodeStat stat = default;
        if (!Errors.Mapped(() => SyncExclusions.TryDescribeSyncable(parent.Value, name, parentStat.Device, IsSyncRoot(parentStat.Id), out stat, out _, onDemand: _onDemand is not null, restoreTime: _watchingState?.ReadOnly != true), id))
        {
            throw new FileSystemClientException<long>("Could not find file system object at the provided path", FileSystemErrorCode.PathNotFound, id);
        }

        return stat;
    }

    /// <summary>Whether the file found at a name (and still there as found) is a document's placeholder.</summary>
    private static bool IsPlaceholder(SafeFd parent, string name, NodeStat found)
    {
        var fd = Libc.OpenAt(parent.Value, name, Libc.O_RDONLY | Libc.O_NOFOLLOW | Libc.O_NONBLOCK | Libc.O_NOCTTY | Libc.O_CLOEXEC, 0);
        if (fd < 0)
        {
            return false;
        }

        using var file = new SafeFd(fd);

        return LinuxFs.TryGetId(file.Value, out var id, out _) && id == found.Id && DocumentPlaceholders.IsOne(file, LinuxFs.Describe(file));
    }

    private NodeStat CheckBeforeRemoval(SafeFd parent, NodeStat parentStat, string name, NodeInfo<long> info)
    {
        var stat = DescribeEntry(parent, parentStat, name, info.Id);

        ThrowIfNot(info.Attributes.HasFlag(FileAttributes.Directory) ? NodeKind.Directory : NodeKind.File, stat, info.Id);
        ThrowIfIdentityMismatch(stat.Id, info.Id);
        ThrowIfMetadataMismatch(stat, info);

        return stat;
    }

    private IDestinationRevision<long> CreateProcess(
        SafeFd parent,
        NodeStat parentStat,
        string tempName,
        string finalName,
        NodeInfo<long>? initialInfo,
        NodeInfo<long> finalInfo,
        uint mode,
        Action<Progress>? progressCallback,
        bool replacesPlaceholder = false,
        OnDemand.OnDemandState? onDemandAfter = null)
    {
        var file = Errors.Mapped(
            () => LinuxFs.Open(parent.Value, tempName, Libc.O_RDWR | Libc.O_CREAT | Libc.O_EXCL | Libc.O_NOFOLLOW, "create", mode),
            0);

        try
        {
            // Marked as a download in progress: only what carries the mark is ever cleaned up after a run that was killed.
            _ = StaleTemporaries.Mark(file);
            var stat = Describe(file, 0);
            var parentPath = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(finalInfo.Path))!;

            var tempInfo = ToNodeInfo(stat, tempName)
                .WithParentId(parentStat.Id)
                .WithPath(Path.Combine(parentPath, tempName));

            return new LinuxRevisionCreationProcess(
                parent,
                file,
                tempName,
                finalName,
                initialInfo,
                tempInfo,
                finalInfo.Copy().WithParentId(parentStat.Id),
                progressCallback,
                _loggerFactory.CreateLogger<LinuxRevisionCreationProcess>(),
                _trash,
                _contentWitness,
                replacesPlaceholder,
                onDemandAfter)
            {
                TrashedPath = _onDemand is null ? null : TrashedPath,
                Watching = _watchingState,
                Kept = Kept,
            };
        }
        catch
        {
            _ = Libc.UnlinkAt(parent.Value, tempName, 0);
            file.Dispose();
            throw;
        }
    }

    private static void ThrowIfHeld(WatchingState? watching, long id, string path)
    {
        if (watching?.FileHold?.Invoke(id, path) is not null)
        {
            throw DADrive.Sync.Safety.Refusal.Of(NeverSynced.FileRefusal, FileSystemErrorCode.UnauthorizedAccess, id);
        }
    }

    // A remote change can get here before the delayed damage check sees a same-size, same-time edit.
    // Keep that edit in place even when there is no longer a trusted checksum to compare it with.
    internal static void CheckBeforeDiscard(IContentWitness? witness, WatchingState? watching, SafeFd parent,
        string name, NodeStat stat, string path, CancellationToken token)
    {
        if (!IsEmptyPlaceholder(stat) && witness is not null && !AsSynced(witness, parent, name, stat, token))
        {
            throw DADrive.Sync.Safety.Refusal.Of(NeverSynced.FileRefusal, FileSystemErrorCode.UnauthorizedAccess, stat.Id);
        }

        ThrowIfHeld(watching, stat.Id, path);
    }

    /// <summary>
    /// Whether a file removed or replaced from the Drive holds what it held when it was last synced, so that it may go to the
    /// Trash. Its record must be one a transfer, the Drive or a version before 1.3 made (never one the
    /// damage check made from the file alone). One written since it was last read, which its change time tells whatever
    /// its write time says (an edit with the old time put back, one the damage check has found), is read again: only the
    /// same content goes. Unsynced, such an edit went to the Trash with its folder while DA Drive said it was up to date
    /// (review of 18dedea, finding 1).
    /// </summary>
    private static bool AsSynced(IContentWitness witness, SafeFd folder, string name, NodeStat entry, CancellationToken cancellationToken)
    {
        if (witness.SyncedRecord(entry.Id, entry.Size, entry.LastWriteTimeUtc) is not { } record
            || !LinuxFs.TryChangeTimeAt(folder.Value, name, out var changed))
        {
            return false;
        }

        if (DateTime.UnixEpoch.AddTicks((changed.Seconds * TimeSpan.TicksPerSecond) + (changed.Nanoseconds / 100)) <= record.SeenUtc)
        {
            return true;
        }

        try
        {
            using var file = LinuxFs.Open(folder.Value, name, Libc.O_RDONLY | Libc.O_NOFOLLOW | Libc.O_NONBLOCK | Libc.O_NOCTTY, "open");
            var observedUtc = DateTime.UtcNow;
            var before = LinuxFs.ChangeTime(file.Value);
            if (LinuxFs.Describe(file).Id != entry.Id) return false;
            var hashes = LinuxFileRevision.ComputeHashes(file, entry.Id, cancellationToken);
            if (!hashes.Sha256.AsSpan().SequenceEqual(record.Sha256) || LinuxFs.ChangeTime(file.Value) != before)
            {
                return false;
            }

            witness.Checked(entry.Id, record.Sha256, observedUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not read: not known to be as synced, and kept.
            return false;
        }

        return true;
    }
}
