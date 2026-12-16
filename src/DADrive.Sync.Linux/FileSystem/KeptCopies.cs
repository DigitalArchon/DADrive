// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>Why Proton's engine kept a copy of an item under a name of its own.</summary>
public enum KeptCopyWhy
{
    /// <summary>Two items of one name met, one on each side (as when a folder is added over files that differ from the Drive's).</summary>
    NameClash,

    /// <summary>Removed on one side while changed on the other, or left alone in a folder removed on the other side: kept, at the top of the sync folder if its folder went.</summary>
    DeleteConflict,

    /// <summary>Changed here while the Drive had a newer version: this computer's version is kept beside the Drive's.</summary>
    EditConflict,
}

/// <summary>
/// What Proton's engine keeps of one sync folder under names of its own, told from what it does, not from names: each
/// name it makes for a copy is noted (<see cref="Named"/>), and the copy is known to be kept once the engine reports an
/// item of that name (<see cref="Took"/>), or once this computer's version was kept beside a download
/// (<see cref="KeptHere"/>). A name noted that no item takes is forgotten among the oldest.
/// </summary>
public sealed class KeptCopies
{
    /// <summary>The most names noted and not yet taken; past that, the oldest go.</summary>
    internal const int MostNamed = 1000;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, (KeptCopyWhy Why, string Own)> _named = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    /// <summary>A copy was kept for sure: where it is (in full), why, and the item's own name.</summary>
    public event Action<string, KeptCopyWhy, string>? Kept;

    /// <summary>The engine made a name for a copy it is to keep.</summary>
    public void Named(string own, string made, KeptCopyWhy why)
    {
        lock (_lock)
        {
            if (_named.TryAdd(made, (why, own)))
            {
                _order.Enqueue(made);
            }

            while (_order.Count > MostNamed)
            {
                _named.Remove(_order.Dequeue());
            }
        }
    }

    /// <summary>The engine reports an item of this name: if the name was made for a copy, the copy is kept, and why.</summary>
    public (KeptCopyWhy Why, string Own)? Took(string name)
    {
        lock (_lock)
        {
            // Left in the queue: it goes from there in its turn, as a name already taken.
            return _named.Remove(name, out var made) ? made : null;
        }
    }

    /// <summary>This computer's version of a file was kept beside the Drive's newer one, at <paramref name="path"/> (in full).</summary>
    public void KeptHere(string path, string own) => Kept?.Invoke(path, KeptCopyWhy.EditConflict, own);
}
