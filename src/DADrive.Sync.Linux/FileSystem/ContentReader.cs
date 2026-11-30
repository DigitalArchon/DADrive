// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem;

internal enum ReadOutcome
{
    /// <summary>Read whole, and the file did not change while it was read.</summary>
    Read,

    /// <summary>Not a regular file (a folder, a link, a special file), or no longer there.</summary>
    NotAFile,

    /// <summary>The file changed while it was read: an ordinary edit, nothing to conclude.</summary>
    Changed,

    /// <summary>The disk could not read it (on btrfs, also a block that failed its checksum).</summary>
    Unreadable,
}

internal sealed record ContentReading(ReadOutcome Outcome, NodeStat Stat, ContentHashes? Hashes);

/// <summary>Reads a local file's whole content again, for the integrity check, at a limited rate.</summary>
internal static class ContentReader
{
    private const int ChunkSize = 1024 * 1024;

    /// <summary>
    /// Opens the file without following a link and without waiting on a special file, reads it whole at most
    /// <paramref name="bytesPerSecond"/>, and says whether it stayed the same file, unchanged, while it was read.
    /// </summary>
    public static unsafe ContentReading Read(string path, long bytesPerSecond, CancellationToken cancellationToken)
    {
        SafeFd file;
        try
        {
            file = LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_RDONLY | Libc.O_NOFOLLOW | Libc.O_NONBLOCK, "open");
        }
        catch (LinuxIoException ex) when (ex.Errno is Libc.ENOENT or Libc.ELOOP or Libc.ENOTDIR)
        {
            return new ContentReading(ReadOutcome.NotAFile, default, null);
        }

        using (file)
        {
            var before = LinuxFs.Describe(file);
            if (before.Kind != NodeKind.File)
            {
                return new ContentReading(ReadOutcome.NotAFile, before, null);
            }

            var buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
            try
            {
                using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                var started = Stopwatch.GetTimestamp();
                long offset = 0;

                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    long read;
                    fixed (byte* pointer = buffer)
                    {
                        read = (long)Libc.PRead(file.Value, pointer, ChunkSize, offset);
                    }

                    if (read < 0)
                    {
                        var errno = Marshal.GetLastPInvokeError();
                        if (errno == Libc.EINTR)
                        {
                            continue;
                        }

                        if (errno == Libc.EIO)
                        {
                            return new ContentReading(ReadOutcome.Unreadable, before, null);
                        }

                        throw new LinuxIoException(errno, "read");
                    }

                    if (read == 0)
                    {
                        break;
                    }

                    sha256.AppendData(buffer, 0, (int)read);
                    sha1.AppendData(buffer, 0, (int)read);
                    offset += read;

                    Pace(offset, started, bytesPerSecond, cancellationToken);
                }

                var after = LinuxFs.Describe(file);
                if (after.Size != before.Size || after.LastWriteTimeUtc != before.LastWriteTimeUtc || offset != before.Size)
                {
                    return new ContentReading(ReadOutcome.Changed, after, null);
                }

                return new ContentReading(ReadOutcome.Read, before, new ContentHashes(sha256.GetHashAndReset(), sha1.GetHashAndReset()));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    /// <summary>Waits as long as it takes to keep the average rate under the limit.</summary>
    private static void Pace(long bytes, long started, long bytesPerSecond, CancellationToken cancellationToken)
    {
        if (bytesPerSecond <= 0)
        {
            return;
        }

        var due = TimeSpan.FromSeconds((double)bytes / bytesPerSecond) - Stopwatch.GetElapsedTime(started);
        if (due > TimeSpan.Zero)
        {
            cancellationToken.WaitHandle.WaitOne(due);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
