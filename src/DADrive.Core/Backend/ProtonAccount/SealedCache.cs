// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using DADrive.Secrets;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>Bounded, replaceable slots in the encrypted vault. A slot collision is a miss.
/// The account, purpose, revision and byte range are bound inside the authenticated envelope.
/// Only put bytes here after signature verification. Always recheck the remote revision first.</summary>
internal sealed class SealedCache(SecretVault vault, string account, string purpose, int slots, Func<bool>? enabled = null)
{
    internal const string Prefix = "verified-cache-";
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(SecretVault, string), byte> Busy = new();

    // A clear retires existing readers even if the user immediately enables caching again.
    // Keep the slot reserved until a write racing the clear has removed its own output.
    private sealed class Epoch { internal long Number; }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SecretVault, Epoch> Epochs = new();
    private readonly long _generation = Volatile.Read(ref Epochs.GetOrCreateValue(vault).Number);
    private bool Current => _generation == Volatile.Read(ref Epochs.GetOrCreateValue(vault).Number) && enabled?.Invoke() != false;

    internal static void Clear(SecretVault vault)
    {
        Interlocked.Increment(ref Epochs.GetOrCreateValue(vault).Number);
        vault.DeleteAll(Prefix);
    }

    private (string Name, byte[] Tag) Slot(string identity)
    {
        var tag = SHA256.HashData(Encoding.UTF8.GetBytes($"{account.Length}/{account}/{purpose}/{identity}"));
        var hash = BitConverter.ToUInt32(tag);
        // Keep adjacent blocks of one file in separate slots.
        if (purpose == "blocks" && identity.Split('/') is [.., var index, _, _] && uint.TryParse(index, out var number))
            hash = unchecked(BitConverter.ToUInt32(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('/', identity.Split('/')[..^3])))) + number);
        return ($"{Prefix}{purpose}-{hash % slots}", tag);
    }

    public byte[]? Read(string identity, int maximum)
    {
        var (name, tag) = Slot(identity);
        if (!Current || !Busy.TryAdd((vault, name), 0)) return null;
        try
        {
            var data = vault.ReadLimited(name, maximum + tag.Length);
            if (!Current || data is null || !data.AsSpan().StartsWith(tag)) return null;
            return data[tag.Length..];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or VaultItemUnreadableException) { return null; }
        finally { Busy.TryRemove((vault, name), out _); }
    }

    public void Write(string identity, byte[] bytes)
    {
        if (bytes.Length is 0 or > 4194304) return;
        var (name, tag) = Slot(identity);
        if (!Current || !Busy.TryAdd((vault, name), 0)) return;
        try
        {
            var data = new byte[tag.Length + bytes.Length];
            tag.CopyTo(data, 0);
            bytes.CopyTo(data, tag.Length);
            vault.Write(name, data);
            if (!Current) vault.Delete(name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Optional, including on a full disk. */ }
        finally { Busy.TryRemove((vault, name), out _); }
    }
}
