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
}

/// <summary>One entry of the change journal. Which fields are set depends on <see cref="Kind"/>.</summary>
/// <param name="At">When the journal learned of it (not when it happened on the Drive, which can be a little earlier).</param>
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
    IReadOnlyList<string>? Children = null);

/// <summary>A Drive item as the journal knows it at some moment.</summary>
public sealed record JournalNode(string Id, string? ParentId, string Name, bool IsFolder, string? RevisionId, long? Size, DateTime? LastWriteTimeUtc);
