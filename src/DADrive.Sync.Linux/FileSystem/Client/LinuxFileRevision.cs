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
    private Stream? _streamView;

    /// <summary>The witness was told of this file's content already (by <see cref="GetContentChecksumAsync"/>).</summary>
    private int _witnessed;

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
                if (_contentWitness is not null && TryGetFileHasChanged(out var changed) && !changed && Interlocked.Exchange(ref _witnessed, 1) == 0)
                {
                    _contentWitness.Saw(_id, Size, LastWriteTimeUtc, hashes);
                }

                return new FileContentChecksum { Sha1 = hashes.Sha1 };
            },
            cancellationToken);
    }

    /// <remarks>
    /// Read through to its end, the content is witnessed as <see cref="GetContentChecksumAsync"/> does: an upload that
    /// asks for no checksum (one into an encrypted folder, whose checksum is of the encrypted content) was otherwise never
    /// recorded, and the file was then not known to be synced (sync-failure review of 6 December, items 58 and 46).
    /// </remarks>
    public Stream GetContentStream()
    {
        if (_streamView is not null)
        {
            return _streamView;
        }

        _stream = new FdStream(_file, writable: false, _id);
        _streamView = _contentWitness is null ? _stream : new WitnessingStream(_stream, this);

        return _streamView;
    }

    /// <summary>The file's content as it is read, hashed on the way, and witnessed once read whole and unchanged.</summary>
    private sealed class WitnessingStream(FdStream inner, LinuxFileRevision revision) : Stream
    {
        private readonly IncrementalHash _sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly IncrementalHash _sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        private long _hashed;
        private bool _broken;

        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            Before();
            var read = inner.Read(buffer);
            After(buffer[..read]);

            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Before();
            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            After(buffer.Span[..read]);

            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _sha256.Dispose();
                _sha1.Dispose();
            }

            base.Dispose(disposing);
        }

        /// <summary>Read from where the hashing got to; read again from the start, it starts again; from anywhere else, it stops.</summary>
        private void Before()
        {
            var position = inner.Position;
            if (position == _hashed || _broken)
            {
                return;
            }

            if (position == 0)
            {
                _sha256.GetHashAndReset();
                _sha1.GetHashAndReset();
                _hashed = 0;
            }
            else
            {
                _broken = true;
            }
        }

        private void After(ReadOnlySpan<byte> read)
        {
            if (_broken)
            {
                return;
            }

            if (read.Length > 0)
            {
                _sha256.AppendData(read);
                _sha1.AppendData(read);
                _hashed += read.Length;

                return;
            }

            // The end: the whole file, if it is as long as it was, and did not change while it was read.
            if (_hashed == revision.Size && revision.TryGetFileHasChanged(out var changed) && !changed
                && revision._contentWitness is { } witness && Interlocked.Exchange(ref revision._witnessed, 1) == 0)
            {
                witness.Saw(revision._id, revision.Size, revision.LastWriteTimeUtc, new ContentHashes(_sha256.GetHashAndReset(), _sha1.GetHashAndReset()));
            }

            _broken = true;
        }
    }

    public Task CopyContentToAsync(Stream destination, CancellationToken cancellationToken)
    {
        return GetContentStream().CopyToAsync(destination, cancellationToken);
    }

    public Task<ReadOnlyMemory<byte>?> TryGetThumbnailAsync(int numberOfPixelsOnLargestSide, int maxNumberOfBytes, CancellationToken cancellationToken)
    {
        if (_thumbnailGenerator is DesktopThumbnailer desktop)
            return desktop.FromHandleAsync(_file, _path, numberOfPixelsOnLargestSide, maxNumberOfBytes, cancellationToken);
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
        _streamView?.Dispose();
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
