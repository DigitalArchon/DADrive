// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.Journal;

public enum JournalRecordKind
{
    /// <summary>The item exists with these properties: seen in a folder listing, or reported created or changed.</summary>
    Present = 1,

    /// <summary>The item is gone: moved to the trash, or deleted.</summary>
    Removed = 2,

    /// <summary>
    /// The complete contents of a folder at this moment. Anything the journal had in that folder that is not
    /// listed is gone. Always written after the <see cref="Present"/> records of the listed items.
    /// </summary>
    Listing = 3,

    /// <summary>Changes may have been missed here: the Drive said so, or its changes could not be read.</summary>
    Gap = 4,

    /// <summary>
    /// A file's version (<see cref="JournalRecord.RevisionId"/>) holds what an earlier one (<see cref="JournalRecord.SameAs"/>)
    /// held: DA Drive put that one back as a new version.
    /// </summary>
    SameVersion = 5,
}

/// <summary>One entry of the change journal. Which fields are set depends on <see cref="Kind"/>.</summary>
/// <param name="At">When the journal learned of it (not when it happened on the Drive, which can be a little earlier).</param>
/// <param name="Made">
/// For <see cref="JournalRecordKind.Present"/>: the Drive said the item was made just then (not moved in, nor back
/// from the trash). A folder made is empty: what is in it from then on is all seen coming.
/// </param>
public sealed record JournalRecord(
    DateTime At,
    JournalRecordKind Kind,
    string? Id = null,
    string? ParentId = null,
    string? Name = null,
    bool IsFolder = false,
    string? RevisionId = null,
    long? Size = null,
    DateTime? LastWriteTimeUtc = null,
    IReadOnlyList<string>? Children = null,
    bool? Made = null,
    string? SameAs = null);

/// <summary>A Drive item as the journal knows it at some moment.</summary>
public sealed record JournalNode(string Id, string? ParentId, string Name, bool IsFolder, string? RevisionId, long? Size, DateTime? LastWriteTimeUtc);

/// <summary>What the change journal knew of one moment (<see cref="ChangeJournal.ViewAt"/>).</summary>
/// <param name="At">The moment.</param>
/// <param name="Begins">When the journal's history begins (its oldest record); null when it holds none.</param>
/// <param name="State">Every item the journal knew of at that moment, by ID.</param>
/// <param name="KnownFolders">
/// The folders whose whole contents at that moment the journal knew: listed, or seen being made, at or before it,
/// with no changes missed between then and the moment. An item not in <see cref="State"/> that came into one of them
/// after the moment was not there at the moment.
/// </param>
/// <param name="Arrived">
/// For each item present at the end of the journal, when it last came to be present (made, or back after it was
/// gone), and in which folder.
/// </param>
/// <param name="GapsAfter">The moments after <see cref="At"/> at which changes may have been missed.</param>
/// <param name="SameVersions">Versions that hold what an earlier one held (put back by DA Drive): each with that earlier one.</param>
public sealed record JournalView(
    DateTime At,
    DateTime? Begins,
    IReadOnlyDictionary<string, JournalNode> State,
    IReadOnlySet<string> KnownFolders,
    IReadOnlyDictionary<string, (DateTime At, string? ParentId)> Arrived,
    IReadOnlyList<DateTime> GapsAfter,
    IReadOnlyDictionary<string, string>? SameVersions = null)
{
    /// <summary>Whether a version holds what another held: the same one, or put back from it (at any remove).</summary>
    public bool IsSameVersion(string? version, string other)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (version is not null && seen.Add(version))
        {
            if (version == other)
            {
                return true;
            }

            version = SameVersions?.GetValueOrDefault(version);
        }

        return false;
    }

    /// <summary>What the folder <paramref name="rootId"/> held at the moment, by path relative to it.</summary>
    public SortedDictionary<string, JournalNode> TreeOf(string rootId)
    {
        var children = State.Values.Where(n => n.ParentId is not null).ToLookup(n => n.ParentId!, StringComparer.Ordinal);
        var result = new SortedDictionary<string, JournalNode>(StringComparer.Ordinal);
        var pending = new Stack<(string Id, string Prefix)>();
        pending.Push((rootId, string.Empty));
        var visited = new HashSet<string>(StringComparer.Ordinal) { rootId };

        while (pending.TryPop(out var folder))
        {
            foreach (var child in children[folder.Id])
            {
                var path = folder.Prefix + child.Name;
                result[path] = child;
                if (child.IsFolder && visited.Add(child.Id))
                {
                    pending.Push((child.Id, path + "/"));
                }
            }
        }

        return result;
    }
}
