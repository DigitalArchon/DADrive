// SPDX-License-Identifier: GPL-3.0-or-later

using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace DADrive.Encryption;

/// <summary>
/// Names in an encrypted folder: each is encrypted with AES-SIV under the folder's names key, bound to the folder, and
/// written as text Proton takes as a name. Deterministic on purpose: the same name in the same encrypted folder always
/// gives the same text, so Proton's check for two items of one name in a folder, and the sync engine's handling of
/// conflicts, work as in any folder.
/// </summary>
/// <remarks>
/// <para>
/// One name, one form. A name of up to <see cref="LongestInBase64Url"/> bytes (UTF-8) is written as unpadded base64url
/// of the synthetic IV and the ciphertext, which fits Proton's 255 characters. A longer one, up to the 255 bytes Linux
/// allows, is written in the denser form (<see cref="DenseText"/>). Text in the other form for its length, or that is
/// not exactly what <see cref="Encrypt"/> gives, is refused: it was not made by DA Drive.
/// </para>
/// <para>Neither form has a dot in it, so no encrypted name has an extension or can be taken for the header file.</para>
/// </remarks>
public sealed class NameCipher : IDisposable
{
    /// <summary>The longest name, in bytes of UTF-8: what a Linux file system holds.</summary>
    public const int LongestName = 255;

    /// <summary>The longest name whose base64url form fits the 255 characters Proton allows.</summary>
    public const int LongestInBase64Url = 175;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly AesSiv _siv;
    private readonly byte[] _associated;
    private readonly Lock _lock = new();

    public NameCipher(FolderKey key)
    {
        _siv = new AesSiv(key.NamesKey);
        _associated = key.NameAssociated.ToArray();
    }

    /// <summary>Whether the name can be kept in an encrypted folder: text, not empty, no longer than a computer holds.</summary>
    public static bool CanEncrypt(string? name) => name is not null && TryGetBytes(name, out _);

    /// <summary>Encrypts a name.</summary>
    /// <exception cref="ArgumentException">The name is not one an encrypted folder can hold (<see cref="CanEncrypt"/>).</exception>
    public string Encrypt(string name)
    {
        if (!TryGetBytes(name, out var plain))
        {
            throw new ArgumentException("Not a name an encrypted folder can hold", nameof(name));
        }

        byte[] sealed_;
        lock (_lock)
        {
            sealed_ = _siv.Encrypt(plain, _associated);
        }

        return plain.Length <= LongestInBase64Url ? Base64Url.EncodeToString(sealed_) : DenseText.Encode(sealed_);
    }

    /// <summary>
    /// Whether text has exactly the form of a name DA Drive encrypted, in either form and of a length that form is for:
    /// the folder it belongs to cannot be told without that folder's key. Text a person typed rarely has it (no dot, no
    /// space, a length the form allows, no stray bits), but can.
    /// </summary>
    public static bool HasEncryptedForm(string? text) => TryParse(text, out _);

    private static bool TryParse(string? encrypted, [NotNullWhen(true)] out byte[]? sealed_)
    {
        sealed_ = null;
        if (string.IsNullOrEmpty(encrypted))
        {
            return false;
        }

        var dense = DenseText.IsDense(encrypted[0]);
        if (dense)
        {
            if (!DenseText.TryDecode(encrypted, out sealed_))
            {
                return false;
            }
        }
        else
        {
            if (!Base64Url.IsValid(encrypted))
            {
                return false;
            }

            sealed_ = Base64Url.DecodeFromChars(encrypted);

            // Exactly as written: no padding, no spaces, no stray bits in the last character.
            if (!string.Equals(Base64Url.EncodeToString(sealed_), encrypted, StringComparison.Ordinal))
            {
                return false;
            }
        }

        // Each length has its one form.
        var length = sealed_.Length - AesSiv.IvSize;

        return length >= 1 && length <= LongestName && dense == length > LongestInBase64Url;
    }

    /// <summary>Decrypts a name; false if the text is not a name encrypted for this folder by DA Drive.</summary>
    public bool TryDecrypt(string? encrypted, [NotNullWhen(true)] out string? name)
    {
        name = null;
        if (!TryParse(encrypted, out var sealed_))
        {
            return false;
        }

        byte[] plain;
        lock (_lock)
        {
            if (!_siv.TryDecrypt(sealed_, _associated, out plain))
            {
                return false;
            }
        }

        try
        {
            var text = StrictUtf8.GetString(plain);
            if (!TryGetBytes(text, out _))
            {
                return false;
            }

            name = text;

            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    public void Dispose() => _siv.Dispose();

    private static bool TryGetBytes(string name, [NotNullWhen(true)] out byte[]? bytes)
    {
        bytes = null;
        if (name.Length is 0 or > LongestName || name is "." or ".." || name.AsSpan().ContainsAny('/', '\0'))
        {
            return false;
        }

        try
        {
            var encoded = StrictUtf8.GetBytes(name);
            if (encoded.Length > LongestName)
            {
                return false;
            }

            bytes = encoded;

            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }
}
