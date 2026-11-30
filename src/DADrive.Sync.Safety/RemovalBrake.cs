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
public sealed record HeldMassRemoval(RemovalDirection Direction, int ItemsHeld, int FilesHeld, DateTime HeldSinceUtc);

/// <summary>
/// Counts removals in one direction and stops them once too many come in a short time. Each removal is
/// known by a key (the ID of the item), so the engine retrying a refused removal is not counted twice.
/// </summary>
/// <remarks>Not thread-safe on its own; <see cref="RemovalGate"/> calls it under a lock.</remarks>
internal sealed class RemovalBrake
{
    private readonly RemovalDirection _direction;
    private readonly RemovalBrakeOptions _options;
    private readonly Dictionary<string, (DateTime At, int Weight)> _admitted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _held = new(StringComparer.Ordinal);
    private DateTime _heldSince;
    private DateTime _releasedUntil = DateTime.MinValue;

    public RemovalBrake(RemovalDirection direction, RemovalBrakeOptions options)
    {
        _direction = direction;
        _options = options;
    }

    public RemovalDirection Direction => _direction;

    public bool IsEngaged => _held.Count > 0;

    public HeldMassRemoval? Held => IsEngaged ? new HeldMassRemoval(_direction, _held.Count, _held.Values.Sum(), _heldSince) : null;

    /// <summary>The largest weight worth computing: anything above it engages the brake on its own.</summary>
    public int WeightCap => _options.Threshold + 1;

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
            _releasedUntil = now + _options.QuietPeriod;
            _admitted[key] = (now, 0);

            return true;
        }

        if (IsEngaged)
        {
            if (!_held.ContainsKey(key))
            {
                _held[key] = 1;
            }

            return false;
        }

        return null;
    }

    /// <summary>Lets the removal go ahead, or engages the brake.</summary>
    /// <param name="newlyEngaged">True if this removal is the one that engaged the brake.</param>
    public bool Admit(string key, int weight, DateTime now, out bool newlyEngaged)
    {
        newlyEngaged = false;

        var decided = TryDecideWithoutWeight(key, now);
        if (decided is not null)
        {
            if (decided == false && _held.TryGetValue(key, out var heldWeight) && heldWeight < weight)
            {
                _held[key] = weight;
            }

            return decided.Value;
        }

        var recent = _admitted.Values.Sum(a => a.Weight);
        if (recent + weight <= _options.Threshold)
        {
            _admitted[key] = (now, weight);

            return true;
        }

        _held[key] = weight;
        _heldSince = now;
        newlyEngaged = true;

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
        _releasedUntil = now + _options.QuietPeriod;
    }

    private void Prune(DateTime now)
    {
        if (_releasedUntil != DateTime.MinValue && now > _releasedUntil)
        {
            // The released burst is over: start counting afresh.
            _releasedUntil = DateTime.MinValue;
            _admitted.Clear();

            return;
        }

        if (_admitted.Count == 0)
        {
            return;
        }

        var cutoff = now - _options.Window;
        foreach (var key in _admitted.Where(a => a.Value.At < cutoff).Select(a => a.Key).ToList())
        {
            _admitted.Remove(key);
        }
    }
}
