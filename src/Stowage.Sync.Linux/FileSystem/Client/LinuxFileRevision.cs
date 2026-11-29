// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers;
using System.Security.Cryptography;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Photos;

namespace Stowage.Sync.Linux.FileSystem.Client;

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
    private FdStream? _stream;

    public LinuxFileRevision(
        SafeFd file,
        NodeStat stat,
        string path,
        IThumbnailGenerator thumbnailGenerator,
        IFileMetadataGenerator fileMetadataGenerator,
        IPhotoTagsGenerator photoTagsGenerator)
    {
        _file = file;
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
        return Task.Run(() => new FileContentChecksum { Sha1 = ComputeSha1(_file, _id, cancellationToken) }, cancellationToken);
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

    internal static ReadOnlyMemory<byte> ComputeSha1(SafeFd file, long id, CancellationToken cancellationToken)
    {
        const int bufferSize = 128 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            var stream = new FdStream(file, writable: false, id);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var read = stream.Read(buffer.AsSpan(0, bufferSize));
                if (read == 0)
                {
                    return sha1.GetHashAndReset();
                }

                sha1.AppendData(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
