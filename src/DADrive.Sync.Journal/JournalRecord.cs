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
/// <param name="Versions">
/// Each file's versions the journal saw, to its end (not only to the moment), in the order they were first seen, with
/// when that was. Two versions made between two looks at the Drive's changes are seen as one, so the list can be short
/// of what the Drive made, never long; and a version is first seen when the journal learned of it, never before it was made.
/// </param>
public sealed record JournalView(
    DateTime At,
    DateTime? Begins,
    IReadOnlyDictionary<string, JournalNode> State,
    IReadOnlySet<string> KnownFolders,
    IReadOnlyDictionary<string, (DateTime At, string? ParentId)> Arrived,
    IReadOnlyList<DateTime> GapsAfter,
    IReadOnlyDictionary<string, string>? SameVersions = null,
    IReadOnlyDictionary<string, IReadOnlyList<(string RevisionId, DateTime At)>>? Versions = null)
{
    /// <summary>
    /// For a file's version: how many newer versions of it the journal saw (at least that many were made), and when the
    /// first of them was first seen (the version was no longer the newest by then, at the latest); null if the journal
    /// never saw that version of the file.
    /// </summary>
    public (int Newer, DateTime? ReplacedBy)? Since(string fileId, string revisionId)
    {
        if (Versions?.GetValueOrDefault(fileId) is not { } seen)
        {
            return null;
        }

        // Gone through as it is: copied first, a look at a hundred thousand files copied as many lists.
        var index = -1;
        for (var i = 0; i < seen.Count; i++)
        {
            if (seen[i].RevisionId == revisionId)
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            return null;
        }

        return (seen.Count - index - 1, index + 1 < seen.Count ? seen[index + 1].At : null);
    }

    /// <summary>
    /// Whether a version holds what another holds: the same one, one put back from the other (at any remove), or two put
    /// back from the same one (two copies of one version: neither is on the other's chain, and a third copy went up for
    /// it; review of beta.3).
    /// </summary>
    public bool IsSameVersion(string? version, string other) => version is not null && (version == other || OriginOf(version) == OriginOf(other));

    /// <summary>The version whose content a version holds: the first it was put back from, at any remove; itself if it was put back from none.</summary>
    public string OriginOf(string version) => SameAs(version).LastOrDefault() ?? version;

    /// <summary>The versions a version was put back from, nearest first (at any remove): each holds what it holds.</summary>
    public IEnumerable<string> SameAs(string version)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { version };
        while (SameVersions?.GetValueOrDefault(version) is { } earlier && seen.Add(earlier))
        {
            version = earlier;
            yield return version;
        }
    }

    /// <summary>What the folder <paramref name="rootId"/> held at the moment, by path relative to it.</summary>
    /// <param name="doubtful">Told of what is left out because it cannot be followed by path (see <see cref="JournalTree.Of"/>).</param>
    public SortedDictionary<string, JournalNode> TreeOf(string rootId, List<(string Path, JournalNode Node)>? doubtful = null, CancellationToken cancellationToken = default) =>
        JournalTree.Of(State.Values, rootId, doubtful, cancellationToken);
}

/// <summary>A folder's items at a moment, by path, from the journal's items by ID.</summary>
public static class JournalTree
{
    /// <summary>
    /// What the folder <paramref name="rootId"/> held, by path relative to it. Left out, with what is below them, and told
    /// of in <paramref name="doubtful"/>: an item whose name is not one name of a folder (empty, ".", "..", or holding a
    /// "/"), and two or more items under one name in one folder. Neither is made by Proton's apps, and a path cannot
    /// tell them apart: kept by path, one of two took the other's place unsaid, and a "/" in a name made a path of
    /// another item. A folder met a second time (a folder that is its own ancestor) is followed once, and left out
    /// where it is met again.
    /// </summary>
    /// <param name="cancellationToken">Looked at folder by folder: a look that was stopped does not go through the rest.</param>
    public static SortedDictionary<string, JournalNode> Of(IEnumerable<JournalNode> nodes, string rootId, List<(string Path, JournalNode Node)>? doubtful = null, CancellationToken cancellationToken = default)
    {
        var children = nodes.Where(n => n.ParentId is not null).ToLookup(n => n.ParentId!, StringComparer.Ordinal);
        var result = new SortedDictionary<string, JournalNode>(StringComparer.Ordinal);
        var pending = new Stack<(string Id, string Prefix)>();
        pending.Push((rootId, string.Empty));
        var visited = new HashSet<string>(StringComparer.Ordinal) { rootId };

        while (pending.TryPop(out var folder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var named in children[folder.Id].GroupBy(c => c.Name, StringComparer.Ordinal))
            {
                var path = folder.Prefix + named.Key;
                var items = named.ToList();
                if (items.Count > 1 || !IsOneName(named.Key))
                {
                    doubtful?.AddRange(items.Select(item => (path, item)));
                    continue;
                }

                var child = items[0];
                if (child.IsFolder && !visited.Add(child.Id))
                {
                    // Met before: the folder itself, or one above it, said to be inside it.
                    doubtful?.Add((path, child));
                    continue;
                }

                result[path] = child;
                if (child.IsFolder)
                {
                    pending.Push((child.Id, path + "/"));
                }
            }
        }

        return result;
    }

    private static bool IsOneName(string name) => name.Length > 0 && name is not "." and not ".." && !name.AsSpan().ContainsAny('/', '\0');
}
