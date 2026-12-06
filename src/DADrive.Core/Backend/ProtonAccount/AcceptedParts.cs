// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Drive.Sdk.Nodes;

namespace DADrive.Core.Backend.ProtonAccount;

/// <summary>
/// The parts of held items the user accepted although their signatures do not check out (an old upload of theirs, or one
/// signed with a key they no longer have): each part as it is, by a fingerprint of what was signed in it. Both of Proton's
/// readers of items ask here (a DA Drive addition to them), so an accepted item syncs, downloads and takes new versions
/// like any other. Anything the server changes in an accepted part gives another fingerprint, and the item is held again.
/// </summary>
/// <remarks>
/// Kept with what else is held for the user's answer (<see cref="Configuration.SafetyRecord"/>), for the same account,
/// so that a restart does not hold again what the user accepted. Only fingerprints and item IDs: nothing secret.
/// </remarks>
internal sealed class AcceptedParts : IUnverifiedItemAcceptance
{
    private readonly Dictionary<string, HashSet<UnverifiedPart>> _accepted = [];
    private readonly Lock _lock = new();

    public bool IsAccepted(string linkId, UnverifiedPart part)
    {
        lock (_lock)
        {
            return _accepted.TryGetValue(linkId, out var parts) && parts.Contains(part);
        }
    }

    /// <summary>The user accepted these parts of the item as they are.</summary>
    public void Accept(string linkId, IEnumerable<UnverifiedPart> parts)
    {
        lock (_lock)
        {
            if (!_accepted.TryGetValue(linkId, out var accepted))
            {
                _accepted[linkId] = accepted = [];
            }

            accepted.UnionWith(parts);
        }
    }

    /// <summary>Everything accepted, for saving.</summary>
    public IReadOnlyList<(string LinkId, UnverifiedPart Part)> All
    {
        get
        {
            lock (_lock)
            {
                return [.. _accepted.OrderBy(a => a.Key, StringComparer.Ordinal).SelectMany(a => a.Value.OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => (a.Key, p)))];
            }
        }
    }

    /// <summary>Takes back what was accepted when the service last ran, for the same account.</summary>
    public void Restore(IEnumerable<(string LinkId, UnverifiedPart Part)> accepted)
    {
        foreach (var group in accepted.GroupBy(a => a.LinkId))
        {
            Accept(group.Key, group.Select(a => a.Part));
        }
    }
}
