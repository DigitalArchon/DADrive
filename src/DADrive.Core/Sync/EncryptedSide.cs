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
/// <param name="StartLimit">How long the start of a file is waited for the first time it is asked for; a minute if not given.</param>
/// <param name="GoesWithoutAnswer">For the Drive's files (by ID) whose start did not come in earlier goes: in how many.</param>
internal sealed record EncryptedSide(IFileSystemClient<string> Raw, FolderKey Key, TimeSpan? StartLimit = null, IReadOnlyDictionary<string, int>? GoesWithoutAnswer = null)
{
    /// <summary>How many files are compared with the Drive's at once.</summary>
    public const int ComparedAtOnce = 4;

    /// <summary>The longest the start of one file is ever waited for.</summary>
    internal static readonly TimeSpan LongestStartLimit = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How long the start of a file is waited for in this go. Proton hands out nothing of a file before a whole block
    /// of it has come (up to 4 MiB), and several files are asked for at once: on a slow line no large file's start
    /// comes within a minute, in any go, however often it is tried, and each try begins from nothing. So a file whose
    /// start did not come is given twice as long in the next go, and twice that in the one after: a line that brings
    /// anything at all brings the block in the end. (With one fixed minute, every large file of an encrypted folder
    /// added again over a slow line was taken for different after five goes, and kept twice.)
    /// </summary>
    internal TimeSpan StartLimitFor(string? remoteId)
    {
        var first = StartLimit ?? TimeSpan.FromSeconds(60);
        var goes = remoteId is not null && GoesWithoutAnswer?.TryGetValue(remoteId, out var before) == true ? Math.Clamp(before, 0, 16) : 0;
        var limit = TimeSpan.FromTicks(first.Ticks << goes);

        return limit > LongestStartLimit && first < LongestStartLimit ? LongestStartLimit : limit;
    }

    /// <summary>
    /// Whether the file here has the content of the Drive's file, for sure: the start of the Drive's file is fetched
    /// (its salt and nonce prefix; Proton hands out a file by blocks of up to 4 MiB, so that much at the most), the
    /// file here is encrypted again under it in memory, and the SHA-1 of that is the one the Drive holds, signed, for
    /// what was uploaded. What can be made out not to match, or not to be comparable (no SHA-1 on the Drive, a Drive
    /// file that cannot be read, the file here changed meanwhile or unreadable), is "not the same". Where the Drive
    /// did not answer (the start of the file did not come in time, Proton could not be reached), the answer is null:
    /// not known. That is never taken for "not the same": the file would be kept twice for a network that dropped.
    /// </summary>
    /// <param name="stored">The Drive's file as Proton has it.</param>
    /// <param name="mine">The file here as the sync folder's listing has it.</param>
    public async Task<bool?> IsSameAsync(NodeInfo<string> stored, string path, NodeInfo<long> mine, CancellationToken cancellationToken)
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

        var (header, answered) = await StartOfAsync(stored, cancellationToken).ConfigureAwait(false);
        if (header is null)
        {
            return answered ? false : null;
        }

        try
        {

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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            // The file here cannot be read, or sealed: not vouched for.
            return false;
        }
    }

    /// <summary>
    /// The first bytes of the Drive's file: its upload's salt and nonce prefix. Null if they cannot be had, with
    /// whether the Drive answered: a file that is shorter than its start, gone, or does not check out was answered
    /// for; one whose start did not come in time, or could not be asked for, was not.
    /// </summary>
    private async Task<(byte[]? Start, bool Answered)> StartOfAsync(NodeInfo<string> stored, CancellationToken cancellationToken)
    {
        using var enough = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        enough.CancelAfter(StartLimitFor(stored.Id));
        var start = new StartOnly(ContentFormat.HeaderSize, enough);
        var answered = false;
        try
        {
            var source = await Raw.OpenFileForReadingAsync(stored, enough.Token).ConfigureAwait(false);
            await using (source.ConfigureAwait(false))
            {
                await source.CopyContentToAsync(start, enough.Token).ConfigureAwait(false);
            }

            // All of it came, and it is shorter than a start: not a file DA Drive made.
            answered = true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Stopped by the start having come (which is all that was wanted), or by its limit.
        }
        catch (FileSystemClientException ex) when (!start.IsWhole && IsAnAnswer(ex.ErrorCode))
        {
            answered = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // With the start in hand: the download ended as one that was stopped does, in whatever way the downloader
            // says that. Without it: Proton could not be reached, or did not answer as it should.
        }

        return start.IsWhole ? (start.Bytes, true) : (null, answered);
    }

    /// <summary>Whether an error says something of the file itself (it is gone, it does not check out), and not of the way to it.</summary>
    private static bool IsAnAnswer(FileSystemErrorCode code) => code is
        FileSystemErrorCode.ObjectNotFound or FileSystemErrorCode.PathNotFound or FileSystemErrorCode.DirectoryNotFound
        or FileSystemErrorCode.IntegrityFailure or FileSystemErrorCode.UnauthorizedAccess or FileSystemErrorCode.IdentityMismatch
        or FileSystemErrorCode.MetadataMismatch or FileSystemErrorCode.CyclicRedundancyCheck;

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
