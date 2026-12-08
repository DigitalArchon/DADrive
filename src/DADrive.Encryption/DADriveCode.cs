// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;

namespace DADrive.Encryption;

/// <summary>
/// The DA Drive code, which ties a user's computers together. The default has 160 random bits, shown as eight groups
/// of four letters and digits. A chosen passphrase uses Argon2id for its account and folder keys. The code
/// is entered once on each computer, kept in the keyring-protected vault, and never sent anywhere.
/// </summary>
/// <remarks>
/// Each use takes its own key from the code through HKDF-SHA-256 with its own salt and info, so that no key says
/// anything about another: change records here, and each further use beside it.
/// </remarks>
public sealed class DADriveCode
{
    public const int Bytes = 20;

    // Crockford's base 32: no I, L, O or U, so nothing in it can be read as something else.
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    private readonly byte[] _secret;

    private readonly string? _passphrase;
    private static ReadOnlySpan<byte> VaultPrefix => "DA Drive passphrase v2:"u8;
    public bool IsPassphrase => _passphrase is not null;

    private DADriveCode(byte[] secret, string? passphrase = null)
    {
        _secret = secret;
        _passphrase = passphrase;
        var derived = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 48, Encoding.ASCII.GetBytes("DA Drive change records"), Encoding.ASCII.GetBytes("v1 key and group"));
        RecordsKey = derived[..32];
        RecordsGroup = derived[32..];
        FolderKeysKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, Encoding.ASCII.GetBytes("DA Drive"), Encoding.ASCII.GetBytes("folder keys v1"));
        Check = CheckOf(secret);
    }

    /// <summary>The AES-256-GCM key change records are locked with.</summary>
    public byte[] RecordsKey { get; }

    /// <summary>Names the group of computers that share this code, in each record's header: says "not ours" without trying the key.</summary>
    public byte[] RecordsGroup { get; }

    /// <summary>The AES-256-GCM key each encrypted folder's own key is locked with, in the folder's header (<see cref="FolderHeader"/>).</summary>
    public byte[] FolderKeysKey { get; }

    /// <summary>
    /// Four letters and digits that are the same wherever the code is the same: shown on each computer, so that a
    /// code mistyped on one of them shows without the code itself being put on the screen. They say nothing of the code.
    /// </summary>
    public string Check { get; }

    public ReadOnlySpan<byte> Secret => _secret;

    public static DADriveCode New() => new(RandomNumberGenerator.GetBytes(Bytes));

    public static DADriveCode FromSecret(ReadOnlySpan<byte> secret) =>
        secret.Length == Bytes ? new DADriveCode(secret.ToArray()) : throw new ArgumentException("A code is 20 bytes", nameof(secret));

    public static DADriveCode FromPassphrase(string typed)
    {
        var normalized = typed.Normalize();
        if (normalized.Length == 0) throw new ArgumentException("Enter a passphrase.", nameof(typed));
        return new DADriveCode(Passphrase.Derive(normalized, "DA Drive passphrase records v2"u8), normalized);
    }

    // A folder's random ID salts its own Argon2id invocation. Remember the most recent result to avoid repeating
    // expensive work during ordinary header checks. The account-wide records key uses a separate domain.
    private readonly object _wrapping = new();
    private byte[]? _lastId;
    private byte[]? _lastWrappingKey;

    internal byte[] WrappingKey(ReadOnlySpan<byte> folderId)
    {
        if (_passphrase is null) return FolderKeysKey;
        lock (_wrapping)
        {
            if (_lastWrappingKey is null || !folderId.SequenceEqual(_lastId))
            {
                _lastWrappingKey = Passphrase.Derive(_passphrase, folderId);
                _lastId = folderId.ToArray();
            }
            return _lastWrappingKey;
        }
    }

    public byte[] ForVault() => _passphrase is null ? _secret.ToArray() : [.. VaultPrefix, .. Encoding.UTF8.GetBytes(_passphrase)];

    public static DADriveCode FromVault(ReadOnlySpan<byte> stored) =>
        stored.StartsWith(VaultPrefix) ? FromPassphrase(new UTF8Encoding(false, true).GetString(stored[VaultPrefix.Length..])) : FromSecret(stored);

    /// <summary>Reads a code as typed: groups may be split by spaces or dashes, in any case, with O read as 0 and I or L as 1.</summary>
    public static DADriveCode? Parse(string? typed)
    {
        if (typed is null)
        {
            return null;
        }

        var bits = 0;
        var value = 0;
        var bytes = new List<byte>(Bytes);
        foreach (var raw in typed.ToUpperInvariant())
        {
            if (raw is ' ' or '-' or '\t' or '\r' or '\n')
            {
                continue;
            }

            var c = raw switch
            {
                'O' => '0',
                'I' or 'L' => '1',
                _ => raw,
            };
            var digit = Alphabet.IndexOf(c, StringComparison.Ordinal);
            if (digit < 0)
            {
                return null;
            }

            value = (value << 5) | digit;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                bytes.Add((byte)(value >> bits));
                value &= (1 << bits) - 1;
            }
        }

        return bytes.Count == Bytes && bits == 0 ? new DADriveCode([.. bytes]) : null;
    }

    private static string CheckOf(byte[] secret) =>
        CheckLetters(HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 3, Encoding.ASCII.GetBytes("DA Drive"), Encoding.ASCII.GetBytes("code check v1")));

    /// <summary>Four letters and digits of the code's alphabet from the first twenty bits of what is given.</summary>
    internal static string CheckLetters(ReadOnlySpan<byte> derived)
    {
        var bits = (derived[0] << 16) | (derived[1] << 8) | derived[2];

        return string.Create(4, bits, static (text, value) =>
        {
            for (var i = 0; i < 4; i++)
            {
                text[i] = Alphabet[(value >> (19 - (5 * i))) & 31];
            }
        });
    }

    /// <summary>As shown to the user: eight groups of four, joined by dashes.</summary>
    public override string ToString()
    {
        if (_passphrase is not null) return _passphrase;
        var text = new StringBuilder(39);
        var bits = 0;
        var value = 0;
        foreach (var b in _secret)
        {
            value = (value << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                Append(Alphabet[(value >> bits) & 31]);
            }
        }

        return text.ToString();

        void Append(char c)
        {
            if (text.Length > 0 && text.Length % 5 == 4)
            {
                text.Append('-');
            }

            text.Append(c);
        }
    }
}
