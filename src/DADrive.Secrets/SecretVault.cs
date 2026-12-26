// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace DADrive.Secrets;

/// <summary>A stored item could not be read back: it was damaged, or written under a key that is no longer in the keyring.</summary>
public sealed class VaultItemUnreadableException : Exception
{
    public VaultItemUnreadableException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// The keyring has no vault key, yet items stored with one are on disk. Making a new key would make them
/// unreadable for good, so that is left to an explicit choice (<see cref="SecretVault.DestroyAsync"/>, then open again).
/// </summary>
public sealed class VaultKeyMissingException : Exception
{
    public VaultKeyMissingException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Keeps the app's secrets (the session with Proton, the key for its local caches) encrypted on disk, with
/// the one key that unlocks them in the desktop keyring.
/// </summary>
/// <remarks>
/// <para>
/// Why not put everything in the keyring: keyrings are made for short secrets, and some handle large or
/// frequently rewritten items badly. One key there and AES-256-GCM files here is the common arrangement.
/// </para>
/// <para>
/// There is no fallback to storing anything readable. If the keyring cannot be used, the vault cannot be
/// opened, and the app has to say so (and sign in afresh each time) rather than keep the session in a file
/// anyone with access to the disk could use.
/// </para>
/// <para>
/// Opening asks the keyring once. When the keyring is locked it asks the user to unlock it, and on KDE every
/// request made while the wallet is closed queues another unlock window, even after the request was given
/// up on. Callers therefore open the vault once per start and, if that fails, wait for the user to retry;
/// they never retry on their own.
/// </para>
/// <para>
/// File format: "STW1", a 12-byte nonce, the ciphertext, a 16-byte tag. The item's name is bound into the
/// encryption, so one item's file cannot be passed off as another's. Files are written to a temporary name,
/// flushed to disk and renamed into place, and are readable by the user only.
/// </para>
/// </remarks>
public sealed class SecretVault
{
    private const string KeyName = "vault-key";

    /// <summary>
    /// The file in the vault's folder that names its key in the keyring, where that is not <see cref="KeyName"/>: a
    /// vault made by "Start afresh" has a key of its own name (see <see cref="OpenAsync"/>). Not secret: a name only.
    /// </summary>
    private const string KeyNameFile = "key-name";
    private const string KeyLabel = "DA Drive: key to its stored sign-in";
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private static readonly byte[] Magic = "STW1"u8.ToArray();

    private readonly string _directory;
    private readonly byte[] _key;
    private readonly ILogger _logger;

    private SecretVault(string directory, byte[] key, ILogger logger)
    {
        _directory = directory;
        _key = key;
        _logger = logger;
    }

    /// <summary>Where the vault lives by default: <c>$XDG_DATA_HOME/dadrive/vault</c>.</summary>
    public static string DefaultDirectory()
    {
        var dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrEmpty(dataHome) || !Path.IsPathRooted(dataHome))
        {
            dataHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        }

        return Path.Combine(dataHome, "dadrive", "vault");
    }

    /// <summary>
    /// Opens the vault, fetching its key from the keyring, or creating a key on first use.
    /// </summary>
    /// <param name="afresh">
    /// A vault made anew after the one before was set aside (<see cref="SetAside"/>): its key goes into the keyring under
    /// a name of its own. Under the same name, the set-aside vault's key could be replaced for good: when the keyring
    /// was only locked (its question closed), storing the new key asks to unlock it, the user does, and the old key,
    /// which may be the only way to what was set aside (the DA Drive code among it), was gone.
    /// </param>
    /// <exception cref="SecretStoreUnavailableException">The keyring could not be used.</exception>
    /// <exception cref="VaultKeyMissingException">The keyring has no key, but items stored with one exist.</exception>
    public static async Task<SecretVault> OpenAsync(ISecretStore keyring, string directory, ILogger logger, CancellationToken cancellationToken, bool afresh = false)
    {
        string keyName;
        if (afresh && !HasStoredItems(directory))
        {
            EnsurePrivateDirectory(directory);
            keyName = $"{KeyName}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}";
            WriteKeyName(directory, keyName);
        }
        else
        {
            keyName = KeyNameOf(directory);
        }

        var stored = await keyring.LookupAsync(keyName, cancellationToken).ConfigureAwait(false);
        byte[] key;

        if (stored is not null && TryDecodeKey(stored, out var existing))
        {
            key = existing;
        }
        else
        {
            if (stored is null && HasStoredItems(directory))
            {
                // The key may only be out of reach for now (another keyring, a profile not yet unlocked). A new
                // key would replace it in the keyring for good.
                throw new VaultKeyMissingException("The keyring has no key for the sign-in stored on this computer");
            }

            if (stored is not null)
            {
                logger.LogWarning("The vault key in the keyring is not valid; a new one is made, and what was stored with the old one cannot be read");
            }

            key = RandomNumberGenerator.GetBytes(KeySize);
            await keyring.StoreAsync(keyName, KeyLabel, Convert.ToBase64String(key), cancellationToken).ConfigureAwait(false);

            // Read back: a keyring that accepts a secret but does not keep it would lose every sign-in.
            var check = await keyring.LookupAsync(keyName, cancellationToken).ConfigureAwait(false);
            if (check is null || !TryDecodeKey(check, out var readBack) || !CryptographicOperations.FixedTimeEquals(readBack, key))
            {
                throw new SecretStoreUnavailableException("The keyring accepted the vault key but did not give it back");
            }
        }

        EnsurePrivateDirectory(directory);
        RemoveUnfinishedWrites(directory, logger);
        ThrowIfItemsCannotBeRead(directory);

        return new SecretVault(directory, key, logger);
    }

    /// <summary>How old a write's temporary file must be to be taken for one a crash cut off: a write takes milliseconds.</summary>
    internal static readonly TimeSpan UnfinishedAfter = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Removes the temporary files of writes that were cut off (a crash, a kill, a power cut) and never given their
    /// item's name. Each has a name of its own, which no later write takes again, so they stayed for good; with the block
    /// cache and private albums writing items of 4 MiB, each could be that large (review of 15 December). Only those
    /// left for a while: a write of another part of the process may be under way.
    /// </summary>
    private static void RemoveUnfinishedWrites(string directory, ILogger logger)
    {
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(directory, ".write-*"))
        {
            try
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) >= UnfinishedAfter)
                {
                    File.Delete(file);
                    removed++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Left for the next time.
            }
        }

        if (removed > 0)
        {
            logger.LogInformation("Removed {Count} unfinished write(s) left in the vault folder", removed);
        }
    }

    /// <summary>
    /// Every stored item can be opened by this user. One left owned by another (after DA Drive was once run as root)
    /// failed where it was first read, deep in the start, with nothing said; here it is the folder's problem, which
    /// is said.
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">One of them cannot be read by this user.</exception>
    private static void ThrowIfItemsCannotBeRead(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            try
            {
                using var readable = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            }
            catch (IOException)
            {
                // In use by a write under way (its temporary), or gone since it was listed: neither is what is looked
                // for here. (Not being allowed is an UnauthorizedAccessException, which goes on to the caller.)
            }
        }
    }

    /// <summary>
    /// Removes the vault key from the keyring and every stored item from disk: what signing out of the app does.
    /// </summary>
    /// <exception cref="SecretStoreUnavailableException">The keyring could not be used; the files are removed anyway.</exception>
    public static async Task DestroyAsync(ISecretStore keyring, string directory, CancellationToken cancellationToken)
    {
        // Its own key only: one under another name opens a vault set aside before.
        var keyName = KeyNameOf(directory);
        if (Directory.Exists(directory))
        {
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                File.Delete(file);
            }
        }

        await keyring.ClearAsync(keyName, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The name of the vault's key in the keyring (<see cref="KeyNameFile"/>), or the first vault's.</summary>
    private static string KeyNameOf(string directory)
    {
        try
        {
            var named = File.ReadAllText(Path.Combine(directory, KeyNameFile)).Trim();
            if (named.Length == KeyName.Length + 33 && named.StartsWith(KeyName + "-", StringComparison.Ordinal) && named[(KeyName.Length + 1)..].All(char.IsAsciiHexDigitLower))
            {
                return named;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
        }

        return KeyName;
    }

    private static void WriteKeyName(string directory, string keyName)
    {
        var path = Path.Combine(directory, KeyNameFile);
        using (var stream = new FileStream(path, new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = PrivateFile }))
        {
            stream.Write(Encoding.UTF8.GetBytes(keyName + "\n"));
            stream.Flush(flushToDisk: true);
        }
    }

    /// <summary>
    /// Sets aside everything stored with a key that is no longer to be had, so that a vault can be made anew under
    /// a new key: the folder is renamed, not deleted. Should the old key turn up (it was in another keyring), what
    /// was stored can still be read with it by hand; without it, it is of no use to anyone.
    /// </summary>
    /// <returns>Where it is now; null if there was nothing to set aside.</returns>
    public static string? SetAside(string directory)
    {
        if (!HasStoredItems(directory))
        {
            return null;
        }

        var trimmed = Path.TrimEndingDirectorySeparator(directory);
        var aside = $"{trimmed}.set-aside-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
        for (var n = 2; Directory.Exists(aside) || File.Exists(aside); n++)
        {
            aside = $"{trimmed}.set-aside-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{n}";
        }

        Directory.Move(trimmed, aside);

        return aside;
    }

    /// <summary>Stores an item, replacing what was stored under that name.</summary>
    public void Write(string name, ReadOnlySpan<byte> plaintext)
    {
        var path = PathOf(name);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var output = new byte[Magic.Length + NonceSize + plaintext.Length + TagSize];

        Magic.CopyTo(output, 0);
        nonce.CopyTo(output, Magic.Length);

        using (var aes = new AesGcm(_key, TagSize))
        {
            aes.Encrypt(
                nonce,
                plaintext,
                output.AsSpan(Magic.Length + NonceSize, plaintext.Length),
                output.AsSpan(Magic.Length + NonceSize + plaintext.Length, TagSize),
                AssociatedData(name));
        }

        // Never follow a pre-existing link or reuse another writer's temporary file.
        var directory = Path.GetDirectoryName(path)!;
        var temporary = Path.Combine(directory, $".write-{Guid.NewGuid():N}");
        var created = false;
        try
        {
            using (var stream = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = PrivateFile,
            }))
            {
                created = true;
                // UnixCreateMode is filtered by the process umask. Keep vault items readable and
                // writable by their owner even then, using the file we just created.
                File.SetUnixFileMode(stream.SafeFileHandle, PrivateFile);
                stream.Write(output);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            created = false;
            DurableDirectory.Sync(directory);
        }
        finally { if (created) File.Delete(temporary); }
    }

    public void WriteString(string name, string plaintext) => Write(name, Encoding.UTF8.GetBytes(plaintext));

    /// <returns>The item, or null if nothing is stored under that name.</returns>
    /// <exception cref="VaultItemUnreadableException">Something is stored, but it cannot be decrypted.</exception>
    public byte[]? Read(string name) => ReadLimited(name, int.MaxValue);

    public byte[]? ReadLimited(string name, int maximum)
    {
        var path = PathOf(name);
        if (!File.Exists(path))
        {
            return null;
        }

        byte[] input;
        using (var stream = File.OpenRead(path))
        {
            var length = stream.Length;
            if (length > (long)maximum + Magic.Length + NonceSize + TagSize) return null;
            input = new byte[checked((int)length)];
            stream.ReadExactly(input);
        }
        if (input.Length < Magic.Length + NonceSize + TagSize || !input.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            throw new VaultItemUnreadableException("The stored item is not in a known format");
        }

        var cipherLength = input.Length - Magic.Length - NonceSize - TagSize;
        var plaintext = new byte[cipherLength];

        try
        {
            using var aes = new AesGcm(_key, TagSize);
            aes.Decrypt(
                input.AsSpan(Magic.Length, NonceSize),
                input.AsSpan(Magic.Length + NonceSize, cipherLength),
                input.AsSpan(Magic.Length + NonceSize + cipherLength, TagSize),
                plaintext,
                AssociatedData(name));
        }
        catch (AuthenticationTagMismatchException)
        {
            _logger.LogWarning("A stored item could not be decrypted; it was damaged or stored under an earlier key");

            throw new VaultItemUnreadableException("The stored item could not be decrypted");
        }

        return plaintext;
    }

    public string? ReadString(string name) => Read(name) is { } bytes ? Encoding.UTF8.GetString(bytes) : null;

    public void Delete(string name)
    {
        File.Delete(PathOf(name));
    }

    /// <summary>The names of the items stored whose name starts with <paramref name="prefix"/>: all of one kind. A file no item can have the name of (a copy made by hand, say) is none.</summary>
    public IReadOnlyList<string> Names(string prefix) => !Directory.Exists(_directory) ? [] :
        [.. Directory.GetFiles(_directory, "*.bin").Select(file => Path.GetFileNameWithoutExtension(file)).Where(name => name.StartsWith(prefix, StringComparison.Ordinal) && IsName(name))];

    /// <summary>
    /// Deletes every item whose name starts with <paramref name="prefix"/> (all of one kind, such as an account's), but
    /// the one named <paramref name="except"/>, if given.
    /// </summary>
    public void DeleteAll(string prefix, string? except = null)
    {
        if (!Directory.Exists(_directory))
        {
            return;
        }

        var kept = except is null ? null : PathOf(except);
        foreach (var file in Directory.GetFiles(_directory, "*.bin"))
        {
            if (Path.GetFileNameWithoutExtension(file).StartsWith(prefix, StringComparison.Ordinal) && file != kept)
            {
                File.Delete(file);
            }
        }
    }

    /// <summary>
    /// Deletes every item whose name starts with <paramref name="prefix"/> but those named in <paramref name="except"/>:
    /// what is left over of a kind, of things that are no longer there.
    /// </summary>
    /// <returns>How many were deleted.</returns>
    public int DeleteAllBut(string prefix, IReadOnlyCollection<string> except)
    {
        if (!Directory.Exists(_directory))
        {
            return 0;
        }

        var kept = except.Select(PathOf).ToHashSet(StringComparer.Ordinal);
        var deleted = 0;
        foreach (var file in Directory.GetFiles(_directory, "*.bin"))
        {
            if (Path.GetFileNameWithoutExtension(file).StartsWith(prefix, StringComparison.Ordinal) && !kept.Contains(file))
            {
                File.Delete(file);
                deleted++;
            }
        }

        return deleted;
    }

    /// <summary>
    /// A 256-bit key of its own for one purpose (such as the change journal), kept in the vault and made on
    /// first use. Deleting the item (<see cref="Delete"/>) makes whatever was encrypted with it unreadable.
    /// </summary>
    public byte[] GetOrCreateKey(string name)
    {
        var existing = Read(name);
        if (existing is { Length: KeySize })
        {
            return existing;
        }

        var key = RandomNumberGenerator.GetBytes(KeySize);
        Write(name, key);

        return key;
    }

    private static byte[] AssociatedData(string name) => Encoding.UTF8.GetBytes("dadrive-vault:" + name);

    private static bool TryDecodeKey(string stored, out byte[] key)
    {
        key = [];
        try
        {
            key = Convert.FromBase64String(stored);
        }
        catch (FormatException)
        {
            return false;
        }

        return key.Length == KeySize;
    }

    private static bool HasStoredItems(string directory)
    {
        return Directory.Exists(directory) && Directory.EnumerateFiles(directory, "*.bin").Any();
    }

    private static void EnsurePrivateDirectory(string directory)
    {
        Directory.CreateDirectory(directory, PrivateDirectory);
        File.SetUnixFileMode(directory, PrivateDirectory);
    }

    private string PathOf(string name)
    {
        if (!IsName(name))
        {
            throw new ArgumentException("Item names are letters, digits, '-' and '_' only", nameof(name));
        }

        return Path.Combine(_directory, name + ".bin");
    }

    private static bool IsName(string name) => name.Length > 0 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
