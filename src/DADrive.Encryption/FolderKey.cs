// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;

namespace DADrive.Encryption;

/// <summary>
/// The key of one encrypted folder: 32 random bytes, made when the folder is, and never changed. With the folder's
/// ID (16 random bytes, also made then) it gives the two keys the folder is encrypted with: one for content, one for
/// names. It is kept on the Drive only inside the folder's header (<see cref="FolderHeader"/>), locked under the user's
/// DA Drive code.
/// </summary>
public sealed class FolderKey
{
    public const int SecretSize = 32;
    public const int IdSize = 16;

    private readonly byte[] _secret;
    private readonly byte[] _id;
    private readonly byte[] _contentAssociated;
    private readonly byte[] _nameAssociated;

    private FolderKey(byte[] secret, byte[] id)
    {
        _secret = secret;
        _id = id;
        ContentKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, id, Encoding.ASCII.GetBytes("content v1"));
        NamesKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 64, id, Encoding.ASCII.GetBytes("names v1"));
        _contentAssociated = [.. Encoding.ASCII.GetBytes("DA Drive content v1"), .. id];
        _nameAssociated = [.. Encoding.ASCII.GetBytes("DA Drive name v1"), .. id];
    }

    /// <summary>The folder key itself, as kept in the vault and in the header.</summary>
    public ReadOnlySpan<byte> Secret => _secret;

    /// <summary>The folder's ID: not secret (it is in the header in the clear), but bound into everything encrypted for the folder.</summary>
    public ReadOnlySpan<byte> Id => _id;

    /// <summary>The key of Tink's streaming encryption (AES-256-GCM in segments) for this folder's content.</summary>
    internal byte[] ContentKey { get; }

    /// <summary>The AES-SIV key (64 bytes) for this folder's names.</summary>
    internal byte[] NamesKey { get; }

    /// <summary>What every file's content is bound to: content of one encrypted folder does not open as another's.</summary>
    internal ReadOnlySpan<byte> ContentAssociated => _contentAssociated;

    internal ReadOnlySpan<byte> NameAssociated => _nameAssociated;

    /// <summary>A new folder's key and ID.</summary>
    public static FolderKey New() => new(RandomNumberGenerator.GetBytes(SecretSize), RandomNumberGenerator.GetBytes(IdSize));

    public static FolderKey From(ReadOnlySpan<byte> secret, ReadOnlySpan<byte> id) =>
        secret.Length == SecretSize && id.Length == IdSize
            ? new FolderKey(secret.ToArray(), id.ToArray())
            : throw new ArgumentException("A folder key is 32 bytes and a folder ID 16");

    /// <summary>Whether this is the same folder's key (the same secret and ID).</summary>
    public bool Matches(FolderKey other) =>
        CryptographicOperations.FixedTimeEquals(_secret, other._secret) && _id.AsSpan().SequenceEqual(other._id);
}
