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
        /// The keys of the address proven an editor's of one of the user's own shares, by fingerprint: the user's key
        /// signed what invited it, to this key, and this key signed the acceptance. Only these are trusted for what the
        /// address signs in the user's Drive, anywhere in it (a file it made, moved out of the shared folder, still
        /// reads): another key pinned for the address proves nothing, as a server chooses what it lists the first time
        /// an address is met (review of 10 December: with a real editor's key and one of its own listed for an address
        /// of its choosing, and that editor's signatures shown under it, its own key counted). Kept once proven, also
        /// after the address is taken off the share: what it made while it was an editor stays readable (the owner's
        /// choice, 9 December 2026; Proton does not change a share's keys when someone is removed, so they could still
        /// read it). A record of 1.0.0-beta.2 said only that the address was proven: it is proven again.
        /// </summary>
        public List<string> MemberKeys { get; init; } = [];

        /// <summary>
        /// The user's shares (by ID) the address may edit on the user's word: DA Drive made it an editor of them (invited
        /// it as one, or made it one), or the user said so when asked. Whether a member is an editor is otherwise the
        /// server's word: nothing signed says which. Heeded only with <see cref="CheckRoles"/> on; kept either way, so
        /// that it can be turned on later. Never taken away (as a proven editor stays proven after removal).
        /// </summary>
        public List<string> EditorOf { get; init; } = [];

        /// <summary>The user's shares the user said the address is not an editor of, when asked: not asked again.</summary>
        public List<string> NotEditorOf { get; init; } = [];
    }

    private sealed class Stored
    {
        public int V { get; init; }

        public Dictionary<string, Entry> Keys { get; init; } = [];
    }

    private readonly Lock _lock = new();
    private Dictionary<string, Entry>? _byEmail;

    /// <summary>
    /// The user's setting (off unless turned on): someone proven an editor counts as one only where DA Drive made them
    /// one, or the user said so (<see cref="Entry.EditorOf"/>). Otherwise the server could have a viewer the user
    /// invited, working with it, taken for an editor.
    /// </summary>
    public bool CheckRoles
    {
        get
        {
            lock (_lock)
            {
                return _checkRoles;
            }
        }

        set
        {
            lock (_lock)
            {
                if (_checkRoles == value)
                {
                    return;
                }

                _checkRoles = value;
            }

            MembersChanged?.Invoke(this, EventArgs.Empty);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private bool _checkRoles;

    /// <summary>Addresses proven to have signed as editors where DA Drive did not make them one, with the shares, waiting for the user's word.</summary>
    private readonly Dictionary<string, HashSet<string>> _askAbout = new(StringComparer.Ordinal);

    /// <summary>The addresses to ask the user about (<see cref="AskAboutEditor"/>), while <see cref="CheckRoles"/> is on.</summary>
    public IReadOnlyList<string> EditorsToConfirm
    {
        get
        {
            lock (_lock)
            {
                return _checkRoles ? [.. _askAbout.Keys.Order(StringComparer.Ordinal)] : [];
            }
        }
    }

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

    /// <summary>Whether a key of the address is proven an editor's of one of the user's own shares (<see cref="Entry.MemberKeys"/>).</summary>
    public bool IsMember(string email) => MemberKeys(email).Count > 0;

    /// <summary>
    /// The fingerprints of the address's keys proven an editor's of one of the user's own shares; with
    /// <see cref="CheckRoles"/> on, only if the user's word makes it an editor of one (<see cref="Entry.EditorOf"/>).
    /// </summary>
    public IReadOnlyCollection<string> MemberKeys(string email)
    {
        lock (_lock)
        {
            return Loaded().TryGetValue(Normalized(email), out var entry) && (!_checkRoles || entry.EditorOf.Count > 0) ? [.. entry.MemberKeys] : [];
        }
    }

    /// <summary>
    /// Whether the user's word makes the address an editor of the share (or of any of theirs: a proven editor's keys
    /// count Drive-wide); if not, and the user has not said otherwise, it is asked about. Always true with
    /// <see cref="CheckRoles"/> off.
    /// </summary>
    public bool EditorOnUsersWord(string email, string shareId)
    {
        bool ask;
        lock (_lock)
        {
            if (!_checkRoles)
            {
                return true;
            }

            var key = Normalized(email);
            if (Loaded().TryGetValue(key, out var entry) && entry.EditorOf.Count > 0)
            {
                return true;
            }

            if (entry?.NotEditorOf.Contains(shareId, StringComparer.Ordinal) == true)
            {
                return false;
            }

            if (!_askAbout.TryGetValue(key, out var shares))
            {
                _askAbout[key] = shares = new HashSet<string>(StringComparer.Ordinal);
            }

            ask = shares.Add(shareId);
        }

        if (ask)
        {
            logger.LogInformation("Someone Proton says is an editor of one of the user's shares, which DA Drive did not make them, is asked about");
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return false;
    }

    /// <summary>Notes that DA Drive made the address an editor of the share (it invited it as one, or made it one).</summary>
    public void GrantEditor(string email, string shareId)
    {
        bool asked;
        lock (_lock)
        {
            var known = Loaded();
            var key = Normalized(email);
            if (!known.TryGetValue(key, out var entry))
            {
                return;
            }

            asked = _askAbout.Remove(key);
            if (entry.EditorOf.Contains(shareId, StringComparer.Ordinal))
            {
                return;
            }

            entry.EditorOf.Add(shareId);
            entry.NotEditorOf.Remove(shareId);
            Save(known);
        }

        MembersChanged?.Invoke(this, EventArgs.Empty);
        if (asked)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// The user's answer about an address asked about (<see cref="EditorsToConfirm"/>): an editor of the shares Proton
    /// said, or not (not asked again for them). False if it was not asked about.
    /// </summary>
    public bool AnswerAboutEditor(string email, bool editor)
    {
        lock (_lock)
        {
            var known = Loaded();
            var key = Normalized(email);
            if (!_askAbout.Remove(key, out var shares) || !known.TryGetValue(key, out var entry))
            {
                return false;
            }

            var into = editor ? entry.EditorOf : entry.NotEditorOf;
            into.AddRange(shares.Where(s => !into.Contains(s, StringComparer.Ordinal)).Order(StringComparer.Ordinal));
            Save(known);
        }

        logger.LogInformation(editor ? "The user said someone is an editor of what they share" : "The user said someone is not an editor of what they share");
        Changed?.Invoke(this, EventArgs.Empty);
        if (editor)
        {
            MembersChanged?.Invoke(this, EventArgs.Empty);
        }

        return true;
    }

    /// <summary>
    /// Notes keys of an address, pinned for it already, as proven an editor's of one of the user's own shares. Whether
    /// any was newly noted.
    /// </summary>
    public bool MarkMember(string email, IReadOnlyCollection<string> fingerprints)
    {
        lock (_lock)
        {
            var known = Loaded();
            if (!known.TryGetValue(Normalized(email), out var entry))
            {
                return false;
            }

            var proven = fingerprints.Where(f => entry.Pinned.Contains(f, StringComparer.Ordinal) && !entry.MemberKeys.Contains(f, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).ToList();
            if (proven.Count == 0)
            {
                return false;
            }

            entry.MemberKeys.AddRange(proven);
            Save(known);
        }

        logger.LogInformation("A key of an address was proven an editor's of one of the user's shares: its signatures are trusted in the user's Drive");
        MembersChanged?.Invoke(this, EventArgs.Empty);

        return true;
    }

    /// <summary>Said when a key is newly trusted as an editor's of one of the user's shares: items it signed may be read now.</summary>
    public event EventHandler? MembersChanged;

    /// <summary>
    /// The user's word that an address's changed keys are the person's: they are pinned, and trusted from now on. If the
    /// person is proven an editor of one of the user's shares, as an editor's too: the user says these are the same
    /// person's, and nothing an editor signed when accepting could prove a key they made afterwards.
    /// </summary>
    public bool TrustChanged(string email)
    {
        bool member;
        lock (_lock)
        {
            var known = Loaded();
            if (!known.TryGetValue(Normalized(email), out var entry) || entry.Changed.Count == 0)
            {
                return false;
            }

            member = entry.MemberKeys.Count > 0;
            if (member)
            {
                entry.MemberKeys.AddRange(entry.Changed.Except(entry.MemberKeys, StringComparer.Ordinal).ToList());
            }

            entry.Pinned.AddRange(entry.Changed);
            entry.Changed.Clear();
            Save(known);
        }

        logger.LogInformation("Changed keys of an address were trusted on the user's word");
        Changed?.Invoke(this, EventArgs.Empty);
        if (member)
        {
            MembersChanged?.Invoke(this, EventArgs.Empty);
        }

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
