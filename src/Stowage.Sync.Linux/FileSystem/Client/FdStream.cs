// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using Stowage.Sync.Linux.Interop;

namespace Stowage.Sync.Linux.FileSystem.Client;

/// <summary>
/// A stream over an open file descriptor that it does not own. It reads and writes at its own
/// position (the descriptor's shared position is never used), does no buffering, and reports failures
/// as engine error codes ("disk full", "storage error") instead of generic I/O exceptions.
/// </summary>
internal sealed unsafe class FdStream : Stream
{
    private readonly SafeFd _fd;
    private readonly bool _writable;
    private readonly long _fileId;
    private long _position;

    public FdStream(SafeFd fd, bool writable, long fileId)
    {
        _fd = fd;
        _writable = writable;
        _fileId = fileId;
    }

    public override bool CanRead => !_writable;

    public override bool CanSeek => true;

    public override bool CanWrite => _writable;

    public override long Length => Errors.Mapped(() => LinuxFs.Describe(_fd).Size, _fileId);

    public override long Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty)
        {
            return 0;
        }

        fixed (byte* pointer = buffer)
        {
            while (true)
            {
                var read = (long)Libc.PRead(_fd.Value, pointer, (nuint)buffer.Length, _position);
                if (read >= 0)
                {
                    _position += read;

                    return (int)read;
                }

                ThrowUnlessInterrupted("read");
            }
        }
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (!_writable)
        {
            throw new NotSupportedException();
        }

        fixed (byte* pointer = buffer)
        {
            var written = 0;
            while (written < buffer.Length)
            {
                var result = (long)Libc.PWrite(_fd.Value, pointer + written, (nuint)(buffer.Length - written), _position);
                if (result < 0)
                {
                    ThrowUnlessInterrupted("write");
                    continue;
                }

                written += (int)result;
                _position += result;
            }
        }
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        return ValueTask.FromResult(Read(buffer.Span));
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Write(buffer.Span);

        return ValueTask.CompletedTask;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };

        return _position;
    }

    public override void SetLength(long value)
    {
        if (Libc.FTruncate(_fd.Value, value) != 0)
        {
            throw Errors.Map(new LinuxIoException(Marshal.GetLastPInvokeError(), "truncate"), _fileId);
        }
    }

    public override void Flush()
    {
        // Nothing is buffered here. Writing through to the disk is done once, when the file is finished.
    }

    private void ThrowUnlessInterrupted(string operation)
    {
        var errno = Marshal.GetLastPInvokeError();
        if (errno != Libc.EINTR)
        {
            throw Errors.Map(new LinuxIoException(errno, operation), _fileId);
        }
    }
}
