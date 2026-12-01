// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DADrive.Encryption;

/// <summary>
/// AES-SIV (RFC 5297): deterministic authenticated encryption, used for names. The same input under the same key
/// always gives the same output, and any change to the output is noticed. .NET has no AES-SIV; this builds it from
/// AES as the RFC does (AES-CMAC for the synthetic IV, AES-CTR for the content).
/// </summary>
/// <remarks>
/// The output is the 16-byte synthetic IV followed by the ciphertext: what RFC 5297 defines, and what Google's Tink
/// writes for an AES-SIV key with "raw" output. Tink takes 64-byte keys only (AES-256 twice); the RFC's own test
/// vectors use 32-byte keys, so both sizes (and 48) are taken here.
/// </remarks>
public sealed class AesSiv : IDisposable
{
    public const int IvSize = 16;

    private const int Block = 16;

    private readonly Aes _mac;
    private readonly Aes _ctr;
    private readonly byte[] _k1 = new byte[Block];
    private readonly byte[] _k2 = new byte[Block];

    /// <param name="key">Two AES keys of the same size, one after the other: 32, 48 or 64 bytes in all.</param>
    public AesSiv(ReadOnlySpan<byte> key)
    {
        if (key.Length is not (32 or 48 or 64))
        {
            throw new ArgumentException("An AES-SIV key is 32, 48 or 64 bytes", nameof(key));
        }

        var half = key.Length / 2;
        _mac = Aes.Create();
        _mac.Key = key[..half].ToArray();
        _ctr = Aes.Create();
        _ctr.Key = key[half..].ToArray();

        // The two subkeys of CMAC (RFC 4493): the encryption of zero, doubled once and twice.
        Span<byte> l = stackalloc byte[Block];
        l.Clear();
        _mac.EncryptEcb(l, l, PaddingMode.None);
        Double(l, _k1);
        Double(_k1, _k2);
        CryptographicOperations.ZeroMemory(l);
    }

    /// <summary>Encrypts: the synthetic IV, then the ciphertext (as long as the plaintext).</summary>
    /// <param name="associated">Bound into the IV and not kept in the output; the same must be given to decrypt.</param>
    public byte[] Encrypt(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associated) => Encrypt(plaintext, [associated.ToArray()]);

    /// <summary>Decrypts and checks; false if the input is not what <see cref="Encrypt(ReadOnlySpan{byte}, ReadOnlySpan{byte})"/> gave for this key and associated data.</summary>
    public bool TryDecrypt(ReadOnlySpan<byte> input, ReadOnlySpan<byte> associated, out byte[] plaintext) =>
        TryDecrypt(input, [associated.ToArray()], out plaintext);

    /// <summary>With any number of strings of associated data, each bound in its place (RFC 5297 allows up to 126).</summary>
    internal byte[] Encrypt(ReadOnlySpan<byte> plaintext, byte[][] associated)
    {
        var output = new byte[IvSize + plaintext.Length];
        S2V(associated, plaintext, output.AsSpan(0, IvSize));
        Ctr(output.AsSpan(0, IvSize), plaintext, output.AsSpan(IvSize));

        return output;
    }

    internal bool TryDecrypt(ReadOnlySpan<byte> input, byte[][] associated, out byte[] plaintext)
    {
        plaintext = [];
        if (input.Length < IvSize)
        {
            return false;
        }

        var decrypted = new byte[input.Length - IvSize];
        Ctr(input[..IvSize], input[IvSize..], decrypted);
        Span<byte> expected = stackalloc byte[IvSize];
        S2V(associated, decrypted, expected);
        if (!CryptographicOperations.FixedTimeEquals(expected, input[..IvSize]))
        {
            CryptographicOperations.ZeroMemory(decrypted);

            return false;
        }

        plaintext = decrypted;

        return true;
    }

    public void Dispose()
    {
        _mac.Dispose();
        _ctr.Dispose();
        CryptographicOperations.ZeroMemory(_k1);
        CryptographicOperations.ZeroMemory(_k2);
    }

    /// <summary>RFC 5297, section 2.4.</summary>
    private void S2V(byte[][] associated, ReadOnlySpan<byte> plaintext, Span<byte> iv)
    {
        Span<byte> d = stackalloc byte[Block];
        Span<byte> mac = stackalloc byte[Block];
        Span<byte> zero = stackalloc byte[Block];
        zero.Clear();
        Cmac(zero, d);

        foreach (var one in associated)
        {
            Double(d, d);
            Cmac(one, mac);
            Xor(d, mac);
        }

        if (plaintext.Length >= Block)
        {
            // The last block of the plaintext is combined with D ("xorend"), and the whole is authenticated.
            var buffer = new byte[plaintext.Length];
            plaintext.CopyTo(buffer);
            Xor(buffer.AsSpan(buffer.Length - Block), d);
            Cmac(buffer, iv);
            CryptographicOperations.ZeroMemory(buffer);
        }
        else
        {
            Span<byte> padded = stackalloc byte[Block];
            padded.Clear();
            plaintext.CopyTo(padded);
            padded[plaintext.Length] = 0x80;
            Double(d, d);
            Xor(padded, d);
            Cmac(padded, iv);
            CryptographicOperations.ZeroMemory(padded);
        }

        CryptographicOperations.ZeroMemory(d);
    }

    /// <summary>AES-CMAC (RFC 4493).</summary>
    private void Cmac(ReadOnlySpan<byte> message, Span<byte> mac)
    {
        Span<byte> x = stackalloc byte[Block];
        x.Clear();
        var whole = message.Length > 0 && message.Length % Block == 0;
        var before = whole ? message.Length - Block : message.Length - (message.Length % Block);
        for (var offset = 0; offset < before; offset += Block)
        {
            Xor(x, message.Slice(offset, Block));
            _mac.EncryptEcb(x, x, PaddingMode.None);
        }

        Span<byte> last = stackalloc byte[Block];
        last.Clear();
        var rest = message[before..];
        rest.CopyTo(last);
        if (whole)
        {
            Xor(last, _k1);
        }
        else
        {
            last[rest.Length] = 0x80;
            Xor(last, _k2);
        }

        Xor(x, last);
        _mac.EncryptEcb(x, mac, PaddingMode.None);
        CryptographicOperations.ZeroMemory(last);
    }

    /// <summary>AES in counter mode, counting from the IV with two of its bits cleared (RFC 5297, section 2.5).</summary>
    private void Ctr(ReadOnlySpan<byte> iv, ReadOnlySpan<byte> input, Span<byte> output)
    {
        if (input.Length == 0)
        {
            return;
        }

        Span<byte> counter = stackalloc byte[Block];
        iv.CopyTo(counter);
        counter[8] &= 0x7f;
        counter[12] &= 0x7f;
        var blocks = (input.Length + Block - 1) / Block;
        var stream = new byte[blocks * Block];
        var high = BinaryPrimitives.ReadUInt64BigEndian(counter);
        var low = BinaryPrimitives.ReadUInt64BigEndian(counter[8..]);
        for (var i = 0; i < blocks; i++)
        {
            BinaryPrimitives.WriteUInt64BigEndian(stream.AsSpan(i * Block), high);
            BinaryPrimitives.WriteUInt64BigEndian(stream.AsSpan((i * Block) + 8), low);
            if (++low == 0)
            {
                high++;
            }
        }

        _ctr.EncryptEcb(stream, stream, PaddingMode.None);
        for (var i = 0; i < input.Length; i++)
        {
            output[i] = (byte)(input[i] ^ stream[i]);
        }

        CryptographicOperations.ZeroMemory(stream);
    }

    /// <summary>Doubling in GF(2^128): a shift left by one bit, with the field's constant folded in when a bit falls off.</summary>
    private static void Double(ReadOnlySpan<byte> input, Span<byte> output)
    {
        var carry = input[0] >> 7;
        for (var i = 0; i < Block - 1; i++)
        {
            output[i] = (byte)((input[i] << 1) | (input[i + 1] >> 7));
        }

        output[Block - 1] = (byte)((input[Block - 1] << 1) ^ (carry * 0x87));
    }

    private static void Xor(Span<byte> target, ReadOnlySpan<byte> other)
    {
        for (var i = 0; i < other.Length; i++)
        {
            target[i] ^= other[i];
        }
    }
}
