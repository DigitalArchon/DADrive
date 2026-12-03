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
internal sealed class Sha1WriteStream(Stream inner, long? atMost = null) : Stream
{
    /// <summary>What a download may bring beyond the size its file is said to have: sizes on the Drive are those of the encrypted blocks.</summary>
    public const long Allowance = 16 * 1024 * 1024;

    /// <summary>The most a file said to be of this size may bring.</summary>
    public static long? AtMostFor(long saidSize) => saidSize < 0 ? null : saidSize + (saidSize / 16) + Allowance;

    private void ThrowIfTooMuch(int more)
    {
        if (atMost is { } most && _written + more > most)
        {
            throw new Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemClientException("More content came than the file is said to hold", Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemErrorCode.IntegrityFailure);
        }
    }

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
    public bool Matches(ReadOnlyMemory<byte>? signedSha1) =>
        signedSha1 is not { Length: > 0 } expected || CryptographicOperations.FixedTimeEquals(Digest(), expected.Span);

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

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ThrowIfTooMuch(buffer.Length);
        await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        _hash.AppendData(buffer.Span);
        _written += buffer.Length;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hash.Dispose();
        }

        base.Dispose(disposing);
    }
}
