// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Ipc;
using Microsoft.Extensions.Logging;

namespace DADrive.Core;

/// <summary>
/// The Drive's trash on the Drive page: what is in it (read like a folder, see <see cref="StartTrashListing"/>), putting
/// an item back, and deleting items for good. Deleting for good is the one thing DA Drive does that cannot be undone:
/// it is never done by sync, only ever on the user's word, only to items a look at the trash has shown, and only to
/// what has been in the trash for a while (<see cref="TrashRules.DeleteForGoodAfter"/>).
/// </summary>
public sealed partial class DADriveService
{
    /// <summary>The most items put back or deleted in one request: each request answers within its time whatever the trash holds.</summary>
    internal const int TrashActionMost = 100;

    private int? _trashListingId;

    /// <summary>The items the newest look at the trash showed, as shown. Guarded by <see cref="_lock"/>.</summary>
    private readonly Dictionary<string, ListedTrash> _listedInTrash = new(StringComparer.Ordinal);

    /// <summary>An item as the trash was shown with it: when it went there, and whether it is a folder, or may be one (it cannot be read).</summary>
    private sealed record ListedTrash(DateTime? TrashedUtc, bool IsFolder);

    /// <summary>Of those, the items that have the header's name, each with the folder it was in and goes back to.</summary>
    private readonly Dictionary<string, string> _headerNamedInTrash = new(StringComparer.Ordinal);

    /// <summary>
    /// Of those, the items that cannot be read on this computer: not known to have the header's name, and not known
    /// not to. Each is in <see cref="_headerNamedInTrash"/> with the folder it was in, or with none (empty) where
    /// Proton did not say. Guarded by <see cref="_lock"/>.
    /// </summary>
    private readonly HashSet<string> _unreadInTrash = new(StringComparer.Ordinal);

    /// <summary>Called under the lock when another listing takes over or the account goes away.</summary>
    private void ResetTrashListing(int? listingId = null)
    {
        _trashListingId = listingId;
        _listedInTrash.Clear();
        _headerNamedInTrash.Clear();
        _unreadInTrash.Clear();
    }

    private void RememberTrashItem(int listingId, DriveItem item)
    {
        lock (_lock)
        {
            // A previous look may finish reading after a refresh. It can still supply its own pages,
            // but must never replace the time or header information used to approve a deletion.
            if (listingId != _trashListingId || !_listings.ContainsKey(listingId)) return;

            // An item that cannot be read is listed as a file, since nothing of it is known: it may as
            // well be a folder, and is taken for one wherever a folder is the more careful guess.
            _listedInTrash[item.Id] = new ListedTrash(item.TrashedUtc, item.IsFolder || item.Held);
            // By the name the Drive has: a file of the user's in an encrypted folder, named so, is
            // another name there, and marks nothing (fifth review, E12).
            if (!item.NameInPlain && string.Equals(item.Name, DADrive.Encryption.FolderHeader.FileName, StringComparison.Ordinal))
            {
                _headerNamedInTrash[item.Id] = item.ParentId;
            }
            else if (item.Held && !item.IsFolder)
            {
                // One that cannot be read may be a header too: its name is not known. It is taken for one
                // by the folder it was in, which Proton gives in plain; with that not known either (empty),
                // it cannot be told that it is none. (Review of 15 December: such an item, three days in
                // the trash, was deleted for good with nothing asked.)
                _headerNamedInTrash[item.Id] = item.ParentId;
                _unreadInTrash.Add(item.Id);
            }
        }
    }

    /// <summary>
    /// The trash's items with the names of those from an encrypted folder in plain, where this computer has the folder's
    /// key at hand: the folders it syncs, and those the Drive page has opened since DA Drive started. A name is taken
    /// for one of a folder's only if that folder's key opens it, which no other name does; nothing is asked of the
    /// Drive for it. On a computer without the key such an item shows as Proton has it: a name that says nothing.
    /// </summary>
    private async IAsyncEnumerable<DriveItem> TrashInPlainAsync(IAsyncEnumerable<DriveItem> trash, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        List<Encrypted.EncryptedFolder> open;
        lock (_lock)
        {
            open = [.. _encrypted.Values.Select(kept => kept.Folder).Concat(_browsing?.Opened ?? []).Where(folder => !folder.Locked).DistinctBy(folder => folder.RootId)];
        }

        await foreach (var item in trash.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return item.Held ? item : InPlain(item);
        }

        DriveItem InPlain(DriveItem item)
        {
            foreach (var folder in open)
            {
                try
                {
                    if (folder.Names.TryDecrypt(item.Name, out var plain))
                    {
                        return item with { Name = plain, Size = item.Size is { } stored && DADrive.Encryption.ContentFormat.TryPlainSize(stored, out var size) ? size : item.Size, NameInPlain = true };
                    }
                }
                catch (ObjectDisposedException)
                {
                    // The folder was taken off this computer meanwhile: its key is gone with it.
                }
            }

            return item;
        }
    }

    /// <summary>Puts items in the Drive's trash back where they were. In a synced folder they then come back to this computer too.</summary>
    public async Task<TrashActionResult> RestoreFromTrashAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        var asked = ListedInTrash(ids, out _, out var headerNamed, out var notRead);

        // A file with the header's name goes back only to the top of an encrypted folder that is set up on this
        // computer, where it is that folder's header. Put back anywhere else, it would mark a plain folder as an
        // encrypted one for every computer. (A folder merely taken for encrypted because such a file lay in it does
        // not count: that is the state this is to keep from coming back.)
        var kept = new List<TrashFailureInfo>();
        lock (_lock)
        {
            // (One that cannot be read is not known to have that name: it goes back as any item does.)
            foreach (var (id, parent) in headerNamed.Where(named => !notRead.Contains(named.Key)))
            {
                if (KeyAtHandOf(parent) is null)
                {
                    asked.Remove(id);
                    kept.Add(new TrashFailureInfo(id, $"\"{DADrive.Encryption.FolderHeader.FileName}\" is the name of the file that marks an encrypted folder, and the folder this one was in is not an encrypted folder set up on this computer: put back there, it could make a plain folder look like an encrypted one. It stays in the trash. (If it is the header of an encrypted folder of yours, put it back on a computer where that folder is synced.)"));
                }
            }
        }

        IReadOnlyList<TrashFailure> failed = [];
        if (asked.Count > 0)
        {
            failed = await Changing(browser => browser.RestoreFromTrashAsync(asked, cancellationToken), cancellationToken).ConfigureAwait(false);
            NoLongerInTrash(asked, failed);
        }

        return new TrashActionResult(asked.Count - failed.Count, [.. kept, .. failed.Select(f => new TrashFailureInfo(f.Id, f.Problem))]);
    }

    /// <summary>
    /// Deletes items in the Drive's trash for good: each only if it is in the trash as the trash was shown with it, read
    /// afresh just before, and only if no sync folder of this computer is it or is in it. The header file of an
    /// encrypted folder whose key is here is deleted only if the folder has a header in place. And nothing is deleted
    /// that has not been in the trash for three days (<see cref="TrashRules.DeleteForGoodAfter"/>).
    /// </summary>
    /// <remarks>
    /// Public beta review of 7 December, second check: an item was deleted on the strength of having been shown, though
    /// it had been put back and trashed again since (from another computer, with a file added to it meanwhile), and a
    /// folder holding a sync folder was deleted with it, as only the sync folder's own ID was checked. Proton deletes a
    /// folder with all that is in it, and offers no way to make that depend on what it holds: what is checked here is
    /// checked a moment before, not as one with the deletion.
    /// </remarks>
    public async Task<TrashActionResult> DeleteFromTrashAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        // What is kept by a rule of DA Drive's own is said to the user, whoever asked (see Refused), and whatever
        // became of the rest of the request.
        var because = new List<(KeptBecause Why, DateTime? From)>();
        try
        {
            return await DeleteFromTrashAsync(ids, because, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Refused(because);
        }
    }

    private async Task<TrashActionResult> DeleteFromTrashAsync(IReadOnlyList<string> ids, List<(KeptBecause Why, DateTime? From)> because, CancellationToken cancellationToken)
    {
        List<string> asked;
        Dictionary<string, ListedTrash> shown;
        Dictionary<string, string> headerNamed;
        HashSet<string> notRead;
        try
        {
            asked = ListedInTrash(ids, out shown, out headerNamed, out notRead);
        }
        catch (ServiceException ex) when (ids is { Count: > 0 })
        {
            // Items the trash was not shown with, or more than one request takes: what a program that never looked asks.
            throw Refused(ids.Count, ex);
        }

        // What has not been in the trash long enough stays, whoever asks. By the time the trash was shown with, which
        // is Proton's: nothing is asked of the Drive for it, and further down an item is deleted only if that time is
        // still the one Proton gives. So no request brings the wait forward, and one that asks for a whole trash of
        // fresh items costs nothing.
        var tooSoon = new List<TrashFailureInfo>();
        if (DeleteForGoodAfter is var wait && wait > TimeSpan.Zero)
        {
            var behind = TrashClockBehind() ?? throw Refused(asked.Count, ClockRefusal());
            tooSoon.AddRange(asked.Select(id => TooSoon(id, shown[id].TrashedUtc, wait, behind)).OfType<TrashFailureInfo>());
            because.AddRange(tooSoon.Select(soon => (soon.DeletableFromUtc is null ? KeptBecause.TimeNotKnown : KeptBecause.TooSoon, soon.DeletableFromUtc)));
            if (tooSoon.Count != 0)
            {
                var ineligible = tooSoon.Select(soon => soon.Id).ToHashSet(StringComparer.Ordinal);
                asked.RemoveAll(ineligible.Contains);
                foreach (var id in ineligible) headerNamed.Remove(id);
            }
            if (asked.Count == 0)
            {
                return new TrashActionResult(0, tooSoon);
            }
        }

        // An encrypted folder's header that is in the trash (removed in Proton's web app, or by the server) is not
        // deleted for good while the folder has no other: see OnlyHeadersAsync.
        var onlyHeaders = headerNamed.Count > 0 ? await OnlyHeadersAsync(headerNamed, notRead, cancellationToken).ConfigureAwait(false) : [];

        // The sync folders of this computer, and every folder above each on the Drive: none of them is deleted for good
        // while the folder is on the list. Restored, it syncs again; deleted, it never can.
        var holdsSyncFolder = new Dictionary<string, Configuration.SyncFolder>(StringComparer.Ordinal);
        var unknownAbove = false;
        foreach (var folder in _folders.Folders)
        {
            holdsSyncFolder.TryAdd(folder.RemoteFolderId, folder);
            try
            {
                foreach (var above in await Browse(browser => browser.AncestryThroughTrashAsync(folder.RemoteFolderId, cancellationToken), cancellationToken).ConfigureAwait(false))
                {
                    holdsSyncFolder.TryAdd(above, folder);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                unknownAbove = true;
            }
        }

        // As each is now: still in the trash, put there when it was as shown. Asked last, after what may take a while
        // (where the sync folders are), so that as little time as can be lies between this look and the deleting.
        var now = await Browse(browser => browser.TrashedNowAsync(asked, cancellationToken), cancellationToken).ConfigureAwait(false)
            ?? throw new ServiceException("This Drive cannot say what is in its trash now, so nothing was deleted.");

        var kept = tooSoon;
        var toDelete = new List<string>(asked.Count);
        foreach (var id in asked)
        {
            if (holdsSyncFolder.TryGetValue(id, out var synced))
            {
                because.Add((KeptBecause.SyncFolder, null));
                kept.Add(new TrashFailureInfo(id, synced.RemoteFolderId == id
                    ? $"That Drive folder is synced with {synced.LocalPath} on this computer. Restore it to sync again, or take the folder off the list of sync folders first (Folders page)."
                    : $"It holds the Drive folder synced with {synced.LocalPath} on this computer. Restore it to sync again, or take that folder off the list of sync folders first (Folders page)."));
            }
            else if (onlyHeaders.TryGetValue(id, out var onlyHeader))
            {
                because.Add((onlyHeader.Read ? KeptBecause.OnlyHeader : KeptBecause.NotChecked, null));
                kept.Add(new TrashFailureInfo(id, onlyHeader.Problem));
            }
            else if (unknownAbove && shown[id].IsFolder)
            {
                because.Add((KeptBecause.NotChecked, null));
                kept.Add(new TrashFailureInfo(id, "Where this computer's sync folders are on the Drive could not be read just now, so it could not be told whether this folder holds one. It was not deleted. Try again in a moment."));
            }
            else if (now.TryGetValue(id, out var unread) && unread is null && shown[id].TrashedUtc is not null)
            {
                // In the trash, and Proton gave no time for it this once (an item that cannot be read, whose time is
                // asked for by itself): not known to be as it was shown, and not said to have changed either.
                because.Add((KeptBecause.NotChecked, null));
                kept.Add(new TrashFailureInfo(id, "When it went to the trash could not be read just now, so it could not be told whether it is still as the trash was shown. It was not deleted. Open the trash again in a moment."));
            }
            else if (!now.TryGetValue(id, out var trashedNow) || trashedNow != shown[id].TrashedUtc)
            {
                because.Add((KeptBecause.Changed, null));
                kept.Add(new TrashFailureInfo(id, "It changed since the trash was shown: it was put back, or moved to the trash again (perhaps from another computer), and may hold more now. It was not deleted. Open the trash again, and look before deleting it."));
            }
            else
            {
                toDelete.Add(id);
            }
        }

        // Once more, by the time as it is known now: the requests above each brought Proton's, and one of them may have
        // shown this computer's clock to be wrong, or the time first reckoned with to have been too late. (Review of 15
        // December: the wait was reckoned once, before any of them, by this computer's clock alone.)
        if (toDelete.Count > 0 && wait > TimeSpan.Zero)
        {
            var behind = TrashClockBehind() ?? throw Refused(toDelete.Count, ClockRefusal());
            foreach (var soon in toDelete.Select(id => TooSoon(id, now[id], wait, behind)).OfType<TrashFailureInfo>().ToList())
            {
                toDelete.Remove(soon.Id);
                because.Add((soon.DeletableFromUtc is null ? KeptBecause.TimeNotKnown : KeptBecause.TooSoon, soon.DeletableFromUtc));
                kept.Add(soon);
            }
        }

        IReadOnlyList<TrashFailure> failed = [];
        if (toDelete.Count > 0)
        {
            failed = await Browse(browser => browser.DeleteFromTrashAsync(toDelete, cancellationToken), cancellationToken).ConfigureAwait(false);
            NoLongerInTrash(toDelete, failed);
            if (_backend is { } backend)
            {
                // What was deleted no longer counts against the Drive's space.
                _ = RefreshStorageAfterDeletingAsync(backend);
            }
        }

        return new TrashActionResult(toDelete.Count - failed.Count, [.. kept, .. failed.Select(f => new TrashFailureInfo(f.Id, f.Problem))]);
    }

    /// <summary>Why DA Drive kept an item it was asked to delete for good, by a rule of its own.</summary>
    internal enum KeptBecause
    {
        /// <summary>In the trash for less than <see cref="TrashRules.DeleteForGoodAfter"/>.</summary>
        TooSoon,

        /// <summary>When it went to the trash is not known.</summary>
        TimeNotKnown,

        /// <summary>It is, or holds, the Drive folder of a sync folder of this computer.</summary>
        SyncFolder,

        /// <summary>The header of an encrypted folder that has no header in place.</summary>
        OnlyHeader,

        /// <summary>What it is now, or what it holds, could not be read from the Drive.</summary>
        NotChecked,

        /// <summary>Put back or trashed again since the trash was shown.</summary>
        Changed,
    }

    /// <summary>
    /// The last requests to delete for good that DA Drive refused, in whole or in part, newest first: for the app to say
    /// on the desktop. The one who asked is told in the answer; this tells the user, who may not be the one who asked:
    /// the service takes this request from any program running as them. Guarded by <see cref="_lock"/>.
    /// </summary>
    private readonly List<RefusedDeletionInfo> _refusedDeletions = [];

    /// <summary>The copies the engine kept under names of its own, newest first (<see cref="KeptCopyInfo"/>). Guarded by <see cref="_lock"/>.</summary>
    private readonly List<KeptCopyInfo> _keptCopies = [];

    private void RecordKeptCopy(int folderId, string path, DADrive.Sync.Linux.FileSystem.KeptCopyWhy why)
    {
        _logger.LogInformation("The engine kept a copy under a name of its own ({Why})", why);
        lock (_lock)
        {
            var at = DateTime.UtcNow;
            _keptCopies.RemoveAll(k => k.FolderId == folderId && k.Path == path);
            _keptCopies.Insert(0, new KeptCopyInfo(folderId, path, why switch
            {
                DADrive.Sync.Linux.FileSystem.KeptCopyWhy.NameClash => "name clash",
                DADrive.Sync.Linux.FileSystem.KeptCopyWhy.DeleteConflict => "delete conflict",
                _ => "edit conflict",
            }, at));
            if (_keptCopies.Count > ServiceState.ListedAtMost)
            {
                _keptCopies.RemoveAt(_keptCopies.Count - 1);
            }
        }

        OnChanged();
    }

    /// <summary>The copies kept in the sync folders there are now. Under <see cref="_lock"/>.</summary>
    private IReadOnlyList<KeptCopyInfo>? KeptCopiesInfo() =>
        _keptCopies.Count == 0 ? null : _keptCopies.Where(k => _folders.Folders.Any(f => f.Id == k.FolderId)).ToList() is { Count: > 0 } kept ? kept : null;

    /// <summary>The most refused requests kept (<see cref="_refusedDeletions"/>).</summary>
    internal const int RefusedDeletionsKept = 5;

    /// <summary>Notes a request refused as a whole, and gives back its refusal to be thrown.</summary>
    private ServiceException Refused(int items, ServiceException refusal)
    {
        Refused(items, refusal.Message);

        return refusal;
    }

    /// <summary>Notes the items of a request that were kept, if any, with why (<see cref="WhyKept"/>).</summary>
    private void Refused(IReadOnlyList<(KeptBecause Why, DateTime? From)> kept)
    {
        if (kept.Count > 0)
        {
            Refused(kept.Count, WhyKept(kept));
        }
    }

    private void Refused(int items, string why)
    {
        _logger.LogWarning("Asked to delete {Count} item(s) in the Drive's trash for good, and did not: {Why}", items, why);
        lock (_lock)
        {
            // Each later than the last, so that the app can tell one it has said from one it has not.
            var at = DateTime.UtcNow;
            if (_refusedDeletions.Count > 0 && at <= _refusedDeletions[0].AtUtc)
            {
                at = _refusedDeletions[0].AtUtc.AddTicks(1);
            }

            _refusedDeletions.Insert(0, new RefusedDeletionInfo(items, why, at));
            if (_refusedDeletions.Count > RefusedDeletionsKept)
            {
                _refusedDeletions.RemoveAt(_refusedDeletions.Count - 1);
            }
        }

        OnChanged();
    }

    /// <summary>
    /// Why the items of one request were kept, in words for the user: the reason most of them share, and how many were
    /// kept for others. Each item's own reason, with what to do about it, goes to whoever asked.
    /// </summary>
    internal static string WhyKept(IReadOnlyList<(KeptBecause Why, DateTime? From)> kept)
    {
        var most = kept.GroupBy(k => k.Why).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First();
        var count = most.Count();
        var others = kept.Count - count;
        var many = count > 1;
        var subject = others == 0 ? (many ? "They" : "It") : many ? $"{count:N0} of them" : "One of them";
        var (they, them, are, were, hold) = many ? ("They", "them", "are", "were", "hold") : ("It", "it", "is", "was", "holds");
        var words = TrashRules.DeleteForGoodAfterWords;
        var why = most.Key switch
        {
            KeptBecause.TooSoon =>
                $"{subject} went to the trash less than {words} ago, and DA Drive deletes for good only what has been there that long, so that nothing is destroyed through it before you have had time to notice. "
                + $"{they} can {(many ? "all " : string.Empty)}be deleted here from {Shown(most.Max(k => k.From) ?? DateTime.MaxValue)}.",
            KeptBecause.TimeNotKnown =>
                $"{subject} went to the trash at a time that is not known, and DA Drive deletes for good only what has been in the trash for {words}. Proton's web app can delete {them}.",
            KeptBecause.SyncFolder =>
                $"{subject} {are}, or {hold}, the Drive folder of one of this computer's sync folders. Restore {them} to sync again, or take the folder off the list of sync folders first.",
            KeptBecause.OnlyHeader =>
                $"{subject} {are}, or may be, the header file of an encrypted folder that has no header in place on the Drive now: without it your code alone cannot open the folder. Restore {them} instead.",
            KeptBecause.Changed =>
                $"{subject} changed since the trash was shown: put back, or moved to the trash again, perhaps from another computer.",
            _ => $"{subject} could not be checked on the Drive just now, so {they.ToLowerInvariant()} {were} not deleted.",
        };

        return others == 0 ? why : $"{why} The other {others:N0} {(others == 1 ? "was" : "were")} kept for other reasons.";
    }

    /// <summary>
    /// How far behind this computer's clock the time is by which an item's days in the trash are counted (zero or
    /// more), or null if there is no time to go by: the clocks differ by more than is allowed, or Proton has not given
    /// its time yet. That time is the earlier of this computer's and Proton's, as its latest answer gave it. When an
    /// item went to the trash is Proton's word, by Proton's clock; a computer whose clock ran a few minutes fast, within
    /// what is allowed, deleted that many minutes short of the three days (review of 15 December). The earlier of the
    /// two, so that neither a clock that is fast here nor an answer dated late brings the day forward.
    /// </summary>
    private TimeSpan? TrashClockBehind()
    {
        var backend = _backend;
        if (_clockHeld || backend is null || backend.ClockSkew is not null || backend.TimeAheadOfHere is not { } ahead)
        {
            return null;
        }

        return ahead < TimeSpan.Zero ? ahead.Negate() : TimeSpan.Zero;
    }

    private static ServiceException ClockRefusal() => new(
        "This computer's clock is too far from Proton's, or Proton has not given its time yet, so DA Drive cannot tell how long anything has been in your Drive's trash. Nothing is deleted for good until the clocks agree.");

    /// <summary>How long an item must have been in the Drive's trash before it is deleted for good; no wait if zero (tests only).</summary>
    private TimeSpan DeleteForGoodAfter => _folderOptions.DeleteForGoodAfter ?? TrashRules.DeleteForGoodAfter;

    /// <summary>
    /// Why an item is not deleted for good yet, if it has not been in the trash long enough; null if it has. An item
    /// whose time in the trash is not known, or is ahead of this computer's clock, has not.
    /// </summary>
    /// <param name="behind">How far behind this computer's clock the time is that the days are counted by (<see cref="TrashClockBehind"/>).</param>
    private static TrashFailureInfo? TooSoon(string id, DateTime? trashedUtc, TimeSpan wait, TimeSpan behind)
    {
        if (trashedUtc is not { } trashed)
        {
            return new TrashFailureInfo(id, $"When it went to the trash is not known, and DA Drive deletes for good only what has been in the trash for {TrashRules.DeleteForGoodAfterWords}. It was not deleted. Proton's web app can delete it.");
        }

        // (A time so late that the wait cannot be added to it is not one Proton gives; it stays, like one ahead of the clock.)
        // From when by this computer's clock, which is the one the user reads and the app compares with.
        var from = trashed > DateTime.MaxValue - wait - behind ? DateTime.MaxValue : trashed + wait + behind;

        return from <= DateTime.UtcNow
            ? null
            : new TrashFailureInfo(
                id,
                $"It went to the trash less than {TrashRules.DeleteForGoodAfterWords} ago, and DA Drive deletes for good only what has been there that long, so that nothing is destroyed through it before you have had time to notice. It can be deleted here from {Shown(from)}. If it should not be in the trash, restore it. To free its space sooner, delete it in Proton's web app.",
                from);
    }

    /// <summary>
    /// The items asked for, if each is one the newest look at the trash showed: nothing else is put back, and above all
    /// nothing else is deleted, whatever the request names.
    /// </summary>
    /// <param name="ids">The items chosen in the trash.</param>
    /// <param name="shown">Times and kinds from the same look as the header checks, even if a refresh starts next.</param>
    /// <param name="headerNamed">
    /// Of those, the files with the header's name, and the folder each was in: taken under the same lock as the check
    /// that they are listed, so that a listing begun in between (which forgets both) cannot let one through unseen.
    /// </param>
    /// <param name="unread">Of those, the ones that cannot be read, and so are only taken for headers (<see cref="_unreadInTrash"/>).</param>
    private List<string> ListedInTrash(IReadOnlyList<string>? ids, out Dictionary<string, ListedTrash> shown,
        out Dictionary<string, string> headerNamed, out HashSet<string> unread)
    {
        if (ids is not { Count: > 0 })
        {
            throw new ServiceException("Nothing was chosen.");
        }

        if (ids.Count > TrashActionMost)
        {
            throw new ServiceException($"At most {TrashActionMost} items are taken from the trash in one request.");
        }

        var asked = ids.Distinct(StringComparer.Ordinal).ToList();
        lock (_lock)
        {
            if (asked.Any(id => id is not { Length: > 0 and <= LongestId } || !_listedInTrash.ContainsKey(id)))
            {
                throw new ServiceException("The trash has changed since it was shown. Open it again.");
            }

            shown = asked.ToDictionary(id => id, id => _listedInTrash[id], StringComparer.Ordinal);
            headerNamed = asked.Where(_headerNamedInTrash.ContainsKey).ToDictionary(id => id, id => _headerNamedInTrash[id], StringComparer.Ordinal);
            unread = asked.Where(_unreadInTrash.Contains).ToHashSet(StringComparer.Ordinal);
        }

        return asked;
    }

    private void NoLongerInTrash(IReadOnlyList<string> asked, IReadOnlyList<TrashFailure> failed)
    {
        var still = failed.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        lock (_lock)
        {
            foreach (var id in asked.Where(id => !still.Contains(id)))
            {
                _listedInTrash.Remove(id);
                _headerNamedInTrash.Remove(id);
                _unreadInTrash.Remove(id);
            }
        }
    }
}
