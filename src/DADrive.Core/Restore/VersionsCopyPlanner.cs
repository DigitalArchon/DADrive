// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;

namespace DADrive.Core.Restore;

/// <summary>An item of a Drive folder as the Drive lists it now, for working out what the folder held at a moment.</summary>
/// <param name="Relative">Where it is below the folder, by its names as this computer shows them.</param>
/// <param name="RevisionId">A file's current version, as the listing gave it; null if it did not say.</param>
/// <param name="Size">A file's size now.</param>
/// <param name="ModifiedUtc">When a file says it was last changed (its uploader's word for its current version).</param>
/// <param name="LooksLikeDocument">Named and sized as a Proton Doc or Sheet is.</param>
internal sealed record ListedNow(string Id, string Relative, bool IsFolder, string? RevisionId = null, long? Size = null, DateTime? ModifiedUtc = null, bool LooksLikeDocument = false);

/// <summary>An item in the Drive's trash that was in the folder, or in a folder below it that is still there.</summary>
/// <param name="Relative">Where it was below the folder; null if its name cannot be read or cannot be a name here.</param>
/// <param name="TrashedUtc">When it went to the trash, as the Drive says; null if it does not.</param>
/// <param name="Size">A file's size, as this computer would have it.</param>
/// <param name="LooksLikeDocument">Named and sized as a Proton Doc or Sheet is: it has no content to fetch.</param>
internal sealed record TrashedNow(string Id, string? Relative, string ParentRelative, bool IsFolder, DateTime? TrashedUtc, long? Size = null, DateTime? ModifiedUtc = null, bool LooksLikeDocument = false);

/// <summary>A file of a copy made from the versions and the trash the Drive keeps.</summary>
/// <param name="RevisionId">
/// The version to fetch: the one the file has now, where that was made by the moment; null where the file was changed
/// since, and its versions are looked at when it is fetched (<see cref="VersionsCopyPlanner.Choose"/>).
/// </param>
/// <param name="InTrash">It is in the Drive's trash now, and is fetched from there.</param>
/// <param name="LastWriteTimeUtc">The time the file is given in the copy, where it is known ahead.</param>
internal sealed record VersionsCopyFile(string Id, string Relative, string? RevisionId, long? Size, bool InTrash = false, DateTime? LastWriteTimeUtc = null, bool LooksLikeDocument = false);

/// <summary>What a copy of a Drive folder as it was at a moment holds, as far as the Drive itself can say.</summary>
/// <param name="Folders">The folders in it, by their paths in it, each after the one it is in.</param>
/// <param name="LeftOut">What was, or may have been, in the folder then and is not in the copy, by path, with why and what to do.</param>
/// <param name="MadeSince">How many files there now were made after the moment: they were not there then, and are not in the copy.</param>
/// <param name="MadeSinceExamples">The first few of those, by path.</param>
internal sealed record VersionsCopyPlan(
    IReadOnlyList<string> Folders,
    IReadOnlyList<VersionsCopyFile> Files,
    IReadOnlyList<(string Path, string Why)> LeftOut,
    int MadeSince,
    IReadOnlyList<string> MadeSinceExamples)
{
    /// <summary>The files that have not changed since the moment: copied as they are, at the very version they have.</summary>
    public int Unchanged => Files.Count(f => f is { RevisionId: not null, InTrash: false });

    /// <summary>The files changed since: the newest version from before is looked for as each is fetched.</summary>
    public int Changed => Files.Count(f => f.RevisionId is null);

    /// <summary>The files that went to the trash since, as they were by then: fetched from the trash.</summary>
    public int FromTrash => Files.Count(f => f.InTrash);

    /// <summary>How much the files are, by their sizes now (a version from then may be another size).</summary>
    public long Bytes => Files.Aggregate(0L, (sum, f) => f.Size is > 0 and var size ? (sum > long.MaxValue - size ? long.MaxValue : sum + size) : sum);
}

/// <summary>Which of a file's versions a copy as it was takes.</summary>
internal enum VersionAsItWas
{
    /// <summary>The newest version made by the moment.</summary>
    Then,

    /// <summary>None from before is kept; on the user's word, the oldest kept.</summary>
    Oldest,

    /// <summary>None from before is kept: the file is not in the copy.</summary>
    Gone,

    /// <summary>The list is not all the Drive keeps, or gives no time for some: which version the file had then cannot be told.</summary>
    NotTold,

    /// <summary>
    /// Two or more versions were made in the second the choice falls on: Proton gives a version's time in whole seconds,
    /// and which of them was the later cannot be told from the list (the order it comes in is not known to say).
    /// </summary>
    Tied,
}

/// <summary>
/// Works out what a copy of a Drive folder as it was at a moment holds, from nothing but what the Drive says now: what
/// is in the folder, what of it is in the trash, and when each item and each file's current version was made. No Drive
/// history is needed, so it can be done from any computer, one set up after the others were lost included.
/// </summary>
/// <remarks>
/// <para>
/// It is for a copy only: nothing on the Drive is changed on the strength of it. What it cannot know is said, and
/// never guessed. A file with no version from before the moment may have been made since, or may only have lost its
/// older versions (Proton keeps so many, for so long): the two are told apart by when the file itself was made, and
/// the second kind is listed as not in the copy, never taken for the first (review of 14 December: that mistake, in a
/// restore in place, would have sent good files to the trash).
/// </para>
/// <para>
/// The times are the Drive's word, unsigned. They decide only what goes into a copy on this computer; every version
/// fetched is checked as any download is.
/// </para>
/// <para>
/// Not known without a history, and said to the user: an item moved or renamed since the moment is copied where it is
/// and as it is named now; an item deleted for good since is not on the Drive at all; what is in a folder that is in
/// the trash cannot be listed while it is there.
/// </para>
/// </remarks>
internal static class VersionsCopyPlanner
{
    /// <summary>How many of the files made since are named in the look.</summary>
    public const int Examples = 10;

    /// <summary>What is said of a file changed since the moment that is in the trash now, in words that fit after its path.</summary>
    public const string ChangedThenTrashed =
        "it was changed after then and is in the Drive's trash now, where Proton lists no earlier versions of a file. Restore it from the trash (Drive page, Open the trash), then make the copy again";

    /// <param name="listed">Everything in the folder now, folders before what is in them.</param>
    /// <param name="times">When each item was made, and each file's current version, by item; an item it does not have is taken as not known.</param>
    /// <param name="trashed">What of the folder is in the trash: items whose own folder is the copy's, or one of <paramref name="listed"/>.</param>
    /// <param name="leftOutByListing">What the listing itself could not take (unreadable, a name this computer cannot hold), by path, with why.</param>
    public static VersionsCopyPlan Plan(
        IReadOnlyList<ListedNow> listed,
        IReadOnlyDictionary<string, DriveItemTimes> times,
        IReadOnlyList<TrashedNow> trashed,
        DateTime momentUtc,
        IReadOnlyList<(string Path, string Why)>? leftOutByListing = null,
        CancellationToken cancellationToken = default)
    {
        var files = new List<VersionsCopyFile>();
        var leftOut = new List<(string Path, string Why)>(leftOutByListing ?? []);
        var madeSince = 0;
        var examples = new List<string>();
        var taken = new HashSet<string>(StringComparer.Ordinal);

        // An item is planned once, whatever the Drive lists: one moved from a folder to another while the folders
        // were being read is listed in both. And no file takes the place of a folder that is there now.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var folderPlaces = listed.Where(l => l.IsFolder).Select(l => l.Relative).ToHashSet(StringComparer.Ordinal);
        foreach (var item in listed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.IsFolder)
            {
                continue;
            }

            if (!seen.Add(item.Id))
            {
                leftOut.Add((item.Relative, "the Drive listed it in two places as the folder was read (it was being moved): it is in the copy at the first, and not here"));

                continue;
            }

            var known = times.GetValueOrDefault(item.Id);
            if (known?.CreatedUtc is { } created && created > momentUtc)
            {
                // Not there then, by when the Drive says the file itself was made (not by its versions, which can be
                // gone without the file being new).
                madeSince++;
                if (examples.Count < Examples)
                {
                    examples.Add(item.Relative);
                }

                continue;
            }

            // As it is now, if its version was made by then; and only if that is the version the listing saw (one
            // saved again between the two readings was changed since, whatever the first reading said).
            var unchanged = known is { RevisionId: { Length: > 0 } revision, RevisionCreatedUtc: { } made } && made <= momentUtc && (item.RevisionId is null || item.RevisionId == revision);
            taken.Add(item.Relative);
            files.Add(new VersionsCopyFile(item.Id, item.Relative, unchanged ? known!.RevisionId : null, item.Size, LastWriteTimeUtc: unchanged ? item.ModifiedUtc : null, LooksLikeDocument: item.LooksLikeDocument));
        }

        var trashedFolders = new List<string>();
        foreach (var item in trashed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var known = times.GetValueOrDefault(item.Id);
            var shown = item.Relative ?? Path.Combine(item.ParentRelative, "(an item in the trash whose name cannot be read)");
            if (item.TrashedUtc is { } went && went <= momentUtc)
            {
                // In the trash already then: not in the folder.
                continue;
            }

            if (known?.CreatedUtc is { } created && created > momentUtc)
            {
                // Made and thrown away since.
                continue;
            }

            if (!seen.Add(item.Id))
            {
                // Listed in the folder as well (put back as the trash was read): it is planned as what the folder has.
                continue;
            }

            if (item.TrashedUtc is null)
            {
                leftOut.Add((shown, "it is in the Drive's trash, and when it went there is not known, so whether it was in the folder then cannot be told"));
            }
            else if (item.Relative is null)
            {
                leftOut.Add((shown, "it went to the Drive's trash after then, and its name cannot be read on this computer or cannot be a file's name here"));
            }
            else if (item.IsFolder)
            {
                trashedFolders.Add(item.Relative);
                leftOut.Add((item.Relative, "this folder went to the Drive's trash after then, and what is in a folder cannot be listed while it is there. Restore it from the trash (Drive page, Open the trash), then make the copy again"));
            }
            else if (item.LooksLikeDocument)
            {
                leftOut.Add((item.Relative, "it is a Proton Doc or Sheet in the Drive's trash: it has no content to copy, and its history is in Proton's editor. Restore it from the trash (Drive page, Open the trash) to have the line that stands for it in the copy"));
            }
            else if (folderPlaces.Contains(item.Relative))
            {
                leftOut.Add((item.Relative + " (the file in the trash)", "it went to the Drive's trash after then, and a folder has its name and place now"));
            }
            else if (!taken.Add(item.Relative))
            {
                leftOut.Add((item.Relative + " (the one in the trash)", "it went to the Drive's trash after then, and another file has its name and place in the copy"));
            }
            else if (known is { RevisionId: { Length: > 0 } revision, RevisionCreatedUtc: { } made } && made <= momentUtc)
            {
                files.Add(new VersionsCopyFile(item.Id, item.Relative, revision, item.Size, InTrash: true, LastWriteTimeUtc: item.ModifiedUtc));
            }
            else
            {
                taken.Remove(item.Relative);
                leftOut.Add((item.Relative, known?.RevisionCreatedUtc is null ? "it is in the Drive's trash, and when its version was made is not known. Restore it from the trash (Drive page, Open the trash), then make the copy again" : ChangedThenTrashed));
            }
        }

        // A folder is in the copy if it was made by then (or when is not known), or if something in the copy is in
        // it: a folder made since that holds a file from before (moved into it since) is where that file is now.
        var needed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            for (var above = Path.GetDirectoryName(file.Relative); !string.IsNullOrEmpty(above) && needed.Add(above); above = Path.GetDirectoryName(above))
            {
            }
        }

        var folders = new List<string>();
        var dropped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in listed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!item.IsFolder)
            {
                continue;
            }

            var above = Path.GetDirectoryName(item.Relative) ?? string.Empty;
            var madeThen = times.GetValueOrDefault(item.Id)?.CreatedUtc is not { } created || created <= momentUtc;
            if (needed.Contains(item.Relative) || (madeThen && !dropped.Contains(above)))
            {
                folders.Add(item.Relative);
            }
            else
            {
                dropped.Add(item.Relative);
            }
        }

        return new VersionsCopyPlan(folders, files, leftOut, madeSince, examples);
    }

    /// <summary>
    /// Which of the versions the Drive keeps of a file is the one it had at a moment: the newest made by then. Only on
    /// a list that is all the Drive keeps, with a time for every version: from a list short of one, or with one undated,
    /// an older version than the file had could be taken for it, and nothing would show that.
    /// </summary>
    /// <param name="oldestIfGone">The user's word that a file with no version from before is given the oldest kept.</param>
    /// <returns>
    /// The choice; the version, where one is chosen; and a time: of the oldest version kept, where none is from before,
    /// or the second that two or more versions share, where the choice is tied.
    /// </returns>
    public static (VersionAsItWas Choice, DriveVersion? Version, DateTime? OldestUtc) Choose(DriveVersionList? versions, DateTime momentUtc, bool oldestIfGone)
    {
        if (versions is not { Count: > 0 })
        {
            return (VersionAsItWas.Gone, null, null);
        }

        if (!versions.Complete || versions.Any(v => v.CreatedUtc is null))
        {
            return (VersionAsItWas.NotTold, null, null);
        }

        // The one version made at the time chosen, or none of them: taken as the list happened to give them, one of two
        // made in the same second was copied as "the file as it was" with nothing said (review of 15 December).
        var distinct = versions.DistinctBy(v => v.Id, StringComparer.Ordinal).ToList();
        var before = distinct.Where(v => v.CreatedUtc <= momentUtc).ToList();
        if (before.Count > 0)
        {
            var newest = before.Max(v => v.CreatedUtc);
            var then = before.Where(v => v.CreatedUtc == newest).ToList();

            return then.Count == 1 ? (VersionAsItWas.Then, then[0], null) : (VersionAsItWas.Tied, null, newest);
        }

        var first = distinct.Min(v => v.CreatedUtc);
        var oldest = distinct.Where(v => v.CreatedUtc == first).ToList();
        if (!oldestIfGone)
        {
            return (VersionAsItWas.Gone, null, first);
        }

        return oldest.Count == 1 ? (VersionAsItWas.Oldest, oldest[0], first) : (VersionAsItWas.Tied, null, first);
    }
}
