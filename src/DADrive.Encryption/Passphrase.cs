// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;

namespace DADrive.Encryption;

public readonly record struct PassphraseStrength(int Characters, int Bits)
{
    public bool Accepted => Characters >= 16 && Bits >= 70;
}

public static class Passphrase
{
    // Header version 2. Only a supported profile can allocate memory on a reader.
    internal const int MemoryKiB = 256 * 1024;
    internal const int Passes = 3;
    internal const int Lanes = 1;

    /// <summary>
    /// Why text cannot be a passphrase; null if it can. Nothing that cannot be typed the same way everywhere: no line
    /// breaks, tabs or other control characters, no space at either end (the recovery tools read a line as typed).
    /// </summary>
    public static string? Problem(string text)
    {
        if (string.IsNullOrEmpty(text)) return "Enter a passphrase.";
        if (text.Any(char.IsControl)) return "A passphrase is one line: no line breaks, tabs or other control characters.";
        if (char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1])) return "A passphrase does not start or end with a space.";
        return null;
    }

    public static PassphraseStrength Estimate(string text)
    {
        var normalized = text.Normalize();
        var characters = 0;
        var sample = new StringBuilder();
        // Keep scoring bounded while accepting long input. A supplementary character counts once for guessing.
        // Map supplementary runes to single tokens, preserving repeats and runs without doubling their length.
        foreach (var rune in normalized.EnumerateRunes())
        {
            if (++characters <= 100)
                sample.Append(rune.IsBmp ? (char)rune.Value : (char)(0xE000 + rune.Value % 6400));
        }
        // The estimator lowercases dictionary words. All computers must use the same casing rules.
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            var bits = sample.Length == 0 ? 0 : (int)Math.Floor(Math.Log2(Zxcvbn.Core.EvaluatePassword(sample.ToString()).Guesses));
            return new(characters, bits);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    // Work on separate requests is serialized so multiple folders cannot exhaust memory.
    private static readonly object Deriving = new();

    internal static byte[] Derive(string text, ReadOnlySpan<byte> salt)
    {
        lock (Deriving)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            try
            {
                using var argon = new Argon2id(bytes) { Salt = salt.ToArray(), MemorySize = MemoryKiB, Iterations = Passes, DegreeOfParallelism = Lanes };
                return argon.GetBytes(32);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
    }
}
