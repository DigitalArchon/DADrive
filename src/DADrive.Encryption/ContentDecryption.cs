// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;

namespace DADrive.Encryption;

/// <summary>
/// Opens encrypted content (<see cref="ContentFormat"/>) as it arrives, a segment at a time. Encrypted bytes are put
/// in; each segment is opened once it is known whether it is the file's last (a byte past it has arrived, or the content
/// has ended), and only what opened is given out.
/// </summary>
/// <remarks>
/// What has been given out before the end is genuine content of this file, in order, but perhaps not all of it: only
/// <see cref="OpenLast"/> succeeding says the file is whole. A caller that keeps the plain content keeps it only then.
/// </remarks>
internal sealed class ContentDecryptor : IDisposable
{
    private readonly FolderKey _key;
    /// <summary>What the buffer for encrypted bytes starts at: it grows as they come, up to a segment and a byte.</summary>
    private const int StartSize = 16 * 1024;

    // Its own, never shared or handed back for reuse: see EncryptingReadStream. They grow with what comes: most files
    // are far smaller than a segment, and need nothing like the two megabytes a whole one takes.
    private byte[] _buffer = GC.AllocateUninitializedArray<byte>(StartSize);
    private byte[] _plain = [];
    private ContentSegments? _segments;
    private int _count;
    private long _index;
    private bool _ended;
    private bool _disposed;

    public ContentDecryptor(FolderKey key) => _key = key;

    /// <summary>Whether a whole segment waits to be opened, with proof (one more byte) that it is not the last.</summary>
    public bool HasSegment => _count == ContentFormat.SegmentSize + 1;

    /// <summary>Takes in encrypted bytes, as many as there is room for before a segment must be opened.</summary>
    /// <returns>How many were taken.</returns>
    public int Add(ReadOnlySpan<byte> encrypted)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var taken = Math.Min(encrypted.Length, ContentFormat.SegmentSize + 1 - _count);
        if (_count + taken > _buffer.Length)
        {
            var larger = GC.AllocateUninitializedArray<byte>(Math.Min(Math.Max(_count + taken, _buffer.Length * 2), ContentFormat.SegmentSize + 1));
            _buffer.AsSpan(0, _count).CopyTo(larger);
            _buffer = larger;
        }

        encrypted[..taken].CopyTo(_buffer.AsSpan(_count));
        _count += taken;

        return taken;
    }

    /// <summary>Opens the waiting segment (<see cref="HasSegment"/>), which is not the last. The result is valid until the next call.</summary>
    public ReadOnlyMemory<byte> OpenSegment()
    {
        if (!HasSegment)
        {
            throw new InvalidOperationException("No whole segment yet");
        }

        var plain = Open(ContentFormat.SegmentSize, last: false);

        // The byte that showed there was more starts the next segment.
        _buffer[0] = _buffer[ContentFormat.SegmentSize];
        _count = 1;

        return plain;
    }

    /// <summary>The content has ended: opens what waits as the last segment. Only this succeeding says the file is whole.</summary>
    public ReadOnlyMemory<byte> OpenLast()
    {
        if (_ended)
        {
            throw new InvalidOperationException("Already ended");
        }

        // After the first segment, a last one holds at least a byte of content and its tag: an empty one is never written.
        if (_count == 0 || (_index > 0 && _count <= ContentFormat.TagSize))
        {
            throw NotOpened();
        }

        var plain = Open(_count, last: true);
        _count = 0;
        _ended = true;

        return plain;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _segments?.Dispose();
        CryptographicOperations.ZeroMemory(_plain);
    }

    private ReadOnlyMemory<byte> Open(int size, bool last)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var offset = 0;
        if (_index == 0)
        {
            if (size < ContentFormat.SmallestEncryptedSize)
            {
                throw NotOpened();
            }

            _segments = new ContentSegments(_key, _buffer.AsSpan(0, ContentFormat.HeaderSize));
            offset = ContentFormat.HeaderSize;
        }

        var length = size - offset - ContentFormat.TagSize;
        if (_plain.Length < length)
        {
            // What the one before held is not left behind. A segment that is not the last is followed by whole ones.
            CryptographicOperations.ZeroMemory(_plain);
            _plain = GC.AllocateUninitializedArray<byte>(last ? length : ContentFormat.PlainSegmentSize);
        }

        if (!_segments!.TryOpen(_index, last, _buffer.AsSpan(offset, size - offset), _plain.AsSpan(0, length)))
        {
            throw NotOpened();
        }

        _index++;

        return _plain.AsMemory(0, length);
    }

    private static ContentNotOpenedException NotOpened() =>
        new("The content does not open with this folder's key: it was changed or cut short, or was not encrypted by DA Drive for this folder");
}

/// <summary>
/// Encrypted content read as plain: wraps the encrypted stream (a download, a file in a zip). The read that would
/// reach the end fails instead if the content was changed or cut short, so a reader that got to the end has it whole.
/// </summary>
public sealed class DecryptingReadStream : Stream
{
    private readonly Stream _encrypted;
    private readonly bool _leaveOpen;
    private readonly ContentDecryptor _decryptor;
    private readonly byte[] _read = new byte[81920];
    private readonly long? _length;
    private ReadOnlyMemory<byte> _plain;
    private int _readOffset;
    private int _readCount;
    private long _position;
    private bool _ended;
    private bool _failed;

    /// <param name="encryptedLength">The encrypted content's length, when known: the plain length follows from it.</param>
    public DecryptingReadStream(Stream encrypted, FolderKey key, long? encryptedLength = null, bool leaveOpen = false)
    {
        _encrypted = encrypted;
        _leaveOpen = leaveOpen;
        _decryptor = new ContentDecryptor(key);
        if (encryptedLength is { } known)
        {
            _length = ContentFormat.TryPlainSize(known, out var plain)
                ? plain
                : throw new ContentNotOpenedException("No encrypted file has this size: it was not made by DA Drive");
        }
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => _length ?? throw new NotSupportedException();

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ThrowIfFailed();
        try
        {
            while (_plain.IsEmpty && !_ended)
            {
                if (!Feed())
                {
                    _readCount = _encrypted.Read(_read, 0, _read.Length);
                    _readOffset = 0;
                    Fed();
                }
            }
        }
        catch (ContentNotOpenedException)
        {
            Fail();
            throw;
        }

        return Take(buffer);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ThrowIfFailed();
        try
        {
            while (_plain.IsEmpty && !_ended)
            {
                if (!Feed())
                {
                    _readCount = await _encrypted.ReadAsync(_read, cancellationToken).ConfigureAwait(false);
                    _readOffset = 0;
                    Fed();
                }
            }
        }
        catch (ContentNotOpenedException)
        {
            Fail();
            throw;
        }

        return Take(buffer.Span);
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _decryptor.Dispose();
            _plain = default;
            if (!_leaveOpen)
            {
                _encrypted.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    /// <summary>Once the content has not opened, nothing more of it is given out, whatever is asked next.</summary>
    private void Fail()
    {
        _failed = true;
        _plain = default;
    }

    private void ThrowIfFailed()
    {
        if (_failed)
        {
            throw new ContentNotOpenedException("The content did not open with this folder's key: nothing more of it is given out");
        }
    }

    /// <summary>Hands what was read to the decryptor; true if that gave plain content (or there is more read to hand over).</summary>
    private bool Feed()
    {
        while (_readOffset < _readCount)
        {
            _readOffset += _decryptor.Add(_read.AsSpan(_readOffset, _readCount - _readOffset));
            if (_decryptor.HasSegment)
            {
                _plain = _decryptor.OpenSegment();
                if (!_plain.IsEmpty)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>After a read of the encrypted stream: at its end, what waits is the last segment.</summary>
    private void Fed()
    {
        if (_readCount == 0)
        {
            var last = _decryptor.OpenLast();
            if (_length is { } told && told != _position + last.Length)
            {
                throw new ContentNotOpenedException("The content is not as long as its size said");
            }

            _plain = last;
            _ended = true;
        }
    }

    private int Take(Span<byte> buffer)
    {
        var count = Math.Min(buffer.Length, _plain.Length);
        _plain.Span[..count].CopyTo(buffer);
        _plain = _plain[count..];
        _position += count;

        return count;
    }
}

/// <summary>
/// Encrypted content written in, plain content written on to a destination: for a download that is pushed to a stream.
/// <see cref="CompleteAsync"/> must be called when all has been written: it opens the last segment, and only its
/// success says the content is whole. Without it the destination holds genuine content that may be cut short.
/// </summary>
public sealed class DecryptingWriteStream : Stream
{
    private readonly Stream _plain;
    private readonly ContentDecryptor _decryptor;
    private bool _completed;
    private bool _refused;
    private bool _broken;

    /// <param name="plain">Where the plain content goes. It is not closed by this stream: it is the caller's.</param>
    public DecryptingWriteStream(Stream plain, FolderKey key)
    {
        _plain = plain;
        _decryptor = new ContentDecryptor(key);
    }

    /// <summary>
    /// Whether content written here did not open with the folder's key. Whatever a downloader makes of the failed
    /// write, this says what it was. Once refused, nothing more is taken.
    /// </summary>
    public bool HasRefused => _refused;

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ThrowIfCompleted();
        while (!buffer.IsEmpty)
        {
            buffer = buffer[_decryptor.Add(buffer)..];
            if (_decryptor.HasSegment)
            {
                var opened = Open(last: false);
                _broken = true;
                _plain.Write(opened.Span);
                _broken = false;
            }
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ThrowIfCompleted();
        while (!buffer.IsEmpty)
        {
            buffer = buffer[_decryptor.Add(buffer.Span)..];
            if (_decryptor.HasSegment)
            {
                var opened = Open(last: false);
                _broken = true;
                await _plain.WriteAsync(opened, cancellationToken).ConfigureAwait(false);
                _broken = false;
            }
        }
    }

    /// <summary>All the encrypted content has been written: opens the last segment and writes it on.</summary>
    /// <exception cref="ContentNotOpenedException">The content was changed or cut short: what the destination holds is not the whole file.</exception>
    public async Task CompleteAsync(CancellationToken cancellationToken)
    {
        ThrowIfCompleted();
        _completed = true;
        await _plain.WriteAsync(Open(last: true), cancellationToken).ConfigureAwait(false);
        await _plain.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public override void Flush() => _plain.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => _plain.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _decryptor.Dispose();
        }

        base.Dispose(disposing);
    }

    private ReadOnlyMemory<byte> Open(bool last)
    {
        try
        {
            return last ? _decryptor.OpenLast() : _decryptor.OpenSegment();
        }
        catch (ContentNotOpenedException)
        {
            _refused = true;
            throw;
        }
    }

    private void ThrowIfCompleted()
    {
        if (_refused)
        {
            throw new ContentNotOpenedException("The content did not open with this folder's key: nothing more of it is taken");
        }

        if (_broken)
        {
            // A segment was opened and its content did not all reach the destination: going on would leave a hole there.
            throw new IOException("An earlier write of the decrypted content did not finish: the download has to start again");
        }

        if (_completed)
        {
            throw new InvalidOperationException("The content was already completed");
        }
    }
}
