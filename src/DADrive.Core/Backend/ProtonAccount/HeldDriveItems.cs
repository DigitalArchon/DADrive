// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Drive.Sdk.Nodes;
using Proton.Drive.Sdk.Sync.Client;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// The items on the Drive that could not be read (decrypted, or verified) and are held: the sync engine keeps each
/// as it was and does not sync it, and it no longer stops its folder's listing or the change feed. Proton's client
/// code reports them here (a DA Drive addition to it); the app shows them.
/// </summary>
internal sealed class HeldDriveItems : IHeldItems
{
    private readonly Dictionary<string, HeldDriveItem> _items = [];
    private readonly Lock _lock = new();

    public event EventHandler? Changed;

    /// <summary>
    /// An item that was held reads correctly now, or the change feed says it was removed: with its link ID. Whoever read
    /// it, the sync folder that holds it may not have (see <see cref="ProtonDriveBackend"/>, which hands it back).
    /// </summary>
    public event EventHandler<string>? Released;

    public IReadOnlyList<HeldDriveItem> Items
    {
        get
        {
            lock (_lock)
            {
                return [.. _items.Values.OrderBy(i => i.SinceUtc)];
            }
        }
    }

    /// <summary>Lists again items held before (when the service last ran); one held since stays as it is.</summary>
    public void Restore(IEnumerable<HeldDriveItem> items)
    {
        lock (_lock)
        {
            foreach (var item in items)
            {
                _items.TryAdd(item.Id, item);
            }
        }
    }

    /// <summary>The item was read again and passed every check, or the change feed says it was removed: it is held no longer.</summary>
    public void Passed(string linkId)
    {
        lock (_lock)
        {
            if (!_items.Remove(linkId))
            {
                return;
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
        Released?.Invoke(this, linkId);
    }

    /// <summary>
    /// Whether an item is held because its version is older than one seen before for it, with its signed details there:
    /// an earlier version made the current one again, which the user can do on the web (restoring a version). Not one
    /// whose details are gone (no Proton app makes such a version), nor one whose name is older (a rename back signs the
    /// name anew): only a server makes those.
    /// </summary>
    internal static bool IsEarlierVersion(string reason) =>
        reason.Contains("its version is older than one seen before", StringComparison.Ordinal)
        && !reason.Contains("signed details are gone", StringComparison.Ordinal);

    /// <summary>Said after what is wrong with a held item, once the Drive has answered that it is not there.</summary>
    internal const string SaidGoneNote = "When it was read again, the Drive said it is not there. It stays on this list until the Drive's own record of its removal comes.";

    /// <summary>
    /// The Drive answered, when the item was read again, that it is not there. It stays held, and says so: that
    /// answer is the server's word alone, and taking the item off the list on it let a server switch the warning
    /// off. The change feed's removal, which the engine takes in like any other change, is what clears it.
    /// </summary>
    public void SaidGone(string linkId)
    {
        lock (_lock)
        {
            if (!_items.TryGetValue(linkId, out var item) || item.SaidGoneUtc is not null)
            {
                return;
            }

            _items[linkId] = item with { SaidGoneUtc = DateTime.UtcNow };
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Hold(string linkId, string? parentLinkId, string reason) => Hold(linkId, parentLinkId, reason, []);

    /// <summary>
    /// Held, with the parts of it the user may accept as they are (none when what is wrong cannot be accepted). Held again
    /// (found in a later listing), it stays as first found, unless those parts changed: then they, and the reason, are
    /// what it is held for now (accepting older ones would not let it through).
    /// </summary>
    public void Hold(string linkId, string? parentLinkId, string reason, IReadOnlyList<UnverifiedPart> acceptable)
    {
        lock (_lock)
        {
            if (_items.TryGetValue(linkId, out var held))
            {
                if ((held.Acceptable ?? []).SequenceEqual(acceptable))
                {
                    return;
                }

                // What it is held for now, and why, with when it was first held kept.
                _items[linkId] = held with { Reason = reason, Acceptable = acceptable };
            }
            else
            {
                _items[linkId] = new HeldDriveItem(linkId, parentLinkId, reason, DateTime.UtcNow, Acceptable: acceptable);
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
