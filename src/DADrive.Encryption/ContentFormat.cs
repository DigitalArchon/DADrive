// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DADrive.Encryption;

/// <summary>
/// How a file's content is encrypted in an encrypted folder: Google Tink's streaming encryption, AES-GCM-HKDF, with
/// the parameters of its <c>AES256_GCM_HKDF_1MB</c> template, so that a phone app can read it with Tink itself.
/// </summary>
/// <remarks>
/// <para>
/// Each upload of a file starts with a 40-byte header: one byte giving the header's length, a random 32-byte salt and a
/// random 7-byte nonce prefix. The encrypted content is cut into segments of 1 MiB, the header being part of the first;
/// each segment is sealed with AES-256-GCM, its 16-byte tag at its end, under a key derived for this one upload:
/// HKDF-SHA-256 of the folder's content key, with the salt, and with the associated data as HKDF's "info". A segment's
/// 12-byte nonce is the prefix, the segment's number (4 bytes, big-endian) and one byte that is 1 for the last segment.
/// </para>
/// <para>
/// So no segment can be changed, moved, dropped or repeated, and the file cannot be cut short, without decryption
/// failing; and the plain size follows exactly from the encrypted one.
/// </para>
/// </remarks>
public static class ContentFormat
{
    /// <summary>The size of an encrypted segment: four fill one of Proton's 4 MiB blocks exactly.</summary>
    public const int SegmentSize = 1 << 20;

    public const int SaltSize = 32;
    public const int NoncePrefixSize = 7;
    public const int HeaderSize = 1 + SaltSize + NoncePrefixSize;
    public const int TagSize = 16;

    /// <summary>The plain bytes in a full segment.</summary>
    public const int PlainSegmentSize = SegmentSize - TagSize;

    /// <summary>The plain bytes in a full first segment, which also holds the header.</summary>
    public const int FirstPlainSegmentSize = PlainSegmentSize - HeaderSize;

    /// <summary>The smallest encrypted file: the header and one empty last segment, for an empty file.</summary>
    public const int SmallestEncryptedSize = HeaderSize + TagSize;

    /// <summary>How many segments a file can have: a segment's number is 32 bits in its nonce.</summary>
    public const long MostSegments = 1L << 32;

    /// <summary>The largest content that can be encrypted: 4 EiB less the room the header and the tags take.</summary>
    public const long LargestPlainSize = (MostSegments * PlainSegmentSize) - HeaderSize;

    /// <summary>The encrypted size of content of the given plain size.</summary>
    public static long EncryptedSize(long plainSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(plainSize);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(plainSize, LargestPlainSize);
        var withHeader = plainSize + HeaderSize;
        var segments = ((withHeader - 1) / PlainSegmentSize) + 1;

        return withHeader + (segments * TagSize);
    }

    /// <summary>
    /// The plain size of content of the given encrypted size; false for a size no content gives (shorter than the
    /// smallest, or ending inside a tag): such a file was not made by DA Drive.
    /// </summary>
    public static bool TryPlainSize(long encryptedSize, out long plainSize)
    {
        plainSize = 0;
        if (encryptedSize < SmallestEncryptedSize)
        {
            return false;
        }

        // A segment's number is 32 bits in its nonce: more segments than that cannot have been written.
        var segments = ((encryptedSize - 1) / SegmentSize) + 1;
        if (segments > MostSegments)
        {
            return false;
        }

        var lastSegment = encryptedSize - ((segments - 1) * SegmentSize);

        // A last segment after the first holds at least one byte of content: an empty one is never written.
        if (segments > 1 && lastSegment <= TagSize)
        {
            return false;
        }

        plainSize = encryptedSize - HeaderSize - (segments * TagSize);

        return true;
    }

    /// <summary>A new upload's header: its own salt and nonce prefix, never used for another.</summary>
    internal static byte[] NewHeader()
    {
        var header = new byte[HeaderSize];
        header[0] = HeaderSize;
        RandomNumberGenerator.Fill(header.AsSpan(1));

        return header;
    }
}

/// <summary>The content does not open with the folder's key: it was changed, cut short, or not made by DA Drive for this folder.</summary>
public sealed class ContentNotOpenedException(string message) : IOException(message);

/// <summary>Seals and opens the segments of one upload of one file (one header: one salt, one nonce prefix).</summary>
internal sealed class ContentSegments : IDisposable
{
    private const int NonceSize = 12;

    private readonly AesGcm _aes;
    private readonly byte[] _prefix;

    public ContentSegments(FolderKey key, ReadOnlySpan<byte> header)
    {
        if (header.Length != ContentFormat.HeaderSize || header[0] != ContentFormat.HeaderSize)
        {
            throw new ContentNotOpenedException("The content does not start as an encrypted file does");
        }

        var derived = HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            key.ContentKey,
            32,
            header.Slice(1, ContentFormat.SaltSize).ToArray(),
            key.ContentAssociated.ToArray());
        _aes = new AesGcm(derived, ContentFormat.TagSize);
        CryptographicOperations.ZeroMemory(derived);
        _prefix = header[(1 + ContentFormat.SaltSize)..].ToArray();
    }

    /// <summary>Seals one segment: the ciphertext, then its tag.</summary>
    /// <param name="output">As long as the plain content plus the tag.</param>
    public void Seal(long index, bool last, ReadOnlySpan<byte> plain, Span<byte> output)
    {
        Span<byte> nonce = stackalloc byte[NonceSize];
        Nonce(index, last, nonce);
        _aes.Encrypt(nonce, plain, output[..plain.Length], output.Slice(plain.Length, ContentFormat.TagSize));
    }

    /// <summary>Opens one segment; false if it is not what was sealed at this place in this file.</summary>
    /// <param name="plain">As long as the segment less its tag.</param>
    public bool TryOpen(long index, bool last, ReadOnlySpan<byte> segment, Span<byte> plain)
    {
        if (segment.Length < ContentFormat.TagSize || index > uint.MaxValue)
        {
            return false;
        }

        Span<byte> nonce = stackalloc byte[NonceSize];
        Nonce(index, last, nonce);
        try
        {
            _aes.Decrypt(nonce, segment[..^ContentFormat.TagSize], segment[^ContentFormat.TagSize..], plain);

            return true;
        }
        catch (AuthenticationTagMismatchException)
        {
            return false;
        }
    }

    public void Dispose() => _aes.Dispose();

    private void Nonce(long index, bool last, Span<byte> nonce)
    {
        // The number is 32 bits in the format: 4 EiB of content, which no file reaches.
        var number = checked((uint)index);
        _prefix.CopyTo(nonce);
        BinaryPrimitives.WriteUInt32BigEndian(nonce[ContentFormat.NoncePrefixSize..], number);
        nonce[NonceSize - 1] = last ? (byte)1 : (byte)0;
    }
}
