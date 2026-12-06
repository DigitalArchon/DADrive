// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;

namespace DADrive.Core.Backend;

/// <summary>
/// Passes what is written on to another stream and takes its SHA-1 on the way: what a download wrote, to be held
/// against the SHA-1 the uploader signed for the file's version. (SHA-1 because that is the digest Proton's clients
/// sign; it is compared with a signed value, not relied on by itself.)
/// </summary>
/// <param name="inner">Where the content goes. Not closed with this stream: it is the caller's.</param>
/// <param name="atMost">
/// The most that may be written: the size the file is said to have, and an allowance. A download is checked against
/// what was signed for it at its end; until then a server could send block after block (a real block of the file's,
/// under rising numbers) and fill the disk through the temporary file. Null for no limit.
/// </param>
/// <param name="room">
/// The room on the disk it is written to, looked at again as the download goes (other downloads, and everything else
/// on the computer, use the disk too): a download that would leave less free than <see cref="DiskRoom"/> leaves stops,
/// and says there is no room. Null where it is written to no disk.
/// </param>
internal sealed class Sha1WriteStream(Stream inner, long? atMost = null, DiskRoom? room = null) : Stream
{
    /// <summary>What a download may bring beyond the size its file is said to have: sizes on the Drive are those of the encrypted blocks.</summary>
    public const long Allowance = 16 * 1024 * 1024;

    /// <summary>How much is written at most between two looks at the room on the disk.</summary>
    public const long RoomLookedAtEvery = 16 * 1024 * 1024;

    /// <summary>How long the disk is given to say how much room it has: one that has not answered by then is gone (a share).</summary>
    public static readonly TimeSpan RoomLookLimit = TimeSpan.FromSeconds(10);

    /// <summary>What a download says when the disk it goes to does not answer.</summary>
    public const string DiskNotAnsweringText = "The disk it goes to does not answer";

    /// <summary>The most a file said to be of this size may bring; no limit from the size where none is said.</summary>
    public static long? AtMostFor(long saidSize) => saidSize < 0 ? null : saidSize + (saidSize / 16) + Allowance;

    /// <summary>Refuses a download, before it starts, of a file said to be larger than the room on its disk.</summary>
    public static void ThrowIfNoRoomFor(long saidSize, DiskRoom room)
    {
        if (saidSize > 0 && room.Spare() is { } spare && saidSize > spare)
        {
            throw DiskRoom.NoRoom();
        }
    }

    private void ThrowIfTooMuch(int more)
    {
        ThrowIfMoreThanSaid(more);
        if (NeedsRoomLook(more))
        {
            TakeRoom(more, room!.Spare());
        }
    }

    /// <summary>
    /// The same, for a write that must not hold its caller: the disk is asked on a thread of its own, and one that has
    /// not answered within <see cref="RoomLookLimit"/>, or by the time the caller stops, is let go of.
    /// </summary>
    private async ValueTask ThrowIfTooMuchAsync(int more, CancellationToken cancellationToken)
    {
        ThrowIfMoreThanSaid(more);
        if (NeedsRoomLook(more))
        {
            long? spare;
            try
            {
                spare = await Task.Run(room!.Spare, CancellationToken.None).WaitAsync(RoomLookLimit, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new IOException(DiskNotAnsweringText);
            }

            TakeRoom(more, spare);
        }
    }

    private void ThrowIfMoreThanSaid(int more)
    {
        if (atMost is { } most && _written + more > most)
        {
            throw new Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemClientException("More content came than the file is said to hold", Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemErrorCode.IntegrityFailure);
        }
    }

    private bool NeedsRoomLook(int more) => room is not null && _written + more > _roomSeenUpTo;

    private void TakeRoom(int more, long? spareNow)
    {
        if (spareNow is not { } spare)
        {
            // The disk cannot be asked: the size it is said to have is the only limit.
            _roomSeenUpTo = long.MaxValue;
        }
        else if (more > spare)
        {
            throw DiskRoom.NoRoom();
        }
        else
        {
            _roomSeenUpTo = _written + Math.Min(spare, RoomLookedAtEvery);
        }
    }

    private long _roomSeenUpTo = -1;

    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
    private long _written;

    /// <summary>How much was written.</summary>
    public long Written => _written;

    /// <summary>The SHA-1 of everything written so far. Asked once, at the end.</summary>
    public byte[] Digest() => _hash.GetHashAndReset();

    /// <summary>
    /// Whether what was written is what was signed for. True where nothing was signed (an old file without a digest):
    /// there is then nothing to hold it against, as for a download by sync.
    /// </summary>
    public bool Matches(ReadOnlyMemory<byte>? signedSha1) => Matches(Digest(), signedSha1);

    /// <summary>Whether a SHA-1 is the one signed for, as <see cref="Matches(ReadOnlyMemory{byte}?)"/> says it.</summary>
    public static bool Matches(byte[] digest, ReadOnlyMemory<byte>? signedSha1) =>
        signedSha1 is not { Length: > 0 } expected || CryptographicOperations.FixedTimeEquals(digest, expected.Span);

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => _written;

    public override long Position
    {
        get => _written;
        set => throw new NotSupportedException();
    }

    public override void Flush() => inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ThrowIfTooMuch(buffer.Length);
        inner.Write(buffer);
        _hash.AppendData(buffer);
        _written += buffer.Length;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <remarks>
    /// Ends when the caller stops waiting, whether or not the write beneath has: Proton's SDK writes a download through
    /// it inside its queue, shared by every download of the account, and a write stuck on a disk that has stopped
    /// answering (a share gone) held the queue for good. The write is let go of, and the stream with it.
    /// </remarks>
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_letGo, this);
        await ThrowIfTooMuchAsync(buffer.Length, cancellationToken).ConfigureAwait(false);
        var writing = inner.WriteAsync(buffer, cancellationToken).AsTask();
        try
        {
            await writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!writing.IsCompleted)
        {
            _letGo = true;
            _ = writing.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

            throw;
        }

        _hash.AppendData(buffer.Span);
        _written += buffer.Length;
    }

    /// <summary>Set once a write was let go of: what it does later is not known, so nothing more is written.</summary>
    private volatile bool _letGo;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hash.Dispose();
        }

        base.Dispose(disposing);
    }
}
