// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Safety;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core.Sync;

/// <summary>
/// The items a sync folder's engine fails to sync for a reason that does not pass by itself: a file this computer does
/// not let it read, a name the Drive cannot hold. The engine tries such an item again about every minute and fails
/// again; the activity list shows each failure, but the folder would say "up to date" beside it. This is what lets the
/// folder say what in it is not synced.
/// </summary>
/// <remarks>
/// <para>
/// Failures that pass (a file in use, a change during the transfer, Proton not reached) are not kept at first, nor are
/// the refusals DA Drive itself makes, which are shown where the user can answer them. One that comes back at every try
/// for a while is kept all the same (<see cref="PassingTriesNamedAfter"/>): an item the Drive refused each time kept
/// the folder at "Syncing" for good, naming nothing.
/// </para>
/// <para>
/// An item is forgotten when the engine syncs it. The engine does not try a failing item every minute for long: it
/// leaves more and more between two tries, up to half an hour, and says nothing meanwhile (and after Proton refused an
/// item for a folder that is full, it holds back everything that would add to that folder). So an item is kept through
/// that silence (<see cref="PassingForgottenAfter"/>), not for three minutes as it was: the card went quiet after a few
/// minutes, and the folder said "Syncing" for good with the files only on this computer (seen over eleven minutes on
/// the stand-in, 15 December 2026, for a full folder and for a file that may not be read).
/// </para>
/// <para>
/// A failing file that is deleted or moved away is one the engine says nothing more of, ever. So that it is not told
/// of for an hour after it is gone, an item going up that has been quiet for <see cref="ForgottenAfter"/> is looked for
/// on this computer by whoever holds this (<see cref="Quiet"/>), and forgotten if it is not there (<see cref="Gone"/>).
/// </para>
/// </remarks>
internal sealed class FailingItems(TimeProvider? clock = null)
{
    /// <summary>
    /// How long the engine has said nothing of a failing item before it is looked for on this computer: at first the
    /// engine tries it again about every minute, so three with nothing said mean it is trying less often, or not at all.
    /// </summary>
    public static readonly TimeSpan ForgottenAfter = TimeSpan.FromMinutes(3);

    /// <summary>The same, for this one: <see cref="ForgottenAfter"/> unless a test of what looks for quiet items shortens it.</summary>
    internal TimeSpan QuietAfter { get; set; } = ForgottenAfter;

    /// <summary>
    /// An item whose every try fails for a reason that would pass by itself is named as failing once it has failed so
    /// this many times in a row, over at least <see cref="PassingLastingAfter"/>.
    /// </summary>
    public const int PassingTriesNamedAfter = 5;

    /// <summary>See <see cref="PassingTriesNamedAfter"/>.</summary>
    public static readonly TimeSpan PassingLastingAfter = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long a failing item is kept with nothing said of it: the engine tries an item that keeps failing less and
    /// less often, up to half an hour apart.
    /// </summary>
    public static readonly TimeSpan PassingForgottenAfter = TimeSpan.FromHours(1);

    /// <summary>
    /// The most items kept track of in one sync folder; with more failing, the folder is described by these, and said
    /// to have that many "or more" (a folder with thousands of files over what Proton takes in one folder said "1000
    /// items"). For each folder by itself: it was for all of them together, so that one folder with a thousand failing
    /// items left another's unrecorded, and that other said nothing at all of what was not synced in it (review of 15
    /// December).
    /// </summary>
    internal const int Kept = 1000;

    /// <summary>
    /// The folders in which an item failed that could not be kept track of, there being <see cref="Kept"/> already,
    /// and when last: such a folder has "or more", whatever becomes of the items that are kept.
    /// </summary>
    private readonly Dictionary<int, DateTimeOffset> _beyond = [];

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private readonly Dictionary<(int FolderId, string Path), (DateTimeOffset Last, string Why, TimeSpan Lapse, bool GoingUp)> _items = [];

    /// <summary>Items whose tries fail for a reason that would pass: since when, the last, and how many in a row.</summary>
    private readonly Dictionary<(int FolderId, string Path), (DateTimeOffset First, DateTimeOffset Last, int Tries)> _passing = [];

    /// <summary>The engine said something of an item.</summary>
    /// <param name="failed">Whether it failed; if not, whether it <paramref name="ended"/> (synced, skipped, stopped) or is only being tried.</param>
    /// <returns>Whether what the folder says may have changed.</returns>
    /// <param name="toDrive">Whether the item was going up to the Drive or coming down, where that is known.</param>
    public bool Record(int folderId, string path, bool failed, bool ended, FileSystemErrorCode code, string? message, bool? toDrive = null)
    {
        var ownRefusal = Failures.IsOwnRefusal(message);
        var why = !failed ? null : ownRefusal ? OwnLasting(message!) : Lasting(code, toDrive);
        var key = (folderId, path);
        lock (_lock)
        {
            var now = _clock.GetUtcNow();
            var lapse = PassingForgottenAfter;
            if (why is null && failed && !ownRefusal)
            {
                // A reason that would pass: counted, and named once it has not passed for a while.
                var tries = _passing.TryGetValue(key, out var before) && now - before.Last <= PassingForgottenAfter
                    ? (before.First, Last: now, Tries: before.Tries + 1)
                    : (First: now, Last: now, Tries: 1);
                if (_passing.ContainsKey(key) || _passing.Keys.Count(k => k.FolderId == folderId) < Kept)
                {
                    _passing[key] = tries;
                }

                if (tries.Tries >= PassingTriesNamedAfter && now - tries.First >= PassingLastingAfter)
                {
                    why = $"it has failed at every try for a while: {ReasonOf(Failures.Describe(code, message, toDrive))}";
                }
            }
            else if (failed || ended)
            {
                _passing.Remove(key);
            }

            if (why is not null)
            {
                if (!_items.ContainsKey(key) && _items.Keys.Count(k => k.FolderId == folderId) >= Kept)
                {
                    // Not kept track of, but not unsaid: the folder has more than it names.
                    var first = !_beyond.ContainsKey(folderId);
                    _beyond[folderId] = now;

                    return first;
                }

                var known = _items.TryGetValue(key, out var was) && was.Why == why;
                _items[key] = (now, why, lapse, toDrive == true);

                return !known;
            }

            // Failed again, this time for a reason that would pass (Proton not reached, say): it is no more synced than
            // it was, and stays told of with the reason that does not pass. It was forgotten at that, until its next
            // try failed for the lasting reason again, which the engine may leave half an hour (review of 15 December).
            if (failed && !ownRefusal)
            {
                if (_items.TryGetValue(key, out var still))
                {
                    _items[key] = still with { Last = now };
                }

                return false;
            }

            // Being tried again says nothing yet: the item stays as it was until that try ends.
            return (failed || ended) && _items.Remove(key);
        }
    }

    /// <summary>
    /// The items going up to the Drive of which the engine has said nothing for <see cref="ForgottenAfter"/>: it is
    /// trying them less often, or they are no longer on this computer where they were (deleted, or moved away), of
    /// which it says nothing at all. Whoever holds this looks, off its own thread and within a limit, and says which
    /// are gone (<see cref="Gone"/>). Not those coming down, which are not here because they could not be brought.
    /// </summary>
    public IReadOnlyList<(int FolderId, string Path)> Quiet()
    {
        lock (_lock)
        {
            var now = _clock.GetUtcNow();

            return [.. _items.Where(i => i.Value.GoingUp && now - i.Value.Last > QuietAfter).Select(i => i.Key)];
        }
    }

    /// <summary>An item that was failing is no longer on this computer where it was: nothing is left to say of it there.</summary>
    /// <returns>Whether it was kept, and is forgotten. Not one the engine has spoken of meanwhile: that is another try, of something that is there.</returns>
    public bool Gone(int folderId, string path)
    {
        lock (_lock)
        {
            return _items.TryGetValue((folderId, path), out var item) && item.GoingUp && _clock.GetUtcNow() - item.Last > QuietAfter && _items.Remove((folderId, path));
        }
    }

    /// <summary>A failure's words as a reason inside a sentence: "Proton's servers had a problem", "it is in use".</summary>
    private static string ReasonOf(string said)
    {
        var reason = said.Split(';', 2)[0].TrimEnd('.');

        return reason.StartsWith("Proton", StringComparison.Ordinal) || reason.Length == 0 ? reason : char.ToLowerInvariant(reason[0]) + reason[1..];
    }

    /// <summary>A sync folder is no longer synced (removed, stopped): nothing in it is failing.</summary>
    public void Forget(int? folderId = null)
    {
        lock (_lock)
        {
            foreach (var key in _items.Keys.Where(k => folderId is null || k.FolderId == folderId).ToList())
            {
                _items.Remove(key);
            }

            foreach (var key in _passing.Keys.Where(k => folderId is null || k.FolderId == folderId).ToList())
            {
                _passing.Remove(key);
            }

            foreach (var folder in _beyond.Keys.Where(k => folderId is null || k == folderId).ToList())
            {
                _beyond.Remove(folder);
            }
        }
    }

    /// <summary>Whether anything is kept, in any folder: while there is, what the folders say may lapse.</summary>
    public bool Any()
    {
        lock (_lock)
        {
            return _items.Count > 0 || _beyond.Count > 0;
        }
    }

    /// <summary>
    /// Why an item is failing, in words for the user; for a folder, why something in it is. Null if it is not.
    /// </summary>
    /// <param name="path">The item's path in its sync folder.</param>
    public string? WhyFailing(int folderId, string path, bool isFolder)
    {
        lock (_lock)
        {
            var now = _clock.GetUtcNow();
            // A folder can itself be refused before the engine tries any of its children.
            if (_items.TryGetValue((folderId, path), out var item) && now - item.Last <= item.Lapse)
            {
                return $"Not synced: {item.Why}. It is tried again {HowOften}.";
            }

            if (!isFolder) return null;

            var below = path + "/";
            var inside = _items.Where(i => i.Key.FolderId == folderId && i.Key.Path.StartsWith(below, StringComparison.Ordinal) && now - i.Value.Last <= i.Value.Lapse).ToList();

            return inside.Count switch
            {
                0 => null,
                1 => $"An item in this folder is not synced: {inside[0].Key.Path} ({inside[0].Value.Why}).",
                _ => $"{inside.Count} items in this folder are not synced.",
            };
        }
    }

    /// <summary>What in a sync folder is not synced, in words for the user; null if nothing.</summary>
    public string? Describe(int folderId)
    {
        List<KeyValuePair<(int FolderId, string Path), (DateTimeOffset Last, string Why, TimeSpan Lapse, bool GoingUp)>> failing;
        bool more;
        lock (_lock)
        {
            var now = _clock.GetUtcNow();
            foreach (var lapsed in _items.Where(i => now - i.Value.Last > i.Value.Lapse).Select(i => i.Key).ToList())
            {
                _items.Remove(lapsed);
            }

            foreach (var lapsed in _passing.Where(i => now - i.Value.Last > PassingForgottenAfter).Select(i => i.Key).ToList())
            {
                _passing.Remove(lapsed);
            }

            foreach (var lapsed in _beyond.Where(i => now - i.Value > PassingForgottenAfter).Select(i => i.Key).ToList())
            {
                _beyond.Remove(lapsed);
            }

            failing = [.. _items.Where(i => i.Key.FolderId == folderId).OrderBy(i => i.Key.Path, StringComparer.Ordinal)];

            // No more are kept track of than this: there may be any number beyond.
            more = failing.Count >= Kept || _beyond.ContainsKey(folderId);
        }

        if (failing.Count == 0)
        {
            // None kept track of now, but some that could not be kept were failing a while ago: not to be left unsaid.
            return more ? $"Items here are not synced. They are tried again {HowOften}." : null;
        }

        var (path, why) = (failing[0].Key.Path, failing[0].Value.Why);
        var often = HowOften;

        return failing.Count == 1 && !more
            ? $"An item here is not synced: {path} ({why}). It is tried again {often}."
            : $"{(failing.Count == 1 ? "Items" : $"{failing.Count:N0} items{(more ? " or more" : string.Empty)}")} here are not synced, {path} among them ({why}). They are tried again {often}.";
    }

    /// <summary>
    /// How often an item kept so is tried again, in words: every minute or so at first, then less and less often, up
    /// to half an hour apart. (It said "every minute or so" of all but the passing failures, which was true of the
    /// first few minutes.)
    /// </summary>
    private const string HowOften = "from time to time";

    /// <summary>
    /// Why, for a refusal of DA Drive's own that the user is asked about nowhere else and that stays until they do
    /// something about the item; null for the holds that have their own question (a damaged file, many removals).
    /// </summary>
    private static string? OwnLasting(string message) =>
        message.Contains("This is an encrypted folder, which is synced only as a sync folder of its own", StringComparison.Ordinal)
            ? "it is in an encrypted folder, which is synced only as a sync folder of its own, with your DA Drive code"
        : message.Contains("marks an encrypted folder for DA Drive on every computer", StringComparison.Ordinal)
            ? "a file of that name marks an encrypted folder, and is not uploaded from a folder that is not one"
        : message.Contains("The name is longer than an encrypted folder can hold", StringComparison.Ordinal)
            ? "its name is longer than an encrypted folder can hold"
        : message.Contains("The file is larger than an encrypted folder can hold", StringComparison.Ordinal)
            ? "it is larger than an encrypted folder can hold"
        : message.Contains(Encrypted.EncryptedFileSystemClient.LockedText, StringComparison.Ordinal)
            ? "it is in an encrypted folder that this computer cannot open"
        : message.Contains(ProtonDocuments.TakesNoContentText, StringComparison.Ordinal)
            ? "the Drive has it as a Proton Doc or Sheet, which is changed in the browser, so what is in its file here is not uploaded. If the file holds something you want, copy it somewhere else first. To have the document's placeholder back, move the file to the Trash here, then put the document back from the trash on the Drive page"
        : message.Contains(DADrive.Sync.Linux.FileSystem.NeverSynced.Refusal, StringComparison.Ordinal)
            ? "it was removed on the Drive, and stays here because it holds things that were never on the Drive (another disk, a link, a special file, a name that is not valid text, an excluded item, or a temporary file). Once they are moved out, it goes to the Trash"
        : message.Contains(DADrive.Sync.Linux.FileSystem.NeverSynced.ChangedRefusal, StringComparison.Ordinal)
            ? "it was removed on the Drive while a file in it was being changed here, and stays here until that change has gone up as a file of its own"
        : message.Contains(DADrive.Sync.Linux.FileSystem.NeverSynced.Excluded, StringComparison.Ordinal)
            ? "it stays on this computer because your rules exclude it from sync"
        : message.Contains(DADrive.Sync.Linux.FileSystem.NeverSynced.FileRefusal, StringComparison.Ordinal)
            ? "DA Drive cannot confirm that this file has no local edits. It kept the file here. Choose Check for damage now: an edit is then reported, with Restore and Keep. If nothing is found, move the file out of the sync folder to let the Drive's change through"
        : message.Contains(DADrive.Sync.Linux.FileSystem.OnDemand.OnDemandStore.NotAsSyncedRefusal, StringComparison.Ordinal)
            ? "DA Drive cannot confirm that these contents are on Drive. It kept the local file. Copy it somewhere safe before replacing it"
        : message.Contains(DADrive.Sync.Linux.FileSystem.Writers.Refusal, StringComparison.Ordinal)
            ? "a program has it open for writing, so the change from the Drive waits until the program closes it; what the program saves meanwhile goes up as an edit of its own"
        : message.Contains(DADrive.Sync.Linux.FileSystem.NeverSynced.MoveNeedsDownload, StringComparison.Ordinal)
            ? "a move on Drive could take online-only files out of sync here. Choose Keep on this computer for the folder"
        : message.Contains(GuardedRemoteFileSystemClientFactory.ExcludedItem, StringComparison.Ordinal)
            ? "it stays on Drive because your rules exclude it from sync"
        : message.Contains(GuardedRemoteFileSystemClientFactory.ExcludedContents, StringComparison.Ordinal)
            ? "it stays on the Drive because it contains excluded or unreadable items"
        : message.Contains(GuardedRemoteFileSystemClientFactory.ExclusionCheckTooLarge, StringComparison.Ordinal)
            ? "it stays on the Drive because there are too many items to check for excluded files"
        : message.Contains(GuardedRemoteFileSystemClientFactory.ExclusionCheckTimedOut, StringComparison.Ordinal)
            ? "it stays on the Drive because checking for excluded files took too long"
        : message.Contains(DADrive.Sync.Linux.FileSystem.WatchingState.NotWatchingRefusal, StringComparison.Ordinal)
            ? "it was removed on the Drive while changes here were not being noticed, and stays until they are, so that nothing new in it goes along unseen"
        : message.Contains(Records.RecordsGate.HeldChangeRemovalText, StringComparison.Ordinal)
            ? "it was removed here while a change of it on the Drive, which no DA Drive recorded, is held for you to look at (see the Account page). It is removed from the Drive once you have answered"
        : message.Contains(DADrive.Sync.Linux.FileSystem.DocumentPlaceholders.BecomesDocumentRefusal, StringComparison.Ordinal)
            ? "the Drive now calls it a Proton Doc or Sheet, which a file of yours never becomes, so it keeps its name on this computer and is left as it is"
        : message.Contains(DADrive.Sync.Safety.GuardedLocalFileSystemClientFactory.ArchiveReadOnly, StringComparison.Ordinal)
            ? "it was changed in the archive's copy on the Drive (in Proton's web app, or on another device), and an archive never changes the folder on this computer. Stop the update, and undo that change on the Drive (the Drive page shows it), or leave the archive as it is"
        : null;

    /// <summary>Why, for a failure that does not pass by itself; null for one that does, or that is told of elsewhere.</summary>
    private static string? Lasting(FileSystemErrorCode code, bool? toDrive) => code switch
    {
        FileSystemErrorCode.UnauthorizedAccess => "this computer does not allow it to be read or changed",
        FileSystemErrorCode.LocalStorageError => "it could not be read or written on this computer",
        FileSystemErrorCode.InvalidName => "its name cannot be used",
        FileSystemErrorCode.TooManyChildren => Failures.FullFolderWhy,
        FileSystemErrorCode.FreeSpaceExceeded => "there is " + Failures.NoSpace(toDrive),
        _ => null,
    };
}
