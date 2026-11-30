// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers;
using System.Security.Cryptography;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;

namespace DADrive.Sync.Linux.FileSystem.Client;

/// <summary>
/// A local file opened for upload. It holds the file open, so everything read comes from the same
/// file even if the name is given to another one meanwhile, and it can tell afterwards whether the
/// file changed while it was being read.
/// </summary>
internal sealed class LinuxFileRevision : ISourceRevision
{
    private readonly SafeFd _file;
    private readonly string _path;
    private readonly long _id;
    private readonly IThumbnailGenerator _thumbnailGenerator;
    private readonly IFileMetadataGenerator _fileMetadataGenerator;
    private readonly IPhotoTagsGenerator _photoTagsGenerator;
    private readonly IContentWitness? _contentWitness;
    private FdStream? _stream;

    public LinuxFileRevision(
        SafeFd file,
        NodeStat stat,
        string path,
        IThumbnailGenerator thumbnailGenerator,
        IFileMetadataGenerator fileMetadataGenerator,
        IPhotoTagsGenerator photoTagsGenerator,
        IContentWitness? contentWitness = null)
    {
        _file = file;
        _contentWitness = contentWitness;
        _path = path;
        _id = stat.Id;
        _thumbnailGenerator = thumbnailGenerator;
        _fileMetadataGenerator = fileMetadataGenerator;
        _photoTagsGenerator = photoTagsGenerator;

        Size = stat.Size;
        LastWriteTimeUtc = stat.LastWriteTimeUtc;
    }

    public long Size { get; }

    public bool CanGetContentStream => true;

    public CancellationToken AbortionToken => CancellationToken.None;

    /// <summary>Linux file systems do not keep a creation time that survives a copy, so the last write time stands in.</summary>
    public DateTime CreationTimeUtc => LastWriteTimeUtc;

    public DateTime LastWriteTimeUtc { get; }

    public Task CheckReadabilityAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Span<byte> probe = stackalloc byte[1];
        _ = new FdStream(_file, writable: false, _id).Read(probe);

        return Task.CompletedTask;
    }

    public Task<FileContentChecksum> GetContentChecksumAsync(CancellationToken cancellationToken)
    {
        return Task.Run(
            () =>
            {
                var hashes = ComputeHashes(_file, _id, cancellationToken);

                // Only for a file that stayed as it was while it was read: the hashes are then of the file on disk.
                if (_contentWitness is not null && TryGetFileHasChanged(out var changed) && !changed)
                {
                    _contentWitness.Saw(_id, Size, LastWriteTimeUtc, hashes);
                }

                return new FileContentChecksum { Sha1 = hashes.Sha1 };
            },
            cancellationToken);
    }

    public Stream GetContentStream()
    {
        return _stream ??= new FdStream(_file, writable: false, _id);
    }

    public Task CopyContentToAsync(Stream destination, CancellationToken cancellationToken)
    {
        return GetContentStream().CopyToAsync(destination, cancellationToken);
    }

    public Task<ReadOnlyMemory<byte>?> TryGetThumbnailAsync(int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken)
    {
        return _thumbnailGenerator.TryGenerateThumbnailAsync(_path, numberOfPixelsOnLargestSide, maxNumberOfBytes, cancellationToken);
    }

    public Task<FileMetadata?> GetMetadataAsync()
    {
        return _fileMetadataGenerator.GetMetadataAsync(_path);
    }

    public Task<IReadOnlySet<PhotoTag>> GetPhotoTagsAsync(CancellationToken cancellationToken)
    {
        return _photoTagsGenerator.GetPhotoTagsAsync(_path, cancellationToken);
    }

    public bool TryGetFileHasChanged(out bool hasChanged)
    {
        try
        {
            var now = LinuxFs.Describe(_file);
            hasChanged = now.Size != Size || now.LastWriteTimeUtc != LastWriteTimeUtc;
        }
        catch (LinuxIoException)
        {
            // If it cannot be looked at again, assume it changed.
            hasChanged = true;
        }

        return true;
    }

    public void Dispose()
    {
        _stream?.Dispose();
        _file.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();

        return ValueTask.CompletedTask;
    }

    /// <summary>The SHA-256 and SHA-1 of the whole file, read once from the start.</summary>
    internal static ContentHashes ComputeHashes(SafeFd file, long id, CancellationToken cancellationToken)
    {
        const int bufferSize = 128 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            var stream = new FdStream(file, writable: false, id);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var read = stream.Read(buffer.AsSpan(0, bufferSize));
                if (read == 0)
                {
                    return new ContentHashes(sha256.GetHashAndReset(), sha1.GetHashAndReset());
                }

                sha256.AppendData(buffer, 0, read);
                sha1.AppendData(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
