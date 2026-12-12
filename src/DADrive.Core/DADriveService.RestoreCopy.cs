// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Text;
using DADrive.Core.Backend;
using DADrive.Core.Configuration;
using DADrive.Core.Restore;
using DADrive.Ipc;
using DADrive.Sync.Journal;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.Client;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core;

/// <summary>
/// A copy of a sync folder as it was at a moment, from the Drive history, made in a folder on this computer the user
/// chooses: what was in the folder then, each file at the version it had. Nothing on the Drive or in the sync folder is
/// changed, so what was made since stays, and the copy can be made of a folder whose Drive folder is gone.
/// </summary>
/// <remarks>
/// <para>
/// What the folder held is the history's word (<see cref="CopyPlanner"/>); each file's version is fetched from the
/// Drive and checked as any version is (<see cref="IDriveBrowser.DownloadVersionAsync"/>), in plain for an encrypted
/// folder. A file that has the same version now is fetched as it is; for the others the Drive's versions are listed,
/// and the one from then (or a copy of it put back since) is fetched, or, on the user's word, the oldest it keeps.
/// </para>
/// <para>
/// It is made as a folder is downloaded from the Drive page (<see cref="FolderDownload"/>): under a working name until
/// all of it has arrived, nothing on this computer written over, a disk that stops answering let go of, and one that did
/// not all arrive taken up again where it left off.
/// </para>
/// </remarks>
public sealed partial class DADriveService
{
    /// <summary>
    /// How long the folder chosen for a copy may take to be looked at before it is taken for gone: a share that is there
    /// answers in a fraction of a second.
    /// </summary>
    internal TimeSpan CopyPlaceLimit { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How often a copy's progress is passed on to the app, at most: a large copy moves on with every block.</summary>
    private static readonly TimeSpan CopyProgressEvery = TimeSpan.FromMilliseconds(250);

    private async Task LookForCopyAsync(RestoreJob job, SyncFolder folder)
    {
        var token = job.Cancel.Token;
        try
        {
            var backend = _backend ?? throw new ServiceException("Sign in first.");
            var journal = _journal ?? throw new ServiceException("The Drive history is off.");
            ThrowIfKeyNotHere(folder);
            var name = CopyName(folder, job.MomentUtc);
            lock (_lock)
            {
                job.CopyName = name;
            }

            var resumes = await CheckCopyPlaceAsync(job.CopyTo!, name, token).ConfigureAwait(false);

            await FlushHistoryAsync(journal, token).ConfigureAwait(false);
            var view = await Task.Run(() => journal.ViewAt(job.MomentUtc), token).WaitAsync(token).ConfigureAwait(false);
            if (view.Begins is not { } begins || begins > job.MomentUtc)
            {
                throw new ServiceException(view.Begins is { } first
                    ? $"The Drive history goes back to {Shown(first)}; it knows nothing of an earlier moment."
                    : "The Drive history has recorded nothing yet.");
            }

            job.Limits = await LimitsAsync(token).ConfigureAwait(false);
            var plan = CopyPlanner.Plan(view, folder.RemoteFolderId, LeftAloneBy(backend));
            if (plan.Files.Count == 0 && plan.Folders.Count == 0 && plan.LeftOut.Count == 0 && !plan.Complete)
            {
                throw new ServiceException($"The Drive history knows nothing of what was in this folder on {Shown(job.MomentUtc)}: it was not recording it then.");
            }

            var described = DescribeCopy(job.MomentUtc, name, job.CopyTo!, plan, view, job.Limits, resumes, DateTime.UtcNow);
            lock (_lock)
            {
                (job.VersionsGone, job.VersionsUnforeseen, job.NothingToPutBack) = (described.VersionsGone, described.VersionsUnforeseen, described.Nothing);
            }

            SetRestore(job, "ready", described.Text, described.Details);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            SetRestore(job, "stopped", "Stopped. Nothing was changed.", []);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Working out a copy of a folder as it was failed: {ExceptionType}", ex.GetType().Name);
            SetRestore(job, "failed", ex is ServiceException ? ex.Message : $"Could not work out the copy of the folder: {Failures.Describe(ex)}. Nothing was changed.", []);
        }
    }

    /// <summary>
    /// Makes the copy that was looked at, on the user's word; or, for one that was stopped or did not all arrive, goes on
    /// with it from what arrived (with the user's word given for it at first).
    /// </summary>
    private void StartCopy(RestoreJob job, bool oldestIfGone)
    {
        CancellationToken token;
        lock (_lock)
        {
            var resuming = job.Stage is "stopped" or "failed" && job.CanResume;
            if (!ReferenceEquals(_restore, job) || !(resuming || job.Stage == "ready") || (job.Stage == "ready" && job.NothingToPutBack))
            {
                throw new ServiceException("Look at what the copy would hold first.");
            }

            job.OldestIfGone = resuming ? job.OldestIfGone : oldestIfGone;
            job.Cancel = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            token = job.Cancel.Token;
            job.CanResume = false;
            job.Stage = "running";
            job.Progress = 0;
            job.Text = "Making the copy…";
            job.Details = [];
        }

        var folder = _folders.Folders.FirstOrDefault(f => f.Id == job.FolderId);
        if (folder is null)
        {
            SetRestore(job, "failed", "That sync folder is not on the list any more.", [], progress: null);

            return;
        }

        OnChanged();
        _ = Task.Run(() => RunCopyAsync(job, folder, token));
    }

    private async Task RunCopyAsync(RestoreJob job, SyncFolder folder, CancellationToken token)
    {
        FolderDownload? download = null;
        CopyPlan? plan = null;
        var oldest = new List<string>();
        try
        {
            var backend = _backend ?? throw new ServiceException("Sign in first.");
            var journal = _journal ?? throw new ServiceException("The Drive history is off.");
            ThrowIfKeyNotHere(folder);
            var browser = Browser();
            var name = job.CopyName!;

            // Read again, as putting back reads again: the history may have learned more of that moment since the look.
            await FlushHistoryAsync(journal, token).ConfigureAwait(false);
            var view = await Task.Run(() => journal.ViewAt(job.MomentUtc), token).WaitAsync(token).ConfigureAwait(false);
            plan = CopyPlanner.Plan(view, folder.RemoteFolderId, LeftAloneBy(backend));

            // Which files have the version from then still: fetched as they are, without asking the Drive for their
            // versions. A folder that cannot be read (gone from the Drive, say) is no reason not to copy it: each file
            // is then asked about by itself.
            SetRestore(job, "running", "Making the copy: reading the folder on the Drive as it is now…", progress: 0);
            Dictionary<string, DriveNow> now;
            try
            {
                now = await ReadSyncFolderAsync(folder, backend, null, null, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                _logger.LogInformation("The folder on the Drive could not be read for a copy of it as it was ({ExceptionType}); each file's versions are asked for", ex.GetType().Name);
                now = new Dictionary<string, DriveNow>(StringComparer.Ordinal);
            }

            var oldestIfGone = job.OldestIfGone;

            // What the folder's files are encrypted with, for those in the Drive's trash now: where they are now is not
            // asked of the Drive, as it is for the others. They were in this folder then, and a file never moves into
            // or out of an encrypted folder.
            var folderKey = folder.Encrypted ? KeptKeyOf(folder)!.Key : null;
            var toFetch = new FolderDownload.Plan { Bytes = plan.Bytes };
            toFetch.Folders.AddRange(plan.Folders);
            foreach (var file in plan.Files)
            {
                var looksLikeDocument = ProtonDocuments.LooksLike(Path.GetFileName(file.Relative), file.Size, isFolder: false) is not null;
                toFetch.Files.Add(new FolderDownload.PlannedFile(
                    file.Id,
                    file.Relative,
                    Math.Max(0, file.Size ?? 0),
                    looksLikeDocument,
                    file.RevisionId,
                    (local, progress, ct, named) => FetchAsItWasAsync(browser, view, now, file, folderKey, oldestIfGone, oldest, local, progress, ct, named)));
            }

            var records = new FolderDownloadRecords(_paths.FolderDownloadsDirectory, backend.AccountId, _folderDownloadsUnderWay, _folderOptions.Trash ?? new DADrive.Sync.Linux.FileSystem.Client.DesktopTrash());
            var made = download = new FolderDownload(browser, _folderFileSlots, ListingStallLimit, DownloadStallLimit, records);
            var files = plan.Files.Count;
            var progress = new CopyProgress(this, job, value => $"Making the copy: {made.Arrived:N0} of {files:N0} {(files == 1 ? "file" : "files")}…");

            // On a thread of its own, and not waited for past Stop: the folder chosen may be on a share that no longer
            // answers. Given a moment to end by itself, then let go of, as a transfer is.
            var key = $"copy:{folder.RemoteFolderId}@{job.MomentUtc.Ticks.ToString(CultureInfo.InvariantCulture)}";
            var running = Task.Run(() => made.RunAsync(key, _ => Task.FromResult(toFetch), name, job.CopyTo!, progress, token), CancellationToken.None);
            try
            {
                await running.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested && !running.IsCompleted)
            {
                _ = running.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                await Task.WhenAny(running, Task.Delay(TransferLetGoAfter)).ConfigureAwait(false);
                if (!running.IsCompleted)
                {
                    _logger.LogWarning("A copy of a folder as it was did not stop in time and was let go of");
                    made.LetGo();
                }

                throw;
            }

            var path = Path.Combine(job.CopyTo!, name);
            lock (_lock)
            {
                job.CopyPath = path;
            }

            var (text, details) = DescribeCopyMade(job.MomentUtc, name, job.CopyTo!, plan, made, Lines(oldest));
            SetRestore(job, "done", text, details, progress: null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            lock (_lock)
            {
                job.CanResume = download?.CanResume == true;
            }

            SetRestore(job, "stopped", "Stopped. " + (download?.StoppedNote ?? "Nothing was copied."), NotHad(download, plan, oldest), progress: null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("A copy of a folder as it was failed: {ExceptionType}", ex.GetType().Name);
            lock (_lock)
            {
                job.CanResume = download?.CanResume == true;
            }

            SetRestore(job, "failed", ex is ServiceException ? ex.Message : $"Making the copy stopped: {Failures.Describe(ex, toDrive: false)}.", NotHad(download, plan, oldest), progress: null);
        }

        static List<string> Lines(List<string> oldest)
        {
            lock (oldest)
            {
                return [.. oldest];
            }
        }

        static List<string> NotHad(FolderDownload? download, CopyPlan? plan, List<string> oldest) =>
            [.. Lines(oldest), .. download?.NotToBeHad.Select(n => $"{n.Relative}: {n.Why}") ?? [], .. plan?.LeftOut.Select(l => $"{l.Path}: left out, as {l.Why}") ?? []];
    }

    /// <summary>
    /// A file of a copy as it was, fetched at the version it had then: as it is now if it has that version still, or
    /// one the Drive keeps that holds what it held; or, on the user's word, the oldest it keeps. A file in the Drive's
    /// trash now (by itself, or in a folder there) is fetched from there. One the Drive has no way to give is not to be
    /// had (<see cref="FolderDownload.NotToBeHadException"/>).
    /// </summary>
    /// <param name="now">The folder on the Drive as it is now: which files have the version from then still.</param>
    /// <param name="key">The folder's key, for a file in the trash in an encrypted folder; null for a folder that is not encrypted.</param>
    /// <param name="oldest">Told of each file given the oldest version kept, once it has arrived.</param>
    private async Task FetchAsItWasAsync(IDriveBrowser browser, JournalView view, IReadOnlyDictionary<string, DriveNow> now, CopyFile file, DADrive.Encryption.FolderKey? key, bool oldestIfGone, List<string> oldest, string local, IProgress<double> progress, CancellationToken cancellationToken, Action<string> named)
    {
        var step = "looking for its version";
        try
        {
            await FetchAsItWasAsync(browser, view, now, file, key, oldestIfGone, oldest, local, progress, cancellationToken, named, s => step = s).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (FolderDownload.NotToBeHadException or OperationCanceledException))
        {
            // What the user is shown is worded from its kind (Failures); the detailed log has the rest.
            _logger.LogInformation("A file of a copy of a folder as it was could not be fetched ({Step}): {ExceptionType}: {Message}", step, ex.GetType().Name, ex.Message);
            throw;
        }
    }

    private async Task FetchAsItWasAsync(IDriveBrowser browser, JournalView view, IReadOnlyDictionary<string, DriveNow> now, CopyFile file, DADrive.Encryption.FolderKey? key, bool oldestIfGone, List<string> oldest, string local, IProgress<double> progress, CancellationToken cancellationToken, Action<string> named, Action<string> step)
    {
        string version;
        string? givenOldest = null;
        var trashed = false;
        if (now.TryGetValue(file.Id, out var item) && !item.Held && item.RevisionId is { Length: > 0 } current && view.IsSameVersion(current, file.RevisionId))
        {
            version = current;
        }
        else
        {
            IReadOnlyList<DriveVersion>? versions;
            try
            {
                versions = await browser.ListVersionsAsync(file.Id, cancellationToken).WaitAsync(BrowserCallLimit, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // It may be in the Drive's trash, by itself or in a folder there: Proton's sync client takes such a file
                // for one that is not there, and Proton lists no versions of it (seen on a real account: it answers 422).
                step("looking for it in the trash");
                trashed = true;
                try
                {
                    versions = await browser.ListTrashedVersionsAsync(file.Id, cancellationToken).WaitAsync(BrowserCallLimit, cancellationToken).ConfigureAwait(false);
                    if (versions is null)
                    {
                        // Not in the trash: gone for good, or not to be reached for another reason (said as it is).
                        if (IsGoneFromDrive(ex))
                        {
                            throw new FolderDownload.NotToBeHadException("it is no longer on the Drive (deleted for good), so no version of it is left");
                        }

                        throw;
                    }
                }
                catch (Exception listing) when (listing is not (FolderDownload.NotToBeHadException or OperationCanceledException) && !ReferenceEquals(listing, ex))
                {
                    // In the trash (only then are its versions asked for), and not listed: the one from then is asked
                    // for as it is, by the name the history has for it. Proton gives it out.
                    _logger.LogInformation("The versions of a file in the trash could not be listed for a copy of a folder as it was ({ExceptionType}): the version from then is asked for as it is", listing.GetType().Name);
                    versions = null;
                }
            }

            var chosen = RestorePlanner.ChooseCopyVersion(view, file.Id, file.RevisionId, versions, oldestIfGone);
            switch (chosen.Choice)
            {
                case VersionChoice.Then:
                    version = chosen.RevisionId!;
                    break;

                case VersionChoice.Oldest:
                    version = chosen.RevisionId!;
                    var made = chosen.MadeUtc is not { } utc ? "of a time the Drive did not give" : chosen.Copy ? $"a copy of an older version, put back on {Shown(utc)}" : $"of {Shown(utc)}";
                    givenOldest = $"{file.Relative}: the version from then is no longer kept by the Drive; given the oldest it keeps ({made})";
                    break;

                case VersionChoice.NoTimes:
                    throw new FolderDownload.NotToBeHadException("the version it had then is no longer kept by the Drive, and the Drive gives no time for some of those it keeps, so which is oldest cannot be told");

                default:
                    throw new FolderDownload.NotToBeHadException(oldestIfGone && versions is { Count: 0 }
                        ? "the Drive lists no version of it"
                        : "the version it had then is no longer kept by the Drive");
            }
        }

        // The time it had then goes with the content it had then; the oldest kept is another content, of another time.
        var time = givenOldest is null ? file.LastWriteTimeUtc : null;
        step(trashed ? "downloading its version from the trash" : "downloading its version");
        try
        {
            await (trashed
                ? browser.DownloadTrashedVersionAsync(file.Id, version, key, local, progress, cancellationToken, named, time)
                : browser.DownloadVersionAsync(file.Id, version, local, progress, cancellationToken, named, time)).ConfigureAwait(false);
        }
        catch (Exception ex) when (trashed && IsGoneFromDrive(ex))
        {
            // Asked for without a list of what is kept: the version from then is gone. Of a file in the trash, Proton
            // lists no versions, so the oldest kept cannot be told.
            throw new FolderDownload.NotToBeHadException("it is in the Drive's trash, and its version from then is no longer kept (of a file in the trash, Proton lists no other versions)");
        }
        if (givenOldest is not null)
        {
            lock (oldest)
            {
                oldest.Add(givenOldest);
            }
        }
    }

    /// <summary>Whether a request failed because the item is not on the Drive at all (deleted for good).</summary>
    private static bool IsGoneFromDrive(Exception exception) => exception switch
    {
        FileSystemClientException { ErrorCode: FileSystemErrorCode.ObjectNotFound or FileSystemErrorCode.PathNotFound } => true,
        Proton.Sdk.Api.ProtonApiException { Code: 2501 } => true,
        _ => exception.InnerException is { } inner && IsGoneFromDrive(inner),
    };

    /// <summary>An encrypted folder can be copied only with its key, which is kept on this computer from the user's code.</summary>
    private void ThrowIfKeyNotHere(SyncFolder folder)
    {
        if (folder.Encrypted && KeptKeyOf(folder) is null)
        {
            throw new ServiceException("This encrypted folder's key is not on this computer: paste your DA Drive code first (Account page).");
        }
    }

    /// <summary>
    /// The name of a copy's own folder: the sync folder's, and the moment, without a colon (which a USB stick's file
    /// system does not take). It fits on any disk with the working ending behind it.
    /// </summary>
    internal static string CopyName(SyncFolder folder, DateTime momentUtc)
    {
        var local = momentUtc.ToLocalTime();
        var when = $" as it was on {local.ToString("d MMM yyyy", CultureInfo.CurrentCulture)} at {local.ToString("HH.mm", CultureInfo.InvariantCulture)}";
        var own = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder.LocalPath));
        if (!NameValidator.IsValid(own))
        {
            own = NameValidator.IsValid(folder.RemoteFolderName) ? folder.RemoteFolderName : "Sync folder";
        }

        var kept = new StringInfo(own);
        while (kept.LengthInTextElements > 1 && Encoding.UTF8.GetByteCount(kept.String + when + FolderDownload.WorkingEnding) > NameValidator.MaxNameBytes)
        {
            kept = new StringInfo(kept.SubstringByTextElements(0, kept.LengthInTextElements - 1));
        }

        return kept.String + when;
    }

    /// <summary>
    /// Whether the folder chosen for a copy can take it: there, outside every sync folder and DA Drive's own folders,
    /// and without anything of the copy's name in it. True if an earlier copy into it did not all arrive (it is then taken
    /// up again). Looked at off the caller's thread and within <see cref="CopyPlaceLimit"/>: it may be on a share.
    /// </summary>
    private async Task<bool> CheckCopyPlaceAsync(string place, string name, CancellationToken cancellationToken)
    {
        var folders = _folders.Folders;
        var looking = Task.Run(() => CheckCopyPlace(place, name, folders), CancellationToken.None);
        _ = looking.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        try
        {
            return await looking.WaitAsync(CopyPlaceLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new ServiceException("The folder you chose did not answer within ten seconds (a share that has gone, or a disk that is not there). Nothing was changed. Choose another, or try again once it answers.");
        }
    }

    private bool CheckCopyPlace(string place, string name, IReadOnlyList<SyncFolder> folders)
    {
        if (!Directory.Exists(place))
        {
            throw new ServiceException("The folder you chose for the copy is not there.");
        }

        foreach (var own in (string[])[_paths.DataDirectory, _paths.ConfigDirectory, _paths.LogDirectory])
        {
            if (IsWithin(place, own))
            {
                throw new ServiceException("The folder you chose is one of DA Drive's own folders (its settings, its records or its log), or inside one. Choose another.");
            }
        }

        // Into a sync folder, the copy would go up to the Drive as new files, and a copy of an encrypted folder in plain
        // into one that is not encrypted.
        foreach (var other in folders)
        {
            if (IsWithin(place, other.LocalPath))
            {
                throw new ServiceException($"The folder you chose is inside a sync folder ({other.LocalPath}): the copy would be synced to the Drive as new files. Choose a folder outside your sync folders.");
            }
        }

        var target = Path.Combine(place, name);
        if (File.Exists(target) || Directory.Exists(target))
        {
            throw new ServiceException($"There is already something called \"{name}\" in the folder you chose, and DA Drive does not write over it. Choose another folder, or move it away.");
        }

        var working = Path.Combine(place, FolderDownload.WorkingName(name));

        return File.Exists(working) || Directory.Exists(working);

        // By the path, by what the folders are (a link above one), and on the disk (a bind mount).
        static bool IsWithin(string inner, string outer) =>
            inner == outer || inner.StartsWith(Path.TrimEndingDirectorySeparator(outer) + "/", StringComparison.Ordinal)
            || IsInsideByIdentity(inner, outer)
            || (DiskPlace.TryFind(inner, out var here) && DiskPlace.TryFind(outer, out var there) && here.IsSameOrInside(there));
    }

    /// <summary>What a copy of the folder as it was would hold, in words, with examples.</summary>
    /// <param name="resumes">An earlier copy into the same folder did not all arrive, and is taken up again.</param>
    private static (string Text, List<string> Details, int VersionsGone, int VersionsUnforeseen, bool Nothing) DescribeCopy(
        DateTime moment, string name, string place, CopyPlan plan, JournalView view, VersionLimits? limits, bool resumes, DateTime nowUtc)
    {
        var details = new List<string>();
        var notes = new List<string>();
        if (plan.Files.Count == 0 && plan.Folders.Count == 0)
        {
            var nothing = $"The folder held nothing on {Shown(moment)}, as far as the Drive history knows: there is nothing to copy.";
            details.AddRange(plan.LeftOut.Take(10).Select(l => $"Left out: {l.Path} ({l.Why})"));

            return (plan.LeftOut.Count > 0 ? $"{nothing} {Items(plan.LeftOut.Count)} it knew of cannot be copied." : nothing, details, 0, 0, true);
        }

        // Versions from then that the Drive likely no longer keeps; and the files changed since whose version from
        // then is not foreseen gone, but may turn out to be as it is fetched (see RestorePlanner.LikelyGone).
        var gone = plan.Files.Where(f => RestorePlanner.LikelyGone(view, f.Id, f.RevisionId, limits, nowUtc)).ToList();
        var goneIds = gone.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var unforeseen = plan.Files.Count(f => !goneIds.Contains(f.Id) && view.Since(f.Id, f.RevisionId) is { Newer: > 0 });

        var what = plan.Folders.Count == 0
            ? Counted(plan.Files.Count, "file")
            : $"{Counted(plan.Files.Count, "file")} in {Counted(plan.Folders.Count, "folder")}";
        var size = plan.Files.Any(f => f.Size is null) ? string.Empty : $", {FolderDownload.Size(plan.Bytes)}";
        var text = $"A copy of the folder as it was on {Shown(moment)}, {what}{size}, goes into a new folder \"{name}\" in {place}. Nothing on the Drive or in the sync folder is changed.";
        if (resumes)
        {
            notes.Add("An earlier copy of it there did not all arrive: what did is kept, and the rest is fetched.");
        }

        var warnings = new List<string>();
        if (gone.Count > 0)
        {
            warnings.Add($"For {Counted(gone.Count, "file")}, the version from then is likely no longer kept by Proton ({DescribeLimits(limits!)}). Unless you choose to take the oldest version Proton still keeps instead, {(gone.Count == 1 ? "it is" : "they are")} left out of the copy.");
            details.AddRange(gone.Take(10).Select(f => $"Version from then likely gone: {f.Relative}"));
        }

        if (gone.Count > 0 || unforeseen > 0)
        {
            notes.Add("A file whose version from then turns out to be gone as it is fetched is left out, or given the oldest version Proton still keeps if you choose that. So is one deleted from the Drive for good since: no version of it is left.");
        }

        if (plan.LeftOut.Count > 0)
        {
            notes.Add($"{Items(plan.LeftOut.Count)} cannot be copied, as listed.");
            details.AddRange(plan.LeftOut.Take(10).Select(l => $"Left out: {l.Path} ({l.Why})"));
        }

        if (!plan.Complete)
        {
            notes.Add("The Drive history did not know everything in this folder at that moment (it was turned on later, or changes may have been missed just before): the copy holds what it knew of.");
        }

        if (view.GapsAfter.Count > 0)
        {
            notes.Add("Changes may have been missed around then (DA Drive could not follow every change at times), so the history may not know the folder exactly as it was.");
        }

        text = string.Join(" ", [.. warnings, text, .. notes]);

        return (text, details, gone.Count, unforeseen, false);
    }

    /// <summary>What the copy holds, once it is there under its name, in words; with what it does not hold.</summary>
    private static (string Text, List<string> Details) DescribeCopyMade(DateTime moment, string name, string place, CopyPlan plan, FolderDownload download, List<string> oldest)
    {
        var notHad = download.NotToBeHad;
        var arrived = download.Arrived;
        var parts = new List<string>
        {
            $"The copy of the folder as it was on {Shown(moment)} is in \"{name}\", in {place}: {Counted(arrived, "file")}{(plan.Folders.Count > 0 ? $" in {Counted(plan.Folders.Count, "folder")}" : string.Empty)}.",
        };
        if (oldest.Count > 0)
        {
            parts.Add($"{Counted(oldest.Count, "file")} {(oldest.Count == 1 ? "was" : "were")} given the oldest version Proton still keeps, as the version from then is no longer kept.");
        }

        if (notHad.Count > 0)
        {
            parts.Add($"{Counted(notHad.Count, "file")} could not be had and {(notHad.Count == 1 ? "is" : "are")} not in it, as listed.");
        }

        if (plan.LeftOut.Count > 0)
        {
            parts.Add($"{Items(plan.LeftOut.Count)} {(plan.LeftOut.Count == 1 ? "was" : "were")} left out, as listed.");
        }

        if (!plan.Complete)
        {
            parts.Add("The Drive history did not know everything in this folder at that moment: the copy holds what it knew of.");
        }

        List<string> details =
        [
            .. oldest,
            .. notHad.Select(n => $"{n.Relative}: {n.Why}"),
            .. plan.LeftOut.Select(l => $"{l.Path}: left out, as {l.Why}"),
        ];

        return (string.Join(" ", parts), details);
    }

    private static string Counted(int count, string what) => count == 1 ? $"1 {what}" : $"{count:N0} {what}s";

    /// <summary>
    /// A copy's progress, passed on to its job: the share of it done, and a line that says how far it is. Told straight
    /// (not posted as <see cref="Progress{T}"/> does, which could come after the copy had ended and say it was still
    /// being made), only while the job runs, and to the app no more often than <see cref="CopyProgressEvery"/>.
    /// </summary>
    private sealed class CopyProgress(DADriveService service, RestoreJob job, Func<double, string> line) : IProgress<double>
    {
        private long _toldAt;

        public void Report(double value)
        {
            var at = Environment.TickCount64;
            var last = Interlocked.Read(ref _toldAt);
            if (at - last < CopyProgressEvery.TotalMilliseconds || Interlocked.CompareExchange(ref _toldAt, at, last) != last)
            {
                return;
            }

            lock (service._lock)
            {
                if (!ReferenceEquals(service._restore, job) || job.Stage != "running")
                {
                    return;
                }

                job.Progress = Math.Clamp(value, 0, 1);
                job.Text = line(value);
            }

            service.OnChanged();
        }
    }
}
