// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;

namespace DADrive.Encryption;

/// <summary>
/// A file's content, encrypted as it is read (<see cref="ContentFormat"/>): what an uploader is given in place of the
/// plain file. Its length is known from the start, from the plain size it is told.
/// </summary>
/// <remarks>
/// <para>
/// <b>Nothing is ever sealed twice under one key and nonce.</b> An uploader may go back to the start and read again
/// (Proton's does, when a small upload fails). The salt and nonce prefix stay those of this upload, so a segment read
/// again is sealed under the same key and nonce: if the file had changed in between, two different contents would be
/// sealed under them, which breaks AES-GCM for the file (the two give away their difference, and allow forgery). So
/// each segment's tag is remembered from the first time it is sealed, and a segment that seals differently on a later
/// read ends the upload with an error, before a byte of it is handed out. The next try is a new stream, with a new salt.
/// </para>
/// <para>
/// A file that turns out shorter or longer than the size told ends the upload too: the size promised to the server
/// could not be kept.
/// </para>
/// <para>Going back is to the start only; any other seek is refused.</para>
/// </remarks>
public sealed class EncryptingReadStream : Stream
{
    private readonly Stream _plain;
    private readonly long _plainStart;
    private readonly long _plainLength;
    private readonly bool _leaveOpen;
    private readonly byte[] _header;
    private readonly ContentSegments _segments;
    private readonly List<UInt128> _tags = [];
    private readonly long _length;

    // The stream's own, never shared or handed back for reuse: a read of the source that was let go of (a file on a
    // share that stopped answering) may still write into the buffer long after this stream was closed. As large as
    // the file needs and no larger: most files are far smaller than a segment, and two megabytes made anew for each
    // of them is most of what encrypting a small file costs.
    private readonly byte[] _plainBuffer;
    private readonly byte[] _segment;
    private int _segmentCount;
    private int _segmentOffset;
    private long _nextIndex;
    private long _plainRead;
    private long _position;
    private bool _lastSealed;
    private bool _failed;
    private bool _disposed;

    /// <summary>Something was read from the source since it was last at its start: going back means moving it.</summary>
    private bool _sourceMoved;

    /// <summary>A read of the source failed or was stopped part-way through a segment: what was read of it is lost.</summary>
    private bool _lostPlace;

    /// <param name="plain">The file's content. Read from where it stands; it must be seekable for the stream to go back to the start.</param>
    /// <param name="plainLength">How much content there is from there: the encrypted length follows from it.</param>
    public EncryptingReadStream(Stream plain, FolderKey key, long plainLength, bool leaveOpen = false)
        : this(plain, key, plainLength, leaveOpen, ContentFormat.NewHeader())
    {
    }

    /// <summary>
    /// With a given salt and nonce prefix: for test vectors only. Every real upload has its own, new and random.
    /// </summary>
    internal EncryptingReadStream(Stream plain, FolderKey key, long plainLength, bool leaveOpen, byte[] header)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(plainLength);
        _plain = plain;
        _plainStart = plain.CanSeek ? plain.Position : 0;
        _plainLength = plainLength;
        _leaveOpen = leaveOpen;
        _header = header;
        _segments = new ContentSegments(key, header);
        _length = ContentFormat.EncryptedSize(plainLength);

        // A segment's content and the byte past it that shows whether the file ends where it was said to; and a
        // sealed segment, the first with the header before it.
        _plainBuffer = GC.AllocateUninitializedArray<byte>((int)Math.Min(ContentFormat.PlainSegmentSize, plainLength) + 1);
        _segment = GC.AllocateUninitializedArray<byte>((int)Math.Min(ContentFormat.SegmentSize, _length));
    }

    /// <summary>
    /// Whether the upload has ended because the file was not what it was: shorter or longer than told, or changed
    /// between two reads. Whatever an uploader makes of the failed read, this says what it was.
    /// </summary>
    public bool HasFailed => _failed;

    /// <summary>
    /// Asked once the whole file has been read, before its last segment is handed out: whether it is the content meant
    /// (the uploader's SHA-1 of the plain file, say). False fails the read as a changed file does, so that the uploader
    /// never finishes: asked after the upload, the version was already made on the Drive, of a file that never was
    /// (review of 01a6a8d, finding 3).
    /// </summary>
    public Func<bool>? WholeAsExpected { get; init; }

    public override bool CanRead => true;

    public override bool CanSeek => _plain.CanSeek;

    public override bool CanWrite => false;

    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0)
        {
            return 0;
        }

        if (_segmentOffset == _segmentCount)
        {
            if (!BeginSegment(out var want))
            {
                return 0;
            }

            var read = 0;
            _lostPlace = true;
            while (read < want + 1)
            {
                // One byte more than the segment holds: a file that goes on past the size told shows here.
                var got = _plain.Read(_plainBuffer, read, WantFromPlain(want, read));
                if (got == 0)
                {
                    break;
                }

                read += got;
            }

            _lostPlace = false;
            Seal(want, read);
        }

        return Take(buffer);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0)
        {
            return 0;
        }

        if (_segmentOffset == _segmentCount)
        {
            if (!BeginSegment(out var want))
            {
                return 0;
            }

            var read = 0;
            _lostPlace = true;
            while (read < want + 1)
            {
                var got = await _plain.ReadAsync(_plainBuffer.AsMemory(read, WantFromPlain(want, read)), cancellationToken).ConfigureAwait(false);
                if (got == 0)
                {
                    break;
                }

                read += got;
            }

            _lostPlace = false;
            Seal(want, read);
        }

        return Take(buffer.Span);
    }

    /// <summary>Back to the start, to be read again as it was; nowhere else.</summary>
    public override long Seek(long offset, SeekOrigin origin)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (origin == SeekOrigin.Begin && offset == _position && (offset != 0 || !_sourceMoved))
        {
            return _position;
        }

        if (offset != 0 || origin != SeekOrigin.Begin || !_plain.CanSeek)
        {
            throw new NotSupportedException("An encrypted upload is read forward, or again from its start");
        }

        // Also when nothing has been handed out yet: a read that failed part-way has moved the source all the same.
        _plain.Seek(_plainStart, SeekOrigin.Begin);
        _sourceMoved = false;
        _lostPlace = false;
        _segmentCount = 0;
        _segmentOffset = 0;
        _nextIndex = 0;
        _plainRead = 0;
        _position = 0;
        _lastSealed = false;

        return 0;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            _segments.Dispose();
            CryptographicOperations.ZeroMemory(_plainBuffer);
            if (!_leaveOpen)
            {
                _plain.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    /// <summary>How much plain content the next segment takes; false when the last one has been handed out.</summary>
    private bool BeginSegment(out int want)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_failed)
        {
            throw Changed();
        }

        if (_lostPlace)
        {
            // The read before this one failed, or was stopped, with part of a segment taken from the source: going on
            // from here would seal content out of place. From the start again, or not at all.
            throw new IOException("An earlier read of the file did not finish: the upload has to be read again from its start");
        }

        _sourceMoved = true;
        want = 0;
        if (_lastSealed)
        {
            return false;
        }

        var room = _nextIndex == 0 ? ContentFormat.FirstPlainSegmentSize : ContentFormat.PlainSegmentSize;
        want = (int)Math.Min(room, _plainLength - _plainRead);

        return true;
    }

    /// <summary>The whole segment, and for the last one a byte more, to see that the file ends where it was said to.</summary>
    private int WantFromPlain(int want, int read) =>
        _plainRead + want == _plainLength ? want + 1 - read : want - read;

    private void Seal(int want, int read)
    {
        var last = _plainRead + want == _plainLength;
        if (read != want)
        {
            // Shorter than told, or (a byte past the last segment) longer.
            _failed = true;
            throw Changed();
        }

        if (last && WholeAsExpected is { } whole && !whole())
        {
            _failed = true;
            throw Changed();
        }

        var offset = 0;
        if (_nextIndex == 0)
        {
            _header.CopyTo(_segment, 0);
            offset = ContentFormat.HeaderSize;
        }

        var size = want + ContentFormat.TagSize;
        _segments.Seal(_nextIndex, last, _plainBuffer.AsSpan(0, want), _segment.AsSpan(offset, size));

        var tag = new UInt128(
            System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(_segment.AsSpan(offset + want)),
            System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(_segment.AsSpan(offset + want + 8)));
        if (_nextIndex < _tags.Count)
        {
            if (_tags[(int)_nextIndex] != tag)
            {
                // Sealed before with other content: this one is never handed out.
                _failed = true;
                CryptographicOperations.ZeroMemory(_segment.AsSpan(0, offset + size));
                _segmentCount = 0;
                _segmentOffset = 0;
                throw Changed();
            }
        }
        else
        {
            _tags.Add(tag);
        }

        _segmentCount = offset + size;
        _segmentOffset = 0;
        _nextIndex++;
        _plainRead += want;
        _lastSealed = last;
    }

    private int Take(Span<byte> buffer)
    {
        var count = Math.Min(buffer.Length, _segmentCount - _segmentOffset);
        _segment.AsSpan(_segmentOffset, count).CopyTo(buffer);
        _segmentOffset += count;
        _position += count;

        return count;
    }

    private static IOException Changed() => new("The file changed while it was being encrypted for upload");
}
