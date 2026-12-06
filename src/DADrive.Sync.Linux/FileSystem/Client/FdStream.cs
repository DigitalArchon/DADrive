// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers;
using System.Runtime.InteropServices;
using DADrive.Sync.Linux.Interop;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Sync.Linux.FileSystem.Client;

/// <summary>
/// A stream over an open file descriptor that it does not own. It reads and writes at its own
/// position (the descriptor's shared position is never used), does no buffering, and reports failures
/// as engine error codes ("disk full", "storage error") instead of generic I/O exceptions.
/// </summary>
/// <remarks>
/// Its asynchronous reads and writes run on a thread of their own and end when their caller stops waiting: Proton's
/// transfers read and write through it inside their queue, shared by every sync folder, and a read or write stuck on
/// a disk that has stopped answering (a share gone) held the queue for good, and every folder's transfers with it.
/// What is let go of so is the stream's last: what the stuck call does later is not known.
/// </remarks>
internal sealed class FdStream : Stream
{
    private readonly SafeFd _fd;
    private readonly bool _writable;
    private readonly long _fileId;
    private long _position;

    /// <summary>Set once a read or write was let go of: nothing more is done through the stream.</summary>
    private volatile bool _letGo;

    public FdStream(SafeFd fd, bool writable, long fileId)
    {
        _fd = fd;
        _writable = writable;
        _fileId = fileId;
    }

    /// <summary>
    /// The end beyond which nothing is written; null for none. A download is checked against what was signed for it at
    /// its end only: until then a server could send block after block and fill the disk (third review, H16).
    /// </summary>
    public long? WriteLimit { get; init; }

    /// <summary>
    /// What may still be written on the disk, for what is written to leave the room a download always leaves free there
    /// (<see cref="DiskReserve.Spare"/>); null for no such check. Looked at again every few megabytes written, as other
    /// downloads and programs use the disk too. A write that would leave less fails as a full disk does.
    /// </summary>
    public Func<SafeFd, long?>? Room { get; init; }

    /// <summary>How much is written between two looks at the disk's room.</summary>
    private const long RoomLookEvery = 8L * 1024 * 1024;

    /// <summary>What may still be written before the disk is looked at again; nothing at first.</summary>
    private long _roomLeft;

    private void ThrowIfNoRoom(int count)
    {
        if (Room is not { } room || count == 0)
        {
            return;
        }

        if (_roomLeft < count)
        {
            var spare = Errors.Mapped(() => room(_fd), _fileId);
            if (spare is { } left && left < count)
            {
                throw new FileSystemClientException<long>(DiskReserve.NoRoomText, FileSystemErrorCode.FreeSpaceExceeded, _fileId);
            }

            _roomLeft = Math.Min(spare ?? long.MaxValue, RoomLookEvery);
        }

        _roomLeft -= count;
    }

    /// <summary>The most a file said to be of this size may bring (as for the Drive page's downloads); null where no size is said.</summary>
    public static long? LimitFor(long? saidSize) => saidSize is { } size and >= 0 ? size + (size / 16) + (16L * 1024 * 1024) : null;

    private void ThrowIfPastLimit(int count)
    {
        if (WriteLimit is { } limit && _position + count > limit)
        {
            throw new FileSystemClientException<long>("More content came than the file is said to hold", FileSystemErrorCode.IntegrityFailure, _fileId);
        }
    }

    public override bool CanRead => !_writable;

    public override bool CanSeek => !_letGo;

    public override bool CanWrite => _writable;

    public override long Length => Errors.Mapped(() => LinuxFs.Describe(_fd).Size, _fileId);

    public override long Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            ThrowIfLetGo();
            _position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override unsafe int Read(Span<byte> buffer)
    {
        ThrowIfLetGo();
        if (buffer.IsEmpty)
        {
            return 0;
        }

        var held = false;
        try
        {
            // Held while it reads: see Write.
            _fd.DangerousAddRef(ref held);
            fixed (byte* pointer = buffer)
            {
                while (true)
                {
                    ThrowIfLetGo();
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
        finally
        {
            if (held)
            {
                _fd.DangerousRelease();
            }
        }
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override unsafe void Write(ReadOnlySpan<byte> buffer)
    {
        if (!_writable)
        {
            throw new NotSupportedException();
        }

        ThrowIfLetGo();
        ThrowIfPastLimit(buffer.Length);
        var held = false;
        try
        {
            // The descriptor is held for as long as this write goes on, so that its owner closing it meanwhile (having let
            // go of a write stuck on a disk that stopped answering) closes it only once the write is over. Written to by
            // its number alone, a write that went on after the close could land in whichever file was given that number
            // next (sync-failure review of 6 December, item 119). And once let go of, it goes no further.
            _fd.DangerousAddRef(ref held);
            ThrowIfNoRoom(buffer.Length);
            fixed (byte* pointer = buffer)
            {
                var written = 0;
                while (written < buffer.Length)
                {
                    ThrowIfLetGo();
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
        finally
        {
            if (held)
            {
                _fd.DangerousRelease();
            }
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ThrowIfLetGo();
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty)
        {
            return 0;
        }

        // Into a buffer of its own: a read let go of may still land later, and the caller's buffer may by then hold
        // another file's content on its way to the Drive.
        byte[]? own = ArrayPool<byte>.Shared.Rent(buffer.Length);
        var length = buffer.Length;
        var reading = Task.Run(() => Read(own.AsSpan(0, length)), CancellationToken.None);
        try
        {
            var read = await reading.WaitAsync(cancellationToken).ConfigureAwait(false);
            own.AsSpan(0, read).CopyTo(buffer.Span);

            return read;
        }
        catch (OperationCanceledException) when (!reading.IsCompleted)
        {
            LetGo(reading);
            own = null;

            throw;
        }
        finally
        {
            if (own is not null)
            {
                ArrayPool<byte>.Shared.Return(own);
            }
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!_writable)
        {
            throw new NotSupportedException();
        }

        ThrowIfLetGo();
        ThrowIfPastLimit(buffer.Length);
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty)
        {
            return;
        }

        var writing = Task.Run(() => Write(buffer.Span), CancellationToken.None);
        try
        {
            await writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!writing.IsCompleted)
        {
            LetGo(writing);

            throw;
        }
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
        ThrowIfLetGo();
        if (Libc.FTruncate(_fd.Value, value) != 0)
        {
            throw Errors.Map(new LinuxIoException(Marshal.GetLastPInvokeError(), "truncate"), _fileId);
        }
    }

    public override void Flush()
    {
        // Nothing is buffered here. Writing through to the disk is done once, when the file is finished.
    }

    /// <summary>A read or write its caller stopped waiting for: the stream is not used again, and how the call ends is only looked at.</summary>
    private void LetGo(Task stuck)
    {
        _letGo = true;
        _ = stuck.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    private void ThrowIfLetGo()
    {
        if (_letGo)
        {
            throw Errors.Map(new LinuxIoException(Libc.EIO, "a read or write let go of"), _fileId);
        }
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
