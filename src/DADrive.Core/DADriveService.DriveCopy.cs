// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using DADrive.Core.Backend;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Core.Encrypted;
using DADrive.Core.Restore;
using DADrive.Ipc;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.Client;
using Microsoft.Extensions.Logging;

namespace DADrive.Core;

/// <summary>
/// A copy of a folder of the Drive as it was at a moment, made in a folder on this computer from nothing but what the
/// Drive itself keeps: its files' versions and its trash. No Drive history is needed and no sync folder, so it works on
/// a computer set up after the others were lost, which is when it is wanted. Nothing on the Drive is changed.
/// </summary>
/// <remarks>
/// <para>
/// What the folder held then is worked out by <see cref="VersionsCopyPlanner"/> from when the Drive says each item and
/// each file's current version was made. It is the copy of a sync folder from the Drive history
/// (<see cref="StartCopy"/>) in everything else: the same job, shown the same way, made as a folder is downloaded
/// (<see cref="FolderDownload"/>), under a working name until it has all arrived, taken up again where it left off.
/// </para>
/// <para>
/// A file that has not changed since the moment is fetched at the very version it had when the folder was looked at,
/// not "as it is": one written over while the copy is made (the reason a copy is being made may still be at work) comes
/// as it was looked at. One changed since has its versions listed as its turn comes, and the newest from before the
/// moment fetched.
/// </para>
/// </remarks>
public sealed partial class DADriveService
{
    /// <summary>How many items' times are asked for between two words to the app of how far the look has got.</summary>
    /// <remarks>
    /// Two requests, as a rule. Where one of the items does not check out, Proton's SDK fails the answer it is in and
    /// they are asked for one by one: a hundred requests then, which still fit the limit each reading is given.
    /// </remarks>
    private const int TimesAtOnce = 100;

    /// <summary>How often, at most, the app is told how far a look has got.</summary>
    private static readonly TimeSpan LookSaidEvery = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Works out, in the background, what a copy of a Drive folder as it was at <paramref name="momentUtc"/> would hold;
    /// what it would hold comes in the state, for the user's word. Nothing is changed.
    /// </summary>
    /// <param name="remoteFolderId">A folder of the user's own Drive ("My files" itself, or one in it).</param>
    /// <param name="copyTo">The folder on this computer the copy is made in, as a folder of its own.</param>
    public void LookForDriveCopy(string remoteFolderId, DateTime momentUtc, string copyTo)
    {
        var moment = momentUtc.Kind == DateTimeKind.Local ? momentUtc.ToUniversalTime() : DateTime.SpecifyKind(momentUtc, DateTimeKind.Utc);
        if (moment > DateTime.UtcNow)
        {
            throw new ServiceException("That moment has not come yet.");
        }

        if (remoteFolderId is not { Length: > 0 and <= LongestId })
        {
            throw new ServiceException("Choose the folder on your Drive to make a copy of.");
        }

        if (ProtonPhotos.Owns(remoteFolderId) || ProtonDriveBrowser.IsSharedWithMe(remoteFolderId))
        {
            throw new ServiceException("A copy as it was is made of a folder in \"My files\": not of Photos, and not of what others share with you.");
        }

        if (copyTo is not { Length: > 0 } || !Path.IsPathFullyQualified(copyTo))
        {
            throw new ServiceException("Choose the folder on this computer to make the copy in.");
        }

        // Signed in, to the account this computer is for, and the Drive reachable: said now, not by a look that fails.
        Browser();
        var job = new RestoreJob(DriveCopyJobId, moment, encrypted: false, Path.TrimEndingDirectorySeparator(Path.GetFullPath(copyTo)))
        {
            DriveFolderId = remoteFolderId,
            Text = "Reading the folder on your Drive…",
        };
        lock (_lock)
        {
            if (_restore is { Stage: "looking" or "running" })
            {
                throw new ServiceException("A folder is being put back or copied already. Wait until it is done, or stop it.");
            }

            _restore = job;
        }

        OnChanged();
        _ = Task.Run(() => LookForDriveCopyAsync(job));
    }

    /// <summary>
    /// What a job that is of a Drive folder, not of a sync folder, has for a folder's number: no sync folder's, so the
    /// app shows it by itself (<see cref="RestoreInfo.FromDrive"/>).
    /// </summary>
    internal const int DriveCopyJobId = RestoreInfo.DriveFolder;

    private static string DriveCopyRecordKey(RestoreJob job) =>
        $"drivecopy:{job.DriveFolderId}@{job.MomentUtc.Ticks.ToString(CultureInfo.InvariantCulture)}";

    private async Task LookForDriveCopyAsync(RestoreJob job)
    {
        var token = job.Cancel.Token;
        try
        {
            var backend = _backend ?? throw new ServiceException("Sign in first.");
            var browser = Browser();
            var read = await ReadDriveCopyAsync(job, backend, browser, said => SetRestore(job, "looking", said), token).ConfigureAwait(false);
            var name = CopyName(read.Name, "Drive folder", job.MomentUtc);
            lock (_lock)
            {
                job.CopyName = name;
            }

            var place = await CheckCopyPlaceAsync(job.CopyTo!, name, backend.AccountId, DriveCopyRecordKey(job), token).ConfigureAwait(false);
            job.CopyPlace = place.Identity;
            job.Limits = await LimitsAsync(token).ConfigureAwait(false);
            var described = DescribeDriveCopy(job.MomentUtc, read.Name, name, job.CopyTo!, read.Plan, job.Limits, place.Resumes);
            lock (_lock)
            {
                // The files changed since: whether a version from before is still kept is found out as each is fetched.
                (job.VersionsGone, job.VersionsUnforeseen, job.NothingToPutBack) = (0, read.Plan.Changed, described.Nothing);
            }

            if (described.Nothing && read.Plan.LeftOut.Count > 0)
            {
                // Nothing that can be copied by itself, but items from then that are there and need something done
                // first: ended here with the whole list of them, each with what to do, to be read and saved. Left at
                // "nothing to copy", with the first twenty and nothing to start, the rest were never told (review of 15
                // December).
                EndRestore(job, "done", described.Text, DriveCopyEntries(null, read.Plan, []));

                return;
            }

            SetRestore(job, "ready", described.Text, described.Details);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            SetRestore(job, "stopped", "Stopped. Nothing was changed.", []);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Working out a copy of a Drive folder as it was failed: {ExceptionType}", ex.GetType().Name);
            SetRestore(job, "failed", ex is ServiceException ? ex.Message : $"Could not work out the copy of the folder: {Failures.Describe(ex, toDrive: false).TrimEnd('.')}. Nothing was changed.", []);
        }
    }

    /// <summary>What was read of the Drive for a copy: the folder's name, what the copy holds, and the key of each file that is fetched from the trash.</summary>
    private sealed record DriveCopyRead(string Name, VersionsCopyPlan Plan, Dictionary<string, DADrive.Encryption.FolderKey?> TrashKeys);

    /// <summary>
    /// Reads the folder as it is now, what of it is in the trash, and when each item and each file's version was made;
    /// and works out from that what the folder held at the job's moment. Every reading has its limit, and says how far it is.
    /// </summary>
    private async Task<DriveCopyRead> ReadDriveCopyAsync(RestoreJob job, IDriveBackend backend, IDriveBrowser browser, Action<string> say, CancellationToken token)
    {
        var folderId = job.DriveFolderId!;

        // The Drive page's client first: its view of the encrypted folders is made with it, and is not there before.
        // (Taken before, on a service that had not used the Drive page yet, there was none: an encrypted folder would
        // have been read as one that is not, and what of it is in the trash copied as it is on the Drive.)
        await browser.ReadyAsync(token).WaitAsync(BrowserCallLimit, token).ConfigureAwait(false);
        BrowsingEncryptedFolders? browsing;
        lock (_lock)
        {
            browsing = _browsing;
        }

        if (browsing is null && backend.Kind == "proton")
        {
            throw new ServiceException("The Drive is not ready to be read yet. Nothing was changed. Try again in a moment.");
        }

        // A reading of whole trees that changes nothing on the Drive: not remembered by the Drive page.
        using var bulk = BulkListing.Begin();

        var top = backend.RootFolderId;
        string name;
        if (folderId == top)
        {
            name = "My files";
        }
        else
        {
            if (await browser.IsFolderAsync(folderId, token).WaitAsync(BrowserCallLimit, token).ConfigureAwait(false) == false)
            {
                throw new ServiceException("That is a file: a copy as it was is made of a folder. A file's earlier versions are under Versions… on the Drive page.");
            }

            name = await browser.NameOfAsync(folderId, token).WaitAsync(BrowserCallLimit, token).ConfigureAwait(false) ?? "Drive folder";
        }

        var ofRoot = await EncryptedFolderOfAsync(browsing, folderId, token).ConfigureAwait(false);
        if (ofRoot is { Locked: true })
        {
            throw new ServiceException("This is an encrypted folder that this computer cannot open yet: paste your DA Drive code (Account page), or for a folder with a code of its own choose Open with its code… on the Drive page, then look again.");
        }

        lock (_lock)
        {
            job.FolderName = name;
            job.Encrypted = ofRoot is not null;
        }

        OnChanged();
        var saidAt = System.Diagnostics.Stopwatch.GetTimestamp();

        // The folder as it is now, whole.
        var listing = new FolderDownload(browser, _folderFileSlots, ListingStallLimit, DownloadStallLimit);
        var leaveAlone = LeftAloneBy(backend);
        var listed = new List<ListedNow>();
        var leftOut = new List<(string Path, string Why)>();
        var folderPaths = new Dictionary<string, string>(StringComparer.Ordinal) { [folderId] = string.Empty };
        var folders = new Queue<(string Id, string Relative, int Depth)>();
        folders.Enqueue((folderId, string.Empty, 0));
        var items = 0;
        while (folders.TryDequeue(out var folder))
        {
            token.ThrowIfCancellationRequested();
            var names = new HashSet<string>(StringComparer.Ordinal);
            var unreadable = 0;
            foreach (var item in await listing.ListAsync(folder.Id, FolderDownload.MostItems - items, token).ConfigureAwait(false))
            {
                items++;
                if (item.Held || item.Id.Length is 0 or > LongestId)
                {
                    unreadable++;
                }
                else if (leaveAlone(item.Id, folder.Id, item.Name))
                {
                    // DA Drive's own (the folder of change records): nothing of the user's.
                }
                else if (item.NotEncrypted || item.ContentNotOurs)
                {
                    leftOut.Add((In(folder.Relative, item.Name), "it is in an encrypted folder and was not made by DA Drive for it, so it is not read as one of the folder's files"));
                }
                else if (!NameValidator.IsValid(item.Name) || !names.Add(item.Name))
                {
                    leftOut.Add((In(folder.Relative, item.Name), "its name cannot be a name on this computer, or another item beside it has the same name"));
                }
                else if (!item.IsFolder)
                {
                    listed.Add(new ListedNow(item.Id, Path.Combine(folder.Relative, item.Name), false, item.RevisionId, item.Size, item.ModifiedUtc, ProtonDocuments.LooksLike(item.Name, item.Size, isFolder: false) is not null));
                }

                else if (folder.Depth >= FolderDownload.Deepest || folderPaths.ContainsKey(item.Id))
                {
                    leftOut.Add((In(folder.Relative, item.Name), $"it is more than {FolderDownload.Deepest} folders deep, or the Drive lists it inside itself"));
                }
                else
                {
                    if (folder.Id == top && !job.Encrypted && await EncryptedFolderOfAsync(browsing, item.Id, token).ConfigureAwait(false) is not null)
                    {
                        // The whole Drive, with an encrypted folder in it: the copy's list names that folder's files
                        // in plain, and is kept out of a sync folder that is not encrypted, as an encrypted folder's
                        // own list is.
                        lock (_lock)
                        {
                            job.Encrypted = true;
                        }
                    }

                    folders.Enqueue((item.Id, Add(folder.Relative, item), folder.Depth + 1));
                }
            }

            if (unreadable > 0)
            {
                leftOut.Add((In(folder.Relative, unreadable == 1 ? "(1 item)" : $"({unreadable:N0} items)"), "cannot be read or does not check out on this computer (the Account page says more of such items), so nothing of it is taken"));
            }

            if (System.Diagnostics.Stopwatch.GetElapsedTime(saidAt) >= LookSaidEvery)
            {
                saidAt = System.Diagnostics.Stopwatch.GetTimestamp();
                say($"Reading the folder on your Drive: {Items(items)} so far…");
            }
        }

        // What of it is in the trash: the items that were themselves moved there from the folder or from a folder
        // that is still in it. (What is in a folder that went to the trash is not listed by the Drive.)
        say($"Read {Items(items)} on your Drive. Reading its trash…");
        var trashed = new List<(DriveItem Item, EncryptedFolder? Of)>();
        var ofParent = new Dictionary<string, EncryptedFolder?>(StringComparer.Ordinal) { [folderId] = ofRoot };
        var unplaced = 0;
        await foreach (var item in WithStallLimit(browser.EnumerateTrashAsync(token), ListingStallLimit, "the trash", token).ConfigureAwait(false))
        {
            if (item.Held && item.ParentId.Length == 0)
            {
                // Cannot be read, and so not known to have been anywhere: it may have been in this folder. Only when
                // it went to the trash is known of it.
                if (item.TrashedUtc is not { } went || went > job.MomentUtc)
                {
                    unplaced++;
                }

                continue;
            }

            if (item.Id.Length is 0 or > LongestId || !folderPaths.ContainsKey(item.ParentId))
            {
                continue;
            }

            if (!ofParent.TryGetValue(item.ParentId, out var of))
            {
                ofParent[item.ParentId] = of = await EncryptedFolderOfAsync(browsing, item.ParentId, token).ConfigureAwait(false);
            }

            trashed.Add((item, of));
        }

        if (unplaced > 0)
        {
            leftOut.Add((unplaced == 1 ? "(1 item in the Drive's trash)" : $"({unplaced:N0} items in the Drive's trash)", "cannot be read on this computer, so where it was cannot be told: it went to the trash after then, and may have been in this folder. The trash on the Drive page lists it as an unreadable item"));
        }

        // When each was made, and each file's version: many in a request, with a word of how far it is in between.
        var ids = listed.Select(l => l.Id).Concat(trashed.Select(t => t.Item.Id)).ToList();
        var times = new Dictionary<string, DriveItemTimes>(StringComparer.Ordinal);
        for (var from = 0; from < ids.Count; from += TimesAtOnce)
        {
            token.ThrowIfCancellationRequested();
            say($"Reading when each of {Items(ids.Count)} was made, and its version: {Math.Min(from, ids.Count):N0} so far…");
            var some = await browser.ItemTimesAsync(ids.GetRange(from, Math.Min(TimesAtOnce, ids.Count - from)), token).WaitAsync(BrowserCallLimit, token).ConfigureAwait(false)
                ?? throw new ServiceException("This Drive does not say when its files and their versions were made, so what a folder held at an earlier moment cannot be worked out from it.");
            foreach (var (id, known) in some)
            {
                times[id] = known;
            }
        }

        var keys = new Dictionary<string, DADrive.Encryption.FolderKey?>(StringComparer.Ordinal);
        var inTrash = new List<TrashedNow>(trashed.Count);
        foreach (var (item, of) in trashed)
        {
            var parent = folderPaths[item.ParentId];
            if (of is null)
            {
                var plain = !item.Held && NameValidator.IsValid(item.Name) ? Path.Combine(parent, item.Name) : null;
                inTrash.Add(new TrashedNow(item.Id, plain, parent, item.IsFolder, item.TrashedUtc, item.Size, item.ModifiedUtc, plain is not null && ProtonDocuments.LooksLike(item.Name, item.Size, item.IsFolder) is not null));
                keys[item.Id] = null;
            }
            else if (!item.Held && string.Equals(item.Name, DADrive.Encryption.FolderHeader.FileName, StringComparison.Ordinal))
            {
                // An earlier copy of the folder's header: nothing of the user's.
            }
            else if (of.Locked)
            {
                inTrash.Add(new TrashedNow(item.Id, null, parent, item.IsFolder, item.TrashedUtc));
            }
            else
            {
                // By the folder's own key, which opens no other name: under any other name it is not one of the folder's.
                string? plain = null;
                try
                {
                    if (!item.Held && of.Names.TryDecrypt(item.Name, out var opened) && opened is not null && NameValidator.IsValid(opened))
                    {
                        plain = Path.Combine(parent, opened);
                    }
                }
                catch (ObjectDisposedException)
                {
                    // The folder was taken off this computer meanwhile: its key is gone with it.
                }

                var size = item.Size is { } stored && DADrive.Encryption.ContentFormat.TryPlainSize(stored, out var own) ? own : item.Size;
                inTrash.Add(new TrashedNow(item.Id, plain, parent, item.IsFolder, item.TrashedUtc, size, item.ModifiedUtc));
                keys[item.Id] = of.Key;
            }
        }

        return new DriveCopyRead(name, VersionsCopyPlanner.Plan(listed, times, inTrash, job.MomentUtc, leftOut, token), keys);

        static string In(string folder, string name) => Path.Combine(folder, name);

        // A folder of the tree: listed, known by its place for what is in the trash, and to be read in its turn.
        string Add(string above, DriveItem item)
        {
            var relative = Path.Combine(above, item.Name);
            listed.Add(new ListedNow(item.Id, relative, true));
            folderPaths[item.Id] = relative;

            return relative;
        }
    }

    /// <summary>The encrypted folder a Drive folder's items are in (locked, if this computer cannot open it); null in none.</summary>
    private static async Task<EncryptedFolder?> EncryptedFolderOfAsync(BrowsingEncryptedFolders? browsing, string folderId, CancellationToken token)
    {
        if (browsing is null)
        {
            return null;
        }

        try
        {
            return await browsing.OfChildrenAsync(folderId, toChange: false, token).AsTask().WaitAsync(BrowserCallLimit, token).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            throw new ServiceException("You signed out, or the Drive was closed, while the folder was being read. Nothing was changed.");
        }
    }

    /// <summary>What comes of a listing, with each next item given its limit: one that stops coming ends the reading, and is not waited for.</summary>
    private static async IAsyncEnumerable<T> WithStallLimit<T>(IAsyncEnumerable<T> source, TimeSpan limit, string what, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        var enumerator = source.GetAsyncEnumerator(token);
        Task<bool>? next = null;
        try
        {
            while (true)
            {
                next = enumerator.MoveNextAsync().AsTask();
                bool more;
                try
                {
                    more = await next.WaitAsync(limit, token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    throw new ServiceException($"The Drive stopped sending {what}. Nothing was changed. Try again later.");
                }

                if (!more)
                {
                    yield break;
                }

                yield return enumerator.Current;
            }
        }
        finally
        {
            if (next is { IsCompleted: true })
            {
                try
                {
                    await enumerator.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or NotSupportedException)
                {
                }
            }
            else
            {
                // A read stuck on the network is let go of, not waited for; what it says later is not used.
                _ = next?.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }
        }
    }

    /// <summary>What a copy of a Drive folder as it was would hold, in words, with examples.</summary>
    private static (string Text, List<string> Details, bool Nothing) DescribeDriveCopy(DateTime moment, string folder, string name, string place, VersionsCopyPlan plan, VersionLimits? limits, bool resumes)
    {
        var details = new List<string>();
        details.AddRange(plan.LeftOut.Take(20).Select(l => $"Not in the copy: {l.Path}: {l.Why}"));
        details.AddRange(plan.MadeSinceExamples.Select(path => $"Made after then, so not in the copy: {path}"));
        if (plan.Files.Count == 0 && plan.LeftOut.Count > 0)
        {
            // Not "nothing from before": there is, and none of it can be taken as it is.
            var since = plan.MadeSince > 0 ? $" {Counted(plan.MadeSince, "file")} in it now {(plan.MadeSince == 1 ? "was" : "were")} made after then." : string.Empty;
            var one = plan.LeftOut.Count == 1;

            return ($"Nothing of \"{folder}\" as it was on {Shown(moment)} can be copied by itself. {Items(plan.LeftOut.Count)} from then {(one ? "is" : "are")} there (in the Drive's trash, or changed since), but {(one ? "it needs" : "each needs")} something done first: {(one ? "it is" : "they are all")} listed, with what to do, and the list can be saved.{since} Nothing was copied, and nothing on your Drive was changed. What was deleted from the Drive for good cannot be seen.", details, true);
        }

        if (plan.Files.Count == 0)
        {
            var why = plan.MadeSince > 0
                ? $"Everything in it now ({Counted(plan.MadeSince, "file")}) was made after then"
                : "It holds no files";
            var unknown = plan.LeftOut.Count > 0 ? $" {Items(plan.LeftOut.Count)} could not be taken, as listed." : string.Empty;

            return ($"There is nothing to copy of \"{folder}\" as it was on {Shown(moment)}. {why}, and nothing from before is in the Drive's trash.{unknown} What was deleted from the Drive for good cannot be seen.", details, true);
        }

        var what = plan.Folders.Count == 0
            ? Counted(plan.Files.Count, "file")
            : $"{Counted(plan.Files.Count, "file")} in {Counted(plan.Folders.Count, "folder")}";
        var parts = new List<string>
        {
            $"A copy of \"{folder}\" as it was on {Shown(moment)}, worked out from the versions and the trash Proton keeps: {what}, about {FolderDownload.Size(plan.Bytes)} by their sizes now, goes into a new folder \"{name}\" in {place}. Nothing on your Drive is changed.",
        };
        if (resumes)
        {
            parts.Add("An earlier copy of it there did not all arrive: what did is kept, and the rest is fetched.");
        }

        if (plan.Unchanged > 0)
        {
            parts.Add($"{Counted(plan.Unchanged, "file")} {(plan.Unchanged == 1 ? "has" : "have")} not changed since then, and {(plan.Unchanged == 1 ? "is" : "are")} copied as {(plan.Unchanged == 1 ? "it is" : "they are")}.");
        }

        if (plan.Changed > 0)
        {
            parts.Add($"{Counted(plan.Changed, "file")} {(plan.Changed == 1 ? "was" : "were")} changed after then: for each, its newest version from before is looked for as the copy is made. Where Proton no longer keeps one ({(limits is null ? "Proton did not say how long it keeps old versions for your account" : DescribeLimits(limits))}), the file is left out and listed, or given the oldest version Proton still keeps if you choose that.");
        }

        if (plan.FromTrash > 0)
        {
            parts.Add($"{Counted(plan.FromTrash, "file")} that went to the Drive's trash after then {(plan.FromTrash == 1 ? "is" : "are")} copied from there.");
        }

        if (plan.MadeSince > 0)
        {
            parts.Add($"{Counted(plan.MadeSince, "file")} made after then {(plan.MadeSince == 1 ? "is" : "are")} not in it.");
        }

        if (plan.LeftOut.Count > 0)
        {
            parts.Add($"{Items(plan.LeftOut.Count)} could not be taken, as listed, each with what to do.");
        }

        if (plan.Files.Any(f => f.LooksLikeDocument))
        {
            parts.Add("A Proton Doc or Sheet has no content here: the copy holds the line that stands for it, and its own history is in Proton's editor.");
        }

        parts.Add("This goes by when Proton says each file and version was made, not by a Drive history: what was moved or renamed since is copied where it is and as it is named now (what was moved out of this folder is not in it), and what was deleted from the Drive for good cannot be seen.");

        return (string.Join(" ", parts), details, false);
    }

    /// <summary>Makes the copy that was looked at, or goes on with one that did not all arrive: called by <see cref="StartCopy"/> for a job of a Drive folder.</summary>
    private void StartDriveCopy(DateTime momentUtc, string copyTo, bool oldestIfGone)
    {
        RestoreJob job;
        CancellationToken token;
        lock (_lock)
        {
            if (_restore is not { DriveFolderId: not null, CopyTo: not null } preview || preview.MomentUtc != momentUtc || preview.CopyTo != copyTo)
            {
                throw new ServiceException("Look at what the copy would hold first.");
            }

            job = preview;
            var resuming = job.Stage is "stopped" or "failed" && job.CanResume;
            if (!(resuming || job.Stage == "ready") || (job.Stage == "ready" && job.NothingToPutBack))
            {
                throw new ServiceException("Look at what the copy would hold first.");
            }

            job.OldestIfGone = resuming ? job.OldestIfGone : oldestIfGone;
            job.Cancel = new CancellationTokenSource();
            token = job.Cancel.Token;
            job.CanResume = false;
            job.Stage = "running";
            job.Progress = 0;
            job.Text = "Making the copy…";
            job.Details = [];
            job.Report = null;
            job.ReportId = null;
        }

        OnChanged();
        _ = Task.Run(() => RunDriveCopyAsync(job, token));
    }

    private async Task RunDriveCopyAsync(RestoreJob job, CancellationToken runToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(runToken, _stopping.Token);
        var token = lifetime.Token;
        FolderDownload? download = null;
        VersionsCopyPlan? plan = null;
        var oldest = new List<(string Path, string Why)>();
        try
        {
            var backend = _backend ?? throw new ServiceException("Sign in first.");
            var browser = Browser();
            var name = job.CopyName!;

            // Read again, as the look read it: what is fetched is the folder as the Drive says it now, not as it said
            // some time ago (the look may be hours old, and the folder may still be changing).
            var read = await ReadDriveCopyAsync(job, backend, browser, said => SetRestore(job, "running", said, progress: 0), token).ConfigureAwait(false);
            plan = read.Plan;
            var moment = job.MomentUtc;
            var oldestIfGone = job.OldestIfGone;
            var byId = plan.Files.ToDictionary(f => f.Id, StringComparer.Ordinal);

            // What tells a file's version in the record of what arrived: the version itself where it is known ahead,
            // and for a file changed since, the moment asked for (the version found for it is kept beside).
            var asAt = "as-at:" + moment.Ticks.ToString(CultureInfo.InvariantCulture);
            var toFetch = new FolderDownload.Plan
            {
                Bytes = plan.Bytes,
                Fetch = (file, local, progress, ct, named) => FetchFromVersionsAsync(browser, byId[file.Id], read.TrashKeys.GetValueOrDefault(file.Id), moment, oldestIfGone, local, progress, ct, named),
                UsedOldest = (file, note) =>
                {
                    lock (oldest)
                    {
                        oldest.Add((file.Relative, note));
                    }
                },
            };
            toFetch.Folders.AddRange(plan.Folders);

            // Nothing an earlier run brought goes to the Trash on a later reading's word: without a history, what
            // this reading does not have is not known to have been absent then. It stays, and is listed.
            toFetch.NotWhole.Add(string.Empty);
            toFetch.NotWhole.UnionWith(plan.Folders);
            foreach (var file in plan.Files)
            {
                toFetch.Files.Add(new FolderDownload.PlannedFile(
                    file.Id,
                    file.Relative,
                    Math.Max(0, file.Size ?? 0),
                    file.LooksLikeDocument && !file.InTrash,
                    file.RevisionId ?? asAt,
                    AsItWas: true,
                    OldestIfGone: oldestIfGone,
                    LastWriteTimeUtc: file.LastWriteTimeUtc));
            }

            var records = new FolderDownloadRecords(_paths.FolderDownloadsDirectory, backend.AccountId, _folderDownloadsUnderWay, _folderOptions.Trash ?? new DADrive.Sync.Linux.FileSystem.Client.DesktopTrash());
            var made = download = new FolderDownload(browser, _folderFileSlots, ListingStallLimit, DownloadStallLimit, records);
            var files = plan.Files.Count;
            var progress = new CopyProgress(this, job, value => $"Making the copy: {made.Arrived:N0} of {files:N0} {(files == 1 ? "file" : "files")}…");
            var key = DriveCopyRecordKey(job);

            // An add that checked its destination before this job started may still be saving the sync list.
            await _changes.WaitAsync(token).ConfigureAwait(false);
            _changes.Release();
            var place = await CheckCopyPlaceAsync(job.CopyTo!, name, backend.AccountId, key, token).ConfigureAwait(false);
            if (place.Identity != job.CopyPlace)
            {
                throw new ServiceException("The destination folder has changed since the preview. Choose the folder again.");
            }

            // On a thread of its own, and not waited for past Stop: the folder chosen may be on a share that no longer
            // answers. Given a moment to end by itself, then let go of, as a transfer is.
            var running = Task.Run(() => made.RunAsync(key, _ => Task.FromResult(toFetch), name, job.CopyTo!, progress, token), CancellationToken.None);
            try
            {
                await running.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _ = running.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                await Task.WhenAny(running, Task.Delay(TransferLetGoAfter)).ConfigureAwait(false);
                if (!running.IsCompleted)
                {
                    _logger.LogWarning("A copy of a Drive folder as it was did not stop in time and was let go of");
                    made.LetGo();
                    throw;
                }

                // Stop may race the final rename. Report the actual result if the worker has finished.
                await running.ConfigureAwait(false);
            }

            lock (_lock)
            {
                job.CopyPath = Path.Combine(job.CopyTo!, name);
            }

            var given = Given();
            EndRestore(job, "done", DescribeDriveCopyMade(job, plan, made, given.Count, caveat: null), DriveCopyEntries(made, plan, given), given.Count);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (download is { Named: true } whole && plan is not null)
            {
                MadeUnconfirmed(whole, plan, "It was stopped before the disk had said that the folder was written through: after a power cut some of it could be missing.");

                return;
            }

            // Started again, it goes on from what arrived (or begins, if nothing did): the look's word still holds.
            lock (_lock)
            {
                job.CanResume = true;
            }

            var given = Given();
            EndRestore(job, "stopped", "Stopped. " + (download?.StoppedNote ?? "Nothing was copied."), DriveCopyEntries(download, plan, given), given.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("A copy of a Drive folder as it was failed: {ExceptionType}", ex.GetType().Name);
            if (download is { Named: true } whole && plan is not null)
            {
                MadeUnconfirmed(whole, plan, "The disk did not say that all of it was written through: after a power cut some of it could be missing.");

                return;
            }

            lock (_lock)
            {
                job.CanResume = true;
            }

            var given = Given();
            EndRestore(job, "failed", ex is ServiceException ? ex.Message : $"Making the copy stopped: {Failures.Describe(ex, toDrive: false)}.", DriveCopyEntries(download, plan, given), given.Count);
        }

        // The folder has its own name, and the run ended otherwise than well after that: the copy is made and is where
        // it was to be, with nothing under the working name to go on from. Said as made, with what is not known of it.
        void MadeUnconfirmed(FolderDownload made, VersionsCopyPlan copied, string caveat)
        {
            lock (_lock)
            {
                job.CopyPath = Path.Combine(job.CopyTo!, job.CopyName!);
                job.CanResume = false;
            }

            var given = Given();
            EndRestore(job, "done", DescribeDriveCopyMade(job, copied, made, given.Count, caveat), DriveCopyEntries(made, copied, given), given.Count);
        }

        List<(string Path, string Why)> Given()
        {
            lock (oldest)
            {
                return [.. oldest];
            }
        }
    }

    /// <summary>Every file given another version, not in the copy or not fetched, and every item left out, each with why: the oldest versions given first.</summary>
    private static List<ReportEntry> DriveCopyEntries(FolderDownload? download, VersionsCopyPlan? plan, List<(string Path, string Why)> oldest) =>
    [
        .. oldest.Select(o => new ReportEntry(o.Path, RestoreReport.GivenOldest, o.Why.StartsWith(o.Path + ": ", StringComparison.Ordinal) ? o.Why[(o.Path.Length + 2)..] : o.Why)),
        .. download?.NotToBeHad.Select(n => new ReportEntry(n.Relative, RestoreReport.NotInCopy, n.Why)) ?? [],
        .. download?.NotFetched.Select(n => new ReportEntry(n.Relative, RestoreReport.NotDownloaded, n.Why.TrimEnd('.'))) ?? [],
        .. download?.FoldersNotMade.Select(n => new ReportEntry(n.Relative, RestoreReport.FolderNotMade, $"it could not be made on this computer, and what is in it was left out ({n.Why.TrimEnd('.')})")) ?? [],
        .. download?.LeftFromEarlier.Select(path => new ReportEntry(path, RestoreReport.KeptFromEarlier, "it arrived before the copy was stopped and is left in it, though the Drive does not show it as part of the folder then any more: whether it is as it was then is not known")) ?? [],
        .. plan?.LeftOut.Select(l => new ReportEntry(l.Path, RestoreReport.LeftOut, l.Why)) ?? [],
    ];

    /// <summary>What the copy holds, once it is there under its name, in words; with what it does not hold.</summary>
    /// <param name="oldest">How many files were given the oldest version kept.</param>
    private static string DescribeDriveCopyMade(RestoreJob job, VersionsCopyPlan plan, FolderDownload download, int oldest, string? caveat)
    {
        var notHad = download.NotToBeHad.Count;
        var parts = new List<string>
        {
            $"The copy of \"{job.FolderName}\" as it was on {Shown(job.MomentUtc)} is in \"{job.CopyName}\", in {job.CopyTo}: {Counted(download.Arrived, "file")}{(plan.Folders.Count > 0 ? $" in {Counted(plan.Folders.Count, "folder")}" : string.Empty)}. Nothing on your Drive was changed.",
        };
        if (oldest > 0)
        {
            parts.Add($"{Counted(oldest, "file")} {(oldest == 1 ? "was" : "were")} given the oldest version Proton still keeps, as none from before then is kept: {(oldest == 1 ? "it is" : "they are")} listed, and may not be as {(oldest == 1 ? "it was" : "they were")}.");
        }

        if (notHad > 0)
        {
            parts.Add($"{Counted(notHad, "file")} could not be had and {(notHad == 1 ? "is" : "are")} not in it, as listed.");
        }

        if (plan.LeftOut.Count > 0)
        {
            parts.Add($"{Items(plan.LeftOut.Count)} {(plan.LeftOut.Count == 1 ? "was" : "were")} left out, as listed, each with what to do.");
        }

        if (plan.MadeSince > 0)
        {
            parts.Add($"{Counted(plan.MadeSince, "file")} made after then {(plan.MadeSince == 1 ? "is" : "are")} not in it.");
        }

        if (download.LeftFromEarlier.Count is > 0 and var left)
        {
            parts.Add($"{Counted(left, "file")} that arrived before the copy was stopped {(left == 1 ? "is" : "are")} left in it, though the Drive does not show {(left == 1 ? "it" : "them")} as part of the folder then any more, as listed.");
        }

        parts.Add("Look through it before you rely on it: what was moved or renamed since then is where it is now (and not in it, if it was moved out of this folder), and what was deleted from the Drive for good is not in it.");
        if (caveat is not null)
        {
            parts.Add(caveat);
        }

        return string.Join(" ", parts);
    }

    /// <summary>
    /// A file of a copy made from the Drive's versions: the version it had when the folder was looked at, where that was
    /// made by the moment; its version from the trash, for one that went there since; or, for one changed since, the
    /// newest of its versions from before the moment. One there is no way to have is not to be had
    /// (<see cref="FolderDownload.NotToBeHadException"/>), and is listed with why.
    /// </summary>
    /// <param name="key">For a file in the trash: the key of the encrypted folder it was in; null for one in none.</param>
    private async Task FetchFromVersionsAsync(IDriveBrowser browser, VersionsCopyFile file, DADrive.Encryption.FolderKey? key, DateTime momentUtc, bool oldestIfGone, string local, IProgress<double> progress, CancellationToken cancellationToken, FolderDownload.VersionNamed named)
    {
        try
        {
            if (file.InTrash)
            {
                await browser.DownloadTrashedVersionAsync(file.Id, file.RevisionId!, key, local, progress, cancellationToken, (sha1, size) => named(sha1, size, file.RevisionId!, null), file.LastWriteTimeUtc).ConfigureAwait(false);

                return;
            }

            if (file.RevisionId is { } asItIs)
            {
                await browser.DownloadVersionAsync(file.Id, asItIs, local, progress, cancellationToken, (sha1, size) => named(sha1, size, asItIs, null), file.LastWriteTimeUtc).ConfigureAwait(false);

                return;
            }

            var versions = await browser.ListVersionsAsync(file.Id, cancellationToken).WaitAsync(BrowserCallLimit, cancellationToken).ConfigureAwait(false);
            var (choice, version, oldestUtc) = VersionsCopyPlanner.Choose(versions, momentUtc, oldestIfGone);
            switch (choice)
            {
                case VersionAsItWas.Then:
                    // Given the time its version was made on the Drive: the nearest there is to when it was last
                    // changed, which only the version's own details say.
                    await browser.DownloadVersionAsync(file.Id, version!.Id, local, progress, cancellationToken, (sha1, size) => named(sha1, size, version.Id, null), version.CreatedUtc).ConfigureAwait(false);
                    break;

                case VersionAsItWas.Oldest:
                    var note = $"it was changed after then, and no version from before is kept by the Drive; given the oldest it keeps (of {Shown(oldestUtc!.Value)}), which may not be as it was";
                    await browser.DownloadVersionAsync(file.Id, version!.Id, local, progress, cancellationToken, (sha1, size) => named(sha1, size, version.Id, note), version.CreatedUtc).ConfigureAwait(false);
                    break;

                case VersionAsItWas.Tied:
                    throw new FolderDownload.NotToBeHadException($"it was changed after then, and more than one of its versions was made in the same second ({Shown(oldestUtc!.Value)}), so which of them it had then cannot be told. Its versions are under Versions… on the Drive page, where each can be downloaded");

                case VersionAsItWas.NotTold:
                    throw new FolderDownload.NotToBeHadException("it was changed after then, and Proton's list of its versions is not whole or gives no time for some of them, so which version it had then cannot be told. Its versions are under Versions… on the Drive page");

                default:
                    throw new FolderDownload.NotToBeHadException(oldestUtc is { } kept
                        ? $"it was changed after then, and no version from before is kept by the Drive (the oldest kept is of {Shown(kept)}). Its versions are under Versions… on the Drive page"
                        : "it was changed after then, and the Drive lists no version of it");
            }
        }
        catch (NamedNotWrittenThroughException)
        {
            // It is there, under its name: nothing more is asked of the Drive.
            throw;
        }
        catch (HeldItemException)
        {
            // As it is on the Drive now, it does not check out: nothing of it is taken.
            throw new FolderDownload.NotToBeHadException("it does not check out on the Drive now and is held by DA Drive's checks (the Account page says more), so nothing of it was taken");
        }
        catch (ServiceException ex) when (file.InTrash && ex.Message.Contains("no longer in the trash", StringComparison.Ordinal))
        {
            throw new FolderDownload.NotToBeHadException("it was in the Drive's trash when the folder was looked at and is not any more (put back, or deleted for good). Look again, and make the copy again");
        }
        catch (Exception ex) when (ex is not (FolderDownload.NotToBeHadException or OperationCanceledException) && !IsOfThisComputer(ex) && IsGoneFromDrive(ex))
        {
            throw new FolderDownload.NotToBeHadException(file.InTrash
                ? "it is no longer in the Drive's trash (deleted for good since the folder was looked at)"
                : "it is no longer where it was on the Drive (moved to the trash or deleted since the folder was looked at). Look again, and make the copy again");
        }
    }
}
