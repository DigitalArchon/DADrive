// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using Proton.Cryptography.Pgp;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// The little of OpenPGP's packet format (RFC 4880) that sharing needs and Proton's crypto library does not offer: a
/// message's key packets, and a session key encrypted with a password (a symmetric-key encrypted session key packet),
/// which is how a public link's password opens its share.
/// </summary>
internal static class OpenPgpPackets
{
    /// <summary>Iterated and salted S2K (RFC 4880, 3.7.1.3), SHA-256, and the count Proton's Go library uses (65,536 octets).</summary>
    private const byte S2KIteratedSalted = 3;

    private const byte HashSha256 = 8;

    private const byte CountCoded = 0x60;

    private const int PublicKeyEncryptedSessionKey = 1;

    private const int SymmetricKeyEncryptedSessionKey = 3;

    /// <summary>The binary form of an armoured message or signature.</summary>
    public static byte[] Dearmor(string armored) => PgpArmorDecoder.Decode(Encoding.ASCII.GetBytes(armored)).ToArray();

    /// <summary>The public-key encrypted session key packets at the start of a binary message, as they are.</summary>
    /// <exception cref="InvalidDataException">The message is not one.</exception>
    public static byte[] KeyPackets(ReadOnlySpan<byte> message)
    {
        using var output = new MemoryStream();
        var position = 0;
        while (position < message.Length)
        {
            var (tag, headerLength, bodyLength) = Header(message[position..]);
            var whole = headerLength + bodyLength;
            if (tag is not (PublicKeyEncryptedSessionKey or SymmetricKeyEncryptedSessionKey))
            {
                break;
            }

            if (tag == PublicKeyEncryptedSessionKey)
            {
                output.Write(message.Slice(position, whole));
            }

            position += whole;
        }

        return output.Length > 0 ? output.ToArray() : throw new InvalidDataException("The message has no key packets");
    }

    /// <summary>How long the key packets at the start of a binary message are, together: what is after them is what they open.</summary>
    public static int KeyPacketsLength(ReadOnlySpan<byte> message)
    {
        var position = 0;
        while (position < message.Length)
        {
            var (tag, headerLength, bodyLength) = Header(message[position..]);
            if (tag is not (PublicKeyEncryptedSessionKey or SymmetricKeyEncryptedSessionKey))
            {
                break;
            }

            position += headerLength + bodyLength;
        }

        return position;
    }

    /// <summary>
    /// A version 4 symmetric-key encrypted session key packet (RFC 4880, 5.3): <paramref name="sessionKey"/>, encrypted
    /// with AES-256 under a key derived from <paramref name="password"/> by an iterated and salted S2K.
    /// </summary>
    public static byte[] PasswordKeyPacket(PgpSessionKey sessionKey, ReadOnlySpan<byte> password)
    {
        if (!sessionKey.TryGetCipher(out var cipher) || cipher is not (SymmetricCipher.Aes128 or SymmetricCipher.Aes192 or SymmetricCipher.Aes256))
        {
            throw new InvalidDataException("A session key of an unknown cipher");
        }

        var salt = RandomNumberGenerator.GetBytes(8);
        var key = S2K(password, salt, CountCoded, 32);
        var token = sessionKey.Export();
        var plain = new byte[1 + token.Length];
        plain[0] = (byte)cipher.Value;
        token.CopyTo(plain, 1);
        var encrypted = CfbEncrypt(key, plain);

        var body = new List<byte> { 4, (byte)SymmetricCipher.Aes256, S2KIteratedSalted, HashSha256 };
        body.AddRange(salt);
        body.Add(CountCoded);
        body.AddRange(encrypted);

        // A new-format packet header, with a one-octet length (the body is far below 192 octets).
        return [(byte)(0xC0 | SymmetricKeyEncryptedSessionKey), (byte)body.Count, .. body];
    }

    /// <summary>The key an iterated and salted S2K with SHA-256 gives (RFC 4880, 3.7.1.3), for keys up to 32 octets.</summary>
    internal static byte[] S2K(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, byte coded, int keyLength)
    {
        var count = (16L + (coded & 15)) << ((coded >> 4) + 6);
        var unit = new byte[salt.Length + password.Length];
        salt.CopyTo(unit);
        password.CopyTo(unit.AsSpan(salt.Length));
        count = Math.Max(count, unit.Length);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var done = 0L; done < count;)
        {
            var take = (int)Math.Min(unit.Length, count - done);
            hash.AppendData(unit, 0, take);
            done += take;
        }

        return hash.GetHashAndReset()[..keyLength];
    }

    /// <summary>OpenPGP's CFB mode for this packet: AES, an IV of zeros, no resynchronisation, any length.</summary>
    private static byte[] CfbEncrypt(byte[] key, byte[] plain)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        var output = new byte[plain.Length];
        var feedback = new byte[16];
        for (var offset = 0; offset < plain.Length; offset += 16)
        {
            var stream = aes.EncryptEcb(feedback, PaddingMode.None);
            var length = Math.Min(16, plain.Length - offset);
            for (var i = 0; i < length; i++)
            {
                output[offset + i] = (byte)(plain[offset + i] ^ stream[i]);
            }

            if (length == 16)
            {
                Array.Copy(output, offset, feedback, 0, 16);
            }
        }

        return output;
    }

    private const int PublicKeyPacket = 6;

    /// <summary>
    /// The fingerprint of a public key's primary key, lowercase hex (RFC 4880, 12.2, for a version 4 key; RFC 9580,
    /// 5.5.4, for version 6): what the key is, whatever user IDs and signatures come with it.
    /// </summary>
    /// <exception cref="InvalidDataException">What was given is not a public key.</exception>
    public static string Fingerprint(PgpPublicKey key)
    {
        var bytes = key.ToBytes(PgpEncoding.None).ToArray();
        var (tag, headerLength, bodyLength) = Header(bytes);
        if (tag != PublicKeyPacket || bodyLength < 1 || headerLength + bodyLength > bytes.Length)
        {
            throw new InvalidDataException("Not a public key");
        }

        var body = bytes.AsSpan(headerLength, bodyLength);
        if (body[0] == 4)
        {
#pragma warning disable CA5350 // A version 4 key's fingerprint is SHA-1 by definition.
            return Convert.ToHexStringLower(SHA1.HashData([0x99, (byte)(bodyLength >> 8), (byte)bodyLength, .. body]));
#pragma warning restore CA5350
        }

        return body[0] == 6
            ? Convert.ToHexStringLower(SHA256.HashData([0x9B, (byte)(bodyLength >> 24), (byte)(bodyLength >> 16), (byte)(bodyLength >> 8), (byte)bodyLength, .. body]))
            : "x" + Convert.ToHexStringLower(SHA256.HashData(body));
    }

    private const int PublicSubkeyPacket = 14;

    /// <summary>
    /// The key IDs of a public key's primary key and of each of its subkeys: the last 8 bytes of a version 4 key's
    /// fingerprint (RFC 4880, 12.2), the first 8 of a version 6 one's (RFC 9580, 5.5.4). A key packet is encrypted to
    /// a subkey, so it names a subkey's ID, not the primary key's.
    /// </summary>
    /// <exception cref="InvalidDataException">What was given is not a public key.</exception>
    public static IReadOnlySet<ulong> KeyIds(PgpPublicKey key)
    {
        var bytes = key.ToBytes(PgpEncoding.None).ToArray();
        var ids = new HashSet<ulong>();
        var position = 0;
        while (position < bytes.Length)
        {
            var (tag, headerLength, bodyLength) = Header(bytes.AsSpan(position));
            if (headerLength == 0)
            {
                throw new InvalidDataException("Not a public key");
            }

            var body = bytes.AsSpan(position + headerLength, bodyLength);
            if (tag is PublicKeyPacket or PublicSubkeyPacket && body.Length > 0)
            {
                if (body[0] == 4)
                {
#pragma warning disable CA5350 // A version 4 key's fingerprint is SHA-1 by definition.
                    ids.Add(System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(SHA1.HashData([0x99, (byte)(bodyLength >> 8), (byte)bodyLength, .. body]).AsSpan(12)));
#pragma warning restore CA5350
                }
                else if (body[0] == 6)
                {
                    ids.Add(System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData([0x9B, (byte)(bodyLength >> 24), (byte)(bodyLength >> 16), (byte)(bodyLength >> 8), (byte)bodyLength, .. body])));
                }
            }

            position += headerLength + bodyLength;
        }

        return ids.Count > 0 ? ids : throw new InvalidDataException("Not a public key");
    }

    /// <summary>
    /// The key ID each public-key encrypted session key packet is encrypted to: a version 3 packet names it (RFC 4880,
    /// 5.1), a version 6 one names the key's fingerprint (RFC 9580, 5.1). A packet that names no key (an anonymous
    /// recipient: a key ID of zero, or no fingerprint) gives 0.
    /// </summary>
    /// <exception cref="InvalidDataException">What was given is not key packets alone, or one is of a version not known.</exception>
    public static IReadOnlyList<ulong> RecipientKeyIds(ReadOnlySpan<byte> keyPackets)
    {
        var ids = new List<ulong>();
        var position = 0;
        while (position < keyPackets.Length)
        {
            var (tag, headerLength, bodyLength) = Header(keyPackets[position..]);
            if (tag != PublicKeyEncryptedSessionKey || headerLength == 0 || bodyLength < 2)
            {
                throw new InvalidDataException("Not key packets alone");
            }

            var body = keyPackets.Slice(position + headerLength, bodyLength);
            ids.Add(body[0] switch
            {
                3 when body.Length >= 9 => System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(body[1..9]),
                6 when body[1] == 0 => 0,
                6 when body[1] is 21 && body.Length >= 23 && body[2] == 4 => System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(body[15..23]),
                6 when body[1] is 33 && body.Length >= 35 && body[2] == 6 => System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(body[3..11]),
                _ => throw new InvalidDataException("A key packet of a version not known"),
            });
            position += headerLength + bodyLength;
        }

        return ids.Count > 0 ? ids : throw new InvalidDataException("No key packets");
    }

    /// <summary>A packet's tag, the length of its header and of its body (RFC 4880, 4.2). Partial lengths are not taken.</summary>
    private static (int Tag, int HeaderLength, int BodyLength) Header(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 2 || (packet[0] & 0x80) == 0)
        {
            throw new InvalidDataException("Not an OpenPGP packet");
        }

        if ((packet[0] & 0x40) != 0)
        {
            var tag = packet[0] & 0x3F;
            var first = packet[1];
            if (first < 192)
            {
                return Checked(tag, 2, first, packet.Length);
            }

            if (first < 224 && packet.Length >= 3)
            {
                return Checked(tag, 3, ((first - 192) << 8) + packet[2] + 192, packet.Length);
            }

            if (first == 255 && packet.Length >= 6)
            {
                var length = (packet[2] << 24) | (packet[3] << 16) | (packet[4] << 8) | packet[5];

                return Checked(tag, 6, length, packet.Length);
            }

            // A partial length: only data packets have one, and they come after the key packets.
            return (tag, 0, int.MaxValue / 2);
        }

        var oldTag = (packet[0] >> 2) & 0x0F;
        return (packet[0] & 3) switch
        {
            0 => Checked(oldTag, 2, packet[1], packet.Length),
            1 when packet.Length >= 3 => Checked(oldTag, 3, (packet[1] << 8) | packet[2], packet.Length),
            2 when packet.Length >= 5 => Checked(oldTag, 5, (packet[1] << 24) | (packet[2] << 16) | (packet[3] << 8) | packet[4], packet.Length),
            _ => (oldTag, 0, int.MaxValue / 2),
        };
    }

    private static (int Tag, int HeaderLength, int BodyLength) Checked(int tag, int header, int body, int available) =>
        body >= 0 && header + (long)body <= available ? (tag, header, body) : throw new InvalidDataException("An OpenPGP packet cut short");
}
