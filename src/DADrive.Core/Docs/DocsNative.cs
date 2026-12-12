// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using System.Text;

namespace DADrive.Core.Docs;

/// <summary>
/// DA Drive's reader of Proton Docs, the small Rust library in <c>src/dadrive-docs</c>: it opens a document's encrypted
/// updates (HKDF-SHA256, then AES-256-GCM with the 16-byte IV Proton's Docs use, which .NET's own AES-GCM does not
/// take) and merges them with yrs, the Rust implementation of Yjs, into the document's tree. It is loaded from DA
/// Drive's own folder only, and reaches neither the network nor the disk.
/// </summary>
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

    /// <summary>
    /// The document the updates make, as the JSON tree the library writes (see src/dadrive-docs/src/lib.rs, <c>tree</c>).
    /// </summary>
    /// <param name="framed">The updates, each a 4-byte big-endian length and then its bytes.</param>
    /// <exception cref="DocsReadException">
    /// Also when the tree itself is more than <see cref="MostTreeBytes"/>: what comes back has a limit as what goes in
    /// has, and is refused before it is copied and read.
    /// </exception>
    public static byte[] Tree(ReadOnlySpan<byte> framed)
    {
        var answer = NativeTree(in MemoryMarshal.GetReference(framed), (nuint)framed.Length, out var output, out var outputLength);

        return Take(answer, output, outputLength, MostTreeBytes);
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

    private static byte[] Take(int answer, nint output, nuint outputLength, int most = int.MaxValue)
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

            if (outputLength > (nuint)most)
            {
                throw new DocsReadException(DocsReadFailure.TooLarge);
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

    [LibraryImport(Library, EntryPoint = "dadrive_docs_tree")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory)]
    private static partial int NativeTree(in byte updates, nuint length, out nint output, out nuint outputLength);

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
