// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Text;
using System.Security.Cryptography;

namespace DADrive.Encryption;

/// <summary>
/// The header file of an encrypted folder: the folder's key, locked (AES-256-GCM) under the key the user's DA Drive
/// code gives for folder keys, with the folder's ID. It sits at the top of the encrypted Drive folder under
/// <see cref="FileName"/>. A computer with the code reads it and can then open the folder; without the code it opens nothing.
/// </summary>
/// <remarks>
/// <code>"DADRE" | version (1) | folder ID (16) | nonce (12) | AES-256-GCM(folder key, 32) | tag (16)</code>
/// 82 bytes. Everything before the nonce is authenticated with the key, so neither the version nor the folder ID
/// can be changed without the unlock failing.
/// </remarks>
public static class FolderHeader
{
    /// <summary>The header file's name in the encrypted Drive folder. No encrypted name can equal it: none has a dot.</summary>
    public const string FileName = ".dadrive-encrypted";

    public const int Size = MagicSize + 1 + FolderKey.IdSize + NonceSize + FolderKey.SecretSize + TagSize;

    private const byte Version = 1;
    private const int MagicSize = 5;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int BoundSize = MagicSize + 1 + FolderKey.IdSize;

    private static ReadOnlySpan<byte> Magic => "DADRE"u8;

    /// <summary>Locks a folder's key under the code. Each call gives different bytes (a new nonce) that open the same.</summary>
    public static byte[] Seal(DADriveCode code, FolderKey key)
    {
        var header = new byte[Size];
        Magic.CopyTo(header);
        header[MagicSize] = Version;
        key.Id.CopyTo(header.AsSpan(MagicSize + 1));
        var nonce = header.AsSpan(BoundSize, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(code.FolderKeysKey, TagSize);
        aes.Encrypt(nonce, key.Secret, header.AsSpan(BoundSize + NonceSize, FolderKey.SecretSize), header.AsSpan(Size - TagSize), header.AsSpan(0, BoundSize));

        return header;
    }

    /// <summary>Whether the bytes are a header at all (of a version known here), whatever code locked it.</summary>
    public static bool IsHeader(ReadOnlySpan<byte> header) =>
        header.Length == Size && header[..MagicSize].SequenceEqual(Magic) && header[MagicSize] == Version;

    /// <summary>Unlocks a header with the code.</summary>
    /// <exception cref="FolderHeaderException">It is not a header, or this code does not open it (another code, or the header was changed).</exception>
    public static FolderKey Open(DADriveCode code, ReadOnlySpan<byte> header)
    {
        if (header.Length >= MagicSize + 1 && header[..MagicSize].SequenceEqual(Magic) && header[MagicSize] != Version)
        {
            throw new FolderHeaderException(FolderHeaderProblem.NewerVersion);
        }

        if (!IsHeader(header))
        {
            throw new FolderHeaderException(FolderHeaderProblem.NotAHeader);
        }

        var secret = new byte[FolderKey.SecretSize];
        try
        {
            using var aes = new AesGcm(code.FolderKeysKey, TagSize);
            aes.Decrypt(header.Slice(BoundSize, NonceSize), header.Slice(BoundSize + NonceSize, FolderKey.SecretSize), header[(Size - TagSize)..], secret, header[..BoundSize]);

            return FolderKey.From(secret, header.Slice(MagicSize + 1, FolderKey.IdSize));
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new FolderHeaderException(FolderHeaderProblem.NotOpened);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    /// <summary>The header as text, for a recovery sheet kept with the code: of no use without the code.</summary>
    public static string ToText(ReadOnlySpan<byte> header) => Base64Url.EncodeToString(header);

    /// <summary>Reads a header from a recovery sheet (spaces and line breaks in it are ignored); null if it is not one.</summary>
    public static byte[]? FromText(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var compact = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        if (compact.Length != Base64Url.GetEncodedLength(Size) || !Base64Url.IsValid(compact))
        {
            return null;
        }

        var header = Base64Url.DecodeFromChars(compact);

        return IsHeader(header) ? header : null;
    }
}

public enum FolderHeaderProblem
{
    /// <summary>Not a header file of an encrypted folder.</summary>
    NotAHeader,

    /// <summary>A header of a format this version of DA Drive does not know.</summary>
    NewerVersion,

    /// <summary>The code does not open it: it was locked with another code, or has been changed.</summary>
    NotOpened,
}

public sealed class FolderHeaderException(FolderHeaderProblem problem) : Exception(problem switch
{
    FolderHeaderProblem.NotAHeader => "This is not the header of an encrypted folder.",
    FolderHeaderProblem.NewerVersion => "This encrypted folder was made by a newer version of DA Drive.",
    _ => "The code does not open this encrypted folder: it was made with another code, or its header has been changed.",
})
{
    public FolderHeaderProblem Problem { get; } = problem;
}
