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

    private readonly Lazy<byte[]> _secret;
    private readonly string? _passphrase;

    /// <summary>The passphrase exactly as typed or kept, where that is not its NFC form: rc.11 stretched it so (see <see cref="AlternativeWrappingKey"/>).</summary>
    private readonly string? _asTyped;
    private static ReadOnlySpan<byte> VaultPrefix => "DA Drive passphrase v2:"u8;
    public bool IsPassphrase => _passphrase is not null;

    private DADriveCode(byte[] secret)
    {
        _secret = new Lazy<byte[]>(secret);
    }

    private DADriveCode(string passphrase, string? asTyped, string? account)
    {
        _passphrase = passphrase;
        _asTyped = asTyped != passphrase ? asTyped : null;

        // Salted with the Proton account the code is used with: a server that has the records of many users has to
        // guess each one's passphrase on its own, and cannot tell who uses the same one. Worked out only when a use
        // of the whole account needs it (a recovery tool opens folders, which are salted by their own IDs).
        _secret = new Lazy<byte[]>(() => Passphrase.Derive(passphrase, RecordsSalt(account ?? throw new InvalidOperationException("A passphrase is used for change records and its check only with the account it belongs to."))));
    }

    /// <summary>What a passphrase is stretched with for the uses of the whole account: a fixed text, then the account's ID.</summary>
    public static byte[] RecordsSalt(string account) => [.. "DA Drive passphrase records v3\0"u8, .. Encoding.UTF8.GetBytes(account)];

    private byte[] Derived(string salt, string info, int length) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, _secret.Value, length, Encoding.ASCII.GetBytes(salt), Encoding.ASCII.GetBytes(info));

    /// <summary>The AES-256-GCM key change records are locked with.</summary>
    public byte[] RecordsKey => Derived("DA Drive change records", "v1 key and group", 48)[..32];

    /// <summary>Names the group of computers that share this code, in each record's header: says "not ours" without trying the key.</summary>
    public byte[] RecordsGroup => Derived("DA Drive change records", "v1 key and group", 48)[32..];

    /// <summary>The AES-256-GCM key each encrypted folder's own key is locked with, in the folder's header (<see cref="FolderHeader"/>).</summary>
    public byte[] FolderKeysKey => Derived("DA Drive", "folder keys v1", 32);

    /// <summary>
    /// Four letters and digits that are the same wherever the code is the same: shown on each computer, so that a
    /// code mistyped on one of them shows without the code itself being put on the screen. They say nothing of the code.
    /// </summary>
    public string Check => CheckOf(_secret.Value);

    public ReadOnlySpan<byte> Secret => _secret.Value;

    /// <summary>Whether this is the same code: the same generated one, or the same passphrase.</summary>
    public bool SameAs(DADriveCode other) =>
        _passphrase is not null || other._passphrase is not null
            ? string.Equals(_passphrase, other._passphrase, StringComparison.Ordinal)
            : CryptographicOperations.FixedTimeEquals(_secret.Value, other._secret.Value);

    public static DADriveCode New() => new(RandomNumberGenerator.GetBytes(Bytes));

    public static DADriveCode FromSecret(ReadOnlySpan<byte> secret) =>
        secret.Length == Bytes ? new DADriveCode(secret.ToArray()) : throw new ArgumentException("A code is 20 bytes", nameof(secret));

    /// <summary>A chosen passphrase, for the Proton account it is used with (null where only folders are opened).</summary>
    public static DADriveCode FromPassphrase(string typed, string? account)
    {
        var normalized = Passphrase.Normalized(typed);
        if (normalized.Length == 0) throw new ArgumentException("Enter a passphrase.", nameof(typed));
        return new DADriveCode(normalized, typed, account);
    }

    // A folder's random ID salts its own Argon2id invocation. Each folder's result is kept while the code is in use, so
    // that the regular checks of several folders' headers do not stretch the passphrase again each time. Bounded: a
    // server listing folders with made-up IDs makes it start over, not grow.
    private readonly Lock _wrapping = new();
    private readonly Dictionary<string, byte[]> _wrappingKeys = new(StringComparer.Ordinal);
    private const int WrappingKeysKept = 256;

    internal byte[] WrappingKey(ReadOnlySpan<byte> folderId, CancellationToken cancellationToken = default)
    {
        if (_passphrase is null) return FolderKeysKey;
        var id = Convert.ToHexString(folderId);
        lock (_wrapping)
        {
            if (_wrappingKeys.TryGetValue(id, out var kept)) return kept;
        }

        var derived = Passphrase.Derive(_passphrase, folderId, cancellationToken);
        lock (_wrapping)
        {
            if (_wrappingKeys.Count >= WrappingKeysKept) _wrappingKeys.Clear();
            _wrappingKeys[id] = derived;
        }

        return derived;
    }

    /// <summary>
    /// The folder key's key from the passphrase as typed, where that differs from its NFC form; null otherwise. DA Drive
    /// 1.0.0-rc.11's service could not normalize (it ran without ICU) and stretched the passphrase as typed: a header it
    /// wrote from a passphrase typed in decomposed form opens with this one. Never used to write.
    /// </summary>
    internal byte[]? AlternativeWrappingKey(ReadOnlySpan<byte> folderId, CancellationToken cancellationToken = default) =>
        _asTyped is null ? null : Passphrase.Derive(_asTyped, folderId, cancellationToken);

    public byte[] ForVault() => _passphrase is null ? _secret.Value.ToArray() : [.. VaultPrefix, .. Encoding.UTF8.GetBytes(_passphrase)];

    public static DADriveCode FromVault(ReadOnlySpan<byte> stored, string account) =>
        stored.StartsWith(VaultPrefix) ? FromPassphrase(new UTF8Encoding(false, true).GetString(stored[VaultPrefix.Length..]), account) : FromSecret(stored);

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
        foreach (var b in _secret.Value)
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
