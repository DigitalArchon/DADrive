// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics.CodeAnalysis;

namespace DADrive.Encryption;

/// <summary>
/// Bytes as text with 14 bits to the character, for encrypted names too long for base64url. Proton allows a name 255
/// characters, counted in UTF-16 units; base64url carries 6 bits in each, which leaves 175 bytes for the plain name,
/// and Linux allows 255. Here each character is the CJK ideograph numbered U+4E00 plus 14 bits (U+4E00 to U+8DFF):
/// all assigned since Unicode 1.1, one UTF-16 unit each, and left as they are by Unicode normalisation.
/// </summary>
/// <remarks>
/// After the last byte comes a single 1 bit, then 0 bits to fill the last character, so that every length reads back
/// one way only. Text that is not exactly what <see cref="Encode"/> gives for some bytes is refused.
/// </remarks>
public static class DenseText
{
    public const char First = (char)0x4E00;
    public const char Last = (char)0x8DFF;

    private const int BitsPerCharacter = 14;

    /// <summary>How many characters the given number of bytes takes.</summary>
    public static int EncodedLength(int bytes) => ((bytes * 8) + 1 + BitsPerCharacter - 1) / BitsPerCharacter;

    public static bool IsDense(char c) => c is >= First and <= Last;

    public static string Encode(ReadOnlySpan<byte> bytes)
    {
        var text = new char[EncodedLength(bytes.Length)];
        var at = 0;
        var value = 0;
        var bits = 0;
        foreach (var b in bytes)
        {
            value = (value << 8) | b;
            bits += 8;
            if (bits >= BitsPerCharacter)
            {
                bits -= BitsPerCharacter;
                text[at++] = (char)(First + (value >> bits));
                value &= (1 << bits) - 1;
            }
        }

        // The closing 1 bit, and zeros to the end of the character. There is always room: fewer than 14 bits wait here.
        value = (value << 1) | 1;
        bits++;
        text[at++] = (char)(First + (value << (BitsPerCharacter - bits)));

        return new string(text, 0, at);
    }

    /// <summary>Reads text back to bytes; false unless the text is exactly what <see cref="Encode"/> gives for them.</summary>
    public static bool TryDecode(ReadOnlySpan<char> text, [NotNullWhen(true)] out byte[]? bytes)
    {
        bytes = null;
        if (text.Length == 0)
        {
            return false;
        }

        foreach (var c in text)
        {
            if (!IsDense(c))
            {
                return false;
            }
        }

        // The last character holds the closing 1 bit: what follows it is zeros, what comes before it is content.
        var last = text[^1] - First;
        if (last == 0)
        {
            return false;
        }

        var padding = int.TrailingZeroCount(last) + 1;
        var contentBits = (text.Length * BitsPerCharacter) - padding;
        if (contentBits % 8 != 0)
        {
            return false;
        }

        var decoded = new byte[contentBits / 8];
        var at = 0;
        var value = 0;
        var bits = 0;
        foreach (var c in text)
        {
            value = (value << BitsPerCharacter) | (c - First);
            bits += BitsPerCharacter;
            while (bits >= 8 && at < decoded.Length)
            {
                bits -= 8;
                decoded[at++] = (byte)(value >> bits);
                value &= (1 << bits) - 1;
            }
        }

        // One encoding per content: the closing bit must have sat in the last character it could, not in one added after.
        if (EncodedLength(decoded.Length) != text.Length)
        {
            return false;
        }

        bytes = decoded;

        return true;
    }
}
