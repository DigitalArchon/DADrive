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
    /// <remarks>
    /// Dated a day ago, as <see cref="FakeProton"/>'s own keys are. Dated now by this computer's clock, it would be used
    /// at the time DA Drive signs and checks at (the servers', as their latest answer gave it), which can be a little
    /// behind: over the turn of a second the key was then made in the future, and OpenPGP refuses it.
    /// </remarks>
    public static PgpPrivateKey NewKey(string email) =>
        PgpPrivateKey.Generate("server", email, KeyGenerationAlgorithm.Default, timeProviderOverride: new FakeProton.DayAgo());

    // The SDK supplies the name and the email as separate OpenPGP user ID fields.
    public static PgpPrivateKey NewDriveKey() =>
        PgpPrivateKey.Generate("Drive key", "no-reply@proton.me", KeyGenerationAlgorithm.Default, timeProviderOverride: new FakeProton.DayAgo());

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
    /// <param name="signedAt">When the signature says it was made; now if not given.</param>
    public static string EncryptToLocked(string armoredLockedKey, byte[] data, PgpPrivateKey? signer = null, DateTimeOffset? signedAt = null)
    {
        using var locked = PgpSecretKey.Import(Encoding.ASCII.GetBytes(armoredLockedKey), PgpEncoding.AsciiArmor);
        var publicPart = (PgpKey)typeof(PgpSecretKey).GetProperty("Base", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(locked)!;
        TimeProvider time = signedAt is { } at ? new FixedTime(at) : TimeProvider.System;

        return Encoding.ASCII.GetString(signer is { } key
            ? PgpEncrypter.EncryptAndSign(data, publicPart, new PgpPrivateKeyRing([key]), PgpEncoding.AsciiArmor, timeProviderOverride: time)
            : PgpEncrypter.Encrypt(data, publicPart, PgpEncoding.AsciiArmor, timeProviderOverride: time));
    }

    /// <summary>A clock stopped at one time, to sign as if then.</summary>
    private sealed class FixedTime(DateTimeOffset at) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => at;
    }

    public static string EncryptAndSign(PgpPublicKey to, byte[] data, PgpPrivateKey signer) =>
        Encoding.ASCII.GetString(PgpEncrypter.EncryptAndSign(data, to, new PgpPrivateKeyRing([signer]), PgpEncoding.AsciiArmor, timeProviderOverride: TimeProvider.System));

    /// <summary>
    /// A folder of the server's making, put into <paramref name="parentId"/> with a key the server holds, its passphrase
    /// and name signed by <paramref name="signer"/> under <paramref name="signatureEmail"/>.
    /// </summary>
    public static FakeDrive.Node PlantFolder(FakeDrive drive, string parentId, string name, PgpPrivateKey signer, string? signatureEmail, out PgpPrivateKey folderKey)
    {
        var parent = drive.Find(parentId)!;
        var passphrase = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        folderKey = NewDriveKey();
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
    /// A file of the server's making, whole: a key the server holds, <paramref name="content"/> in one block under a
    /// content key the server holds, signed with that file key as Proton's apps sign it, and its passphrase, name,
    /// manifest and attributes signed by <paramref name="signer"/> under <paramref name="signatureEmail"/>. With the
    /// user's own key as the signer, it is a file like any other.
    /// </summary>
    /// <param name="modificationTime">The file's time in its signed details, written as the uploading app wrote it; none if null.</param>
    public static FakeDrive.Node PlantFile(FakeDrive drive, string parentId, string name, byte[] content, PgpPrivateKey signer, string? signatureEmail, string? modificationTime = null) =>
        drive.Plant(MakeFile(drive, parentId, name, content, signer, signatureEmail, modificationTime));

    /// <summary>
    /// A file as <see cref="PlantFile"/> makes it, not yet put anywhere: readable in the folder <paramref name="parentId"/>
    /// (its name and key are locked to that folder's key), under an ID and version ID of the server's choosing.
    /// </summary>
    public static FakeDrive.Node MakeFile(
        FakeDrive drive,
        string parentId,
        string name,
        byte[] content,
        PgpPrivateKey signer,
        string? signatureEmail,
        string? modificationTime = null,
        string? id = null,
        string? revisionId = null)
    {
        var parent = drive.Find(parentId)!;
        var passphrase = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        using var fileKey = NewDriveKey();
        var file = new FakeDrive.Node
        {
            Id = id ?? drive.NewLinkId(),
            ParentId = parentId,
            Type = FakeDrive.LinkType.File,
            State = FakeDrive.LinkState.Active,
            Name = EncryptToLocked(parent.NodeKey, Encoding.UTF8.GetBytes(name), signer),
            Hash = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
            NodeKey = Locked(fileKey, passphrase),
            NodePassphrase = EncryptToLocked(parent.NodeKey, Encoding.ASCII.GetBytes(passphrase)),
            NodePassphraseSignature = SignDetached(signer, Encoding.ASCII.GetBytes(passphrase)),
            SignatureEmail = signatureEmail,
            NameSignatureEmail = signatureEmail,
            MediaType = "application/octet-stream",
        };
        using var contentKey = ReplaceContentKey(file, fileKey);

        var blobId = "planted-" + Guid.NewGuid().ToString("N");
        drive.ReplaceBlob(blobId, LegacyPackets.WithIntegrityCheck(contentKey, content));
        var revision = new FakeDrive.Revision
        {
            Id = revisionId ?? "planted-revision-" + Guid.NewGuid().ToString("N"),
            State = FakeDrive.RevisionState.Active,
            CreateTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            VerificationCode = RandomNumberGenerator.GetBytes(32),
            SignatureEmail = signatureEmail,
            XAttr = EncryptToLocked(
                file.NodeKey,
                Encoding.UTF8.GetBytes("{\"Common\":{\"Size\":" + content.Length + (modificationTime is null ? string.Empty : ",\"ModificationTime\":\"" + modificationTime + "\"") + "}}"),
                signer),
        };
        revision.Blocks[1] = new FakeDrive.Block { Index = 1, BlobId = blobId };
        revision.EncryptedSize = drive.Blob(blobId).Length;
        revision.ManifestSignature = SignDetached(signer, Manifest(drive, revision));
        file.Revisions.Add(revision);
        file.ActiveRevisionId = revision.Id;

        return file;
    }

    /// <summary>
    /// Replaces an existing folder's key with one of the server's (as if the folder had been made again on another
    /// device): its passphrase signed by <paramref name="signer"/>, its name left as it was.
    /// </summary>
    public static PgpPrivateKey ReplaceFolderKey(FakeDrive drive, FakeDrive.Node folder, PgpPrivateKey signer)
    {
        var parent = drive.Find(folder.ParentId!)!;
        var passphrase = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var folderKey = NewDriveKey();
        var hashKey = Encoding.ASCII.GetBytes(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));

        folder.NodeKey = Locked(folderKey, passphrase);
        folder.NodePassphrase = EncryptToLocked(parent.NodeKey, Encoding.ASCII.GetBytes(passphrase));
        folder.NodePassphraseSignature = SignDetached(signer, Encoding.ASCII.GetBytes(passphrase));
        folder.NodeHashKey = EncryptAndSign(folderKey.ToPublic(), hashKey, folderKey);

        return folderKey;
    }

    /// <summary>
    /// Replaces a file's content key with one of the server's, encrypted to the file's public key as a server can, and
    /// signed by <paramref name="signer"/>. A new version encrypted with it would be readable by the server.
    /// </summary>
    public static PgpSessionKey ReplaceContentKey(FakeDrive.Node file, PgpPrivateKey signer)
    {
        var contentKey = PgpSessionKey.Generate();
        using var locked = PgpSecretKey.Import(Encoding.ASCII.GetBytes(file.NodeKey), PgpEncoding.AsciiArmor);
        var publicPart = (PgpKey)typeof(PgpSecretKey).GetProperty("Base", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(locked)!;

        using var packets = new MemoryStream();
        contentKey.ToKeyPackets(new PgpKeyRing([publicPart]), packets, timeProviderOverride: TimeProvider.System);
        file.ContentKeyPacket = Convert.ToBase64String(packets.ToArray());
        file.ContentKeyPacketSignature = SignDetached(signer, contentKey.Export());

        return contentKey;
    }

    /// <summary>
    /// A share of the server's making: a key it holds, its passphrase encrypted to the user's address key (a public key,
    /// so any server has it) and signed by <paramref name="signer"/>, said to be made by <paramref name="creatorEmail"/>.
    /// </summary>
    public static FakeDrive.ShareRecord MakeShare(FakeDrive drive, string addressPublicKey, PgpPrivateKey signer, string creatorEmail, out PgpPrivateKey shareKey)
    {
        var passphrase = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        shareKey = NewDriveKey();
        var own = drive.Share!;

        return new FakeDrive.ShareRecord
        {
            Key = Locked(shareKey, passphrase),
            Passphrase = EncryptTo(PublicKey(addressPublicKey), Encoding.ASCII.GetBytes(passphrase)),
            PassphraseSignature = SignDetached(signer, Encoding.ASCII.GetBytes(passphrase)),
            AddressId = own.AddressId,
            AddressKeyId = own.AddressKeyId,
            CreatorEmail = creatorEmail,
        };
    }

    /// <summary>
    /// Makes an item anew under a key of the server's, as if it had been uploaded anonymously (through a link) into a
    /// folder whose key is <paramref name="parentKey"/>: its passphrase and name encrypted to that key and signed with it,
    /// and no emails. Such an item checks out against its folder's key, which here is the server's too.
    /// </summary>
    public static PgpPrivateKey ReKeyAnonymously(FakeDrive.Node node, PgpPrivateKey parentKey, string name)
    {
        var passphrase = Encoding.ASCII.GetBytes(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        var key = NewDriveKey();

        node.NodeKey = Locked(key, Encoding.ASCII.GetString(passphrase));
        node.NodePassphrase = EncryptTo(parentKey.ToPublic(), passphrase);
        node.NodePassphraseSignature = SignDetached(parentKey, passphrase);
        node.Name = EncryptAndSign(parentKey.ToPublic(), Encoding.UTF8.GetBytes(name), parentKey);
        node.SignatureEmail = null;
        node.NameSignatureEmail = null;
        if (node.Type == FakeDrive.LinkType.Folder)
        {
            node.NodeHashKey = EncryptAndSign(key.ToPublic(), Encoding.ASCII.GetBytes(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))), key);
        }

        return key;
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
