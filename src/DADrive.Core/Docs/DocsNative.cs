// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace DADrive.Core.Docs;

/// <summary>
/// DA Drive's reader of Proton Docs, the small Rust library in <c>src/dadrive-docs</c>: it opens a document's encrypted
/// updates (HKDF-SHA256, then AES-256-GCM with the 16-byte IV Proton's Docs use, which .NET's own AES-GCM does not
/// take) and merges them with yrs, the Rust implementation of Yjs, into the document's tree. It is loaded from DA
/// Drive's own folder only, and reaches neither the network nor the disk.
/// </summary>
/// <remarks>
/// Opening an update is a call into the library. Merging the updates is not: it is the library's own program,
/// <c>dadrive-docs-reader</c>, started for one document, limited in memory and time, and ended if it does not answer
/// (<see cref="TreeAsync"/>). yrs reads what a document's authors wrote as deep and as large as they wrote it, and a
/// document made for it could end the process that reads it, which was DA Drive's service (review of 12 December,
/// finding 6).
/// </remarks>
internal static partial class DocsNative
{
    private const string Library = "dadrive_docs";

    /// <summary>The library's answers (src/dadrive-docs/src/lib.rs).</summary>
    private const int Ok = 0;
    private const int BadInput = 1;
    private const int NotAuthentic = 2;
    private const int Unreadable = 3;
    private const int TooLarge = 4;

    /// <summary>
    /// Opens one encrypted update: <c>salt ‖ iv ‖ ciphertext ‖ tag</c>, with the document's content key and the
    /// update's context (<c>docs.rts.&lt;version&gt;.&lt;author&gt;.&lt;time&gt;</c>), which is also its authenticated data.
    /// </summary>
    /// <exception cref="DocsReadException">It does not open with them, or the library failed.</exception>
    public static byte[] Open(ReadOnlySpan<byte> contentKey, ReadOnlySpan<byte> encrypted, string context)
    {
        var contextBytes = Encoding.UTF8.GetBytes(context);
        var answer = NativeOpen(
            in MemoryMarshal.GetReference(contentKey), (nuint)contentKey.Length,
            in MemoryMarshal.GetReference(encrypted), (nuint)encrypted.Length,
            in MemoryMarshal.GetReference(contextBytes.AsSpan()), (nuint)contextBytes.Length,
            out var output, out var outputLength);

        return Take(answer, output, outputLength);
    }

    /// <summary>The reverse of <see cref="Open"/>, with the salt (32 bytes) and IV (16) given: for tests only.</summary>
    public static byte[] Seal(ReadOnlySpan<byte> contentKey, ReadOnlySpan<byte> plain, string context, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> iv)
    {
        if (salt.Length != 32 || iv.Length != 16)
        {
            throw new ArgumentException("A salt of 32 bytes and an IV of 16");
        }

        var contextBytes = Encoding.UTF8.GetBytes(context);
        var answer = NativeSeal(
            in MemoryMarshal.GetReference(contentKey), (nuint)contentKey.Length,
            in MemoryMarshal.GetReference(plain), (nuint)plain.Length,
            in MemoryMarshal.GetReference(contextBytes.AsSpan()), (nuint)contextBytes.Length,
            in MemoryMarshal.GetReference(salt), in MemoryMarshal.GetReference(iv),
            out var output, out var outputLength);

        return Take(answer, output, outputLength);
    }

    /// <summary>The reader's program, next to DA Drive's own.</summary>
    internal const string ReaderProgram = "dadrive-docs-reader";

    /// <summary>
    /// How long the reader is given for one document before it is ended: a real document takes well under a second,
    /// and the reader limits its own processor time to less than this.
    /// </summary>
    internal static readonly TimeSpan TreeLimit = TimeSpan.FromSeconds(150);

    /// <summary>
    /// The document the updates make, as the JSON tree the reader writes (see src/dadrive-docs/src/lib.rs, <c>tree</c>).
    /// Read by the reader's own program: the updates go to it on its standard input, the tree comes back on its
    /// standard output, and its exit status is the answer.
    /// </summary>
    /// <param name="framed">The updates, each a 4-byte big-endian length and then its bytes.</param>
    /// <param name="limit">For tests: how long the reader is given, when not <see cref="TreeLimit"/>.</param>
    /// <param name="program">For tests: the program run in the reader's place.</param>
    /// <exception cref="DocsReadException">
    /// The reader refused, or was ended by what it read (its memory or time ran out, its stack did), or by its limit
    /// here. Also when the tree itself is more than <see cref="MostTreeBytes"/>: what comes back has a limit as what
    /// goes in has, and is refused as it arrives.
    /// </exception>
    public static async Task<ReadOnlyMemory<byte>> TreeAsync(ReadOnlyMemory<byte> framed, CancellationToken cancellationToken, TimeSpan? limit = null, string? program = null)
    {
        var path = program ?? Path.Combine(AppContext.BaseDirectory, ReaderProgram);
        var start = new ProcessStartInfo(path)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        // It is given nothing of DA Drive's own: no variable of its environment, and only its three streams.
        start.Environment.Clear();
        Process process;
        try
        {
            process = Process.Start(start) ?? throw new DocsReadException(DocsReadFailure.Failed);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            throw new DocsReadException(DocsReadFailure.Failed);
        }

        using (process)
        {
            using var within = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            within.CancelAfter(limit ?? TreeLimit);
            try
            {
                var writing = WriteAsync(process.StandardInput.BaseStream, framed, within.Token);
                var saying = DrainAsync(process.StandardError.BaseStream, within.Token);
                var tree = await ReadWithinAsync(process.StandardOutput.BaseStream, MostTreeBytes, within.Token).ConfigureAwait(false);
                await writing.ConfigureAwait(false);
                await saying.ConfigureAwait(false);
                await process.WaitForExitAsync(within.Token).ConfigureAwait(false);

                return process.ExitCode switch
                {
                    Ok => tree,
                    BadInput => throw new DocsReadException(DocsReadFailure.BadInput),
                    NotAuthentic => throw new DocsReadException(DocsReadFailure.NotAuthentic),
                    Unreadable => throw new DocsReadException(DocsReadFailure.Unreadable),
                    TooLarge => throw new DocsReadException(DocsReadFailure.TooLarge),

                    // Ended by a signal (128 and the signal's number): its memory, its time or its stack ran out on
                    // what it was given, which is a document larger or deeper than is read.
                    > 128 => throw new DocsReadException(DocsReadFailure.TooLarge),
                    _ => throw new DocsReadException(DocsReadFailure.Failed),
                };
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Its time here ran out.
                throw new DocsReadException(DocsReadFailure.TooLarge);
            }
            finally
            {
                // Ended, and not waited for: a process that does not go at once is the kernel's to take away.
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                }
            }
        }
    }

    /// <summary>For tests: <see cref="TreeAsync"/>, waited for.</summary>
    public static byte[] Tree(ReadOnlySpan<byte> framed) => TreeAsync(framed.ToArray(), CancellationToken.None).GetAwaiter().GetResult().ToArray();

    private static async Task WriteAsync(Stream input, ReadOnlyMemory<byte> framed, CancellationToken cancellationToken)
    {
        try
        {
            await input.WriteAsync(framed, cancellationToken).ConfigureAwait(false);
            await input.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // It ended before it had read everything (more than it takes): its exit status says why.
        }
        finally
        {
            try
            {
                input.Close();
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>Reads to the end of what the reader says of itself, and keeps none of it: a pipe nobody reads fills, and stops whoever writes it.</summary>
    private static async Task DrainAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        try
        {
            while (await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false) > 0)
            {
            }
        }
        catch (IOException)
        {
        }
    }

    // Read straight into the storage JsonDocument will use. A short tree needs only the initial
    // block. Grow only after another byte arrives, including at the exact limit, without ever
    // exposing the unused tail of the buffer or making a second copy of the complete tree.
    internal static async Task<ReadOnlyMemory<byte>> ReadWithinAsync(Stream stream, int most, CancellationToken cancellationToken)
    {
        var bytes = new byte[Math.Min(16 * 1024, most)];
        var length = 0;
        byte[]? extra = null;
        while (true)
        {
            if (length == bytes.Length)
            {
                extra ??= new byte[1];
                if (await stream.ReadAsync(extra, cancellationToken).ConfigureAwait(false) == 0)
                {
                    return bytes;
                }

                if (length == most)
                {
                    throw new DocsReadException(DocsReadFailure.TooLarge);
                }

                Array.Resize(ref bytes, Math.Min(most, length * 2));
                bytes[length++] = extra[0];

                continue;
            }

            var count = await stream.ReadAsync(bytes.AsMemory(length), cancellationToken).ConfigureAwait(false);
            if (count == 0)
            {
                return bytes.AsMemory(0, length);
            }

            length += count;
        }
    }

    /// <summary>The most a document's tree may be, as JSON: as much as all its updates may be together.</summary>
    internal const int MostTreeBytes = DocsFrame.MostTotalBytes;

    /// <summary>The updates as <see cref="Tree"/> takes them (<see cref="DocsFrame"/>, which the reader fills directly).</summary>
    public static byte[] Frame(IEnumerable<byte[]> updates)
    {
        var frame = new DocsFrame();
        foreach (var update in updates)
        {
            frame.Add(update);
        }

        return frame.Framed.ToArray();
    }

    private static byte[] Take(int answer, nint output, nuint outputLength)
    {
        try
        {
            if (answer != Ok)
            {
                throw new DocsReadException(answer switch
                {
                    NotAuthentic => DocsReadFailure.NotAuthentic,
                    Unreadable => DocsReadFailure.Unreadable,
                    TooLarge => DocsReadFailure.TooLarge,
                    BadInput => DocsReadFailure.BadInput,
                    _ => DocsReadFailure.Failed,
                });
            }

            var result = new byte[(int)outputLength];
            if (result.Length > 0)
            {
                Marshal.Copy(output, result, 0, result.Length);
            }

            return result;
        }
        finally
        {
            if (output != 0)
            {
                NativeFree(output, outputLength);
            }
        }
    }

    [LibraryImport(Library, EntryPoint = "dadrive_docs_open")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int NativeOpen(
        in byte key, nuint keyLength, in byte encrypted, nuint encryptedLength, in byte context, nuint contextLength, out nint output, out nuint outputLength);

    [LibraryImport(Library, EntryPoint = "dadrive_docs_seal")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int NativeSeal(
        in byte key, nuint keyLength, in byte plain, nuint plainLength, in byte context, nuint contextLength, in byte salt, in byte iv, out nint output, out nuint outputLength);

    [LibraryImport(Library, EntryPoint = "dadrive_docs_free")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial void NativeFree(nint pointer, nuint length);
}

/// <summary>Why the reader refused.</summary>
internal enum DocsReadFailure
{
    /// <summary>Something handed to it was out of range: a key of the wrong size, a malformed list.</summary>
    BadInput,

    /// <summary>An update does not open with the document's key and its own context: not made with them, or changed.</summary>
    NotAuthentic,

    /// <summary>An opened update is not one yrs can read.</summary>
    Unreadable,

    /// <summary>More than any real document: too large, or nested too deep.</summary>
    TooLarge,

    /// <summary>The library itself failed.</summary>
    Failed,
}

internal sealed class DocsReadException(DocsReadFailure failure) : Exception($"The document could not be read ({failure})")
{
    public DocsReadFailure Failure { get; } = failure;
}
