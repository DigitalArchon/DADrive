// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using Proton.Cryptography.Pgp;

namespace DADrive.Core.Tests;

/// <summary>
/// What a server can do with OpenPGP: make keys of its own, encrypt to anyone's public key, and sign with its own
/// keys. It never holds the user's private keys or passphrases.
/// </summary>
internal static class ServerCrypto
{
    /// <summary>A key the server makes, under whatever email it likes.</summary>
    public static PgpPrivateKey NewKey(string email) =>
        PgpPrivateKey.Generate("server", email, KeyGenerationAlgorithm.Default, timeProviderOverride: TimeProvider.System);

    public static PgpPublicKey PublicKey(string armored) => PgpPublicKey.Import(Encoding.ASCII.GetBytes(armored), PgpEncoding.AsciiArmor);

    public static string ArmoredPublicKey(PgpPrivateKey key) => Encoding.ASCII.GetString(key.ToPublic().ToBytes(PgpEncoding.AsciiArmor));

    /// <summary>The key locked with a passphrase, armored, as Proton stores private keys.</summary>
    public static string Locked(PgpPrivateKey key, string passphrase)
    {
        using var locked = key.Lock(Encoding.UTF8.GetBytes(passphrase));

        return Encoding.ASCII.GetString(locked.ToBytes(PgpEncoding.AsciiArmor));
    }

    public static string EncryptTo(PgpPublicKey key, byte[] data) =>
        Encoding.ASCII.GetString(PgpEncrypter.Encrypt(data, key, PgpEncoding.AsciiArmor, timeProviderOverride: TimeProvider.System));

    public static string SignDetached(PgpPrivateKey key, byte[] data) =>
        Encoding.ASCII.GetString(key.Sign(data, PgpEncoding.AsciiArmor, SigningOutputType.SignatureOnly, timeProviderOverride: TimeProvider.System));

    public static byte[] Decrypt(PgpPrivateKey key, string armoredMessage) =>
        [.. PgpDecrypter.Decrypt(Encoding.ASCII.GetBytes(armoredMessage), new DecryptionSecrets(new PgpPrivateKeyRing([key])), PgpEncoding.AsciiArmor, TimeProvider.System)];

    /// <summary>
    /// A version's manifest as the SDK signs it: the SHA-256 of each thumbnail (by type), then of each block (by
    /// index), over the encrypted bytes the server holds.
    /// </summary>
    public static byte[] Manifest(FakeDrive drive, FakeDrive.Revision revision) =>
    [
        .. revision.Thumbnails.Values.OrderBy(t => t.Type).SelectMany(t => SHA256.HashData(drive.Blob(t.BlobId!))),
        .. revision.Blocks.Values.OrderBy(b => b.Index).SelectMany(b => SHA256.HashData(drive.Blob(b.BlobId))),
    ];
}
