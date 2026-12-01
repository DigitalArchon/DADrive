// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using Proton.Cryptography.Pgp;

namespace DADrive.Core.Tests;

/// <summary>
/// OpenPGP encrypted data packets made by hand, as a server could make them: the legacy kind with no integrity check
/// (tag 9, "symmetrically encrypted data"), whose plaintext anyone holding the ciphertext can change bit by bit unseen,
/// and for comparison the kind with one (tag 18, version 1, with its SHA-1 check packet at the end). Both use OpenPGP's
/// CFB mode with AES (RFC 4880, sections 5.7, 5.13 and 13.9).
/// </summary>
internal static class LegacyPackets
{
    private const int BlockSize = 16;

    /// <summary>The data as a legacy packet without an integrity check, encrypted with <paramref name="sessionKey"/>.</summary>
    public static byte[] WithoutIntegrityCheck(PgpSessionKey sessionKey, byte[] data)
    {
        using var aes = Aes(sessionKey);
        var literal = LiteralData(data);

        // A block of random bytes and its last two again, then a resync: the rest starts afresh from the ciphertext.
        var prefix = Prefix();
        var head = Cfb(aes, prefix, new byte[BlockSize]);
        var body = Cfb(aes, literal, head[2..(BlockSize + 2)]);

        return Packet(9, [.. head, .. body]);
    }

    /// <summary>The same with the integrity check, as OpenPGP implementations have made it since 2007.</summary>
    public static byte[] WithIntegrityCheck(PgpSessionKey sessionKey, byte[] data)
    {
        using var aes = Aes(sessionKey);
        byte[] plain = [.. Prefix(), .. LiteralData(data), 0xD3, 0x14];
        byte[] checkedPlain = [.. plain, .. SHA1.HashData(plain)];

        return Packet(18, [1, .. Cfb(aes, checkedPlain, new byte[BlockSize])]);
    }

    /// <summary>A whole message: the session key encrypted to <paramref name="to"/>, then the packet.</summary>
    public static byte[] Message(PgpSessionKey sessionKey, PgpPrivateKey to, byte[] packet)
    {
        using var output = new MemoryStream();
        sessionKey.ToKeyPackets(new PgpKeyRing(to.ToPublic()), output, timeProviderOverride: TimeProvider.System);
        output.Write(packet);

        return output.ToArray();
    }

    private static System.Security.Cryptography.Aes Aes(PgpSessionKey sessionKey)
    {
        Assert.True(sessionKey.TryGetCipher(out var cipher));
        Assert.Equal(SymmetricCipher.Aes256, cipher);
        var aes = System.Security.Cryptography.Aes.Create();
        aes.Key = sessionKey.Export();

        return aes;
    }

    private static byte[] Prefix()
    {
        var random = RandomNumberGenerator.GetBytes(BlockSize);

        return [.. random, random[^2], random[^1]];
    }

    /// <summary>A literal data packet: binary, no file name, no date.</summary>
    private static byte[] LiteralData(byte[] data) => Packet(11, [(byte)'b', 0, 0, 0, 0, 0, .. data]);

    /// <summary>CFB with full-block feedback, cut to the length of the input.</summary>
    private static byte[] Cfb(System.Security.Cryptography.Aes aes, byte[] plain, byte[] iv)
    {
        var padded = new byte[(plain.Length + BlockSize - 1) / BlockSize * BlockSize];
        plain.CopyTo(padded, 0);

        return aes.EncryptCfb(padded, iv, PaddingMode.None, feedbackSizeInBits: 128)[..plain.Length];
    }

    /// <summary>A packet in the new format, with a five-byte length.</summary>
    private static byte[] Packet(int tag, byte[] body) =>
        [(byte)(0xC0 | tag), 0xFF, (byte)(body.Length >> 24), (byte)(body.Length >> 16), (byte)(body.Length >> 8), (byte)body.Length, .. body];
}
