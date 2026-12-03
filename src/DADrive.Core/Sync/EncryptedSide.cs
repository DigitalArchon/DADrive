// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using DADrive.Encryption;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core.Sync;

/// <summary>
/// The Drive's side of an encrypted folder for the comparison made before its first sync (<see cref="Adoption"/>): the
/// folder as Proton has it (encrypted names, encrypted sizes, the SHA-1 of the encrypted content), and the folder's key.
/// </summary>
/// <param name="Raw">Proton's client as it is, below DA Drive's encryption.</param>
internal sealed record EncryptedSide(IFileSystemClient<string> Raw, FolderKey Key)
{
    /// <summary>How many files are compared with the Drive's at once.</summary>
    public const int ComparedAtOnce = 4;

    /// <summary>How long the start of one file is waited for; the file is then not taken for the same (and is synced as any other).</summary>
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Whether the file here has the content of the Drive's file, for sure: the start of the Drive's file is fetched
    /// (its salt and nonce prefix; Proton hands out a file by blocks of up to 4 MiB, so that much at the most), the
    /// file here is encrypted again under it in memory, and the SHA-1 of that is the one the Drive holds, signed, for
    /// what was uploaded. Anything that cannot be made out (no SHA-1 on the Drive, the start not to be had, the file
    /// here changed meanwhile) is "not the same".
    /// </summary>
    /// <param name="stored">The Drive's file as Proton has it.</param>
    /// <param name="mine">The file here as the sync folder's listing has it.</param>
    public async Task<bool> IsSameAsync(NodeInfo<string> stored, string path, NodeInfo<long> mine, CancellationToken cancellationToken)
    {
        if (stored.Sha1Digest is not { Length: 40 } digest
            || !ContentFormat.TryPlainSize(stored.Size, out var plainSize) || plainSize != mine.Size)
        {
            return false;
        }

        byte[] expected;
        try
        {
            expected = Convert.FromHexString(digest);
        }
        catch (FormatException)
        {
            return false;
        }

        try
        {
            if (await StartOfAsync(stored, cancellationToken).ConfigureAwait(false) is not { } header)
            {
                return false;
            }

            // Read off the caller's thread pool turn: a large file takes a while.
            var actual = await Task.Run(
                async () =>
                {
                    await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);

                    return await SealedDigest.Sha1Async(file, Key, mine.Size, header, cancellationToken).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);

            // Still the file that was listed: one changed while it was read is not vouched for.
            var now = new FileInfo(path);

            return now.Exists && now.Length == mine.Size && now.LastWriteTimeUtc == mine.LastWriteTimeUtc
                && CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileSystemClientException or CryptographicException or TimeoutException)
        {
            return false;
        }
    }

    /// <summary>The first bytes of the Drive's file: its upload's salt and nonce prefix. Null if they cannot be had.</summary>
    private async Task<byte[]?> StartOfAsync(NodeInfo<string> stored, CancellationToken cancellationToken)
    {
        using var enough = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        enough.CancelAfter(StartLimit);
        var start = new StartOnly(ContentFormat.HeaderSize, enough);
        try
        {
            var source = await Raw.OpenFileForReadingAsync(stored, enough.Token).ConfigureAwait(false);
            await using (source.ConfigureAwait(false))
            {
                await source.CopyContentToAsync(start, enough.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Stopped by the start having come (which is all that was wanted), or by its limit.
        }
        catch (Exception ex) when (start.IsWhole && ex is not OperationCanceledException)
        {
            // The download ended as one that was stopped does, in whatever way the downloader says that.
        }

        return start.IsWhole ? start.Bytes : null;
    }

    /// <summary>Takes the first bytes of a download and has the rest stopped.</summary>
    private sealed class StartOnly(int wanted, CancellationTokenSource enough) : Stream
    {
        private int _taken;

        public byte[] Bytes { get; } = new byte[wanted];

        public bool IsWhole => _taken == wanted;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _taken;

        public override long Position
        {
            get => _taken;
            set => throw new NotSupportedException();
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            var take = Math.Min(wanted - _taken, buffer.Length);
            buffer[..take].CopyTo(Bytes.AsSpan(_taken));
            _taken += take;
            if (IsWhole)
            {
                enough.Cancel();
            }
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span);

            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer.AsSpan(offset, count));

            return Task.CompletedTask;
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
