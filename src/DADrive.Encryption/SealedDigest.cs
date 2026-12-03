// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers;
using System.Security.Cryptography;

namespace DADrive.Encryption;

/// <summary>
/// Tells, without downloading it, whether a file on this computer has the content of a file in an encrypted folder on
/// the Drive. The Drive holds a signed SHA-1 of what was uploaded, which is the encrypted content; that content begins
/// with the upload's own salt and nonce prefix (<see cref="ContentFormat.HeaderSize"/> bytes). Encrypted again under
/// that same header, the same plain content gives the same bytes, and so the same SHA-1; any other content does not.
/// </summary>
/// <remarks>
/// Sealing under a header that another upload used is the one thing an upload must never do: two different contents
/// under one key and nonce break AES-GCM for the file, for whoever holds both results. Here the result is hashed as
/// it is made and thrown away: nothing of it is stored, sent or handed out, only its SHA-1.
/// </remarks>
public static class SealedDigest
{
    /// <summary>The SHA-1 the content would have on the Drive, had it been encrypted in the upload this header is of.</summary>
    /// <param name="plain">The content, read from where it stands.</param>
    /// <param name="plainLength">How long the content is said to be.</param>
    /// <param name="header">The first <see cref="ContentFormat.HeaderSize"/> bytes of the encrypted file on the Drive.</param>
    /// <exception cref="ContentNotOpenedException">The header is not one an encrypted file starts with.</exception>
    /// <exception cref="IOException">The content is not as long as it was said to be, or could not be read.</exception>
    public static async Task<byte[]> Sha1Async(Stream plain, FolderKey key, long plainLength, ReadOnlyMemory<byte> header, CancellationToken cancellationToken)
    {
        // SHA-1 because that is the checksum Proton's Drive keeps; the comparison rests on it as every download does.
#pragma warning disable CA5350
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
#pragma warning restore CA5350
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 17);
        try
        {
            await using var sealedContent = new EncryptingReadStream(plain, key, plainLength, leaveOpen: true, header.ToArray());
            int read;
            while ((read = await sealedContent.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                sha1.AppendData(buffer, 0, read);
            }

            return sha1.GetHashAndReset();
        }
        finally
        {
            // What was sealed is not left lying in a buffer another part of the program will be handed.
            CryptographicOperations.ZeroMemory(buffer);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
