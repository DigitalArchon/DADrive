// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;
using DADrive.Sync.Safety;

namespace DADrive.Sync.Linux.FileSystem.Client;

internal sealed class LinuxFileSystemClientFactory : ILocalFileSystemClientFactory
{
    private readonly IThumbnailGenerator _thumbnailGenerator;
    private readonly IFileMetadataGenerator _fileMetadataGenerator;
    private readonly IPhotoTagsGenerator _photoTagsGenerator;
    private readonly DesktopTrash _trash;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IContentWitness? _contentWitness;
    private readonly long _syncRootId;
    private readonly FurtherNames? _furtherNames;
    private readonly SkippedEntries? _skipped;
    private readonly string? _syncRootPath;
    private readonly WatchingState? _watchingState;
    private readonly ulong _syncRootFileSystemId;

    /// <param name="syncRootId">The sync folder's file ID: the desktop Trash is left out there only.</param>
    /// <param name="furtherNames">The sync folder's further names, kept by its watcher: left out of listings.</param>
    /// <param name="skipped">Told what listings leave out that the user would expect synced.</param>
    /// <param name="syncRootPath">The sync folder's path: every path is followed from it down, never through a link.</param>
    /// <param name="watchingState">Whether the folder's changes are noticed just now, shared with its event log client factory.</param>
    /// <param name="syncRootFileSystemId">The file system the sync folder was set up on (its f_fsid), 0 if not known.</param>
    public LinuxFileSystemClientFactory(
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
        ulong syncRootFileSystemId = 0)
    {
        _watchingState = watchingState;
        _syncRootFileSystemId = syncRootFileSystemId;
        _syncRootPath = syncRootPath;
        _contentWitness = contentWitness;
        _syncRootId = syncRootId;
        _furtherNames = furtherNames;
        _skipped = skipped;
        _thumbnailGenerator = thumbnailGenerator;
        _fileMetadataGenerator = fileMetadataGenerator;
        _photoTagsGenerator = photoTagsGenerator;
        _trash = trash;
        _loggerFactory = loggerFactory;
    }

    public IFileSystemClient<long> CreateClassicClient()
    {
        return new LinuxFileSystemClient(_thumbnailGenerator, _fileMetadataGenerator, _photoTagsGenerator, _trash, _loggerFactory, _contentWitness, _syncRootId, _furtherNames, _skipped, _syncRootPath, _watchingState, _syncRootFileSystemId);
    }

    /// <summary>Files that exist only as placeholders until opened are a virtual drive by another name. DA Drive does not have one.</summary>
    public IFileSystemClient<long> CreateOnDemandHydrationClient()
    {
        throw new NotSupportedException("On-demand files are not supported; every synced file is fully present on disk.");
    }

    public IPhotoFileSystemClient<long> CreatePhotoClient()
    {
        throw new NotSupportedException("Photo import is not supported yet.");
    }
}

internal sealed class LinuxEventLogClientFactory : ILocalEventLogClientFactory
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILocalFolderRemovalWitness? _removalWitness;
    private readonly FurtherNames? _furtherNames;
    private readonly IWatchingObserver? _watchingObserver;
    private readonly DateTime? _staleTemporariesBefore;
    private readonly WatchingState? _watchingState;
    private readonly ulong _rootFileSystemId;

    /// <param name="furtherNames">The sync folder's further names, shared with its file client factory.</param>
    /// <param name="watchingObserver">Told when watching the folder stops and when it starts again.</param>
    /// <param name="staleTemporariesBefore">When this run of the folder's sync began: unfinished downloads from before it are removed.</param>
    /// <param name="watchingState">Whether changes are noticed just now, shared with the folder's file client factory.</param>
    /// <param name="rootFileSystemId">The file system the sync folder was set up on (its f_fsid), 0 if not known.</param>
    public LinuxEventLogClientFactory(
        ILoggerFactory loggerFactory,
        ILocalFolderRemovalWitness? removalWitness = null,
        FurtherNames? furtherNames = null,
        IWatchingObserver? watchingObserver = null,
        DateTime? staleTemporariesBefore = null,
        WatchingState? watchingState = null,
        ulong rootFileSystemId = 0)
    {
        _watchingState = watchingState;
        _rootFileSystemId = rootFileSystemId;
        _staleTemporariesBefore = staleTemporariesBefore;
        _loggerFactory = loggerFactory;
        _removalWitness = removalWitness;
        _furtherNames = furtherNames;
        _watchingObserver = watchingObserver;
    }

    public IRootableEventLogClient<long> Create() => new LinuxEventLogClient(_loggerFactory, _removalWitness, _furtherNames, _watchingObserver, _staleTemporariesBefore, _watchingState, _rootFileSystemId);
}
