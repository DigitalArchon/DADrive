// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using DADrive.Core.Backend.ProtonAccount;
using Proton.Cryptography.Pgp;

namespace DADrive.Core.Tests;

/// <summary>
/// The OpenPGP packets sharing makes and reads itself, checked against Proton's own crypto library: what a public link's
/// visitor runs to open the share must open what DA Drive made.
/// </summary>
public sealed class OpenPgpPacketsTests
{
    [Fact]
    public void A_session_key_encrypted_with_a_password_opens_a_message_with_that_password_alone()
    {
        using var sessionKey = PgpSessionKey.Generate();
        var data = PgpEncrypter.Encrypt("the share's passphrase"u8, sessionKey);
        var password = "a key password from bcrypt"u8.ToArray();

        var message = OpenPgpPackets.PasswordKeyPacket(sessionKey, password).Concat(data).ToArray();

        Assert.Equal("the share's passphrase", Encoding.UTF8.GetString(PgpDecrypter.Decrypt(message, new DecryptionSecrets(password))));
        Assert.ThrowsAny<Exception>(() => PgpDecrypter.Decrypt(message, new DecryptionSecrets("another password"u8)));
    }

    [Fact]
    public void The_key_packets_of_a_message_are_taken_whole_and_open_its_session_key()
    {
        using var key = PgpPrivateKey.Generate("Drive key", "no-reply@proton.me", KeyGenerationAlgorithm.Default);
        using var other = PgpPrivateKey.Generate("Drive key", "no-reply@proton.me", KeyGenerationAlgorithm.Default);
        using var sessionKey = PgpSessionKey.Generate();
        var armored = PgpEncrypter.Encrypt("passphrase"u8, new EncryptionSecrets(new PgpKeyRing(new List<PgpPublicKey> { key.ToPublic(), other.ToPublic() }), sessionKey), PgpEncoding.AsciiArmor);

        var message = OpenPgpPackets.Dearmor(Encoding.ASCII.GetString(armored));
        var packets = OpenPgpPackets.KeyPackets(message);

        using var opened = PgpDecrypter.DecryptSessionKey(packets, new PgpPrivateKeyRing(other));
        Assert.Equal(sessionKey.Export(), opened.Export());
        Assert.Equal("passphrase", Encoding.UTF8.GetString(PgpDecrypter.Decrypt(message, opened)));
        Assert.Throws<InvalidDataException>(() => OpenPgpPackets.KeyPackets([0x01, 0x02]));
    }

    [Fact]
    public void The_S2K_follows_RFC_4880_counting_salt_and_password_together()
    {
        // 65,536 octets of salt and password, hashed as one stream with SHA-256.
        var salt = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var password = "password"u8.ToArray();
        var unit = salt.Concat(password).ToArray();
        var stream = Enumerable.Range(0, 65536 / unit.Length + 1).SelectMany(_ => unit).Take(65536).ToArray();

        Assert.Equal(System.Security.Cryptography.SHA256.HashData(stream), OpenPgpPackets.S2K(password, salt, 0x60, 32));
    }
}
