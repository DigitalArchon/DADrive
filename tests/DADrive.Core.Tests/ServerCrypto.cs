// SPDX-License-Identifier: GPL-3.0-or-later

using System.Reflection;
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

    /// <summary>
    /// Encrypts to the public half of a locked private key, as a server can: the public parts of an OpenPGP secret
    /// key are stored in the clear. Proton's C# wrapper keeps the handle for them internal, so it is taken by
    /// reflection here.
    /// </summary>
    public static string EncryptToLocked(string armoredLockedKey, byte[] data, PgpPrivateKey? signer = null)
    {
        using var locked = PgpSecretKey.Import(Encoding.ASCII.GetBytes(armoredLockedKey), PgpEncoding.AsciiArmor);
        var publicPart = (PgpKey)typeof(PgpSecretKey).GetProperty("Base", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(locked)!;

        return Encoding.ASCII.GetString(signer is { } key
            ? PgpEncrypter.EncryptAndSign(data, publicPart, new PgpPrivateKeyRing([key]), PgpEncoding.AsciiArmor, timeProviderOverride: TimeProvider.System)
            : PgpEncrypter.Encrypt(data, publicPart, PgpEncoding.AsciiArmor, timeProviderOverride: TimeProvider.System));
    }

    public static string EncryptAndSign(PgpPublicKey to, byte[] data, PgpPrivateKey signer) =>
        Encoding.ASCII.GetString(PgpEncrypter.EncryptAndSign(data, to, new PgpPrivateKeyRing([signer]), PgpEncoding.AsciiArmor, timeProviderOverride: TimeProvider.System));

    /// <summary>
    /// A folder of the server's making, put into <paramref name="parentId"/> with a key the server holds, its passphrase
    /// and name signed by <paramref name="signer"/> under <paramref name="signatureEmail"/>.
    /// </summary>
    public static FakeDrive.Node PlantFolder(FakeDrive drive, string parentId, string name, PgpPrivateKey signer, string signatureEmail, out PgpPrivateKey folderKey)
    {
        var parent = drive.Find(parentId)!;
        var passphrase = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        folderKey = NewKey("Drive key <no-reply@proton.me>");
        var hashKey = Encoding.ASCII.GetBytes(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));

        return drive.Plant(new FakeDrive.Node
        {
            Id = drive.NewLinkId(),
            ParentId = parentId,
            Type = FakeDrive.LinkType.Folder,
            State = FakeDrive.LinkState.Active,
            Name = EncryptToLocked(parent.NodeKey, Encoding.UTF8.GetBytes(name), signer),
            Hash = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
            NodeKey = Locked(folderKey, passphrase),
            NodePassphrase = EncryptToLocked(parent.NodeKey, Encoding.ASCII.GetBytes(passphrase)),
            NodePassphraseSignature = SignDetached(signer, Encoding.ASCII.GetBytes(passphrase)),
            SignatureEmail = signatureEmail,
            NameSignatureEmail = signatureEmail,
            NodeHashKey = EncryptAndSign(folderKey.ToPublic(), hashKey, folderKey),
        });
    }

    /// <summary>
    /// Replaces an existing folder's key with one of the server's (as if the folder had been made again on another
    /// device): its passphrase signed by <paramref name="signer"/>, its name left as it was.
    /// </summary>
    public static PgpPrivateKey ReplaceFolderKey(FakeDrive drive, FakeDrive.Node folder, PgpPrivateKey signer)
    {
        var parent = drive.Find(folder.ParentId!)!;
        var passphrase = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var folderKey = NewKey("Drive key <no-reply@proton.me>");
        var hashKey = Encoding.ASCII.GetBytes(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));

        folder.NodeKey = Locked(folderKey, passphrase);
        folder.NodePassphrase = EncryptToLocked(parent.NodeKey, Encoding.ASCII.GetBytes(passphrase));
        folder.NodePassphraseSignature = SignDetached(signer, Encoding.ASCII.GetBytes(passphrase));
        folder.NodeHashKey = EncryptAndSign(folderKey.ToPublic(), hashKey, folderKey);

        return folderKey;
    }

    /// <summary>Whether the server can open a message with a key it holds.</summary>
    public static bool CanDecrypt(PgpPrivateKey key, string armoredMessage)
    {
        try
        {
            Decrypt(key, armoredMessage);

            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or PgpException)
        {
            return false;
        }
    }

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
