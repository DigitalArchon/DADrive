// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Cryptography.Pgp;
using Proton.Drive.Sdk.Sync.Client;
using Proton.Drive.Sdk.Sync.Client.Contracts;
using Proton.Drive.Sdk.Sync.Client.Cryptography;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// The one place where both of Proton's clients (its Windows sync client and the Drive SDK) learn which keys
/// belong to an email address, narrowed to keys DA Drive can actually trust.
/// </summary>
/// <remarks>
/// <para>
/// Proton's provider answers from what the server lists. For your own addresses that includes keys that did not
/// unlock (a server can list a key of its own that you could never have made) and, for anyone else, the keys the
/// server's key directory returns, unverified ones included. Every signature check in both clients gets its keys
/// here, so a server that can add a key here can make anything look signed by you.
/// </para>
/// <para>Here, a key counts only if it is yours and unlocked with your user key:</para>
/// <list type="bullet">
/// <item>your addresses' keys that unlocked (with the patched provider, that also means the key's token carried a
/// valid signature by your user key, so a key the server made and encrypted to you does not count);</item>
/// <item>the primary key of an address is always one of those, whichever key the server marked primary;</item>
/// <item>emails are compared trimmed and without regard to case, the one way everywhere (<see cref="AddressName"/>:
/// the server could otherwise spell yours differently and so reach its key directory);</item>
/// <item>someone else's keys only for what they share with the user (read within <see cref="ForSharedContent"/>),
/// and only those DA Drive pinned when it first met the address (<see cref="PinnedKeys"/>); in the user's own Drive
/// only the keys proven an editor's of one of the user's shares (<see cref="ProveMembers"/>; the key, not every key
/// pinned for the editor's address): otherwise a server could make an item in it look signed by a key it lists for
/// some address of its choosing (review of 6 December, finding 3; Proton's Windows client takes the listed keys
/// everywhere);</item>
/// <item>a key you marked compromised is never used to check a signature (anyone who stole it could sign), and the
/// primary key, which new things are encrypted to and signed with, is one marked neither compromised nor obsolete
/// where there is one.</item>
/// </list>
/// <para>
/// The marks come from the server, unsigned. Heeding them can only make DA Drive trust less: a server that marks a good
/// key compromised gets items held, which it could cause anyway. A server that hides a real compromise is not caught
/// here; that needs Proton's Key Transparency (out of scope).
/// </para>
/// </remarks>
/// <param name="directory">Proton's key directory, for others' keys; none in tests that need no one else's.</param>
/// <param name="pins">Others' keys as first seen; none in tests that need no one else's.</param>
internal sealed class TrustedAddressKeys(IAddressKeyProvider proton, IAddressApiClient addresses, IKeyApiClient? directory = null, PinnedKeys? pins = null) : IAddressKeyProvider
{
    /// <summary>Set for the reads of what others share with the user, and everything those reads do (it flows with them).</summary>
    private static readonly AsyncLocal<bool> SharedContent = new();

    /// <summary>
    /// What is read until the result is disposed is content others share with the user: signatures in it are checked
    /// against the pinned keys of the addresses they are made in. Nothing of the user's own Drive is to be read in it.
    /// </summary>
    public static IDisposable ForSharedContent()
    {
        var was = SharedContent.Value;
        SharedContent.Value = true;

        return new Restore(was);
    }

    private sealed class Restore(bool was) : IDisposable
    {
        public void Dispose() => SharedContent.Value = was;
    }

    // Proton's key flags (as in its web app): the key is not compromised, so signatures by it count; the key is not
    // obsolete, so things may be encrypted to it. Proton's C# enum gives a third flag the value 3, so plain numbers here.
    private const int NotCompromised = 1;
    private const int NotObsolete = 2;

    private readonly SemaphoreSlim _listing = new(1, 1);
    private Listing? _own;

    /// <summary>Set while the user's shares are being looked through for editors: what that reads does not start another look.</summary>
    private static readonly AsyncLocal<bool> Proving = new();

    /// <summary>
    /// At most one look through the user's shares a minute, whatever a server plants signed in others' names (a look
    /// goes through them twice at most: <see cref="MostPasses"/>).
    /// </summary>
    public TimeSpan ProofsApart { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long a read of an item waits for a look through the user's shares that it started. The look goes on after
    /// that, and what it proves is used from then on (held items are read again: <see cref="PinnedKeys.MembersChanged"/>);
    /// waiting longer could wait for ever, if the look itself needs the item that read is still reading.
    /// </summary>
    private static readonly TimeSpan ProofWait = TimeSpan.FromSeconds(30);

    /// <summary>How long one look may go on at most (each request in it has its own limits too); the next may start then.</summary>
    private static readonly TimeSpan LookLimit = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _proving = new(1, 1);

    /// <summary>When the last look started (<see cref="Environment.TickCount64"/>), or none yet.</summary>
    private long _provedMs = long.MinValue / 2;

    /// <summary>
    /// The next look may start at once, not a minute after the last: the user changed what counts (made someone an editor,
    /// turned the checking of roles on), and the held items are about to be read again.
    /// </summary>
    /// <remarks>
    /// Said while a look is under way, that look goes through the shares once more when it ends: it may have read the
    /// share in question before the change, and the read that asks next would find a look taken and wait for the
    /// hourly one (review of 1.0.0-beta.3).
    /// </remarks>
    public void LookAgainSoon()
    {
        Interlocked.Exchange(ref _provedMs, long.MinValue / 2);
        lock (_unproven)
        {
            _unproven.Clear();
        }

        lock (_passes)
        {
            if (_proving.CurrentCount == 0)
            {
                _again = true;
            }
        }
    }

    /// <summary>
    /// Set while a look is under way, by <see cref="LookAgainSoon"/> or by a read that found the look taken: the look
    /// goes through the shares once more when it ends (it may have read the share in question before what the read
    /// is about came to be). Read and set under <see cref="_passes"/>, as the look's end is decided, so that none is
    /// set just as the look ends and lost.
    /// </summary>
    private bool _again;

    private readonly Lock _passes = new();

    /// <summary>Takes the look if none is under way; one under way is asked to go through the shares once more.</summary>
    private bool TakeLookOrAskAgain()
    {
        lock (_passes)
        {
            if (_proving.Wait(0))
            {
                return true;
            }

            _again = true;

            return false;
        }
    }

    /// <summary>
    /// Looks through the user's shares now, in the background, whatever the wait since the last look; one under way looks
    /// once more when it ends. Nothing before the Drive is open (<see cref="ProveMembers"/> not set yet).
    /// </summary>
    /// <remarks>
    /// Not counted as the look of this minute: the next read of an item signed by someone not proven may start one of
    /// its own at once. Counted, someone who accepted just after the setting was turned on had their first file held,
    /// with nothing to look again until the held items' hourly reading (found by the lab run of the review of beta.3).
    /// </remarks>
    public void LookNow()
    {
        LookAgainSoon();
        if (ProveMembers is not { } prove || !TakeLookOrAskAgain())
        {
            return;
        }

        var flowed = Proving.Value;
        try
        {
            Proving.Value = true;
            _ = LookAsync(prove);
        }
        catch
        {
            _proving.Release();
            throw;
        }
        finally
        {
            Proving.Value = flowed;
        }
    }

    /// <summary>How many times one look goes through the shares at most, asked again while it was under way.</summary>
    private const int MostPasses = 2;

    /// <summary>
    /// Addresses a look did not prove, with when one of their signatures may start another and how long it waited last:
    /// twice as long each time, from <see cref="ProofsApart"/> up to an hour. An item signed in a name that will never be
    /// proven (a stranger's, or a former editor never proven) started a look, two requests for each item the user
    /// shares, every minute it was read (review of 10 December).
    /// </summary>
    private readonly Dictionary<string, (long NextMs, long WaitedMs)> _unproven = new(StringComparer.Ordinal);

    private static readonly TimeSpan LongestUnprovenWait = TimeSpan.FromHours(1);

    private const int MostUnproven = 1000;

    /// <summary>
    /// Looks through the user's own shares for who is proven an editor of one, and pins it (<see cref="PinnedKeys.MarkMember"/>);
    /// set once the account's Drive is open (<see cref="ProtonDriveSharing.ProveMembersAsync"/>). Started when an item in
    /// the user's Drive is signed by someone not yet proven one, so that an editor's change reads as soon as it comes.
    /// </summary>
    public Func<CancellationToken, Task>? ProveMembers { get; set; }

    public async Task<Address> GetAddressAsync(string addressId, CancellationToken cancellationToken)
    {
        var own = await OwnAddressesAsync(cancellationToken).ConfigureAwait(false);

        return Trusted(await proton.GetAddressAsync(addressId, cancellationToken).ConfigureAwait(false), own.Flags);
    }

    public async Task<Address> GetUserDefaultAddressAsync(CancellationToken cancellationToken)
    {
        var own = await OwnAddressesAsync(cancellationToken).ConfigureAwait(false);

        return Trusted(await proton.GetUserDefaultAddressAsync(cancellationToken).ConfigureAwait(false), own.Flags);
    }

    public async Task<IReadOnlyCollection<AddressKey>> GetAddressKeysAsync(IReadOnlyCollection<string> addressIds, CancellationToken cancellationToken)
    {
        var keys = await proton.GetAddressKeysAsync(addressIds, cancellationToken).ConfigureAwait(false);

        return [.. keys.Where(k => k.PrivateKeyIsUnlocked)];
    }

    public async Task<IReadOnlyList<PgpPublicKey>> GetPublicKeysForEmailAddressAsync(string emailAddress, CancellationToken cancellationToken)
    {
        var own = await OwnAddressesAsync(cancellationToken).ConfigureAwait(false);
        var ids = own.Addresses.Where(a => AddressName.Same(a.Email, emailAddress)).Select(a => a.Id).ToList();
        if (ids.Count == 0)
        {
            // Someone else's address: in what they share with the user, the keys pinned for it; in the user's own Drive,
            // only those of them proven an editor's of one of the user's shares.
            if (SharedContent.Value)
            {
                return [.. (await OthersKeysAsync(emailAddress, cancellationToken, kept: true).ConfigureAwait(false)).Select(k => k.Key)];
            }

            if (!await IsMemberAsync(emailAddress, cancellationToken).ConfigureAwait(false))
            {
                return [];
            }

            var proven = pins!.MemberKeys(emailAddress);

            return [.. (await OthersKeysAsync(emailAddress, cancellationToken, kept: true).ConfigureAwait(false)).Select(k => k.Key).Where(k => proven.Contains(OpenPgpPackets.Fingerprint(k), StringComparer.Ordinal))];
        }

        var keys = await GetAddressKeysAsync(ids, cancellationToken).ConfigureAwait(false);

        return [.. keys.Where(k => Has(own.Flags, k.Id, NotCompromised)).Select(k => k.PrivateKey.ToPublic())];
    }

    /// <summary>
    /// The keys of someone else's Proton address that DA Drive trusts: those Proton lists as the address's own (not ones
    /// of another provider's, unverified) and not compromised, and pinned for it (<see cref="PinnedKeys"/>); each with
    /// whether things may be encrypted to it (not obsolete). None for one of the user's own addresses.
    /// </summary>
    /// <param name="kept">
    /// What the key directory listed in the last ten minutes will do (a signature being read: there are eight to a
    /// file). Otherwise it is asked now: before anything is written, shared or shown as checked, a change of keys is
    /// to be seen at once.
    /// </param>
    public async Task<IReadOnlyList<(PgpPublicKey Key, bool ForEncryption)>> OthersKeysAsync(string email, CancellationToken cancellationToken, bool kept = false)
    {
        if (directory is null || pins is null)
        {
            return [];
        }

        var own = await OwnAddressesAsync(cancellationToken).ConfigureAwait(false);
        if (own.Addresses.Any(a => AddressName.Same(a.Email, email)))
        {
            return [];
        }

        if (await ListedAsync(email, kept, cancellationToken).ConfigureAwait(false) is not { } entries)
        {
            // Not an address Proton knows (its answer: 33102), or no answer: no keys, so nothing is taken as theirs.
            return [];
        }

        var trusted = pins.Trusted(email, [.. entries.Select(e => e.Key)]);

        return [.. entries.Where(e => trusted.Contains(e.Key))];
    }

    /// <summary>How long what Proton's key directory listed for an address is used again without asking.</summary>
    private static readonly TimeSpan ListedFor = TimeSpan.FromMinutes(10);

    /// <summary>Addresses whose listed keys are kept at most; beyond that, all are asked for anew.</summary>
    private const int MostListed = 1000;

    /// <summary>How long "no answer" from the key directory stands for the signatures read meanwhile: until the next look may start (a minute).</summary>
    private TimeSpan NoAnswerFor => ProofsApart;

    private readonly SemaphoreSlim _asking = new(1, 1);
    private readonly Dictionary<string, (long AtMs, IReadOnlyList<(PgpPublicKey Key, bool ForEncryption)>? Keys)> _listed = new(StringComparer.Ordinal);

    /// <summary>
    /// The keys Proton's key directory lists for an address as its own, not marked compromised; null if it gave no
    /// answer. An answer is kept for ten minutes for the signatures read in that time (Proton's own provider keeps it
    /// for the session): each asks here, eight times for one file, so a folder an editor filled asked the directory
    /// thousands of times (review of 10 December). What is trusted of the answer is decided each time (the pins may
    /// have changed). No answer is kept too, for a minute, for those reads: an editor whose address the directory
    /// no longer answers for, or a directory that refuses for a while, had every signature ask again, one after
    /// another (review of 1.0.0-beta.3). A read that is not of a signature always asks, and what it gets replaces
    /// what was kept.
    /// </summary>
    private async Task<IReadOnlyList<(PgpPublicKey Key, bool ForEncryption)>?> ListedAsync(string email, bool kept, CancellationToken cancellationToken)
    {
        var key = AddressName.Normalized(email);

        // What is kept is read without waiting for the directory's answer about another address.
        if (kept && Kept(key, out var known))
        {
            return known;
        }

        await _asking.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Asked meanwhile by the read before this one.
            if (kept && Kept(key, out known))
            {
                return known;
            }

            PublicKeyListResponse listed;
            try
            {
                listed = await directory!.GetActivePublicKeysAsync(email, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                Keep(key, null);

                return null;
            }

            var entries = new List<(PgpPublicKey Key, bool ForEncryption)>();
            foreach (var entry in listed.Address?.Keys ?? [])
            {
                if (((int)entry.Flags & NotCompromised) == 0 || string.IsNullOrEmpty(entry.PublicKey))
                {
                    continue;
                }

                try
                {
                    entries.Add((PgpPublicKey.Import(System.Text.Encoding.ASCII.GetBytes(entry.PublicKey), PgpEncoding.AsciiArmor), ((int)entry.Flags & NotObsolete) != 0));
                }
                catch (PgpException)
                {
                    // Not a key: left out.
                }
            }

            Keep(key, entries);

            return entries;
        }
        finally
        {
            _asking.Release();
        }
    }

    /// <summary>What the directory last said of an address, if that still stands: its keys, or (true, with null) no answer.</summary>
    private bool Kept(string key, out IReadOnlyList<(PgpPublicKey Key, bool ForEncryption)>? keys)
    {
        lock (_listed)
        {
            if (_listed.TryGetValue(key, out var known)
                && Environment.TickCount64 - known.AtMs < (known.Keys is null ? NoAnswerFor : ListedFor).TotalMilliseconds)
            {
                keys = known.Keys;

                return true;
            }
        }

        keys = null;

        return false;
    }

    private void Keep(string key, IReadOnlyList<(PgpPublicKey Key, bool ForEncryption)>? keys)
    {
        lock (_listed)
        {
            if (_listed.Count >= MostListed)
            {
                _listed.Clear();
            }

            _listed[key] = (Environment.TickCount64, keys);
        }
    }

    /// <summary>
    /// The keys Proton's key directory lists now for someone else's address, as its own and not compromised, without
    /// pinning them (none for one of the user's own addresses): to see whether one of them proves anything before the
    /// address is pinned as first met.
    /// </summary>
    public async Task<IReadOnlyList<PgpPublicKey>> ListedKeysAsync(string email, CancellationToken cancellationToken)
    {
        if (directory is null)
        {
            return [];
        }

        var own = await OwnAddressesAsync(cancellationToken).ConfigureAwait(false);
        if (own.Addresses.Any(a => AddressName.Same(a.Email, email)))
        {
            return [];
        }

        return [.. (await ListedAsync(email, kept: false, cancellationToken).ConfigureAwait(false) ?? []).Select(e => e.Key)];
    }

    /// <summary>
    /// Whether someone else's address is proven an editor of one of the user's shares; if not yet, the shares are looked
    /// through for it first, unless they were in the last minute, or are being now (a read meanwhile is not held up: an
    /// item it holds is read again once the look proves anyone).
    /// </summary>
    private async Task<bool> IsMemberAsync(string email, CancellationToken cancellationToken)
    {
        if (pins is null)
        {
            return false;
        }

        if (pins.IsMember(email))
        {
            return true;
        }

        var key = AddressName.Normalized(email);
        lock (_unproven)
        {
            if (_unproven.TryGetValue(key, out var unproven) && Environment.TickCount64 < unproven.NextMs)
            {
                return false;
            }
        }

        // (Not the look's own reads. And a read that finds a look under way asks it to go through the shares once more:
        // the look may have passed the share this item's signer is a member of before they became one.)
        if (ProveMembers is not { } prove || Proving.Value || !TakeLookOrAskAgain())
        {
            return false;
        }

        Task look;
        try
        {
            if (Environment.TickCount64 - Interlocked.Read(ref _provedMs) < ProofsApart.TotalMilliseconds)
            {
                _proving.Release();

                return false;
            }

            Interlocked.Exchange(ref _provedMs, Environment.TickCount64);
            Proving.Value = true;
            look = LookAsync(prove);
        }
        catch
        {
            _proving.Release();
            throw;
        }
        finally
        {
            Proving.Value = false;
        }

        try
        {
            await look.WaitAsync(ProofWait, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Still looking: what it proves is used from then on.
            return pins.IsMember(email);
        }

        if (pins.IsMember(email))
        {
            return true;
        }

        lock (_unproven)
        {
            if (_unproven.Count >= MostUnproven)
            {
                _unproven.Clear();
            }

            var waited = _unproven.TryGetValue(key, out var last)
                ? Math.Min(last.WaitedMs * 2, (long)LongestUnprovenWait.TotalMilliseconds)
                : (long)ProofsApart.TotalMilliseconds;
            _unproven[key] = (Environment.TickCount64 + waited, waited);
        }

        return false;
    }

    /// <summary>One look through the user's shares, on its own (not stopped with the read that started it); the next may start once it ends.</summary>
    private async Task LookAsync(Func<CancellationToken, Task> prove)
    {
        var released = false;
        try
        {
            await Task.Yield();
            using var limit = new CancellationTokenSource(LookLimit);
            for (var pass = 1; ; pass++)
            {
                lock (_passes)
                {
                    _again = false;
                }

                await prove(limit.Token).ConfigureAwait(false);

                // Whether to go through them once more is decided as the look is given up, under the one lock: a read
                // that finds the look taken is then sure of another pass, or finds it free.
                lock (_passes)
                {
                    if (!_again || pass >= MostPasses)
                    {
                        _proving.Release();
                        released = true;

                        return;
                    }
                }
            }
        }
        catch (Exception)
        {
            // Nobody proven by this look; the next may.
        }
        finally
        {
            if (!released)
            {
                lock (_passes)
                {
                    _proving.Release();
                }
            }
        }
    }

    /// <summary>Whether the keys listed for someone else's address changed since it was first met (and wait for the user's word).</summary>
    public bool ChangedFor(string email) => pins?.WithChangedKeys.Contains(AddressName.Normalized(email), StringComparer.Ordinal) == true;

    /// <summary>
    /// The user's own address of that email, with its unlocked keys only and a usable primary key (as
    /// <see cref="GetAddressAsync"/> gives it); null if it is not one of the user's.
    /// </summary>
    public async Task<Address?> OwnAddressAsync(string email, CancellationToken cancellationToken)
    {
        var own = await OwnAddressesAsync(cancellationToken).ConfigureAwait(false);
        var match = own.Addresses.FirstOrDefault(a => AddressName.Same(a.Email, email));

        return match.Id is { } id ? await GetAddressAsync(id, cancellationToken).ConfigureAwait(false) : null;
    }

    public void ClearUserAddressesCache()
    {
        _own = null;
        proton.ClearUserAddressesCache();
    }

    /// <summary>Whether the key has the flag; a key the listing did not mention has none.</summary>
    private static bool Has(IReadOnlyDictionary<string, int> flags, string keyId, int flag) =>
        flags.TryGetValue(keyId, out var keyFlags) && (keyFlags & flag) != 0;

    /// <summary>
    /// The address with only its unlocked keys, and an unlocked one as its primary key: the one the server marked primary
    /// if it is marked neither compromised nor obsolete, otherwise the first that is, otherwise (none is) as before.
    /// </summary>
    private static Address Trusted(Address address, IReadOnlyDictionary<string, int> flags)
    {
        var marked = address.Keys[address.PrimaryKeyIndex];
        var keys = address.Keys.Where(k => k.PrivateKeyIsUnlocked).ToList();
        if (keys.Count == 0)
        {
            throw new UnknownUserAddressException(address.Id);
        }

        bool Usable(AddressKey key) => Has(flags, key.Id, NotCompromised) && Has(flags, key.Id, NotObsolete);

        var primary = keys.Contains(marked) && Usable(marked)
            ? marked
            : keys.FirstOrDefault(Usable) ?? (keys.Contains(marked) ? marked : keys[0]);

        return address with { Keys = keys.AsReadOnly(), PrimaryKeyIndex = keys.IndexOf(primary) };
    }

    private async Task<Listing> OwnAddressesAsync(CancellationToken cancellationToken)
    {
        if (_own is { } known)
        {
            return known;
        }

        await _listing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_own is null)
            {
                var response = await addresses.GetAddressesAsync(cancellationToken).ThrowOnFailure().ConfigureAwait(false);
                _own = new Listing(
                    [.. response.Addresses.Select(a => (a.Id, a.EmailAddress))],
                    response.Addresses.SelectMany(a => a.Keys).GroupBy(k => k.Id).ToDictionary(g => g.Key, g => (int)g.First().Flags));
            }

            return _own;
        }
        finally
        {
            _listing.Release();
        }
    }

    /// <summary>The user's own addresses, and the flags of each of their keys by key ID, as listed once.</summary>
    private sealed record Listing(IReadOnlyList<(string Id, string Email)> Addresses, IReadOnlyDictionary<string, int> Flags);
}
