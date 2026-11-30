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
    /// The most files (counting each file inside a removed folder, and the folder itself) that may be removed
    /// in one direction within <see cref="Window"/> without asking.
    /// </summary>
    public int Threshold { get; init; } = 100;

    public TimeSpan Window { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// After the user lets a held mass removal go ahead, the rest of the same burst is not asked about again.
    /// The burst counts as over once no removal has been asked for in this long.
    /// </summary>
    public TimeSpan QuietPeriod { get; init; } = TimeSpan.FromMinutes(5);
}

/// <summary>A mass removal in one direction, held until the user answers.</summary>
/// <param name="ItemsHeld">How many removals the engine has asked for and been refused since the brake engaged.</param>
/// <param name="FilesHeld">How many files those removals involve, counting the contents of folders (each folder counted up to the threshold).</param>
/// <param name="Replaced">How many of the items held are files that would be replaced by another version rather than removed.</param>
public sealed record HeldMassRemoval(RemovalDirection Direction, int ItemsHeld, int FilesHeld, DateTime HeldSinceUtc, int Replaced = 0);

/// <summary>One removal the brake knows of: the item's key, how many files it counts for, and when it was let through or held.</summary>
public sealed record BrakeEntry(string Key, int Weight, DateTime AtUtc);

/// <summary>
/// What one direction's brake knows, kept across restarts: the removals let through in the current window, those held,
/// whether it holds everything until the user answers, and until when a released burst goes on.
/// </summary>
public sealed record RemovalBrakeState(
    IReadOnlyList<BrakeEntry> Admitted,
    IReadOnlyList<BrakeEntry> Held,
    DateTime? HeldSinceUtc,
    DateTime? ReleasedUntilUtc,
    bool HoldingAll = false)
{
    public static readonly RemovalBrakeState Empty = new([], [], null, null);
}

/// <summary>
/// Counts removals in one direction, and files replaced by another version, and stops them once too many come in a
/// short time. Each is known by a key (the ID of the item), so the engine retrying a refused one is not counted twice.
/// </summary>
/// <remarks>Not thread-safe on its own; <see cref="RemovalGate"/> calls it under a lock.</remarks>
internal sealed class RemovalBrake
{
    /// <summary>Starts the key of a replacement (a file given another version), as against a removal.</summary>
    public const string ReplacementPrefix = "replace:";

    private readonly RemovalDirection _direction;
    private readonly Dictionary<string, (DateTime At, int Weight)> _admitted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (DateTime At, int Weight)> _held = new(StringComparer.Ordinal);
    private DateTime _heldSince;
    private DateTime _releasedUntil = DateTime.MinValue;

    /// <summary>Every removal is held until the user answers, however few (what was held before is not known).</summary>
    private bool _holdingAll;

    public RemovalBrake(RemovalDirection direction, RemovalBrakeOptions options)
    {
        _direction = direction;
        Options = options;
    }

    public RemovalDirection Direction => _direction;

    /// <summary>When the brake engages. Changing it keeps what was let through and what is held.</summary>
    public RemovalBrakeOptions Options { get; set; }

    /// <summary>Goes up whenever anything worth keeping changes.</summary>
    public int Version { get; private set; }

    public bool IsEngaged => _held.Count > 0 || _holdingAll;

    public HeldMassRemoval? Held => _held.Count > 0
        ? new HeldMassRemoval(_direction, _held.Count, _held.Values.Sum(h => h.Weight), _heldSince, _held.Keys.Count(k => k.StartsWith(ReplacementPrefix, StringComparison.Ordinal)))
        : null;

    /// <summary>The largest weight worth computing: anything above it engages the brake on its own.</summary>
    public int WeightCap => Options.Threshold + 1;

    public RemovalBrakeState Export() => new(
        [.. _admitted.Select(a => new BrakeEntry(a.Key, a.Value.Weight, a.Value.At))],
        [.. _held.Select(h => new BrakeEntry(h.Key, h.Value.Weight, h.Value.At))],
        _held.Count > 0 ? _heldSince : null,
        _releasedUntil == DateTime.MinValue ? null : _releasedUntil,
        _holdingAll);

    /// <summary>Takes up what was kept: the brake is as it was when that was saved.</summary>
    public void Restore(RemovalBrakeState state)
    {
        _admitted.Clear();
        _held.Clear();
        foreach (var entry in state.Admitted)
        {
            _admitted[entry.Key] = (entry.AtUtc, Math.Max(entry.Weight, 0));
        }

        foreach (var entry in state.Held)
        {
            _held[entry.Key] = (entry.AtUtc, Math.Max(entry.Weight, 1));
        }

        _heldSince = state.HeldSinceUtc ?? (_held.Count > 0 ? _held.Values.Min(h => h.At) : default);
        _releasedUntil = state.ReleasedUntilUtc ?? DateTime.MinValue;
        _holdingAll = state.HoldingAll;
        Version++;
    }

    /// <summary>From now until the user answers, every removal is held.</summary>
    public void HoldAll()
    {
        _holdingAll = true;
        Version++;
    }

    /// <summary>Decides without needing the weight, when that is possible. Null means: weigh it and call <see cref="Admit"/>.</summary>
    public bool? TryDecideWithoutWeight(string key, DateTime now)
    {
        Prune(now);

        if (_admitted.ContainsKey(key))
        {
            // Asked again (the engine retries): the answer stays yes.
            return true;
        }

        if (now <= _releasedUntil)
        {
            // The user let this burst go ahead; it is still going.
            _releasedUntil = now + Options.QuietPeriod;
            _admitted[key] = (now, 0);
            Version++;

            return true;
        }

        if (IsEngaged)
        {
            if (!_held.ContainsKey(key))
            {
                if (_held.Count == 0)
                {
                    _heldSince = now;
                }

                _held[key] = (now, 1);
                Version++;
            }

            return false;
        }

        return null;
    }

    /// <summary>Lets the removal go ahead, or engages the brake.</summary>
    public bool Admit(string key, int weight, DateTime now)
    {
        var decided = TryDecideWithoutWeight(key, now);
        if (decided is not null)
        {
            if (decided == false && _held.TryGetValue(key, out var held) && held.Weight < weight)
            {
                _held[key] = (held.At, weight);
                Version++;
            }

            return decided.Value;
        }

        var recent = _admitted.Values.Sum(a => a.Weight);
        if (recent + weight <= Options.Threshold)
        {
            _admitted[key] = (now, weight);
            Version++;

            return true;
        }

        _held[key] = (now, weight);
        _heldSince = now;
        Version++;

        return false;
    }

    /// <summary>The user's "yes, go ahead": what is held goes through, and so does the rest of this burst.</summary>
    public void Release(DateTime now)
    {
        foreach (var key in _held.Keys)
        {
            _admitted[key] = (now, 0);
        }

        _held.Clear();
        _holdingAll = false;
        _releasedUntil = now + Options.QuietPeriod;
        Version++;
    }

    private void Prune(DateTime now)
    {
        if (_releasedUntil != DateTime.MinValue && now > _releasedUntil)
        {
            // The released burst is over: start counting afresh.
            _releasedUntil = DateTime.MinValue;
            _admitted.Clear();
            Version++;

            return;
        }

        if (_admitted.Count == 0)
        {
            return;
        }

        var cutoff = now - Options.Window;
        foreach (var key in _admitted.Where(a => a.Value.At < cutoff).Select(a => a.Key).ToList())
        {
            _admitted.Remove(key);
            Version++;
        }
    }
}
