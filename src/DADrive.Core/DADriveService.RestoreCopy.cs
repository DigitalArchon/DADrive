// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using System.Text;
using DADrive.Core.Backend;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Core.Configuration;
using DADrive.Core.Restore;
using DADrive.Ipc;
using DADrive.Sync.Journal;
using DADrive.Sync.Safety;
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
/// folder. The version from then is asked for by its name first, which most files still have; only where that is not
/// had are the Drive's versions of the file listed, and a copy of it put back since fetched, or on the user's word the
/// oldest kept. Nothing of the folder on the Drive is read first: a large folder took minutes to be read through.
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

            var place = await CheckCopyPlaceAsync(job.CopyTo!, name, backend.AccountId, CopyRecordKey(folder, job), token).ConfigureAwait(false);
            job.CopyPlace = place.Identity;
            var (view, plan) = await ReadCopyPlanAsync(job, folder, backend, journal, token).ConfigureAwait(false);
            job.Limits = await LimitsAsync(token).ConfigureAwait(false);
            var described = DescribeCopy(job.MomentUtc, name, job.CopyTo!, plan, view, job.Limits, place.Resumes, DateTime.UtcNow);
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

    private async Task<(JournalView View, CopyPlan Plan)> ReadCopyPlanAsync(RestoreJob job, SyncFolder folder, IDriveBackend backend, ChangeJournal journal, CancellationToken token)
    {
        await FlushHistoryAsync(journal, token).ConfigureAwait(false);
        var view = await Task.Run(() => journal.ViewAt(job.MomentUtc, token), token).WaitAsync(token).ConfigureAwait(false);
        if (view.Begins is not { } begins || begins > job.MomentUtc)
        {
            throw new ServiceException(view.Begins is { } first
                ? $"The Drive history goes back to {Shown(first)}; it knows nothing of an earlier moment."
                : "The Drive history has recorded nothing yet.");
        }

        var plan = CopyPlanner.Plan(view, folder.RemoteFolderId, LeftAloneBy(backend), token);
        if (plan.Files.Count == 0 && plan.Folders.Count == 0 && plan.LeftOut.Count == 0 && !plan.Complete)
        {
            throw new ServiceException($"The Drive history knows nothing of what was in this folder on {Shown(job.MomentUtc)}: it was not recording it then.");
        }

        return (view, plan);
    }

    /// <summary>
    /// Makes the copy that was looked at, on the user's word; or, for one that was stopped or did not all arrive, goes on
    /// with it from what arrived (with the user's word given for it at first).
    /// </summary>
    public void StartCopy(int folderId, DateTime momentUtc, string copyTo, bool oldestIfGone = false)
    {
        if (folderId == DriveCopyJobId)
        {
            // A copy of a Drive folder from the Drive's own versions: it has no sync folder.
            StartDriveCopy(momentUtc.Kind == DateTimeKind.Local ? momentUtc.ToUniversalTime() : DateTime.SpecifyKind(momentUtc, DateTimeKind.Utc), copyTo, oldestIfGone);

            return;
        }

        RestoreJob job;
        CancellationToken token;

        // Before anything of the job is changed: one that was stopped keeps what it says, and its list, when it
        // cannot be gone on with (its folder was taken off the list since).
        var folder = _folders.Folders.FirstOrDefault(f => f.Id == folderId) ?? throw new ServiceException("That sync folder is not on the list any more.");
        lock (_lock)
        {
            if (_restore is not { CopyTo: not null } preview || preview.FolderId != folderId || preview.MomentUtc != momentUtc || preview.CopyTo != copyTo)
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
        _ = Task.Run(() => RunCopyAsync(job, folder, token));
    }

    private async Task RunCopyAsync(RestoreJob job, SyncFolder folder, CancellationToken runToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(runToken, _stopping.Token);
        var token = lifetime.Token;
        FolderDownload? download = null;
        CopyPlan? plan = null;
        var oldest = new List<(string Path, string Why)>();
        try
        {
            var backend = _backend ?? throw new ServiceException("Sign in first.");
            var journal = _journal ?? throw new ServiceException("The Drive history is off.");
            ThrowIfKeyNotHere(folder);
            var browser = Browser();
            var name = job.CopyName!;

            // Read again, as putting back reads again: the history may have learned more of that moment since the look.
            var snapshot = await ReadCopyPlanAsync(job, folder, backend, journal, token).ConfigureAwait(false);
            plan = snapshot.Plan;
            var view = snapshot.View;
            var oldestIfGone = job.OldestIfGone;

            // What the folder's files are encrypted with, for those in the Drive's trash now: where they are now is not
            // asked of the Drive, as it is for the others. They were in this folder then, and a file never moves into
            // or out of an encrypted folder.
            var folderKey = folder.Encrypted ? KeptKeyOf(folder)!.Key : null;
            // Told when a file was given the oldest version kept: as it arrives, or kept from an earlier run that gave it.
            void UsedOldest(string relative, string note)
            {
                // A note of a run before the path was kept apart from it (earlier builds) begins with the path.
                var why = note.StartsWith(relative + ": ", StringComparison.Ordinal) ? note[(relative.Length + 2)..] : note;
                lock (oldest)
                {
                    oldest.Add((relative, why));
                }
            }

            // One way to fetch, and one to be told of the oldest given, for all the files: each carries what it takes
            // (its version and its time from then), not delegates of its own.
            var toFetch = new FolderDownload.Plan
            {
                Bytes = plan.Bytes,
                Fetch = (file, local, progress, ct, named) => FetchAsItWasAsync(browser, view, new CopyFile(file.Id, file.Relative, file.RevisionId!, file.Size, file.LastWriteTimeUtc), folderKey, oldestIfGone, local, progress, ct, named),
                UsedOldest = (file, note) => UsedOldest(file.Relative, note),
            };
            toFetch.Folders.AddRange(plan.Folders);

            // Taken up again, the history is read anew and may place something otherwise than it did (a name that
            // two items have by now cannot be told apart, a folder is no longer known whole). What the earlier run
            // brought and this plan does not have goes to the Trash only where the history knows the folder whole:
            // the plan said nothing of that, and a file that had arrived went to the Trash because its place had
            // become doubtful (review of the changes since 1.0.0-beta.3, finding 2).
            toFetch.NotWhole.UnionWith(plan.NotWhole);
            foreach (var file in plan.Files)
            {
                var looksLikeDocument = ProtonDocuments.LooksLike(Path.GetFileName(file.Relative), file.Size, isFolder: false) is not null;
                toFetch.Files.Add(new FolderDownload.PlannedFile(
                    file.Id,
                    file.Relative,
                    Math.Max(0, file.Size ?? 0),
                    looksLikeDocument,
                    file.RevisionId,
                    AsItWas: true,
                    OldestIfGone: oldestIfGone,
                    LastWriteTimeUtc: file.LastWriteTimeUtc));
            }

            var records = new FolderDownloadRecords(_paths.FolderDownloadsDirectory, backend.AccountId, _folderDownloadsUnderWay, _folderOptions.Trash ?? new DADrive.Sync.Linux.FileSystem.Client.DesktopTrash());
            var made = download = new FolderDownload(browser, _folderFileSlots, ListingStallLimit, DownloadStallLimit, records);
            var files = plan.Files.Count;
            var progress = new CopyProgress(this, job, value => $"Making the copy: {made.Arrived:N0} of {files:N0} {(files == 1 ? "file" : "files")}…");

            // On a thread of its own, and not waited for past Stop: the folder chosen may be on a share that no longer
            // answers. Given a moment to end by itself, then let go of, as a transfer is.
            var key = CopyRecordKey(folder, job);
            // An add that checked its destination before this job started may still be saving the sync
            // list. Wait for it before taking our snapshot. Later adds see this running copy in CheckNewFolder.
            await _changes.WaitAsync(token).ConfigureAwait(false);
            _changes.Release();
            var place = await CheckCopyPlaceAsync(job.CopyTo!, name, backend.AccountId, key, token).ConfigureAwait(false);
            if (place.Identity != job.CopyPlace)
            {
                throw new ServiceException("The destination folder has changed since the preview. Choose the folder again.");
            }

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
                    _logger.LogWarning("A copy of a folder as it was did not stop in time and was let go of");
                    made.LetGo();
                    throw;
                }

                // Stop may race the final rename. Report the actual result if the worker has finished.
                await running.ConfigureAwait(false);
            }

            var path = Path.Combine(job.CopyTo!, name);
            lock (_lock)
            {
                job.CopyPath = path;
            }

            var substitutions = Given(oldest);
            EndRestore(job, "done", DescribeCopyMade(job.MomentUtc, name, job.CopyTo!, plan, made, substitutions.Count), Entries(made, plan, substitutions), substitutions.Count);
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

            var substitutions = Given(oldest);
            EndRestore(job, "stopped", "Stopped. " + (download?.StoppedNote ?? "Nothing was copied."), Entries(download, plan, substitutions), substitutions.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("A copy of a folder as it was failed: {ExceptionType}", ex.GetType().Name);
            if (download is { Named: true } whole && plan is not null)
            {
                MadeUnconfirmed(whole, plan, "The disk did not say that all of it was written through: after a power cut some of it could be missing.");

                return;
            }

            lock (_lock)
            {
                job.CanResume = true;
            }

            var substitutions = Given(oldest);
            EndRestore(job, "failed", ex is ServiceException ? ex.Message : $"Making the copy stopped: {Failures.Describe(ex, toDrive: false)}.", Entries(download, plan, substitutions), substitutions.Count);
        }

        // The folder has its own name, and the run ended otherwise than well after that: the copy is made and is where
        // it was to be, with nothing under the working name to go on from. Said as made, with what is not known of it;
        // offered to be resumed, the resume failed on the name the copy has (review of the changes since 1.0.0-beta.3,
        // finding 3).
        void MadeUnconfirmed(FolderDownload made, CopyPlan copied, string caveat)
        {
            lock (_lock)
            {
                job.CopyPath = Path.Combine(job.CopyTo!, job.CopyName!);
                job.CanResume = false;
            }

            var substitutions = Given(oldest);
            EndRestore(job, "done", DescribeCopyMade(job.MomentUtc, job.CopyName!, job.CopyTo!, copied, made, substitutions.Count) + " " + caveat, Entries(made, copied, substitutions), substitutions.Count);
        }

        static List<(string Path, string Why)> Given(List<(string Path, string Why)> oldest)
        {
            lock (oldest)
            {
                return [.. oldest];
            }
        }

        // Every file given another version, not in the copy, not fetched, and every item left out, each with why.
        // The same reason is given to many files: each of its wordings is made once, not once a row (a hundred
        // thousand rows held as many copies of a few sentences; performance finding 2 of the same review).
        static List<ReportEntry> Entries(FolderDownload? download, CopyPlan? plan, List<(string Path, string Why)> oldest)
        {
            var worded = new Dictionary<(int Kind, string Why), string>();
            string Worded(int kind, string why)
            {
                if (!worded.TryGetValue((kind, why), out var said))
                {
                    worded[(kind, why)] = said = kind switch
                    {
                        0 => why.TrimEnd('.'),
                        1 => $"it could not be made on this computer, and what is in it was left out ({why.TrimEnd('.')})",
                        _ => $"left out, as {why}",
                    };
                }

                return said;
            }

            return Listed(download, plan, oldest, Worded);
        }

        static List<ReportEntry> Listed(FolderDownload? download, CopyPlan? plan, List<(string Path, string Why)> oldest, Func<int, string, string> worded) =>
        [
            .. oldest.Select(o => new ReportEntry(o.Path, RestoreReport.GivenOldest, o.Why)),
            .. download?.NotToBeHad.Select(n => new ReportEntry(n.Relative, RestoreReport.NotInCopy, n.Why)) ?? [],
            .. download?.NotFetched.Select(n => new ReportEntry(n.Relative, RestoreReport.NotDownloaded, worded(0, n.Why))) ?? [],
            .. download?.FoldersNotMade.Select(n => new ReportEntry(n.Relative, RestoreReport.FolderNotMade, worded(1, n.Why))) ?? [],
            .. download?.LeftFromEarlier.Select(path => new ReportEntry(path, RestoreReport.KeptFromEarlier, "it arrived before the copy was stopped and is left in it, though the Drive history can no longer tell whether it was at this place then")) ?? [],
            .. download?.MovedToTrash.Select(path => new ReportEntry(path, RestoreReport.MovedToTrash, "it arrived before the copy was stopped; the Drive history now says it was not at this place then, so it went to this computer's Trash")) ?? [],
            .. plan?.LeftOut.Select(l => new ReportEntry(l.Path, RestoreReport.LeftOut, worded(2, l.Why))) ?? [],
        ];
    }

    /// <summary>
    /// A file of a copy as it was, fetched at the version it had then: asked for by the history's name for it, which most
    /// files still have (as their current version or an old one). Where that is not had, the Drive's versions of the
    /// file are listed: one put back since holds what it held, or on the user's word the oldest kept is fetched. A file
    /// in the Drive's trash now (by itself, or in a folder there) is fetched from there. One the Drive has no way to give
    /// is not to be had (<see cref="FolderDownload.NotToBeHadException"/>).
    /// </summary>
    /// <param name="key">The folder's key, for a file in the trash in an encrypted folder; null for a folder that is not encrypted.</param>
    private async Task FetchAsItWasAsync(IDriveBrowser browser, JournalView view, CopyFile file, DADrive.Encryption.FolderKey? key, bool oldestIfGone, string local, IProgress<double> progress, CancellationToken cancellationToken, FolderDownload.VersionNamed named)
    {
        var step = "downloading its version from then";
        try
        {
            await FetchAsItWasAsync(browser, view, file, key, oldestIfGone, local, progress, cancellationToken, named, s => step = s).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (FolderDownload.NotToBeHadException or OperationCanceledException))
        {
            _logger.LogInformation("A file of a copy of a folder as it was could not be fetched ({Step}): {ExceptionType}", step, ex.GetType().Name);
            throw;
        }
    }

    private async Task FetchAsItWasAsync(IDriveBrowser browser, JournalView view, CopyFile file, DADrive.Encryption.FolderKey? key, bool oldestIfGone, string local, IProgress<double> progress, CancellationToken cancellationToken, FolderDownload.VersionNamed named, Action<string> step)
    {
        // The version from then, as it is: no more is asked of the Drive than for any download.
        Exception first;
        try
        {
            await browser.DownloadVersionAsync(file.Id, file.RevisionId, local, progress, cancellationToken, (sha1, size) => named(sha1, size, file.RevisionId, null), file.LastWriteTimeUtc, file.Size).ConfigureAwait(false);

            return;
        }
        catch (NamedNotWrittenThroughException)
        {
            // It is there, under its name: no other version is looked for, and nothing more is asked of the Drive.
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            first = ex;
        }

        if (IsOfThisComputer(first))
        {
            // The folder the copy goes into did not take it (no room, not allowed, gone): the Drive is not asked which
            // versions it keeps, nor whether the file is in its trash, for a failure that is not its own. Each such
            // file cost two more requests, and a full disk as many again for every file after it.
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(first);
        }

        if (first is VersionNotAsRecordedException notAsRecorded)
        {
            // Another version's content, perhaps: no other version is asked for in its place.
            throw new FolderDownload.NotToBeHadException(notAsRecorded.Message);
        }

        if (first is HeldItemException)
        {
            // As it is on the Drive now, it does not check out: nothing of it is taken.
            throw new FolderDownload.NotToBeHadException("it does not check out on the Drive now and is held by DA Drive's checks (the Account page says more), so nothing of it was taken");
        }

        string? givenOldest = null;
        var trashed = false;
        DriveVersionList? versions;
        try
        {
            step("listing its versions");
            versions = await browser.ListVersionsAsync(file.Id, cancellationToken).WaitAsync(BrowserCallLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The sync client may see a trashed file as missing. Its version list can also be refused by Proton.
            step("looking for it in the trash");
            try
            {
                versions = await browser.ListTrashedVersionsAsync(file.Id, cancellationToken).WaitAsync(BrowserCallLimit, cancellationToken).ConfigureAwait(false);
                trashed = versions is not null;
            }
            catch (VersionRequestException listing) when (listing.Status == System.Net.HttpStatusCode.UnprocessableEntity)
            {
                // Membership was confirmed before the version list was requested. Try the historical revision directly.
                trashed = true;
                versions = null;
            }

            if (!trashed)
            {
                if (IsGoneFromDrive(ex))
                {
                    throw new FolderDownload.NotToBeHadException("it is no longer on the Drive (deleted for good), so no version of it is left");
                }

                throw;
            }
        }

        var chosen = RestorePlanner.ChooseCopyVersion(view, file.Id, file.RevisionId, versions, oldestIfGone, versions?.Complete ?? true);
        string version;
        switch (chosen.Choice)
        {
            case VersionChoice.Then:
                version = chosen.RevisionId!;
                if (version == file.RevisionId && !trashed)
                {
                    // Listed, so kept: it was not had as it was asked for a moment ago, for another reason (said as it is).
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(first);
                }

                break;

            case VersionChoice.Oldest:
                version = chosen.RevisionId!;
                var made = chosen.MadeUtc is not { } utc ? "of a time the Drive did not give" : chosen.Copy ? $"a copy of an older version, put back on {Shown(utc)}" : $"of {Shown(utc)}";
                givenOldest = $"the version from then is no longer kept by the Drive; given the oldest it keeps ({made})";
                break;

            case VersionChoice.ListNotWhole:
                // Not known to be gone: not fetched this time (and asked for again when the copy is taken up again),
                // rather than left out for good or given another version on the word of a list that is short.
                throw new ServiceException($"its version from then could not be fetched ({Failures.Describe(first, toDrive: false).TrimEnd('.')}), and {VersionListNotWhole}");

            case VersionChoice.NoTimes:
                throw new FolderDownload.NotToBeHadException("the version it had then is no longer kept by the Drive, and the Drive gives no time for some of those it keeps, so which is oldest cannot be told");

            default:
                throw new FolderDownload.NotToBeHadException(oldestIfGone && versions is { Count: 0 }
                    ? "the Drive lists no version of it"
                    : "the version it had then is no longer kept by the Drive");
        }

        // The time it had then goes with the content it had then; the oldest kept is another content, of another time.
        var time = givenOldest is null ? file.LastWriteTimeUtc : null;
        step(trashed ? "downloading its version from the trash" : "downloading the version chosen");
        void Named(string sha1, long size) => named(sha1, size, version, givenOldest);

        try
        {
            // The size recorded for the version from then binds what comes to it; the oldest kept is another version.
            var size = givenOldest is null && version == file.RevisionId ? file.Size : null;
            await (trashed
                ? browser.DownloadTrashedVersionAsync(file.Id, version, key, local, progress, cancellationToken, Named, time, size)
                : browser.DownloadVersionAsync(file.Id, version, local, progress, cancellationToken, Named, time, size)).ConfigureAwait(false);
        }
        catch (Exception ex) when (trashed && IsGoneFromDrive(ex))
        {
            // Asked for without a list of what is kept: the version from then is gone. Of a file in the trash, Proton
            // lists no versions, so the oldest kept cannot be told.
            throw new FolderDownload.NotToBeHadException("it is in the Drive's trash, and its version from then is no longer kept (of a file in the trash, Proton lists no other versions)");
        }
    }

    /// <summary>
    /// Whether a download failed for a reason that is this computer's for sure: the place it is written to has no room,
    /// does not allow it, is not there or failed as it was written. Not what may be the Drive's (a connection that
    /// broke is an <see cref="IOException"/> too, and is not taken for the disk's).
    /// </summary>
    internal static bool IsOfThisComputer(Exception exception) => exception switch
    {
        UnauthorizedAccessException or DirectoryNotFoundException or FileNotFoundException or PathTooLongException => true,
        DADrive.Sync.Linux.FileSystem.LinuxIoException => true,
        FileSystemClientException { ErrorCode: FileSystemErrorCode.FreeSpaceExceeded } => true,
        HttpIOException => false,

        // As the runtime gives a failed write: the system's own number for no room, over quota, read-only, a name too
        // long, or a disk that failed.
        IOException { InnerException: null, HResult: 28 or 122 or 30 or 36 or 5 } => true,
        _ => false,
    };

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
        var own = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder.LocalPath));
        if (!NameValidator.IsValid(own))
        {
            own = folder.RemoteFolderName;
        }

        return CopyName(own, "Sync folder", momentUtc);
    }

    /// <param name="own">The folder's own name; <paramref name="otherwise"/> is used where it cannot be a name here.</param>
    internal static string CopyName(string own, string otherwise, DateTime momentUtc)
    {
        var local = momentUtc.ToLocalTime();
        var when = $" as it was on {local.ToString("d MMM yyyy", CultureInfo.CurrentCulture)} at {local.ToString("HH.mm", CultureInfo.InvariantCulture)}";
        if (!NameValidator.IsValid(own))
        {
            own = otherwise;
        }

        var kept = new StringInfo(own);
        while (kept.LengthInTextElements > 0 && Encoding.UTF8.GetByteCount(kept.String + when + FolderDownload.WorkingEnding) > NameValidator.MaxNameBytes)
        {
            kept = new StringInfo(kept.SubstringByTextElements(0, kept.LengthInTextElements - 1));
        }

        return (kept.LengthInTextElements == 0 ? otherwise : kept.String) + when;
    }

    private static string CopyRecordKey(SyncFolder folder, RestoreJob job) =>
        $"copy:{folder.RemoteFolderId}@{job.MomentUtc.Ticks.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// Whether the folder chosen for a copy can take it: there, outside every sync folder and DA Drive's own folders,
    /// and without anything of the copy's name in it. True if an earlier copy into it did not all arrive (it is then taken
    /// up again). Looked at off the caller's thread and within <see cref="CopyPlaceLimit"/>: it may be on a share.
    /// </summary>
    private async Task<(SyncRootIdentity Identity, bool Resumes)> CheckCopyPlaceAsync(string place, string name, string account, string key, CancellationToken cancellationToken)
    {
        var folders = _folders.Folders;
        var looking = Task.Run(() => CheckCopyPlace(place, name, folders, account, key), CancellationToken.None);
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

    private (SyncRootIdentity Identity, bool Resumes) CheckCopyPlace(string place, string name, IReadOnlyList<SyncFolder> folders, string account, string key)
    {
        if (!Directory.Exists(place))
        {
            throw new ServiceException("The folder you chose for the copy is not there.");
        }

        foreach (var own in (string[])[_paths.DataDirectory, _paths.ConfigDirectory, _paths.LogDirectory, _paths.RuntimeDirectory])
        {
            if (IsWithin(place, own))
            {
                throw new ServiceException("The folder you chose is one of DA Drive's own folders or inside one. Choose another.");
            }
        }

        var target = Path.Combine(place, name);
        var working = Path.Combine(place, FolderDownload.WorkingName(name));
        // Into a sync folder, the copy would go up to the Drive as new files, and a copy of an encrypted folder in plain
        // into one that is not encrypted. A folder with files on demand is in two places, and what is written into
        // either goes up: only its store was looked at, which no one chooses, and a copy into the place it is shown at
        // was taken (review of the changes since 1.0.0-beta.3, integration note 1).
        foreach (var other in folders)
        {
            foreach (var its in PlacesOf(other))
            {
                if (IsWithin(place, its))
                {
                    throw new ServiceException($"The folder you chose is inside a sync folder ({other.ShownPath}): the copy would be synced to the Drive as new files. Choose a folder outside your sync folders.");
                }

                // A stopped copy or one of its subfolders may itself have been set up for syncing.
                if (IsWithin(its, working) || IsWithin(its, target) || IsWithin(working, its))
                {
                    throw new ServiceException($"The copy overlaps a sync folder ({other.ShownPath}). Choose another destination.");
                }
            }
        }

        if (File.Exists(target) || Directory.Exists(target))
        {
            throw new ServiceException($"There is already something called \"{name}\" in the folder you chose, and DA Drive does not write over it. Choose another folder, or move it away.");
        }

        if (!LinuxRootInspector.TryIdentify(place, out var identity))
        {
            throw new ServiceException("The folder you chose for the copy could not be identified.");
        }

        var partial = Directory.Exists(working) || File.Exists(working);
        if (partial && !FolderDownloadRecord.CanResume(_paths.FolderDownloadsDirectory, account, key, working))
        {
            throw new ServiceException($"There is already something called \"{Path.GetFileName(working)}\" in the destination that DA Drive cannot resume for this copy. Move it away or choose another folder.");
        }

        return (identity, partial);

    }

    /// <summary>
    /// Where what is written goes up to the Drive from a sync folder: the folder itself, and for a folder with files on
    /// demand also the place it is shown at (<see cref="SyncFolder.MountPath"/>; its own is then its store).
    /// </summary>
    private static IEnumerable<string> PlacesOf(SyncFolder folder) =>
        folder.MountPath is { } shown ? [folder.LocalPath, shown] : [folder.LocalPath];

    /// <summary>
    /// Why a folder cannot be synced, or a folder with files on demand shown, at a place just now, if a copy of a folder
    /// as it was is being made there: the copy may be writing an encrypted folder's files in plain, and neither its
    /// working folder nor the folder it will be named as may become part of a sync meanwhile. A place that is not
    /// there yet is where its folder is. Touches the disk: not under the lock, and not without a limit.
    /// </summary>
    private string? CopyBeingMadeAt(string path)
    {
        RestoreJob? copy;
        lock (_lock)
        {
            copy = _restore is { Stage: "running", CopyTo: not null } job ? job : null;
        }

        if (copy is not { CopyTo: { } place, CopyName: { } name })
        {
            return null;
        }

        string[] made = [Path.Combine(place, FolderDownload.WorkingName(name)), Path.Combine(place, name)];
        var within = Directory.Exists(path) ? path : Path.GetDirectoryName(path) ?? path;

        return made.Any(folder => IsWithin(path, folder) || IsWithin(within, folder) || IsWithin(folder, path))
            ? "A copy of a folder as it was is being made there. Wait until it finishes or choose another folder."
            : null;
    }

    /// <summary>
    /// Whether a folder is another or inside it: by the path, by what the folders are (a link above one), and on the disk
    /// (a bind mount). Touches the disk: not under the lock, and not without a limit.
    /// </summary>
    private static bool IsWithin(string inner, string outer) =>
        inner == outer || inner.StartsWith(Path.TrimEndingDirectorySeparator(outer) + "/", StringComparison.Ordinal)
        || IsInsideByIdentity(inner, outer)
        || (DiskPlace.TryFind(inner, out var here) && DiskPlace.TryFind(outer, out var there) && here.IsSameOrInside(there));

    /// <summary>What a copy of the folder as it was would hold, in words, with examples.</summary>
    /// <param name="resumes">An earlier copy into the same folder did not all arrive, and is taken up again.</param>
    private static (string Text, List<string> Details, int VersionsGone, int VersionsUnforeseen, bool Nothing) DescribeCopy(
        DateTime moment, string name, string place, CopyPlan plan, JournalView view, VersionLimits? limits, bool resumes, DateTime nowUtc)
    {
        var details = new List<string>();
        var notes = new List<string>();
        if (plan.Files.Count == 0 && plan.Folders.Count == 0 && plan.LeftOut.Count != 0)
        {
            var nothing = $"None of the entries recorded for {Shown(moment)} can be copied.";
            details.AddRange(plan.LeftOut.Take(10).Select(l => $"Left out: {l.Path} ({l.Why})"));

            return (nothing, details, 0, 0, true);
        }

        // Versions from then that the Drive likely no longer keeps; and the files changed since whose version from
        // then is not foreseen gone, but may turn out to be as it is fetched (see RestorePlanner.LikelyGone).
        var gone = plan.Files.Where(f => view.Since(f.Id, f.RevisionId) is { Newer: > 0 } && RestorePlanner.LikelyGone(view, f.Id, f.RevisionId, limits, nowUtc)).ToList();
        // A file may have changed on another computer since this history last saw it.
        var unforeseen = plan.Files.Count - gone.Count;

        var what = plan.Files.Count == 0 && plan.Folders.Count == 0 ? "an empty folder" : plan.Folders.Count == 0
            ? Counted(plan.Files.Count, "file")
            : $"{Counted(plan.Files.Count, "file")} in {Counted(plan.Folders.Count, "folder")}";
        var size = plan.Files.Count == 0 || plan.Files.Any(f => f.Size is null) ? string.Empty : $", {FolderDownload.Size(plan.Bytes)}";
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
            notes.Add("A file whose version from then turns out to be gone as it is fetched is left out, or given the oldest version Proton still keeps if you choose that. A file deleted from the Drive for good is always left out.");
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
    /// <param name="oldest">How many files were given the oldest version kept.</param>
    private static string DescribeCopyMade(DateTime moment, string name, string place, CopyPlan plan, FolderDownload download, int oldest)
    {
        var notHad = download.NotToBeHad;
        var arrived = download.Arrived;
        var parts = new List<string>
        {
            $"The copy of the folder as it was on {Shown(moment)} is in \"{name}\", in {place}: {Counted(arrived, "file")}{(plan.Folders.Count > 0 ? $" in {Counted(plan.Folders.Count, "folder")}" : string.Empty)}.",
        };
        if (oldest > 0)
        {
            parts.Add($"{Counted(oldest, "file")} {(oldest == 1 ? "was" : "were")} given the oldest version Proton still keeps, as the version from then is no longer kept.");
        }

        if (notHad.Count > 0)
        {
            parts.Add($"{Counted(notHad.Count, "file")} could not be had and {(notHad.Count == 1 ? "is" : "are")} not in it, as listed.");
        }

        if (plan.LeftOut.Count > 0)
        {
            parts.Add($"{Items(plan.LeftOut.Count)} {(plan.LeftOut.Count == 1 ? "was" : "were")} left out, as listed.");
        }

        // Taken up again with a history that says otherwise than when it began: what had arrived by then.
        var (left, trashed) = (download.LeftFromEarlier.Count, download.MovedToTrash.Count);
        if (left > 0)
        {
            parts.Add($"{Counted(left, "file")} that arrived before the copy was stopped {(left == 1 ? "is" : "are")} left in it, though the Drive history can no longer tell whether {(left == 1 ? "it was" : "they were")} there then, as listed.");
        }

        if (trashed > 0)
        {
            parts.Add($"{Counted(trashed, "file")} that arrived before the copy was stopped went to this computer's Trash: the Drive history now says {(trashed == 1 ? "it was" : "they were")} not there then, as listed.");
        }

        if (!plan.Complete)
        {
            parts.Add("The Drive history did not know everything in this folder at that moment: the copy holds what it knew of.");
        }

        return string.Join(" ", parts);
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
