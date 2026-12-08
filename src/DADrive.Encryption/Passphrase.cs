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

    /// <summary>The longest passphrase that can be chosen, in UTF-8 bytes. The recovery tools read up to <see cref="MostBytesRead"/>.</summary>
    public const int MostBytesChosen = 1024;

    /// <summary>The longest first line the recovery tools take as a code (UTF-8 bytes): room for any passphrase chosen before there was a limit.</summary>
    public const int MostBytesRead = 16 * 1024;

    /// <summary>Whether this process can normalize text at all: without ICU (invariant globalization), Normalize does nothing.</summary>
    private static readonly bool CanNormalize = "e\u0301".Normalize() == "\u00e9";

    /// <summary>
    /// A passphrase in NFC, as every reader (the service, the app, both recovery tools) takes it. Refused, rather than
    /// taken as typed, where this process cannot normalize and the text needs it: the same passphrase typed another way
    /// would give other keys.
    /// </summary>
    /// <exception cref="InvalidOperationException">The text is not all ASCII, and Unicode normalization is not available here.</exception>
    public static string Normalized(string text)
    {
        if (CanNormalize) return text.Normalize();
        if (System.Text.Ascii.IsValid(text)) return text;
        throw new InvalidOperationException("Unicode normalization is not available here (no ICU), so a passphrase with letters beyond ASCII cannot be used.");
    }

    public static PassphraseStrength Estimate(string text)
    {
        var normalized = Normalized(text);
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

    // Work on separate requests is serialized so multiple folders cannot exhaust memory. A request waiting its turn can
    // be cancelled (review of rc.12: it waited behind the others with no way out); one under way runs to its end.
    private static readonly SemaphoreSlim Deriving = new(1, 1);

    /// <summary>Whether a passphrase is being stretched now (another one waits its turn).</summary>
    internal static bool Busy => Deriving.CurrentCount == 0;

    internal static byte[] Derive(string text, ReadOnlySpan<byte> salt, CancellationToken cancellationToken = default)
    {
        Deriving.Wait(cancellationToken);
        try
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
        finally
        {
            Deriving.Release();
        }
    }
}
