// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;
using DADrive.Secrets;
using Microsoft.Extensions.Logging;
using Proton.Cryptography.Pgp;
using Proton.Drive.Sdk.Sync.Client;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// The keys of other people's Proton addresses as DA Drive first saw them, kept: what is shared with the user is checked
/// against these, not against whatever the server lists at the moment (trust on first use).
/// </summary>
/// <remarks>
/// <para>
/// Proton's key directory is the server's word. Without Proton's Key Transparency (out of scope) a server could list a
/// key of its own for anyone; pinning does not stop it doing so the first time an address is met, but it stops it
/// swapping a key in later, once the user has shared with that person: a key the address did not have when it was
/// first seen is not trusted, the address is said to have changed keys, and only the user's word (they have checked
/// with the person) adds it. Keys the address no longer lists are not used either: what is trusted is what is both
/// pinned and listed now.
/// </para>
/// <para>
/// Kept by fingerprint in the vault (encrypted), and outlives a session's end (a server that ends sessions cannot
/// reset it); deleted at sign-out with the account's other records. Rarely written: only when an address is first met,
/// or its keys change.
/// </para>
/// </remarks>
internal sealed class PinnedKeys(SecretVault? vault, ILogger logger)
{
    public const string ItemName = VaultRepositoryFactory.ItemPrefix + "pinned-keys";

    private const int Format = 1;

    private sealed class Entry
    {
        public List<string> Pinned { get; init; } = [];

        /// <summary>Keys listed for the address since that it did not have when it was first seen: not trusted until the user says so.</summary>
        public List<string> Changed { get; init; } = [];

        /// <summary>
        /// The user exchanged an invitation with the address: sent it one, or accepted one from it whose signature
        /// checked out. Only then are its keys trusted for what the user writes into folders it made.
        /// </summary>
        public bool Met { get; set; }

        /// <summary>
        /// Proven an editor of one of the user's own shares: the user's key signed what invited it, to a key pinned for
        /// it, and that key signed the acceptance. Its keys are then trusted for what it signs in the user's Drive,
        /// anywhere in it (a file it made, moved out of the shared folder, still reads). Kept once proven, also after
        /// it is taken off the share: what it made while it was an editor stays readable (the owner's choice, 9
        /// December 2026; Proton does not change a share's keys when someone is removed, so they could still read it).
        /// </summary>
        public bool Member { get; set; }
    }

    private sealed class Stored
    {
        public int V { get; init; }

        public Dictionary<string, Entry> Keys { get; init; } = [];
    }

    private readonly Lock _lock = new();
    private Dictionary<string, Entry>? _byEmail;

    /// <summary>Said when an address's keys are found changed, or trusted again.</summary>
    public event EventHandler? Changed;

    /// <summary>The addresses whose keys changed since they were first seen, waiting for the user's word.</summary>
    public IReadOnlyList<string> WithChangedKeys
    {
        get
        {
            lock (_lock)
            {
                return [.. Loaded().Where(e => e.Value.Changed.Count > 0).Select(e => e.Key).Order(StringComparer.Ordinal)];
            }
        }
    }

    /// <summary>
    /// Of the keys listed for an address now, the ones to trust: all of them the first time the address is met (and
    /// they are pinned), the pinned ones after that. Listed keys that are not pinned are noted as a change of keys.
    /// </summary>
    public IReadOnlyList<PgpPublicKey> Trusted(string email, IReadOnlyList<PgpPublicKey> listed)
    {
        if (listed.Count == 0)
        {
            return [];
        }

        var key = Normalized(email);
        var fingerprints = listed.Select(OpenPgpPackets.Fingerprint).ToList();
        bool said;
        List<PgpPublicKey> trusted;
        lock (_lock)
        {
            var known = Loaded();
            if (!known.TryGetValue(key, out var entry))
            {
                known[key] = new Entry { Pinned = [.. fingerprints.Distinct(StringComparer.Ordinal)] };
                Save(known);

                return listed;
            }

            trusted = [.. listed.Where((_, i) => entry.Pinned.Contains(fingerprints[i], StringComparer.Ordinal))];
            var unknown = fingerprints.Where(f => !entry.Pinned.Contains(f, StringComparer.Ordinal) && !entry.Changed.Contains(f, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).ToList();
            said = unknown.Count > 0;
            if (said)
            {
                entry.Changed.AddRange(unknown);
                Save(known);
                logger.LogWarning("Keys that were not there when an address was first met are listed for it now: not trusted until the user says so");
            }
        }

        if (said)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return trusted;
    }

    /// <summary>Whether the user exchanged an invitation with the address (<see cref="Entry.Met"/>).</summary>
    public bool IsMet(string email)
    {
        lock (_lock)
        {
            return Loaded().TryGetValue(Normalized(email), out var entry) && entry.Met;
        }
    }

    /// <summary>Notes that the user exchanged an invitation with an address whose keys are pinned already.</summary>
    public void MarkMet(string email)
    {
        lock (_lock)
        {
            var known = Loaded();
            if (known.TryGetValue(Normalized(email), out var entry) && !entry.Met)
            {
                entry.Met = true;
                Save(known);
            }
        }
    }

    /// <summary>Whether the address is proven an editor of one of the user's own shares (<see cref="Entry.Member"/>).</summary>
    public bool IsMember(string email)
    {
        lock (_lock)
        {
            return Loaded().TryGetValue(Normalized(email), out var entry) && entry.Member;
        }
    }

    /// <summary>Notes that an address whose keys are pinned already is proven an editor of one of the user's own shares.</summary>
    public void MarkMember(string email)
    {
        lock (_lock)
        {
            var known = Loaded();
            if (!known.TryGetValue(Normalized(email), out var entry) || entry.Member)
            {
                return;
            }

            entry.Member = true;
            Save(known);
        }

        logger.LogInformation("An address was proven an editor of one of the user's shares: its signatures are trusted in the user's Drive");
        MembersChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Said when an address is newly proven an editor of one of the user's shares: items it signed may be read now.</summary>
    public event EventHandler? MembersChanged;

    /// <summary>The user's word that an address's changed keys are the person's: they are pinned, and trusted from now on.</summary>
    public bool TrustChanged(string email)
    {
        lock (_lock)
        {
            var known = Loaded();
            if (!known.TryGetValue(Normalized(email), out var entry) || entry.Changed.Count == 0)
            {
                return false;
            }

            entry.Pinned.AddRange(entry.Changed);
            entry.Changed.Clear();
            Save(known);
        }

        logger.LogInformation("Changed keys of an address were trusted on the user's word");
        Changed?.Invoke(this, EventArgs.Empty);

        return true;
    }

    private static string Normalized(string email) => email.Trim().ToLowerInvariant();

    private Dictionary<string, Entry> Loaded()
    {
        if (_byEmail is { } known)
        {
            return known;
        }

        try
        {
            if (vault?.Read(ItemName) is { } bytes && JsonSerializer.Deserialize<Stored>(bytes) is { V: Format } stored)
            {
                return _byEmail = new Dictionary<string, Entry>(stored.Keys, StringComparer.Ordinal);
            }
        }
        catch (Exception ex) when (ex is VaultItemUnreadableException or IOException or JsonException)
        {
            // Met again as if for the first time: what changed meanwhile is not caught, nothing else is lost.
            logger.LogWarning("The record of others' keys could not be read ({ExceptionType}); starting a new one", ex.GetType().Name);
        }

        return _byEmail = new Dictionary<string, Entry>(StringComparer.Ordinal);
    }

    private void Save(Dictionary<string, Entry> known)
    {
        try
        {
            vault?.Write(ItemName, JsonSerializer.SerializeToUtf8Bytes(new Stored { V = Format, Keys = known }));
        }
        catch (IOException ex)
        {
            logger.LogWarning("The record of others' keys could not be written ({ExceptionType})", ex.GetType().Name);
        }
    }
}
