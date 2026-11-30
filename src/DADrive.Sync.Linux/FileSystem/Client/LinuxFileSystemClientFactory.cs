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

    public LinuxFileSystemClientFactory(
        IThumbnailGenerator thumbnailGenerator,
        IFileMetadataGenerator fileMetadataGenerator,
        IPhotoTagsGenerator photoTagsGenerator,
        DesktopTrash trash,
        ILoggerFactory loggerFactory,
        IContentWitness? contentWitness = null)
    {
        _contentWitness = contentWitness;
        _thumbnailGenerator = thumbnailGenerator;
        _fileMetadataGenerator = fileMetadataGenerator;
        _photoTagsGenerator = photoTagsGenerator;
        _trash = trash;
        _loggerFactory = loggerFactory;
    }

    public IFileSystemClient<long> CreateClassicClient()
    {
        return new LinuxFileSystemClient(_thumbnailGenerator, _fileMetadataGenerator, _photoTagsGenerator, _trash, _loggerFactory, _contentWitness);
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

    public LinuxEventLogClientFactory(ILoggerFactory loggerFactory, ILocalFolderRemovalWitness? removalWitness = null)
    {
        _loggerFactory = loggerFactory;
        _removalWitness = removalWitness;
    }

    public IRootableEventLogClient<long> Create() => new LinuxEventLogClient(_loggerFactory, _removalWitness);
}
