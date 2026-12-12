// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Journal;

namespace DADrive.Core.Restore;

/// <summary>An item in a sync folder on the Drive now, as read for putting the folder back.</summary>
/// <param name="Held">Held by DA Drive's checks: left as it is.</param>
internal sealed record DriveNow(string Id, string ParentId, string Name, bool IsFolder, string? RevisionId, bool Held = false);

/// <summary>An item in the Drive's trash.</summary>
/// <param name="ParentId">The folder it goes back to when it is brought back.</param>
internal sealed record Trashed(string Id, string? ParentId, string Name);

internal enum RestoreStepKind
{
    /// <summary>Brought back from the Drive's trash (it goes back to the folder it was in when it was trashed).</summary>
    BringBack,

    /// <summary>Renamed where it is, to free the place of an item that goes back there.</summary>
    PutAside,

    /// <summary>A folder deleted for good, made again: a new folder, with the name it had.</summary>
    MakeFolder,

    /// <summary>Moved back into the folder it was in (keeping its name).</summary>
    Move,

    /// <summary>Renamed back to what it was called (where it is).</summary>
    Rename,

    /// <summary>Made since (or come since): moved to the Drive's trash, from where it can be brought back.</summary>
    Trash,

    /// <summary>The version a file had then is made its newest version again (the ones since stay in its history).</summary>
    PutBackVersion,
}

/// <summary>One step of putting a folder back.</summary>
/// <param name="Id">
/// The item. For <see cref="RestoreStepKind.MakeFolder"/>, the folder's ID then: steps after it that name that ID as a
/// parent mean the folder made.
/// </param>
/// <param name="ParentId">Where it goes (an ID then, as above); null for steps that do not move.</param>
/// <param name="Name">The name it gets; null for steps that do not name.</param>
/// <param name="Path">The item, as it was then in the sync folder (or as it is now, for what was not there), for saying.</param>
/// <param name="RevisionNow">
/// For <see cref="RestoreStepKind.PutBackVersion"/>: the version the file had when the Drive was read for the plan. A file
/// that has another by its step was saved since, and is left as it is (review of beta.2, P3).
/// </param>
internal sealed record RestoreStep(RestoreStepKind Kind, string Id, string? ParentId, string? Name, string? RevisionId, string Path, string? RevisionNow = null);

/// <summary>What is done for a file whose version from then is to be put back (see <see cref="RestorePlanner.ChooseVersion"/>).</summary>
internal enum VersionChoice
{
    /// <summary>The version from then is put back, or a kept one noted as holding what it held.</summary>
    Then,

    /// <summary>The version from then is gone: the kept version that holds the oldest content is put back, on the user's word.</summary>
    Oldest,

    /// <summary>The version from then is gone, and the file already holds what the kept version of the oldest content holds: left as it is.</summary>
    HasOldest,

    /// <summary>The version from then is gone, and the file already holds content older than any kept (put back before): left as it is.</summary>
    HasOlder,

    /// <summary>The file has another version than when the Drive was read for the plan (saved since): left as it is.</summary>
    Changed,

    /// <summary>
    /// The Drive's list of the file's versions does not hold the one it has now (the server left it out, or it lies past
    /// the most listed), so whether it was saved since, and which listed version is an old one, cannot be told: left as it is.
    /// </summary>
    CurrentNotListed,

    /// <summary>
    /// The version from then is not in the Drive's list of the file's versions, and that list is not known to be whole
    /// (<see cref="Backend.DriveVersionList.Complete"/>): whether the version is still kept cannot be told. Not taken
    /// for gone, and no other is given in its place.
    /// </summary>
    ListNotWhole,

    /// <summary>
    /// The version from then is gone, and the user did not say to give the oldest kept: left as it is. (Not for a file
    /// that has the oldest kept already, or an older one: that is said of it with or without the user's word.)
    /// </summary>
    Gone,

    /// <summary>The version from then is gone, and the Drive keeps none older than the one the file has: left as it is.</summary>
    NoneOlder,

    /// <summary>The version from then is gone, and the Drive gives no time for some kept versions, so which is oldest cannot be told.</summary>
    NoTimes,
}

/// <param name="RevisionId">The version put back (for <see cref="VersionChoice.Then"/> and <see cref="VersionChoice.Oldest"/>), or the oldest kept (for <see cref="VersionChoice.HasOldest"/>).</param>
/// <param name="MadeUtc">When the Drive says that version was made (its word, for saying).</param>
/// <param name="Copy">
/// For <see cref="VersionChoice.Oldest"/> and <see cref="VersionChoice.HasOldest"/>: that version is itself a copy DA
/// Drive put back of an earlier one, so what it holds is older than <paramref name="MadeUtc"/>.
/// </param>
internal sealed record ChosenVersion(VersionChoice Choice, string? RevisionId = null, DateTime? MadeUtc = null, bool Copy = false);

/// <summary>What putting a sync folder back as it was at a moment comes to.</summary>
/// <param name="Steps">In the order they are taken.</param>
/// <param name="ComesBack">Items that come back from the trash with a folder brought back (not counted in <paramref name="Steps"/>).</param>
/// <param name="Lost">
/// Files that were there then and are deleted for good, so no version of them is left to put back.
/// </param>
/// <param name="NotRestored">Items still in the trash after the first pass, and missing children of those folders.</param>
/// <param name="LeftAsTheyAre">
/// Items there now that the history cannot say were not there then (it did not know the whole folder then, or never
/// saw them), items that were elsewhere on the Drive then and came since, and folders made since that hold any of
/// those: left where they are.
/// </param>
/// <param name="Held">Items held by DA Drive's checks: left as they are.</param>
/// <param name="Complete">The history knew everything in the folder at that moment.</param>
internal sealed record RestorePlan(
    IReadOnlyList<RestoreStep> Steps,
    int ComesBack,
    IReadOnlyList<string> Lost,
    IReadOnlyList<(string Id, string Path, string Why)> NotRestored,
    IReadOnlyList<string> LeftAsTheyAre,
    IReadOnlyList<string> Held,
    bool Complete)
{
    /// <summary>How many items steps of these kinds are for (an item moved and renamed counts once).</summary>
    public int Count(params RestoreStepKind[] kinds) => Steps.Where(s => kinds.Contains(s.Kind)).Select(s => s.Id).Distinct(StringComparer.Ordinal).Count();

    /// <summary>The first round brings items back from the trash; the rest is worked out again once they are back.</summary>
    public bool BringsBackFirst => Steps.Any(s => s.Kind == RestoreStepKind.BringBack);
}

/// <summary>
/// Works out how to put a sync folder on the Drive back as it was at a moment, from what the Drive history knew of
/// that moment and what is on the Drive now. Nothing is deleted for good: a file is given its old version as a new one
/// (those since stay in its history), what was made since goes to the Drive's trash, and what was trashed comes back
/// from it. Only what the history knows is acted on.
/// </summary>
/// <remarks>
/// What was made since is told by the history knowing the whole folder then: every folder in it listed, and no change
/// missed between the listing and the moment. An item the history did not have in the folder then, in a folder it knew
/// whole, was not there. Where it did not know the folder whole (it was turned on later, or changes may have been
/// missed), an item it does not have might have been there all along, unknown to it: it is left as it is. So is one
/// it never saw, and one that was elsewhere on the Drive then and came into the folder since.
/// </remarks>
internal static class RestorePlanner
{
    /// <summary>
    /// Whether the Drive is likely no longer to keep a file's version, by its limits for the account and what the history
    /// saw since, without asking the Drive file by file. Gone for sure, if the Drive keeps to its limits: the history saw
    /// more newer versions than the old versions it keeps of a file besides the current one (it sees no more than were
    /// made; seen on a real account on 9 December 2026: with a limit of 10, a file of 12 versions kept its newest 11); or the version was replaced
    /// longer ago than old versions are kept (the history saw the newer one no earlier than it came, so the version was
    /// no longer the newest by then, and made before it). Not known (false): a version the history never saw, or no
    /// limits from the Drive. A version not said gone here may still be gone: the history sees no more versions than
    /// were made, and may have seen fewer (two made between two looks at the Drive's changes are seen as one, several made
    /// while this computer was off as the last of them), and one may have been deleted by hand on Proton's website.
    /// Putting back finds that out, for any file, and does as the user said for it: so the user's word on it is asked at
    /// every look that gives files a version back (review of beta.3: it was asked only where Proton did not say its
    /// limits, and a file found gone otherwise could never be given the oldest kept).
    /// </summary>
    /// <remarks>
    /// A version noted as holding what the one from then held (an earlier put-back's copy) is as good as it: the version
    /// from then is likely gone only if each of those is too (review of beta.2, P2).
    /// </remarks>
    public static bool LikelyGone(JournalView view, string fileId, string revisionId, Backend.VersionLimits? limits, DateTime nowUtc)
    {
        if (limits is null)
        {
            return false;
        }

        if (limits.Days == 0)
        {
            return true;
        }

        return Gone(revisionId) && SameSeen(view, fileId, revisionId).All(Gone);

        bool Gone(string version) => GoneItself(view, fileId, version, limits, nowUtc);
    }

    /// <summary>Whether one version is gone by the Drive's limits and what the history saw since it, copies of it apart.</summary>
    private static bool GoneItself(JournalView view, string fileId, string version, Backend.VersionLimits limits, DateTime nowUtc)
    {
        if (view.Since(fileId, version) is not { } since)
        {
            return false;
        }

        return (limits.MaxVersions is { } most && since.Newer > most)
            || (limits.Days is { } days && since.ReplacedBy is { } replaced && replaced < nowUtc - TimeSpan.FromDays(days));
    }

    /// <summary>
    /// Whether a file whose version from then is likely gone is likely to be left as it is whatever the user chooses: the
    /// version it has now is a copy DA Drive put back before, of a version that is itself gone by the Drive's limits, so
    /// it holds content older than any the Drive keeps beside it (see <see cref="ChooseVersion"/>, which decides when it
    /// is put back, by the versions the Drive lists). Told from the history alone, as <see cref="LikelyGone"/> is.
    /// </summary>
    /// <remarks>
    /// Not told ahead: a file that already holds what the oldest kept version holds. Which versions are kept is known
    /// for sure only from the Drive's list of them, file by file.
    /// </remarks>
    public static bool LikelyHasOlder(JournalView view, string fileId, string? revisionNow, Backend.VersionLimits? limits, DateTime nowUtc)
    {
        if (limits is null || revisionNow is null)
        {
            return false;
        }

        var origin = view.OriginOf(revisionNow);

        return origin != revisionNow && (limits.Days == 0 || GoneItself(view, fileId, origin, limits, nowUtc));
    }

    /// <summary>
    /// Whether the version an upload is said to have made may be noted in the history as holding what the version put
    /// back held. Which version the upload made is the server's word, its answer to the upload: one that names a version
    /// there was before the upload is not taken. Noted, a later look would take that version for a kept copy of the one
    /// from then, and put its content back as that (review of beta.3).
    /// </summary>
    /// <param name="made">The version the upload is said to have made.</param>
    /// <param name="from">The version whose content went up.</param>
    /// <param name="revisionNow">The version the file had before the upload.</param>
    /// <param name="versions">The versions the Drive listed of the file before the upload; null if none were listed.</param>
    public static bool MayBeNoted(JournalView view, string fileId, string made, string from, string? revisionNow, IReadOnlyList<Backend.DriveVersion>? versions) =>
        made.Length > 0 && made != from && made != revisionNow
        && versions?.Any(v => v.Id == made) != true
        && view.Since(fileId, made) is null
        && view.SameVersions?.ContainsKey(made) != true;

    /// <summary>The versions of a file the history saw that are noted as holding what <paramref name="revisionId"/> held, besides it.</summary>
    private static IEnumerable<string> SameSeen(JournalView view, string fileId, string revisionId) =>
        (view.Versions?.GetValueOrDefault(fileId) ?? []).Select(v => v.RevisionId).Where(v => v != revisionId && view.IsSameVersion(v, revisionId));

    /// <summary>
    /// Which version to put back for a file, from the versions the Drive keeps of it now: the one from then, or a kept one
    /// noted as holding what it held (an earlier put-back's copy); where both are gone and the user said so, the kept one
    /// that holds the oldest content. A file whose version is not the one it had when the Drive was read for the plan was
    /// saved since, and is left as it is.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Which holds the oldest content goes by what each kept version holds, not by when it was made: a kept version that
    /// is itself a put-back copy holds what the version it was copied from held, which is older than the copy. One whose
    /// chain of copies reaches a version no longer kept holds content older than any kept version made by a save: Proton
    /// drops a file's oldest versions first, so everything older than that one is gone too. Ranked by when they were
    /// made, such a copy came last, and the next oldest by date was given in its place (review of beta.3: at the count
    /// limit, a save between two runs moved the file one version on each time, as in P1 of the review of beta.2). Not so
    /// for a version deleted by hand on Proton's website out of the middle of a file's versions: that cannot be told
    /// from one pushed out, and a kept copy of it is then taken for older than it is.
    /// </para>
    /// <para>
    /// A file that already holds that content, or content older still (a put-back of a version since pushed out), is
    /// left as it is.
    /// </para>
    /// </remarks>
    /// <param name="revisionNow">The version the file had when the Drive was read for the plan.</param>
    /// <param name="versions">The versions the Drive keeps of the file now, its current one marked; null if it lists none.</param>
    /// <param name="whole">Whether a version that is not listed is not kept (<see cref="Backend.DriveVersionList.Complete"/>); false: the one from then, not listed, is not taken for gone.</param>
    public static ChosenVersion ChooseVersion(JournalView view, string fileId, string revisionThen, string? revisionNow, IReadOnlyList<Backend.DriveVersion>? versions, bool oldestIfGone, bool whole = true)
    {
        var current = versions?.FirstOrDefault(v => v.Current);
        if (versions is not null && current is null)
        {
            // Not "saved since": that is not known (it was said, review of beta.3). Nor is any listed version known to
            // be an old one: the one the file has may be among them, unmarked.
            return new ChosenVersion(VersionChoice.CurrentNotListed);
        }

        if (revisionNow is not null && current is not null && current.Id != revisionNow)
        {
            return new ChosenVersion(VersionChoice.Changed);
        }

        var old = versions?.Where(v => !v.Current).ToList() ?? [];
        if ((old.FirstOrDefault(v => v.Id == revisionThen) ?? old.FirstOrDefault(v => view.IsSameVersion(v.Id, revisionThen))) is { } then)
        {
            return new ChosenVersion(VersionChoice.Then, then.Id, then.CreatedUtc);
        }

        if (versions is not null && !whole)
        {
            // Not listed, in a list that is short: it may be kept. Neither said to be gone nor replaced by the oldest
            // of what happens to be listed.
            return new ChosenVersion(VersionChoice.ListNotWhole);
        }

        // Without the user's word for the oldest kept, the file is left as it is whatever is found; but where it has that
        // already, or an older one, that is what is said of it, as the look said (review of beta.3: it was listed as
        // not put back, "no longer kept by the Drive", and the run as failed).
        if (old.Count == 0)
        {
            return new ChosenVersion(oldestIfGone ? VersionChoice.NoneOlder : VersionChoice.Gone);
        }

        if (old.Any(v => v.CreatedUtc is null))
        {
            return new ChosenVersion(oldestIfGone ? VersionChoice.NoTimes : VersionChoice.Gone);
        }

        var contents = new Contents(view, fileId, versions!);
        var give = old.OrderBy(v => contents.Of(v).PushedOut ? 0 : 1).ThenBy(v => contents.Of(v).Since).ThenBy(v => v.CreatedUtc).First();
        var given = contents.Of(give);
        if (current is not null)
        {
            if (view.IsSameVersion(current.Id, give.Id))
            {
                return new ChosenVersion(VersionChoice.HasOldest, give.Id, give.CreatedUtc, given.Copy);
            }

            // Older than what would be given: put back from a version since pushed out, where every kept one holds what a
            // kept save made; or, where the one to give is such a copy too, from an earlier one. Where that cannot be
            // told (no time for either), the file is left as it is: it is never moved on to later content on a guess.
            var has = contents.Of(current);
            if (has.PushedOut && (!given.PushedOut || has.Since is not { } mine || given.Since is not { } theirs || mine <= theirs))
            {
                return new ChosenVersion(VersionChoice.HasOlder);
            }
        }

        return oldestIfGone ? new ChosenVersion(VersionChoice.Oldest, give.Id, give.CreatedUtc, given.Copy) : new ChosenVersion(VersionChoice.Gone);
    }

    /// <summary>
    /// Which version of a file to bring into a copy of its folder as it was then: the one from then, or a kept one noted
    /// as holding what it held (an earlier put-back's copy), the current one included; where both are gone and the user
    /// said so, the kept one that holds the oldest content, ranked as <see cref="ChooseVersion"/> ranks them. Nothing is
    /// put on the Drive, so what the file has now does not matter: it may itself be the one to bring.
    /// </summary>
    /// <returns>
    /// <see cref="VersionChoice.Then"/> or <see cref="VersionChoice.Oldest"/> with the version to bring; otherwise
    /// <see cref="VersionChoice.Gone"/> (gone, and the oldest not asked for) or <see cref="VersionChoice.NoTimes"/>.
    /// </returns>
    /// <param name="versions">The versions the Drive keeps of the file now; null if it lists none, when the one from then is asked for as it is.</param>
    /// <param name="whole">Whether a version that is not listed is not kept (<see cref="Backend.DriveVersionList.Complete"/>); false: the one from then, not listed, is not taken for gone.</param>
    public static ChosenVersion ChooseCopyVersion(JournalView view, string fileId, string revisionThen, IReadOnlyList<Backend.DriveVersion>? versions, bool oldestIfGone, bool whole = true)
    {
        if (versions is null)
        {
            return new ChosenVersion(VersionChoice.Then, revisionThen);
        }

        if ((versions.FirstOrDefault(v => v.Id == revisionThen) ?? versions.FirstOrDefault(v => view.IsSameVersion(v.Id, revisionThen))) is { } then)
        {
            return new ChosenVersion(VersionChoice.Then, then.Id, then.CreatedUtc);
        }

        if (!whole)
        {
            return new ChosenVersion(VersionChoice.ListNotWhole);
        }

        if (!oldestIfGone || versions.Count == 0)
        {
            return new ChosenVersion(VersionChoice.Gone);
        }

        if (versions.Any(v => v.CreatedUtc is null))
        {
            return new ChosenVersion(VersionChoice.NoTimes);
        }

        var contents = new Contents(view, fileId, versions);
        var give = versions.OrderBy(v => contents.Of(v).PushedOut ? 0 : 1).ThenBy(v => contents.Of(v).Since).ThenBy(v => v.CreatedUtc).First();

        return new ChosenVersion(VersionChoice.Oldest, give.Id, give.CreatedUtc, contents.Of(give).Copy);
    }

    /// <summary>What each kept version of a file holds, as far as the Drive's list and the history can tell.</summary>
    private sealed class Contents
    {
        private readonly JournalView _view;
        private readonly Dictionary<string, DateTime?> _kept = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTime> _seen = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (bool Copy, bool PushedOut, DateTime? Since)> _held = new(StringComparer.Ordinal);

        public Contents(JournalView view, string fileId, IReadOnlyList<Backend.DriveVersion> versions)
        {
            _view = view;
            foreach (var version in versions)
            {
                _kept.TryAdd(version.Id, version.CreatedUtc);
            }

            foreach (var (revision, at) in view.Versions?.GetValueOrDefault(fileId) ?? [])
            {
                _seen.TryAdd(revision, at);
            }
        }

        /// <summary>
        /// What a kept version holds: whether it is a copy of an earlier one (put back by DA Drive), whether its chain of
        /// copies reaches a version the Drive no longer keeps, and the earliest time known at which its content was there:
        /// of the version and of each it was copied from, the Drive's time for one it keeps, and for one it does not,
        /// when the history first saw it (never before it was made). Null if no time is known.
        /// </summary>
        public (bool Copy, bool PushedOut, DateTime? Since) Of(Backend.DriveVersion version)
        {
            if (_held.TryGetValue(version.Id, out var held))
            {
                return held;
            }

            var copy = false;
            var pushedOut = false;
            var since = version.CreatedUtc;
            foreach (var earlier in _view.SameAs(version.Id))
            {
                copy = true;
                DateTime? at = _kept.TryGetValue(earlier, out var made) ? made : _seen.TryGetValue(earlier, out var seen) ? seen : null;
                pushedOut |= !_kept.ContainsKey(earlier);
                if (at is { } known && (since is null || known < since))
                {
                    since = known;
                }
            }

            return _held[version.Id] = (copy, pushedOut, since);
        }
    }

    /// <summary>The name of the file that marks an encrypted folder: never moved, made or put back by a restore.</summary>
    private static readonly string HeaderName = DADrive.Encryption.FolderHeader.FileName;

    /// <param name="bringBack">
    /// Plan bringing back from the trash what is there (the first round); false once that was done, when what is still
    /// in the trash could not be brought back.
    /// </param>
    /// <param name="leaveAlone">Items never touched, then or now, nor said anything of (DA Drive's own, such as the folder of change records).</param>
    public static RestorePlan Plan(JournalView view, string rootId, IReadOnlyDictionary<string, DriveNow> now, IReadOnlyDictionary<string, Trashed> trash, bool bringBack, Func<string, string?, string, bool>? leaveAlone = null)
    {
        var then = new SortedDictionary<string, JournalNode>(StringComparer.Ordinal);
        var dropped = new HashSet<string>(StringComparer.Ordinal);
        var doubtful = new List<(string Path, JournalNode Node)>();
        foreach (var (path, node) in view.TreeOf(rootId, doubtful))
        {
            // What is below an item left alone is left alone with it.
            if ((node.ParentId is { } above && dropped.Contains(above)) || leaveAlone?.Invoke(node.Id, node.ParentId, node.Name) == true)
            {
                dropped.Add(node.Id);
                continue;
            }

            then[path] = node;
        }

        if (leaveAlone is not null)
        {
            var kept = new Dictionary<string, DriveNow>(StringComparer.Ordinal);
            foreach (var item in now.Values.Where(i => !leaveAlone(i.Id, i.ParentId, i.Name)))
            {
                kept[item.Id] = item;
            }

            foreach (var item in now.Values.Where(i => kept.ContainsKey(i.Id) && RestorePlanner.Above(i.Id, now).Any(a => now.ContainsKey(a) && !kept.ContainsKey(a))).ToList())
            {
                kept.Remove(item.Id);
            }

            now = kept;
        }

        var thenIds = then.Values.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var ordered = then.OrderBy(p => p.Key.Count(c => c == '/')).ThenBy(p => p.Key, StringComparer.Ordinal).ToList();
        var lost = new List<string>();
        var notRestored = new List<(string Id, string Path, string Why)>();
        var unavailable = new HashSet<string>(StringComparer.Ordinal);
        var left = new List<string>();
        var held = new List<string>();
        var comesBack = 0;

        // The history knew everything in the folder then: the folder and every folder in it were listed, with nothing missed since.
        // Not where it cannot be followed by path (a name two items had, or one that is not a name: no Proton app makes
        // either): those are left as they are, and so is what came since, anywhere.
        var complete = doubtful.Count == 0 && view.KnownFolders.Contains(rootId) && then.Values.Where(n => n.IsFolder).All(n => view.KnownFolders.Contains(n.Id));
        left.AddRange(doubtful.Where(d => !now.ContainsKey(d.Node.Id)).Select(d => d.Path));

        var bringing = bringBack && then.Values.Any(n => !now.ContainsKey(n.Id) && trash.ContainsKey(n.Id));
        var places = new Places(now.Values, then.Values);
        var steps = new List<RestoreStep>();
        var comingBack = new HashSet<string>(StringComparer.Ordinal);

        // What was there then, from the top down: each goes into a folder already in its place.
        foreach (var (path, node) in ordered)
        {
            if (node.Name == HeaderName || node.ParentId is not { } parent)
            {
                continue;
            }

            if (comingBack.Contains(parent))
            {
                // Comes back with its folder, if it was trashed with it; if not, it is found missing in the next round.
                comingBack.Add(node.Id);
                comesBack++;
                continue;
            }

            if (now.TryGetValue(node.Id, out var item))
            {
                if (item.Held)
                {
                    held.Add(path);
                }
                else if (!bringing)
                {
                    places.PlaceAt(node.Id, parent, node.Name, path, steps);
                }

                continue;
            }

            if (trash.TryGetValue(node.Id, out var trashed))
            {
                if (bringing)
                {
                    steps.Add(new RestoreStep(RestoreStepKind.BringBack, node.Id, trashed.ParentId, trashed.Name, null, path));
                    comingBack.Add(node.Id);
                }
                else
                {
                    unavailable.Add(node.Id);
                    notRestored.Add((node.Id, path, "still in the Drive's trash"));
                }

                continue;
            }

            if (bringing)
            {
                continue;
            }

            // Only the top folder appears in the trash. Until it comes back we cannot tell which
            // children it still holds, or recreate a missing folder inside it.
            if (unavailable.Contains(parent))
            {
                unavailable.Add(node.Id);
                notRestored.Add((node.Id, path, "its folder was not brought back from the Drive's trash"));
                continue;
            }

            if (node.IsFolder)
            {
                places.Make(node.Id, parent, node.Name, path, steps);
                continue;
            }

            lost.Add(path);
        }

        if (bringing)
        {
            // Only what comes back is done in the first round: where everything goes is worked out once it is back.
            return new RestorePlan(steps, comesBack, lost, notRestored, left, held, complete);
        }

        // What came since: to the trash, the topmost of it, once what was there then has been moved out of it.
        var newcomers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in now.Values.Where(i => i.Id != rootId && !thenIds.Contains(i.Id)))
        {
            if (item.Held)
            {
                held.Add(PathNow(item.Id, now, rootId));
            }
            else if (complete && !view.State.ContainsKey(item.Id) && view.Arrived.TryGetValue(item.Id, out var arrived) && arrived.At > view.At)
            {
                newcomers.Add(item.Id);
            }
            else
            {
                left.Add(PathNow(item.Id, now, rootId));
            }
        }

        // A folder that holds anything that stays (left as it is, or held) stays too: it would take that to the trash.
        // A held item stays where it is now even if it was there then, in a folder made since, say: that folder stays
        // with it (public beta review of 7 December: only items not there then were counted).
        var holdsWhatStays = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in now.Values.Where(i => i.Id != rootId && (i.Held || (!thenIds.Contains(i.Id) && !newcomers.Contains(i.Id)))))
        {
            foreach (var above in Above(item.Id, now))
            {
                if (!holdsWhatStays.Add(above))
                {
                    break;
                }
            }
        }

        var going = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in newcomers.OrderBy(i => Above(i, now).Count()).ThenBy(i => i, StringComparer.Ordinal))
        {
            if (Above(id, now).Any(going.Contains))
            {
                // Goes with the folder above it.
                continue;
            }

            if (holdsWhatStays.Contains(id))
            {
                left.Add(PathNow(id, now, rootId));
                continue;
            }

            going.Add(id);
            steps.Add(new RestoreStep(RestoreStepKind.Trash, id, null, null, null, PathNow(id, now, rootId)));
        }

        // Each file's version then, where it has had another since.
        foreach (var (path, node) in ordered)
        {
            if (!node.IsFolder && now.TryGetValue(node.Id, out var item) && !item.Held && node.Name != HeaderName
                && node.RevisionId is { Length: > 0 } revision && !view.IsSameVersion(item.RevisionId, revision))
            {
                steps.Add(new RestoreStep(RestoreStepKind.PutBackVersion, node.Id, null, null, revision, path, item.RevisionId));
            }
        }

        return new RestorePlan(steps, comesBack, lost, notRestored, left, held, complete);
    }

    /// <summary>The folders above an item now, nearest first.</summary>
    internal static IEnumerable<string> Above(string id, IReadOnlyDictionary<string, DriveNow> now)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { id };
        while (now.TryGetValue(id, out var item) && now.ContainsKey(item.ParentId) && seen.Add(item.ParentId))
        {
            id = item.ParentId;
            yield return id;
        }
    }

    /// <summary>Where an item is now in the sync folder, for saying.</summary>
    internal static string PathNow(string id, IReadOnlyDictionary<string, DriveNow> now, string rootId)
    {
        var parts = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (id != rootId && now.TryGetValue(id, out var item) && seen.Add(id))
        {
            parts.Add(item.Name);
            id = item.ParentId;
        }

        parts.Reverse();

        return string.Join('/', parts);
    }

    /// <summary>Where each item is, and which item has each place, as the steps planned so far leave them.</summary>
    private sealed class Places
    {
        private readonly Dictionary<(string Parent, string Name), string> _occupant = [];
        private readonly Dictionary<string, (string Parent, string Name)> _place = new(StringComparer.Ordinal);
        private readonly ILookup<string, string> _namesThen;

        public Places(IEnumerable<DriveNow> now, IEnumerable<JournalNode> then)
        {
            foreach (var item in now)
            {
                _occupant[(item.ParentId, item.Name)] = item.Id;
                _place[item.Id] = (item.ParentId, item.Name);
            }

            _namesThen = then.Where(n => n.ParentId is not null).ToLookup(n => n.ParentId!, n => n.Name, StringComparer.Ordinal);
        }

        /// <summary>A folder made again, in its place (a place no item has: what had it is put aside first).</summary>
        public void Make(string id, string parent, string name, string path, List<RestoreStep> steps)
        {
            FreePlace(parent, name, id, steps);
            steps.Add(new RestoreStep(RestoreStepKind.MakeFolder, id, parent, name, null, path));
            Set(id, parent, name);
        }

        /// <summary>An item moved, renamed or both, to its place then; what has that place is put aside first.</summary>
        public void PlaceAt(string id, string parent, string name, string path, List<RestoreStep> steps)
        {
            var (atParent, atName) = _place[id];
            if ((atParent, atName) == (parent, name))
            {
                return;
            }

            FreePlace(parent, name, id, steps);
            if (atParent == parent)
            {
                Rename(id, name, path, steps);
            }
            else if (atName == name)
            {
                Move(id, parent, path, steps);
            }
            else if (!_occupant.ContainsKey((atParent, name)))
            {
                Rename(id, name, path, steps);
                Move(id, parent, path, steps);
            }
            else if (!_occupant.ContainsKey((parent, atName)))
            {
                Move(id, parent, path, steps);
                Rename(id, name, path, steps);
            }
            else
            {
                // Its name is taken where it goes, and the name it goes by is taken where it is: by way of a third.
                Rename(id, FreeName(atParent, atName, also: parent), path, steps);
                Move(id, parent, path, steps);
                Rename(id, name, path, steps);
            }
        }

        private void FreePlace(string parent, string name, string id, List<RestoreStep> steps)
        {
            if (_occupant.TryGetValue((parent, name), out var other) && other != id)
            {
                var free = FreeName(parent, name);
                steps.Add(new RestoreStep(RestoreStepKind.PutAside, other, null, free, null, name));
                Set(other, parent, free);
            }
        }

        private void Rename(string id, string name, string path, List<RestoreStep> steps)
        {
            steps.Add(new RestoreStep(RestoreStepKind.Rename, id, null, name, null, path));
            Set(id, _place[id].Parent, name);
        }

        private void Move(string id, string parent, string path, List<RestoreStep> steps)
        {
            steps.Add(new RestoreStep(RestoreStepKind.Move, id, parent, null, null, path));
            Set(id, parent, _place[id].Name);
        }

        private void Set(string id, string parent, string name)
        {
            if (_place.TryGetValue(id, out var was) && _occupant.TryGetValue(was, out var there) && there == id)
            {
                _occupant.Remove(was);
            }

            _place[id] = (parent, name);
            _occupant[(parent, name)] = id;
        }

        /// <summary>A name that nothing has in the folder now (nor in <paramref name="also"/>) and nothing had then: the name, put aside.</summary>
        private string FreeName(string parent, string name, string? also = null)
        {
            var extension = Path.GetExtension(name);
            var stem = extension.Length > 0 && extension.Length < name.Length ? name[..^extension.Length] : name;
            if (stem == name)
            {
                extension = string.Empty;
            }

            for (var n = 1; ; n++)
            {
                var candidate = n == 1 ? $"{stem} (put aside){extension}" : $"{stem} (put aside {n}){extension}";
                if (!_occupant.ContainsKey((parent, candidate)) && !_namesThen[parent].Contains(candidate, StringComparer.Ordinal)
                    && (also is null || (!_occupant.ContainsKey((also, candidate)) && !_namesThen[also].Contains(candidate, StringComparer.Ordinal))))
                {
                    return candidate;
                }
            }
        }
    }
}
