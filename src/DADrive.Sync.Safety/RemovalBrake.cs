// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.Safety;

/// <summary>Which side the engine is removing something from.</summary>
public enum RemovalDirection
{
    /// <summary>The engine is removing items from the Drive, because they are gone locally.</summary>
    ToDrive,

    /// <summary>The engine is removing items from the local folder, because they are gone from the Drive.</summary>
    ToLocal,
}

/// <summary>When the mass-removal brake engages.</summary>
public sealed record RemovalBrakeOptions
{
    /// <summary>
    /// The most files (counting each file inside a removed folder, and the folder itself, and each file replaced by
    /// another version) that may go in one direction, in one sync folder, within <see cref="Window"/> without asking.
    /// </summary>
    public int Threshold { get; init; } = 100;

    public TimeSpan Window { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The most that may go without asking within a day: ten times <see cref="Threshold"/>. Below the threshold in every
    /// window, a steady trickle would otherwise never be asked about (a hundred every ten minutes is fourteen thousand a day).
    /// </summary>
    public int DailyLimit => (int)Math.Min(int.MaxValue, Threshold * 10L);
}

/// <summary>A mass removal in one direction and one sync folder, held until the user answers.</summary>
/// <param name="ItemsHeld">How many removals the engine is asking for and being refused.</param>
/// <param name="FilesHeld">How many files those removals involve, counting the contents of folders (each folder counted up to the threshold).</param>
/// <param name="Replaced">How many of the items held are files that would be replaced by another version rather than removed.</param>
/// <param name="Shown">
/// Stands for exactly the removals shown (each item, and how many files it counts for): an answer that names it is for
/// those and no others. A count alone let other removals through when what was held changed under an open question: a
/// folder of hundreds held earlier and asked for again took the place of the one file shown (sync-failure review of
/// 6 December, item 184).
/// </param>
public sealed record HeldMassRemoval(RemovalDirection Direction, int FolderId, int ItemsHeld, int FilesHeld, DateTime HeldSinceUtc, int Replaced = 0, string Shown = "");

/// <summary>One removal let through: the item's key, how many files it counted for, and when.</summary>
public sealed record BrakeEntry(string Key, int Weight, DateTime AtUtc);

/// <summary>One removal held: the item's key, how many files it counts for, when it was held, and when the engine last asked for it.</summary>
/// <param name="AskedAtRunning">The folder's engine time (<see cref="RemovalGate.CountRunningTime"/>) when it was last asked for.</param>
/// <param name="Declined">The user said no: it stays held, and is no longer asked about.</param>
public sealed record HeldBrakeEntry(string Key, int Weight, DateTime HeldUtc, DateTime LastAskedUtc, TimeSpan AskedAtRunning = default, bool Declined = false);

/// <summary>
/// What one brake (one direction, one sync folder) knows, kept across restarts: the removals let through in the
/// current window, those held, and whether it holds everything until the user answers.
/// </summary>
public sealed record RemovalBrakeState(
    RemovalDirection Direction,
    int FolderId,
    IReadOnlyList<BrakeEntry> Admitted,
    IReadOnlyList<HeldBrakeEntry> Held,
    bool HoldingAll = false);

/// <summary>
/// Counts removals in one direction and one sync folder, and files replaced by another version, and stops them once
/// too many come in a short time. Each is known by a key (the ID of the item), so the engine retrying a refused one is
/// not counted twice.
/// </summary>
/// <remarks>
/// <para>
/// Once engaged, every further removal is weighed and held too, so that what the user is shown is what would go. The
/// user's answer lets through at most what was shown; counting then starts afresh, so what comes after is asked about
/// again once it passes the threshold.
/// </para>
/// <para>
/// A held removal the engine no longer asks for (the user put the files back, say) stops being shown after a while,
/// and is forgotten after a day of the folder's engine running without asking for it. Time the engine was not running
/// does not count (the computer off or asleep, the folder paused, signed out): the engine could not ask then, and a
/// hold must not lapse because the user paused on seeing it. Forgotten, it would count afresh if the engine asked for
/// it again: never more than the threshold goes without asking.
/// </para>
/// <para>
/// The user can also say no (<see cref="Decline"/>): those removals stay held, but are no longer asked about, and do not
/// keep the brake engaged; they are forgotten in the same way once the engine stops asking for them.
/// </para>
/// <para>Not thread-safe on its own; <see cref="RemovalGate"/> calls it under a lock.</para>
/// </remarks>
internal sealed class RemovalBrake
{
    /// <summary>Starts the key of a replacement (a file given another version), as against a removal.</summary>
    public const string ReplacementPrefix = "replace:";

    /// <summary>How long a held removal is shown after the engine last asked for it. The engine asks again every minute or so.</summary>
    internal static readonly TimeSpan ShownFor = TimeSpan.FromMinutes(15);

    /// <summary>What the daily limit counts over.</summary>
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);

    /// <summary>
    /// How long a removal let through is let through again unweighed when the engine asks for it again (it tries again
    /// one that did not go through): long enough for its tries, not so long that what was put into a folder since goes
    /// with it unweighed. Before, the yes stood for the day (third review, S45). After this it is weighed again, as it is
    /// now, without counting itself twice.
    /// </summary>
    internal static readonly TimeSpan YesStandsFor = TimeSpan.FromHours(1);

    /// <summary>How long a held removal the engine no longer asks for is kept, in time the folder's engine was running.</summary>
    internal static readonly TimeSpan KeptFor = TimeSpan.FromDays(1);

    private readonly Dictionary<string, (DateTime At, int Weight)> _admitted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HeldBrakeEntry> _held = new(StringComparer.Ordinal);

    /// <summary>Every removal is held until the user answers, however few (what was held before is not known).</summary>
    private bool _holdingAll;

    public RemovalBrake(RemovalDirection direction, int folderId, RemovalBrakeOptions options)
    {
        Direction = direction;
        FolderId = folderId;
        Options = options;
    }

    public RemovalDirection Direction { get; }

    public int FolderId { get; }

    /// <summary>When the brake engages. Changing it keeps what was let through and what is held.</summary>
    public RemovalBrakeOptions Options { get; set; }

    /// <summary>Goes up whenever anything worth saving at once changes (not when the engine merely asks again).</summary>
    public int Version { get; private set; }

    public bool IsEngaged => _holdingAll || _held.Values.Any(h => !h.Declined);

    /// <summary>Nothing worth keeping: no need to save it, or to keep it at all.</summary>
    public bool IsEmpty => _held.Count == 0 && _admitted.Count == 0 && !_holdingAll;

    /// <summary>The largest weight worth computing: anything above it engages the brake on its own.</summary>
    public int WeightCap => Options.Threshold + 1;

    /// <summary>What is held and still being asked for, to show the user; null if nothing is.</summary>
    public HeldMassRemoval? Held(DateTime now)
    {
        var shown = Shown(now).ToList();

        return shown.Count == 0
            ? null
            : new HeldMassRemoval(
                Direction,
                FolderId,
                shown.Count,
                shown.Sum(h => h.Weight),
                shown.Min(h => h.HeldUtc),
                shown.Count(h => h.Key.StartsWith(ReplacementPrefix, StringComparison.Ordinal)),
                TokenOf(shown));
    }

    /// <summary>What stands for a set of held removals: each item's key and weight, in a fixed order, hashed.</summary>
    private static string TokenOf(IEnumerable<HeldBrakeEntry> shown) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            string.Join('\n', shown.OrderBy(h => h.Key, StringComparer.Ordinal).Select(h => h.Key + "\t" + h.Weight.ToString(System.Globalization.CultureInfo.InvariantCulture))))))[..32];

    /// <summary>The removals shown now, if they are the ones the answer names (or the answer names none); otherwise null.</summary>
    private List<HeldBrakeEntry>? ShownAsAnswered(DateTime now, string? shownToken)
    {
        var shown = Shown(now).OrderBy(h => h.HeldUtc).ThenBy(h => h.Key, StringComparer.Ordinal).ToList();

        return shownToken is null || (shown.Count > 0 && TokenOf(shown) == shownToken) ? shown : null;
    }

    public RemovalBrakeState Export() => new(
        Direction,
        FolderId,
        [.. _admitted.Select(a => new BrakeEntry(a.Key, a.Value.Weight, a.Value.At))],
        [.. _held.Values],
        _holdingAll);

    /// <summary>Takes up what was kept: the brake is as it was when that was saved.</summary>
    public void Restore(RemovalBrakeState state)
    {
        _admitted.Clear();
        _held.Clear();
        foreach (var entry in state.Admitted ?? [])
        {
            _admitted[entry.Key] = (entry.AtUtc, Math.Max(entry.Weight, 0));
        }

        foreach (var entry in state.Held ?? [])
        {
            _held[entry.Key] = entry with { Weight = Math.Max(entry.Weight, 1) };
        }

        _holdingAll = state.HoldingAll;
        Version++;
    }

    /// <summary>
    /// From now until the user answers, every removal is held. No yes given before stands: it is of a record that may be
    /// older than what was held since. Kept through the hold, one went through again on a retry after the user's "keep
    /// them" (review of c844157, finding 5). What was let through is not counted on either: counting starts afresh at the
    /// user's answer in any case.
    /// </summary>
    public void HoldAll()
    {
        _admitted.Clear();
        _holdingAll = true;
        Version++;
    }

    /// <summary>The removals the user said no to that the engine still asks for.</summary>
    public int DeclinedCount(DateTime now) => _held.Values.Count(h => h.Declined && now - h.LastAskedUtc <= ShownFor);

    /// <summary>Decides without needing the weight, when that is possible. Null means: weigh it and call <see cref="Admit"/>.</summary>
    /// <param name="running">How long the folder's engine has run (<see cref="RemovalGate.CountRunningTime"/>).</param>
    public bool? TryDecideWithoutWeight(string key, DateTime now, TimeSpan running)
    {
        PruneAdmitted(now);

        // Held (or declined by the user) before anything else: no earlier yes outweighs that (review of c844157,
        // finding 5).
        if (_held.TryGetValue(key, out var held))
        {
            // Still wanted: it stays held, and shown. Not saved for this alone: a restart restores the time asked and
            // the engine time together, so nothing lapses for it.
            _held[key] = held with { LastAskedUtc = now, AskedAtRunning = running };

            return false;
        }

        // Asked again (the engine retries): the answer stays yes, for a while. Not while every removal is held: what was
        // let through is then of a record that may be older than what was held since, and the user is told that every
        // removal waits for them (review of 2e7d00a, finding 5).
        if (!_holdingAll && _admitted.TryGetValue(key, out var admitted) && now - admitted.At <= YesStandsFor)
        {
            return true;
        }

        return null;
    }

    /// <summary>
    /// The engine still asks for this removal, and is refused for another reason before the brake is asked: one held
    /// here stays held, as when the brake itself refuses it.
    /// </summary>
    public void StillAsked(string key, DateTime now, TimeSpan running)
    {
        if (_held.TryGetValue(key, out var held))
        {
            _held[key] = held with { LastAskedUtc = now, AskedAtRunning = running };
        }
    }

    /// <summary>Lets the removal go ahead, or holds it.</summary>
    public bool Admit(string key, int weight, DateTime now, TimeSpan running)
    {
        var decided = TryDecideWithoutWeight(key, now, running);
        if (decided is not null)
        {
            return decided.Value;
        }

        // One let through before and weighed again now counts once, as it is now.
        var recent = _admitted.Where(a => a.Key != key && a.Value.At >= now - Options.Window).Sum(a => (long)a.Value.Weight);
        var today = _admitted.Where(a => a.Key != key).Sum(a => (long)a.Value.Weight);
        if (!IsEngaged && recent + weight <= Options.Threshold && today + weight <= Options.DailyLimit)
        {
            _admitted[key] = (now, weight);
            Version++;

            return true;
        }

        _held[key] = new HeldBrakeEntry(key, weight, now, now, running);
        Version++;

        return false;
    }

    /// <summary>
    /// The user's "yes, go ahead" for what they were shown: at most <paramref name="count"/> held removals, those held
    /// longest first. Held removals the engine has stopped asking for, though it has been running, are forgotten too
    /// (it will not act on them; asked again later, they are counted afresh). Those it has not had the time to ask for
    /// again (the folder was paused, or DA Drive has just started) stay held: the user was not shown them now, so this
    /// answer is not for them. Counting then starts afresh.
    /// </summary>
    /// <param name="running">How long the folder's engine has run (<see cref="RemovalGate.CountRunningTime"/>).</param>
    /// <param name="shownToken">
    /// <see cref="HeldMassRemoval.Shown"/> as the user was shown it: only if what is held is still exactly that is anything
    /// let through. Null for an answer that names a count only.
    /// </param>
    /// <returns>How many were let through: none if nothing was held, or what is held is not what was shown.</returns>
    public int Release(DateTime now, int count, TimeSpan running, string? shownToken = null)
    {
        if (ShownAsAnswered(now, shownToken) is not { Count: > 0 } shown)
        {
            return 0;
        }

        foreach (var key in _admitted.Keys.ToList())
        {
            _admitted[key] = (_admitted[key].At, 0);
        }

        var released = shown.Take(Math.Max(count, 0)).ToList();
        foreach (var held in released)
        {
            _held.Remove(held.Key);
            _admitted[held.Key] = (now, 0);
        }

        foreach (var stale in _held.Values.Where(h => !h.Declined && now - h.LastAskedUtc > ShownFor && running - h.AskedAtRunning > ShownFor).ToList())
        {
            _held.Remove(stale.Key);
        }

        _holdingAll = false;
        Version++;

        return released.Count;
    }

    /// <summary>
    /// The user's "no, keep them" for what they were shown: at most <paramref name="count"/> held removals, those held
    /// longest first, stay held for as long as the engine asks for them, without asking the user again. Counting starts
    /// afresh for anything else.
    /// </summary>
    /// <param name="shownToken">As for <see cref="Release"/>.</param>
    /// <returns>How many were declined: none if nothing was held, or what is held is not what was shown.</returns>
    public int Decline(DateTime now, int count, string? shownToken = null)
    {
        var declined = (ShownAsAnswered(now, shownToken) ?? []).Take(Math.Max(count, 0)).ToList();
        if (declined.Count == 0)
        {
            return 0;
        }

        foreach (var held in declined)
        {
            _held[held.Key] = held with { Declined = true };
            _admitted.Remove(held.Key);
        }

        _holdingAll = false;
        Version++;

        return declined.Count;
    }

    /// <summary>The removals the user said no to are asked about again.</summary>
    /// <returns>How many.</returns>
    public int AskAgain()
    {
        var declined = _held.Values.Where(h => h.Declined).ToList();
        foreach (var held in declined)
        {
            _held[held.Key] = held with { Declined = false };
        }

        if (declined.Count > 0)
        {
            Version++;
        }

        return declined.Count;
    }

    /// <summary>Forgets the held removals the engine has not asked for in a day of its running.</summary>
    /// <param name="running">How long the folder's engine has run.</param>
    public void PruneHeld(TimeSpan running)
    {
        foreach (var key in _held.Values.Where(h => running - h.AskedAtRunning > KeptFor).Select(h => h.Key).ToList())
        {
            _held.Remove(key);
            Version++;
        }
    }

    private IEnumerable<HeldBrakeEntry> Shown(DateTime now) => _held.Values.Where(h => !h.Declined && now - h.LastAskedUtc <= ShownFor);

    private void PruneAdmitted(DateTime now)
    {
        // What went through is kept a day, for the daily limit; the window counts its own part of it.
        var cutoff = now - Day;
        foreach (var key in _admitted.Where(a => a.Value.At < cutoff).Select(a => a.Key).ToList())
        {
            _admitted.Remove(key);
            Version++;
        }
    }
}
