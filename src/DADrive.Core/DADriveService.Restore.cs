// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;
using DADrive.Core.Backend;
using DADrive.Core.Configuration;
using DADrive.Core.Encrypted;
using DADrive.Core.Restore;
using DADrive.Ipc;
using DADrive.Sync.Journal;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core;

/// <summary>
/// Putting a sync folder back as it was at a moment, from the Drive history (<see cref="ChangeJournal"/>): what it
/// would do is worked out and shown first (<see cref="LookForRestore"/>), and done on the user's word
/// (<see cref="StartRestore"/>). See <see cref="RestorePlanner"/> for what is done, and what is left as it is.
/// </summary>
/// <remarks>
/// <para>
/// Everything is done on the Drive, as the Drive page does it, and the sync folder follows as it follows any change on
/// the Drive. Nothing is deleted for good: a file gets its old version as a new one (made and signed now, as
/// <see cref="StartRestoreVersion"/> does, so that no DA Drive takes it for a server rolling the file back), what was
/// made since goes to the Drive's trash, and what was trashed comes back from it.
/// </para>
/// <para>
/// The history knows a folder whole from the moment it has read all of it: when the folder was first synced with the
/// history on, or when the history was turned on (it then reads every sync folder on the Drive once, as change records
/// do for their starting point).
/// </para>
/// </remarks>
public sealed partial class DADriveService
{
    /// <summary>How long one folder's listing may take, as for the change records' starting point.</summary>
    private static readonly TimeSpan RestoreListingLimit = TimeSpan.FromMinutes(2);

    private sealed class RestoreJob(int folderId, DateTime momentUtc, bool encrypted, string? copyTo = null, string? folderName = null)
    {
        public int FolderId { get; } = folderId;

        /// <summary>
        /// For a copy of a folder of the Drive from the Drive's own versions (<see cref="LookForDriveCopy"/>): that
        /// folder. Null for a put-back or a copy of a sync folder from the Drive history.
        /// </summary>
        public string? DriveFolderId { get; init; }

        /// <summary>
        /// The sync folder's name on this computer when it was looked at: what the job is shown by once the folder is
        /// off the list. For a copy of a Drive folder: that folder's name, once it is read.
        /// </summary>
        public string? FolderName { get; set; } = folderName;

        /// <summary>Putting back in place, while it runs: waited for (briefly) when its folder is taken off the list.</summary>
        public Task? Run { get; set; }

        public DateTime MomentUtc { get; } = momentUtc;

        // A report still names the source's files after the user stops syncing that folder.
        public bool Encrypted { get; set; } = encrypted;

        /// <summary>For a copy of the folder as it was: the folder on this computer it is made in (see <see cref="StartCopy"/>).</summary>
        public string? CopyTo { get; } = copyTo;

        /// <summary>For a copy: the name of its own folder there.</summary>
        public string? CopyName { get; set; }

        public DADrive.Sync.Safety.SyncRootIdentity? CopyPlace { get; set; }

        /// <summary>For a copy: its own folder, once it is there under its name.</summary>
        public string? CopyPath { get; set; }

        /// <summary>For a copy that did not all arrive: starting it again goes on from what arrived.</summary>
        public bool CanResume { get; set; }

        /// <summary>Once it has ended: every item it did not do as asked, or did otherwise, for the user to save whole (see <see cref="SaveRestoreReportAsync"/>).</summary>
        public IReadOnlyList<ReportEntry>? Report { get; set; }

        /// <summary>
        /// A name for <see cref="Report"/> as it is now, made anew each time the job ends: a save names the list it
        /// means, and one asked for while another list was on show is refused (the place and name were chosen for that one).
        /// </summary>
        public string? ReportId { get; set; }

        /// <summary>A new one for each run: a copy that was stopped can be started again.</summary>
        public CancellationTokenSource Cancel { get; set; } = new();

        public string Stage { get; set; } = "looking";

        public string Text { get; set; } = "Looking at the Drive history and at the folder on the Drive…";

        public IReadOnlyList<string> Details { get; set; } = [];

        public double? Progress { get; set; }

        public RestorePlan? Plan { get; set; }

        /// <summary>What the look showed would be done (see <see cref="Effect"/>): all that putting back may do.</summary>
        public IReadOnlySet<string> Shown { get; set; } = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>How long, and how many, old versions the Drive keeps for the account, as it said at the look; null if it did not.</summary>
        public VersionLimits? Limits { get; set; }

        /// <summary>Files whose version from then the Drive is likely no longer to keep (see <see cref="RestorePlanner.LikelyGone"/>).</summary>
        public int VersionsGone { get; set; }

        /// <summary>The other files given a version back: theirs is not foreseen gone; whether it is still kept is found out for sure as each is put back.</summary>
        public int VersionsUnforeseen { get; set; }

        /// <summary>The look found nothing to put back.</summary>
        public bool NothingToPutBack { get; set; }

        /// <summary>The user's word: a file whose version from then is gone gets the oldest the Drive still keeps.</summary>
        public bool OldestIfGone { get; set; }
    }

    /// <summary>The account's version limits as last read, and when, so that each look does not ask again.</summary>
    private (IDriveBackend Backend, VersionLimits Limits, DateTime AtUtc)? _versionLimits;

    /// <summary>How long the account's version limits are taken as they were read: they change only when its plan or setting does.</summary>
    private static readonly TimeSpan VersionLimitsFor = TimeSpan.FromHours(1);

    /// <summary>How long, and how many, old versions Proton keeps for the account, as it says; null if it does not say.</summary>
    public async Task<VersionLimitsInfo?> VersionLimitsAsync(CancellationToken cancellationToken) =>
        await LimitsAsync(cancellationToken).ConfigureAwait(false) is { } limits ? new VersionLimitsInfo(limits.Days, limits.MaxVersions) : null;

    private async Task<VersionLimits?> LimitsAsync(CancellationToken cancellationToken)
    {
        var backend = _backend;
        lock (_lock)
        {
            if (_versionLimits is { } known && known.Backend == backend && DateTime.UtcNow - known.AtUtc < VersionLimitsFor)
            {
                return known.Limits;
            }
        }

        if (backend is null)
        {
            return null;
        }

        try
        {
            if (await Browse(b => b.VersionLimitsAsync(cancellationToken), cancellationToken).ConfigureAwait(false) is not { } limits)
            {
                return null;
            }

            lock (_lock)
            {
                _versionLimits = (backend, limits, DateTime.UtcNow);
            }

            return limits;
        }
        catch (ServiceException)
        {
            // Not said: a look goes on without it.
            return null;
        }
    }

    /// <summary>
    /// How long putting a version back up to the Drive may go without progress, once the first of it has gone up, before
    /// it is given up, as its download is (<see cref="DownloadStallLimit"/>); and before that, how long nothing at all
    /// may go up to the Drive from this service (see <see cref="UploadWatchedAsync"/>).
    /// </summary>
    internal TimeSpan UploadStallLimit { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>The restore looked at, running or last done; guarded by <see cref="_lock"/>.</summary>
    private RestoreJob? _restore;

    /// <summary>The Drive history's reading of the sync folders when it was last turned on (for tests to wait on).</summary>
    internal Task HistoryStartingPoint { get; private set; } = Task.CompletedTask;

    /// <summary>Whether the Drive history has recorded an item as come into a sync folder by now (for tests to wait on).</summary>
    internal async Task<bool> HistoryHasArrivedAsync(string id, CancellationToken cancellationToken)
    {
        if (_journal is not { } journal || !await journal.FlushAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        return journal.ViewAt(DateTime.UtcNow).Arrived.ContainsKey(id);
    }

    /// <summary>Whether the Drive history has seen a version of a file by now (for tests to wait on).</summary>
    internal async Task<bool> HistoryHasSeenVersionAsync(string id, string revisionId, CancellationToken cancellationToken)
    {
        if (_journal is not { } journal || !await journal.FlushAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        return journal.ViewAt(DateTime.UtcNow).Since(id, revisionId) is not null;
    }

    /// <summary>How far back the Drive history goes; null when it is off or holds nothing.</summary>
    public async Task<DateTime?> HistoryBeginsAsync(CancellationToken cancellationToken)
    {
        if (_journal is not { } journal)
        {
            return null;
        }

        return await Task.Run(journal.BeginsUtc, cancellationToken).WaitAsync(BrowserCallLimit, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Works out, in the background, what putting a sync folder back as it was at <paramref name="momentUtc"/> would do.
    /// Nothing is changed; what it would do comes in the state, for the user's word.
    /// </summary>
    /// <param name="copyTo">
    /// A folder on this computer to make a copy of the sync folder as it was in, instead of putting the folder itself
    /// back: nothing on the Drive or in the sync folder is changed. Null to put the folder back.
    /// </param>
    public void LookForRestore(int folderId, DateTime momentUtc, string? copyTo = null)
    {
        var moment = momentUtc.Kind == DateTimeKind.Local ? momentUtc.ToUniversalTime() : DateTime.SpecifyKind(momentUtc, DateTimeKind.Utc);
        if (_journal is null)
        {
            throw new ServiceException("The Drive history is off, so there is nothing to put a folder back from. Turn it on in Settings: from then on, folders can be put back to any moment it has recorded.");
        }

        if (moment > DateTime.UtcNow)
        {
            throw new ServiceException("That moment has not come yet.");
        }

        var folder = _folders.Folders.FirstOrDefault(f => f.Id == folderId) ?? throw new ServiceException("That sync folder is not on the list any more.");
        if (copyTo is not null && (copyTo.Length == 0 || !Path.IsPathFullyQualified(copyTo)))
        {
            throw new ServiceException("Choose the folder on this computer to make the copy in.");
        }

        var job = new RestoreJob(folderId, moment, folder.Encrypted, copyTo is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(copyTo)), Path.GetFileName(Path.TrimEndingDirectorySeparator(folder.LocalPath)));
        lock (_lock)
        {
            if (_restore is { Stage: "looking" or "running" })
            {
                throw new ServiceException("A folder is being put back already. Wait until it is done, or stop it.");
            }

            _restore = job;
        }

        OnChanged();
        _ = Task.Run(() => job.CopyTo is null ? LookAsync(job, folder) : LookForCopyAsync(job, folder));
    }

    /// <summary>Does what was worked out for the folder, on the user's word.</summary>
    /// <param name="oldestIfGone">A file whose version from then the Drive no longer keeps gets the oldest it still keeps.</param>
    public void StartRestore(int folderId, bool oldestIfGone = false)
    {
        RestoreJob job;
        lock (_lock)
        {
            if (_restore is not { Stage: "ready", Plan: not null, CopyTo: null } ready || ready.FolderId != folderId)
            {
                throw new ServiceException("Look at what putting the folder back would do first.");
            }

            job = ready;
            job.OldestIfGone = oldestIfGone;
            job.Stage = "running";
            job.Progress = 0;
            job.Text = "Putting the folder back…";
        }

        var folder = _folders.Folders.FirstOrDefault(f => f.Id == folderId);
        if (folder is null)
        {
            lock (_lock)
            {
                job.Stage = "failed";
                job.Text = "That sync folder is not on the list any more.";
            }

            OnChanged();

            return;
        }

        var run = Task.Run(() => RunRestoreAsync(job, folder));
        lock (_lock)
        {
            job.Run = run;
        }

        OnChanged();
    }

    /// <summary>How long a put-back under way is given to stop when its folder is taken off the sync list.</summary>
    internal TimeSpan RestoreStopLimit { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Called as a sync folder is taken off the list, holding <see cref="_changes"/>: what becomes of a restore or copy of
    /// it. The panel with its Stop was on the folder's card, which goes with the folder: a copy went on unseen, with
    /// nothing to stop it by and no new look allowed until it ended (review of the changes since 1.0.0-beta.3, finding 6).
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>A look (under way, or waiting for the user's word) is taken away: there is no folder left to start it for.</item>
    /// <item>
    /// Putting the folder back in place is stopped first, and the removal waits for that (within
    /// <see cref="RestoreStopLimit"/>, or it is refused for now): it changes the very folder on the Drive that is being
    /// taken off the list, and an encrypted folder's key goes with the folder.
    /// </item>
    /// <item>
    /// A copy goes on: it changes nothing on the Drive or in the sync folder and has what it needs, and a folder may
    /// be taken off the list just so that damage stops syncing while the copy is made. The app shows it by the
    /// folder's name (<see cref="RestoreInfo.FolderName"/>), with Stop and what it did. It cannot be resumed.
    /// </item>
    /// </list>
    /// What has ended stays, with its list, until it is taken away.
    /// </remarks>
    private async Task EndRestoreOfRemovedFolderAsync(int folderId)
    {
        Task? run;
        lock (_lock)
        {
            if (_restore is not { } job || job.FolderId != folderId)
            {
                return;
            }

            if (job.Stage is "looking" or "ready")
            {
                job.Cancel.Cancel();
                _restore = null;

                return;
            }

            if (job.Stage != "running" || job.CopyTo is not null)
            {
                return;
            }

            job.Cancel.Cancel();
            run = job.Run;
        }

        _logger.LogInformation("Sync folder {FolderId} is being put back: stopped before the folder is taken off the list", folderId);
        OnChanged();
        try
        {
            if (run is not null)
            {
                await run.WaitAsync(RestoreStopLimit).ConfigureAwait(false);
            }
        }
        catch (TimeoutException)
        {
            throw new ServiceException("This folder is being put back, and that has not stopped yet. Try removing it again in a moment.");
        }
    }

    /// <summary>Stops looking or putting back; what was done stays done.</summary>
    public void StopRestore()
    {
        RestoreJob? job;
        lock (_lock)
        {
            job = _restore;
        }

        job?.Cancel.Cancel();
    }

    /// <summary>Takes away what is said of a restore that is not under way.</summary>
    public void DismissRestore()
    {
        lock (_lock)
        {
            if (_restore is { Stage: not ("looking" or "running") })
            {
                _restore = null;
            }
        }

        OnChanged();
    }

    /// <summary>What the app shows of the restore; called under the lock.</summary>
    private RestoreInfo? DescribeRestore()
    {
        if (_restore is not { } job)
        {
            return null;
        }

        var ended = job.Stage is "done" or "stopped" or "failed";

        // A copy that did not all arrive can be gone on with only for a folder still on the list: said, where the
        // text offers it, rather than offered and then refused.
        var listed = job.DriveFolderId is not null || _folders.Folders.Any(f => f.Id == job.FolderId);
        var resumable = job.CanResume && job.Stage is "stopped" or "failed";
        var text = resumable && !listed ? job.Text + " The folder it is a copy of is no longer on the sync list, so it cannot be resumed." : job.Text;
        var info = job.Stage == "ready"
            ? new RestoreInfo(job.FolderId, job.MomentUtc, job.Stage, text, Listed(job), job.Progress, job.VersionsGone, job.VersionsUnforeseen, job.NothingToPutBack)
            : new RestoreInfo(job.FolderId, job.MomentUtc, job.Stage, text, Listed(job), job.Progress);

        return info with
        {
            FolderName = job.FolderName,
            FromDrive = job.DriveFolderId is not null,
            CopyTo = job.CopyTo,
            CopyPath = job.CopyPath,
            CanResume = resumable && listed,
            Reported = ended ? job.Report?.Count ?? 0 : 0,
            ReportId = ended ? job.ReportId : null,
        };
    }

    /// <summary>
    /// What the panel lists of a restore: at most <see cref="ServiceState.ListedAtMost"/> lines, and where there are
    /// more, a last line that says how many (they were cut off unsaid), and where the full list is.
    /// </summary>
    private static IReadOnlyList<string> Listed(RestoreJob job)
    {
        if (job.Details.Count <= ServiceState.ListedAtMost)
        {
            return job.Details;
        }

        var shown = ServiceState.ListedAtMost - 1;
        var where = job.Report is { Count: > 0 } && job.Stage is "done" or "stopped" or "failed" ? ": save the full list to see them all" : string.Empty;

        return [.. job.Details.Take(shown), $"And {job.Details.Count - shown:N0} more{where}"];
    }

    /// <summary>Says how a restore ended, with every item it did not do as asked, or did otherwise (each also listed, up to the panel's limit).</summary>
    /// <param name="versions">How many entries at the start concern the oldest versions kept.</param>
    private static readonly IReadOnlySet<string> EmptyShown = new HashSet<string>(StringComparer.Ordinal);

    private void EndRestore(RestoreJob job, string stage, string text, IReadOnlyList<ReportEntry> report, int versions = 0)
    {
        var lines = RestoreReport.Panel(report, versions);
        lock (_lock)
        {
            job.Report = report;
            job.ReportId = Guid.NewGuid().ToString("N");

            // Ended: what the look worked out is not used again (a new look works it out anew, and a copy taken up
            // again reads the history again), and for a large folder it is most of what the job holds.
            job.Plan = null;
            job.Shown = EmptyShown;
        }

        SetRestore(job, stage, text, lines, progress: null);
    }

    private void SetRestore(RestoreJob job, string stage, string text, IReadOnlyList<string>? details = null, double? progress = null)
    {
        lock (_lock)
        {
            job.Stage = stage;
            job.Text = text;
            job.Details = details ?? job.Details;
            job.Progress = progress;
        }

        OnChanged();
    }

    /// <summary>
    /// Has the history write what it was told so far, before it is read for a look or for putting back: the versions
    /// sync has seen, and the notes of versions put back. If it has not within its limit, that is logged (it was not):
    /// what is read then may be short of them, and a version put back just before is offered again.
    /// </summary>
    private async Task FlushHistoryAsync(ChangeJournal journal, CancellationToken cancellationToken)
    {
        if (!await journal.FlushAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false))
        {
            _logger.LogWarning("The Drive history had not written all it was told within ten seconds: what it is read as now may be short of the last changes and of versions put back just before");
        }
    }

    private async Task LookAsync(RestoreJob job, SyncFolder folder)
    {
        try
        {
            var backend = _backend ?? throw new ServiceException("Sign in first.");
            var journal = _journal ?? throw new ServiceException("The Drive history is off.");

            // What syncing has seen up to now goes into the history first.
            await FlushHistoryAsync(journal, job.Cancel.Token).ConfigureAwait(false);
            var view = await Task.Run(() => journal.ViewAt(job.MomentUtc, job.Cancel.Token), job.Cancel.Token).WaitAsync(job.Cancel.Token).ConfigureAwait(false);
            if (view.Begins is not { } begins || begins > job.MomentUtc)
            {
                throw new ServiceException(view.Begins is { } first
                    ? $"The Drive history goes back to {Shown(first)}; it knows nothing of an earlier moment."
                    : "The Drive history has recorded nothing yet.");
            }

            job.Limits = await LimitsAsync(job.Cancel.Token).ConfigureAwait(false);
            var (now, trash) = await ReadForRestoreAsync(job, folder, backend).ConfigureAwait(false);
            var (plan, rest, effects) = PlanRestore(view, folder, now, trash, backend);
            if (!view.TreeOf(folder.RemoteFolderId).Any() && now.Count > 0 && !plan.Complete)
            {
                throw new ServiceException($"The Drive history knows nothing of what was in this folder on {Shown(job.MomentUtc)}: it was not recording it then.");
            }

            lock (_lock)
            {
                job.Plan = plan;
                job.Shown = effects;
            }

            var described = DescribePlan(job.MomentUtc, plan, rest, view, now, folder.RemoteFolderId, job.Limits, DateTime.UtcNow);
            lock (_lock)
            {
                (job.VersionsGone, job.VersionsUnforeseen, job.NothingToPutBack) = (described.VersionsGone, described.VersionsUnforeseen, described.Nothing);
            }

            SetRestore(job, "ready", described.Text, described.Details);
        }
        catch (OperationCanceledException) when (job.Cancel.IsCancellationRequested)
        {
            SetRestore(job, "stopped", "Stopped. Nothing was changed.", []);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Working out how to put a folder back failed: {ExceptionType}", ex.GetType().Name);
            SetRestore(job, "failed", ex is ServiceException ? ex.Message : $"Could not work out how to put the folder back: {Failures.Describe(ex)}. Nothing was changed.", []);
        }
    }

    /// <summary>
    /// What putting the folder back would do. What comes back from the trash is done first, and the rest worked out once
    /// it is back: <c>Then</c> is that, as it would be with it back where it was (null when nothing comes back).
    /// <c>Effects</c> are what both would do, each step with the item as it is (see <see cref="Effect"/>).
    /// </summary>
    private sealed record Preview(RestorePlan Plan, RestorePlan? Then, HashSet<string> Effects);

    private Preview PlanRestore(JournalView view, SyncFolder folder, Dictionary<string, DriveNow> now, Dictionary<string, Trashed> trash, IDriveBackend backend)
    {
        var plan = RestorePlanner.Plan(view, folder.RemoteFolderId, now, trash, bringBack: true, LeftAloneBy(backend));
        var effects = Effects(plan, now);
        if (!plan.BringsBackFirst)
        {
            return new Preview(plan, null, effects);
        }

        var assumed = AssumingBack(view, folder.RemoteFolderId, now, plan);
        var rest = RestorePlanner.Plan(view, folder.RemoteFolderId, assumed, trash.Where(t => !plan.Steps.Any(s => s.Id == t.Key)).ToDictionary(), bringBack: false, LeftAloneBy(backend));
        effects.UnionWith(Effects(rest, assumed));

        return new Preview(plan, rest, effects);
    }

    /// <summary>
    /// What a step does, as far as the user is concerned: which item, what is done to it, where it goes or which version
    /// it gets, and the item as it was when that was worked out: where it is, its name and its version, and for a folder
    /// going to the trash, everything in it. A file renamed since the look, or a file come into a folder that goes to the
    /// trash, is then another effect, shown before it is done (public beta review of 7 December, second check: both went
    /// to the trash on the look's word). The name an item in the way is put aside under is not part of it, nor one an
    /// item passes through on its way to its name then: they depend on the other names there at the time.
    /// </summary>
    /// <param name="childrenNow">What each folder holds now, by the folder's ID: made once for all the steps, when first asked for.</param>
    private static string Effect(RestoreStep step, IReadOnlyDictionary<string, DriveNow> now, Func<ILookup<string, DriveNow>> childrenNow)
    {
        var what = step.Kind switch
        {
            RestoreStepKind.Move => $"{step.Kind}|{step.Id}|{step.ParentId}",
            RestoreStepKind.MakeFolder => $"{step.Kind}|{step.Id}|{step.ParentId}|{step.Name}",
            RestoreStepKind.PutBackVersion => $"{step.Kind}|{step.Id}|{step.RevisionId}",
            _ => $"{step.Kind}|{step.Id}",
        };
        if (step.Kind == RestoreStepKind.MakeFolder || !now.TryGetValue(step.Id, out var item))
        {
            return what;
        }

        static string State(DriveNow item) => $"{item.Id}:{item.ParentId}/{item.Name}@{item.RevisionId}";
        what += "|" + State(item);
        if (step.Kind == RestoreStepKind.Trash && item.IsFolder)
        {
            // Everything in it, from the folder down. It was looked for by walking up from every item on the Drive,
            // for each folder going to the trash.
            var children = childrenNow();
            var inside = new List<DriveNow>();
            var seen = new HashSet<string>(StringComparer.Ordinal) { step.Id };
            var pending = new Stack<string>();
            pending.Push(step.Id);
            while (pending.TryPop(out var folderId))
            {
                foreach (var child in children[folderId])
                {
                    if (seen.Add(child.Id))
                    {
                        inside.Add(child);
                        pending.Push(child.Id);
                    }
                }
            }

            what += "{" + string.Join(",", inside.Select(State).Order(StringComparer.Ordinal)) + "}";
        }

        return what;
    }

    private static HashSet<string> Effects(RestorePlan plan, IReadOnlyDictionary<string, DriveNow> now)
    {
        ILookup<string, DriveNow>? children = null;

        return [.. plan.Steps.Select(step => Effect(step, now, () => children ??= now.Values.ToLookup(item => item.ParentId, StringComparer.Ordinal)))];
    }

    /// <summary>
    /// Whether putting back, worked out again from the Drive and the history as they are now, would do anything the look
    /// did not show: a file synced up since the look that the history now has as made since, say, or one that came back
    /// from the trash inside a folder brought back (public beta review of 7 December). If so, it is shown as a new look,
    /// worked out from what was read now, and nothing more is done until the user says so again.
    /// </summary>
    /// <param name="effects">What would be done now (see <see cref="Effect"/>).</param>
    /// <param name="preview">What a look now would show: the same, or worked out from it when it is to be shown.</param>
    /// <param name="broughtBack">How many items were brought back from the trash before it was found.</param>
    private bool ShowAgainIfMore(RestoreJob job, JournalView view, HashSet<string> effects, Func<Preview> preview, int broughtBack, Dictionary<string, DriveNow> now, string rootId)
    {
        IReadOnlySet<string> shown;
        lock (_lock)
        {
            shown = job.Shown;
        }

        if (effects.IsSubsetOf(shown))
        {
            return false;
        }

        var (newPlan, newRest, newEffects) = preview();
        var described = DescribePlan(job.MomentUtc, newPlan, newRest, view, now, rootId, job.Limits, DateTime.UtcNow);
        var what = broughtBack > 0
            ? $"{Items(broughtBack)} {(broughtBack == 1 ? "was" : "were")} brought back from the Drive's trash, as shown. After that, putting the folder back would do more than was shown, so nothing more was changed. Look at what it would do now, and put it back if that is right."
            : "The folder on the Drive, or what the Drive history knows of it, has changed since you looked: putting the folder back would now do more than was shown, so nothing was changed. Look at what it would do now, and put it back if that is right.";
        lock (_lock)
        {
            job.Plan = newPlan;
            job.Shown = newEffects;
            (job.VersionsGone, job.VersionsUnforeseen, job.NothingToPutBack) = (described.VersionsGone, described.VersionsUnforeseen, described.Nothing);
        }

        SetRestore(job, "ready", what + " " + described.Text, described.Details, progress: null);

        return true;
    }

    /// <summary>
    /// The folder on the Drive now, and the Drive's trash, read for a restore. With change records on, an item as no DA
    /// Drive of the user's left it (changed on the web, say, and waiting for the user's answer on the Account page) is
    /// held, as the sync engine is shown it: the restore leaves it, and the folders above it, as they are (public beta
    /// review of 7 December, second check: such a change could be put back over before the user had answered).
    /// </summary>
    private async Task<(Dictionary<string, DriveNow> Now, Dictionary<string, Trashed> Trash)> ReadForRestoreAsync(RestoreJob job, SyncFolder folder, IDriveBackend backend)
    {
        var (now, trash) = await ReadDriveForRestoreAsync(job, folder, backend).ConfigureAwait(false);
        if (GateRecords(folder.Id) is { } records)
        {
            var waiting = records.Held.Where(h => h.FolderId == folder.Id).Select(h => h.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var item in now.Values.Where(i => !i.Held).ToList())
            {
                var seen = new Records.ObservedItem(Records.IdKey.Of(item.Id), Records.IdKey.Of(item.ParentId), item.Name, item.IsFolder, item.IsFolder ? UInt128.Zero : Records.IdKey.Of(item.RevisionId), false);
                if (waiting.Contains(item.Id) || !records.Vouches(seen))
                {
                    now[item.Id] = item with { Held = true };
                }
            }
        }

        return (now, trash);
    }

    private async Task<(Dictionary<string, DriveNow> Now, Dictionary<string, Trashed> Trash)> ReadDriveForRestoreAsync(RestoreJob job, SyncFolder folder, IDriveBackend backend)
    {
        var now = await ReadSyncFolderAsync(folder, backend, null, count =>
        {
            if (count % 500 == 0)
            {
                lock (_lock)
                {
                    job.Text = $"Reading the folder on the Drive: {count:N0} items so far…";
                }

                OnChanged();
            }
        }, job.Cancel.Token).ConfigureAwait(false);

        var trash = new Dictionary<string, Trashed>(StringComparer.Ordinal);
        var browser = Browser();
        using var stalled = CancellationTokenSource.CreateLinkedTokenSource(job.Cancel.Token);
        stalled.CancelAfter(ListingStallLimit);
        try
        {
            await foreach (var item in browser.EnumerateTrashAsync(stalled.Token).ConfigureAwait(false))
            {
                stalled.CancelAfter(ListingStallLimit);
                trash[item.Id] = new Trashed(item.Id, item.ParentId, item.Name);
            }
        }
        catch (OperationCanceledException) when (!job.Cancel.IsCancellationRequested)
        {
            throw new ServiceException("The Drive's trash could not be read in time, so what is in it could not be told. Nothing was changed. Try again.");
        }

        return (now, trash);
    }

    /// <summary>
    /// What a restore never touches: the folder of change records' files, DA Drive's own (a sync folder may be the
    /// Drive's top), then or now.
    /// </summary>
    private Func<string, string?, string, bool> LeftAloneBy(IDriveBackend backend)
    {
        var records = _records?.RecordsFolderId;
        var top = backend.RootFolderId;

        return (id, parent, name) => id == records || (parent == top && IsRecordsFolderName(name));
    }

    /// <summary>
    /// Reads a sync folder on the Drive through, as its engine reads it (in plain for an encrypted folder, with what is
    /// held marked); into the Drive history too, when one is given: every item, and each folder whole.
    /// </summary>
    private async Task<Dictionary<string, DriveNow>> ReadSyncFolderAsync(SyncFolder folder, IDriveBackend backend, ChangeJournal? history, Action<int>? counted, CancellationToken cancellationToken)
    {
        await backend.WaitUntilReadyAsync(cancellationToken).ConfigureAwait(false);
        IFileSystemClient<string> client = RawClient(backend);
        if (folder.Encrypted)
        {
            var key = KeptKeyOf(folder) ?? throw new ServiceException("This encrypted folder's key is not on this computer: paste your DA Drive code first (Account page).");
            client = new EncryptedFileSystemClient(client, new OneEncryptedFolder(key), null);
        }

        var items = new Dictionary<string, DriveNow>(StringComparer.Ordinal);
        var pending = new Stack<string>([folder.RemoteFolderId]);
        while (pending.TryPop(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(RestoreListingLimit);
            var listed = new List<string>();
            try
            {
                await foreach (var child in client.EnumerateAsync(NodeInfo<string>.Directory().WithId(current), limit.Token).ConfigureAwait(false))
                {
                    if (child.Id is not { Length: > 0 } id)
                    {
                        continue;
                    }

                    var isFolder = child.Attributes.HasFlag(FileAttributes.Directory);
                    items[id] = new DriveNow(id, current, child.Name, isFolder, isFolder ? null : child.RevisionId, child.IsHeld);
                    listed.Add(id);
                    if (!child.IsHeld && child.Name.Length > 0)
                    {
                        history?.RecordPresent(id, current, child.Name, isFolder, child.RevisionId, child.Size >= 0 ? child.Size : null, child.LastWriteTimeUtc == default ? null : child.LastWriteTimeUtc);
                    }

                    if (isFolder && !child.IsHeld)
                    {
                        pending.Push(id);
                    }

                    counted?.Invoke(items.Count);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ServiceException("A folder on the Drive could not be read in time. Nothing was changed. Try again.");
            }

            history?.RecordListing(current, listed);
        }

        return items;
    }

    private async Task RunRestoreAsync(RestoreJob job, SyncFolder folder)
    {
        var done = new Dictionary<RestoreStepKind, HashSet<string>>();
        var failures = new List<(string Path, string Why)>();
        var failed = new HashSet<string>(StringComparer.Ordinal);
        var oldest = new List<(string Path, string Why)>();
        var already = new List<(string Path, string Why)>();

        // Files whose version was being made on the Drive when the run let go of the upload (Stop, or the stall limit).
        var leftToEnd = new List<(string Path, string Why)>();
        var plan = job.Plan!;
        var comesBack = 0;
        try
        {
            var backend = _backend ?? throw new ServiceException("Sign in first.");
            var journal = _journal ?? throw new ServiceException("The Drive history is off.");
            ThrowIfClockHeld();
            var browser = Browser();

            // All of it read again, the history too: it may have learned of more since it was looked at, and the
            // Drive may have changed.
            await FlushHistoryAsync(journal, job.Cancel.Token).ConfigureAwait(false);
            var view = await Task.Run(() => journal.ViewAt(job.MomentUtc, job.Cancel.Token), job.Cancel.Token).WaitAsync(job.Cancel.Token).ConfigureAwait(false);
            var (now, trashNow) = await ReadForRestoreAsync(job, folder, backend).ConfigureAwait(false);
            var first = PlanRestore(view, folder, now, trashNow, backend);
            plan = first.Plan;
            if (ShowAgainIfMore(job, view, first.Effects, () => first, broughtBack: 0, now, folder.RemoteFolderId))
            {
                return;
            }

            if (plan.BringsBackFirst)
            {
                // From the trash first: where the rest goes is worked out once it is back.
                var asked = plan.Steps.Where(s => s.Kind == RestoreStepKind.BringBack).ToList();
                foreach (var batch in asked.Chunk(TrashActionMost))
                {
                    job.Cancel.Token.ThrowIfCancellationRequested();
                    var refused = await browser.RestoreFromTrashAsync([.. batch.Select(s => s.Id)], job.Cancel.Token).WaitAsync(BrowserCallLimit, job.Cancel.Token).ConfigureAwait(false);
                    var refusedIds = refused.ToDictionary(r => r.Id, r => r.Problem, StringComparer.Ordinal);
                    foreach (var step in batch)
                    {
                        if (refusedIds.TryGetValue(step.Id, out var problem))
                        {
                            failed.Add(step.Id);
                            failures.Add((step.Path, $"not brought back from the trash ({problem})"));
                        }
                        else
                        {
                            Done(step);
                        }
                    }
                }

                comesBack = plan.ComesBack;
                LookSoon();
                SetRestore(job, "running", "Brought back from the trash; reading the folder again…", progress: 0.1);
                var (read, trash) = await ReadForRestoreAsync(job, folder, backend).ConfigureAwait(false);
                now = read;
                plan = RestorePlanner.Plan(view, folder.RemoteFolderId, now, trash, bringBack: false, LeftAloneBy(backend));
                foreach (var item in plan.NotRestored)
                {
                    if (failed.Add(item.Id))
                    {
                        failures.Add((item.Path, item.Why));
                    }
                }

                // Brought back, a folder may hold what the look could not see in the trash: something made in it since.
                if (ShowAgainIfMore(job, view, Effects(plan, read), () => PlanRestore(view, folder, read, trash, backend), done.GetValueOrDefault(RestoreStepKind.BringBack)?.Count ?? 0, read, folder.RemoteFolderId))
                {
                    return;
                }
            }

            var made = new Dictionary<string, string>(StringComparer.Ordinal);
            string Actual(string id) => made.TryGetValue(id, out var madeId) ? madeId : id;

            // The folders above what could not be put back, as the Drive is now: a folder to go to the trash is
            // looked up here. Each such folder went through every failed item and walked up from it, also from the
            // many that are not on the Drive now (what a folder still in the trash holds is listed among them):
            // 10,000 of those and 100 folders to trash made a million walks (review of the changes since
            // 1.0.0-beta.3, performance finding 4). Nothing is read between here and the last step, so it holds.
            var aboveFailed = new HashSet<string>(StringComparer.Ordinal);
            void NoteAbove(string id)
            {
                if (now.ContainsKey(id))
                {
                    aboveFailed.UnionWith(RestorePlanner.Above(id, now));
                }
            }

            bool Fail(string id)
            {
                if (!failed.Add(id))
                {
                    return false;
                }

                NoteAbove(id);

                return true;
            }

            foreach (var id in failed)
            {
                NoteAbove(id);
            }

            var steps = plan.Steps;
            for (var i = 0; i < steps.Count; i++)
            {
                job.Cancel.Token.ThrowIfCancellationRequested();
                var step = steps[i];
                lock (_lock)
                {
                    job.Progress = 0.1 + (0.9 * i / steps.Count);
                    job.Text = $"Putting the folder back: {i:N0} of {steps.Count:N0} steps…";
                }

                OnChanged();
                if (failed.Contains(step.Id) || (step.ParentId is { } parent && failed.Contains(parent)))
                {
                    // An earlier step for it, or for the folder it goes into, could not be taken.
                    if (Fail(step.Id))
                    {
                        failures.Add((step.Path, "its destination folder could not be put back"));
                    }
                    continue;
                }

                try
                {
                    switch (step.Kind)
                    {
                        case RestoreStepKind.PutAside or RestoreStepKind.Rename:
                            await browser.RenameAsync(step.Id, step.Name!, job.Cancel.Token).WaitAsync(BrowserCallLimit, job.Cancel.Token).ConfigureAwait(false);
                            break;

                        case RestoreStepKind.MakeFolder:
                            made[step.Id] = await browser.CreateFolderAsync(Actual(step.ParentId!), step.Name!, job.Cancel.Token).WaitAsync(BrowserCallLimit, job.Cancel.Token).ConfigureAwait(false);
                            break;

                        case RestoreStepKind.Move:
                            await browser.MoveAsync(step.Id, Actual(step.ParentId!), job.Cancel.Token).WaitAsync(BrowserCallLimit, job.Cancel.Token).ConfigureAwait(false);
                            break;

                        case RestoreStepKind.Trash:
                            if (aboveFailed.Contains(step.Id))
                            {
                                // What was there then could not all be moved out of it: it stays, so as not to take that along.
                                failures.Add((step.Path, "left where it is, as it still holds something that could not be moved back"));
                                Fail(step.Id);
                                continue;
                            }

                            await browser.TrashAsync(step.Id, job.Cancel.Token).WaitAsync(BrowserCallLimit, job.Cancel.Token).ConfigureAwait(false);
                            break;

                        case RestoreStepKind.PutBackVersion:
                            var (choice, line) = await PutBackVersionAsync(browser, journal, view, step, job.OldestIfGone, leftToEnd, job.Cancel.Token).ConfigureAwait(false);
                            if (choice == VersionChoice.Oldest)
                            {
                                oldest.Add((step.Path, line!));
                            }
                            else if (choice is VersionChoice.HasOldest or VersionChoice.HasOlder)
                            {
                                // Nothing done: not counted as put back.
                                already.Add((step.Path, line!));
                                continue;
                            }

                            break;
                    }

                    Done(step);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !job.Cancel.IsCancellationRequested)
                {
                    _logger.LogInformation("A step of putting a folder back failed ({Kind}): {ExceptionType}", step.Kind, ex.GetType().Name);
                    Fail(step.Id);
                    failures.Add((step.Path, ex is ServiceException ? ex.Message : ex is TimeoutException ? "the Drive did not answer in time" : Failures.Describe(ex)));
                }
            }

            LookSoon();
            var summary = Summary(job.MomentUtc, done, comesBack, plan, failures.Count, oldest: oldest.Count, already: already.Count);
            EndRestore(job, failures.Count == 0 ? "done" : "failed", summary, Entries(), oldest.Count + already.Count);
        }
        catch (OperationCanceledException) when (job.Cancel.IsCancellationRequested)
        {
            LookSoon();
            EndRestore(job, "stopped", "Stopped. " + Summary(job.MomentUtc, done, comesBack, plan, failures.Count, stopped: true, oldest: oldest.Count, already: already.Count), Entries(), oldest.Count + already.Count);
        }
        catch (Exception ex)
        {
            LookSoon();
            _logger.LogWarning("Putting a folder back failed: {ExceptionType}", ex.GetType().Name);
            EndRestore(job, "failed", (ex is ServiceException ? ex.Message : $"Putting the folder back stopped: {Failures.Describe(ex)}.") + " " + Summary(job.MomentUtc, done, comesBack, plan, failures.Count, stopped: true, oldest: oldest.Count, already: already.Count), Entries(), oldest.Count + already.Count);
        }

        // Every item it did not do as asked, or did otherwise, for the full list: also what was left as it is.
        List<ReportEntry> Entries() =>
        [
            .. oldest.Select(o => new ReportEntry(o.Path, RestoreReport.GivenOldest, o.Why)),
            .. already.Select(a => new ReportEntry(a.Path, RestoreReport.LeftAsItIs, a.Why)),
            .. leftToEnd.Select(l => new ReportEntry(l.Path, RestoreReport.MayHaveIt, l.Why)),
            .. failures.Select(f => new ReportEntry(f.Path, RestoreReport.NotPutBack, f.Why)),
            .. plan.Lost.Select(p => new ReportEntry(p, RestoreReport.DeletedForGood, LostWhy)),
            .. plan.LeftAsTheyAre.Select(p => new ReportEntry(p, RestoreReport.LeftAsItIs, "the Drive history did not know it at that moment, or it came from elsewhere on the Drive since")),
            .. plan.Held.Select(p => new ReportEntry(p, RestoreReport.LeftAsItIs, "held by DA Drive's checks")),
        ];

        void Done(RestoreStep step)
        {
            if (!done.TryGetValue(step.Kind, out var ids))
            {
                done[step.Kind] = ids = new HashSet<string>(StringComparer.Ordinal);
            }

            ids.Add(step.Id);
        }
    }

    /// <summary>Said of a file whose version from then is not in a list of its versions that is not known to be whole.</summary>
    private const string VersionListNotWhole = "the Drive's list of its versions was not whole (cut short, or with entries DA Drive could not read) and does not hold the version it had then, so whether that version is still kept cannot be told";

    /// <summary>
    /// A file's version from then, made its newest again: downloaded (and checked) and put up as a new version. If the
    /// Drive no longer keeps it, nor a copy of it put back before, and the user said so (<paramref name="oldestIfGone"/>),
    /// the oldest version it does keep instead: the nearest to then there is (see <see cref="RestorePlanner.ChooseVersion"/>).
    /// Which is oldest goes by the times the Drive gives (its word, unsigned); its content is checked as any version's is.
    /// A file saved since the Drive was read for the plan is left as it is.
    /// </summary>
    /// <param name="view">The Drive history, as read for the plan: which versions hold what others held.</param>
    /// <param name="leftToEnd">Told of the file if its upload was let go of while the Drive was making its version (see <see cref="UploadWatchedAsync"/>): not counted as put back, and it may be.</param>
    /// <returns>What was done, and for the oldest kept, what is said of it.</returns>
    private async Task<(VersionChoice Choice, string? Line)> PutBackVersionAsync(IDriveBrowser browser, ChangeJournal journal, JournalView view, RestoreStep step, bool oldestIfGone, List<(string Path, string Why)> leftToEnd, CancellationToken cancellationToken)
    {
        var versions = await browser.ListVersionsAsync(step.Id, cancellationToken).WaitAsync(BrowserCallLimit, cancellationToken).ConfigureAwait(false);
        var chosen = RestorePlanner.ChooseVersion(view, step.Id, step.RevisionId!, step.RevisionNow, versions, oldestIfGone, versions?.Complete ?? true);

        // A copy put back before holds what an older version held: its own date is when it was put back.
        var made = chosen.MadeUtc is not { } utc ? "of a time the Drive did not give" : chosen.Copy ? $"a copy of an older version, put back on {Shown(utc)}" : $"of {Shown(utc)}";
        switch (chosen.Choice)
        {
            case VersionChoice.Changed:
                throw new ServiceException(IDriveBrowser.ChangedSince);
            case VersionChoice.CurrentNotListed:
                throw new ServiceException("the Drive's list of its versions does not hold the version it has now, so which of them are old ones, and whether it was saved since it was looked at, cannot be told; left as it is");
            case VersionChoice.ListNotWhole:
                throw new ServiceException(VersionListNotWhole + "; left as it is");
            case VersionChoice.Gone:
                throw new ServiceException("the version it had then is no longer kept by the Drive");
            case VersionChoice.NoneOlder:
                throw new ServiceException("the version it had then is no longer kept by the Drive, nor any older than the one it has now");
            case VersionChoice.NoTimes:
                throw new ServiceException("the version it had then is no longer kept by the Drive, and the Drive gives no time for some of those it keeps, so which is oldest cannot be told; left as it is");
            case VersionChoice.HasOldest:
                return (chosen.Choice, $"the version from then is no longer kept by the Drive, and the file already has the oldest it keeps ({made}); left as it is");
            case VersionChoice.HasOlder:
                return (chosen.Choice, "the version from then is no longer kept by the Drive, and the file already has one older than any it keeps (put back before); left as it is");
        }

        var revision = chosen.RevisionId!;
        Directory.CreateDirectory(_paths.RestoreDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var fetched = Path.Combine(_paths.RestoreDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            await WatchedAsync(new Progress<double>(), cancellationToken, (watched, limited) => browser.DownloadVersionAsync(step.Id, revision, fetched, watched, limited), restoring: true).ConfigureAwait(false);
            // Noted in the history: the version this upload made holds what the one put back held (the one from then, or
            // the oldest kept, where that was put back instead: a later look offers the one from then again, finds it
            // gone again, and leaves the file as it is; review of beta.2, P1). Noted when the upload has the Drive's
            // answer, whether or not this is still waiting for it by then (see UploadWatchedAsync).
            await UploadWatchedAsync(
                browser,
                step,
                fetched,
                id => NoteVersionPutBack(journal, view, step, versions, id, revision),
                () => leftToEnd.Add((step.Path, "its version was being made on the Drive when this stopped waiting for it; the file may have it after all")),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                File.Delete(fetched);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Cleared at the next start with the rest of the folder.
            }
        }

        return chosen.Choice == VersionChoice.Oldest
            ? (chosen.Choice, $"the version from then is no longer kept by the Drive; given the oldest it keeps ({made})")
            : (chosen.Choice, null);
    }

    /// <summary>
    /// Notes in the Drive history that the version a put-back's upload made holds what the version put back held. The
    /// version is the one the upload's own answer names: not whichever is newest when asked afterwards, which a save
    /// from elsewhere in between makes another (public beta review of 7 December, second check). Not said, it is not
    /// noted, and nor is one that cannot be the version just made (<see cref="RestorePlanner.MayBeNoted"/>): a later look
    /// then offers the file again.
    /// </summary>
    /// <remarks>
    /// Called when the upload has its answer, which may be after the run let go of it (Stop, or the stall limit), on any
    /// thread: the note is true whatever the run said of the file, and without it the next run puts another copy up, or
    /// moves the file one version on (review of beta.3). The history it was to go into may be closed by then, or another
    /// (turned off, wiped, signed out): then it is not noted.
    /// </remarks>
    private void NoteVersionPutBack(ChangeJournal journal, JournalView view, RestoreStep step, IReadOnlyList<DriveVersion>? versions, string? made, string from)
    {
        if (made is null)
        {
            _logger.LogInformation("The version put back could not be noted in the Drive history: the Drive did not say which it is");

            return;
        }

        if (!RestorePlanner.MayBeNoted(view, step.Id, made, from, step.RevisionNow, versions))
        {
            _logger.LogWarning("The version put back was not noted in the Drive history: the Drive named one that was there before as the one made");

            return;
        }

        if (!ReferenceEquals(_journal, journal))
        {
            _logger.LogInformation("The version put back was not noted in the Drive history: the history was turned off or started afresh meanwhile");

            return;
        }

        // A history closed just now takes it and drops it.
        journal.RecordSameVersion(step.Id, made, from);
    }

    /// <summary>
    /// A version put up as the file's newest, over the version it had when the Drive was read for the plan (one saved
    /// since is not put over): given up, as its download is, when nothing has gone up for <see cref="UploadStallLimit"/>.
    /// It is let go of then, not waited for (Stop too is not kept waiting by an upload that does not take notice of it).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The limit runs from the upload's first progress, not from when it is asked for: until then it may be waiting its
    /// turn. Every upload of the service goes through the one upload queue of Proton's library, sync's own too
    /// (Proton.Drive.Sdk, <c>TransferQueue</c>: a file is let in only while there is room for a block of it, and one
    /// file at a time queues its blocks, so a file behind a large one sends nothing until nearly all of that one has
    /// gone up). Counted from the start, the limit gave every put-back upload up that waited behind a large file of
    /// sync's for longer than it, as having "made no progress", and again at each new try (review of beta.3).
    /// </para>
    /// <para>
    /// While it waits for its turn, it is given up only if nothing at all went up for the limit: neither any of this
    /// file, nor any of another upload of the service (<see cref="UploadMoved"/>), whose moving shows that the queue
    /// ahead of it is moving. That is a sign of progress, not a longer limit; Proton's queue is first come, first
    /// served, so the turn comes. Stop ends the wait at once, in either part.
    /// </para>
    /// <para>
    /// An upload let go of is told to stop, unless all of its content has gone up (or, for a small file, which Proton's
    /// library may send whole in one request, is ready to): what is left then is the one request that makes it the
    /// file's version, and that is left to end by itself, within <see cref="CommitLetGoLimit"/>. Stopped there, the
    /// request has often reached the Drive already, and its answer is thrown away: the file then has the version, and
    /// nothing knows it is a copy (review of beta.3). <paramref name="answered"/> is told the Drive's answer whenever
    /// it comes, also after this has stopped waiting. Stop is not kept waiting by any of it.
    /// </para>
    /// </remarks>
    /// <param name="answered">Called once if the upload ends with the Drive's answer: with the version it made, or null if the Drive did not say.</param>
    /// <param name="leftToEnd">Called if the upload is let go of with only that last request left, before this returns.</param>
    private async Task UploadWatchedAsync(IDriveBrowser browser, RestoreStep step, string fetched, Action<string?> answered, Action leftToEnd, CancellationToken cancellationToken)
    {
        using var stalled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var limit = UploadStallLimit;
        var watch = new UploadWatch(stalled, limit, UploadMoved);

        // What ends the upload itself: its own, as it may go on after this has let go of it.
        var sending = new CancellationTokenSource();
        Task<string?>? uploading = null;
        try
        {
            uploading = browser.UploadNewVersionAsync(step.Id, fetched, watch, sending.Token, over: step.RevisionNow);
            var noted = NotedAsync(uploading, answered);
            _ = noted.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

            // Its turn first: one limit after another, for as long as something went up in each.
            var moved = Interlocked.Read(ref _uploadsMoved);
            while (!noted.IsCompleted && !watch.Started.IsCompleted)
            {
                using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var lapsed = Task.Delay(limit, window.Token);
                var first = await Task.WhenAny(noted, watch.Started, lapsed).ConfigureAwait(false);
                await window.CancelAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (first != lapsed)
                {
                    break;
                }

                var now = Interlocked.Read(ref _uploadsMoved);
                if (now == moved)
                {
                    await stalled.CancelAsync().ConfigureAwait(false);
                    break;
                }

                moved = now;
            }

            await noted.WaitAsync(stalled.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stalled.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The limit, and nothing else: only then is this what happened.
            throw new ServiceException("putting the version up to the Drive made no progress for some minutes, so it was given up. Try again");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Not Stop, and not the limit: broken off by whatever sent it (a request of Proton's library that ran out of
            // time, say). It said "made no progress for some minutes" for this too, whatever had happened.
            throw new ServiceException("putting the version up to the Drive was broken off before the Drive answered. Try again");
        }
        finally
        {
            if (uploading is null || uploading.IsCompleted)
            {
                sending.Dispose();
            }
            else
            {
                // Let go of. With content still to go up, it is told to stop; with all of it up, its last request is
                // given a limit of its own.
                if (watch.AllUp)
                {
                    sending.CancelAfter(CommitLetGoLimit);
                    leftToEnd();
                }
                else
                {
                    await sending.CancelAsync().ConfigureAwait(false);
                }

                _ = uploading.ContinueWith(static (_, state) => ((CancellationTokenSource)state!).Dispose(), sending, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }
        }
    }

    /// <summary>
    /// How long the last request of an upload that was let go of (see <see cref="UploadWatchedAsync"/>) may still take
    /// before it is told to stop after all.
    /// </summary>
    internal TimeSpan CommitLetGoLimit { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>An upload, with its answer told to <paramref name="answered"/> when it ends with one, whoever still waits for it.</summary>
    private static async Task NotedAsync(Task<string?> uploading, Action<string?> answered)
    {
        var made = await uploading.ConfigureAwait(false);
        answered(made);
    }

    /// <summary>How many signs there have been that an upload of the service to the Drive moved (see <see cref="UploadMoved"/>).</summary>
    private long _uploadsMoved;

    /// <summary>The same, for tests to wait on.</summary>
    internal long UploadsMoved => Interlocked.Read(ref _uploadsMoved);

    /// <summary>
    /// An upload to the Drive moved: more of a file went up, or a file was done. Told by sync (each folder's engine says
    /// how far each of its uploads is), by the Drive page's transfers and by a put-back's own uploads. An upload waiting
    /// its turn behind them takes it as the sign that its turn is coming (see <see cref="UploadWatchedAsync"/>).
    /// </summary>
    internal void UploadMoved() => Interlocked.Increment(ref _uploadsMoved);

    /// <summary>
    /// A put-back upload's progress: says when the first of it has gone up (its turn has come), puts the stall limit off
    /// each time more has, and counts as an upload moving.
    /// </summary>
    private sealed class UploadWatch(CancellationTokenSource limit, TimeSpan stallLimit, Action moved) : IProgress<double>
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when some of the file has gone up.</summary>
        public Task Started => _started.Task;

        /// <summary>All of the file's content has gone up: what is left is the request that makes it the file's version.</summary>
        public bool AllUp => Volatile.Read(ref _allUp);

        private bool _allUp;

        public void Report(double value)
        {
            // Nothing gone up yet says nothing of its turn.
            if (value <= 0)
            {
                return;
            }

            try
            {
                limit.CancelAfter(stallLimit);
            }
            catch (ObjectDisposedException)
            {
                // Over already.
            }

            if (value >= 1)
            {
                Volatile.Write(ref _allUp, true);
            }

            moved();
            _started.TrySetResult();
        }
    }

    /// <summary>
    /// The folder as it would be with what comes back from the trash back where it was (and what was in it with it),
    /// for showing what the rest of putting it back would do.
    /// </summary>
    private static Dictionary<string, DriveNow> AssumingBack(JournalView view, string rootId, Dictionary<string, DriveNow> now, RestorePlan plan)
    {
        var back = plan.Steps.Where(s => s.Kind == RestoreStepKind.BringBack).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var assumed = new Dictionary<string, DriveNow>(now, StringComparer.Ordinal);
        foreach (var (_, node) in view.TreeOf(rootId).OrderBy(p => p.Key.Count(c => c == '/')))
        {
            if (!now.ContainsKey(node.Id) && node.ParentId is { } parent && (back.Contains(node.Id) || (assumed.ContainsKey(parent) && !now.ContainsKey(parent))))
            {
                assumed[node.Id] = new DriveNow(node.Id, parent, node.Name, node.IsFolder, node.RevisionId);
            }
        }

        return assumed;
    }

    /// <summary>What putting the folder back would do, in words, with examples.</summary>
    /// <param name="rest">With items to bring back from the trash first: what the rest would be, once they are.</param>
    /// <param name="now">What is in the folder on the Drive now.</param>
    /// <param name="limits">How long, and how many, old versions the Drive keeps for the account; null if not known.</param>
    /// <returns>
    /// With how many files' version from then the Drive likely no longer keeps, how many other files are given a version
    /// back (whether theirs is kept is found out for sure as it is put back), and whether there is nothing to put back.
    /// </returns>
    private static (string Text, List<string> Details, int VersionsGone, int VersionsUnforeseen, bool Nothing) DescribePlan(
        DateTime moment, RestorePlan plan, RestorePlan? rest, JournalView view, Dictionary<string, DriveNow> now, string rootId, VersionLimits? limits, DateTime nowUtc)
    {
        var parts = new List<string>();
        var details = new List<string>();
        var warnings = new List<string>();
        if (plan.BringsBackFirst)
        {
            var count = plan.Count(RestoreStepKind.BringBack);
            parts.Add($"{Items(count)} brought back from the Drive's trash{(plan.ComesBack > 0 ? $" (with {Items(plan.ComesBack)} in them)" : string.Empty)}");
            details.AddRange(plan.Steps.Take(10).Select(s => $"Brought back from the trash: {s.Path}"));
        }

        var shown = rest ?? plan;

        // Versions from then that the Drive likely no longer keeps, by its limits and the versions seen since: not
        // counted as given back the version they had then.
        var versionSteps = shown.Steps.Where(s => s.Kind == RestoreStepKind.PutBackVersion).ToList();
        var gone = versionSteps.Where(s => RestorePlanner.LikelyGone(view, s.Id, s.RevisionId!, limits, nowUtc)).ToList();
        var goneIds = gone.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);

        // The rest: not foreseen gone, which is not kept for sure. The history may have seen fewer versions of a file
        // than were made, so any of them may turn out gone as it is put back (see RestorePlanner.LikelyGone).
        var unforeseen = versionSteps.Count - gone.Count;
        // Of those, the files that are left as they are whatever is chosen, as far as the history can tell: what they
        // have now was put back before, from a version that is gone too (it said "given the oldest, if you choose that"
        // of them; review of beta.3).
        var hasOlder = gone.Where(s => RestorePlanner.LikelyHasOlder(view, s.Id, s.RevisionNow, limits, nowUtc)).ToList();
        var hasOlderIds = hasOlder.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var toOldest = gone.Count - hasOlder.Count;
        Add(versionSteps.Count - gone.Count, "file", "files", "given back the version they had then", "Version from then:");
        if (toOldest > 0)
        {
            parts.Add($"{toOldest:N0} {(toOldest == 1 ? "file" : "files")} whose version from then is likely gone given the oldest version Proton still keeps, if you choose that");
        }

        if (hasOlder.Count > 0)
        {
            parts.Add($"{hasOlder.Count:N0} {(hasOlder.Count == 1 ? "file" : "files")} whose version from then is likely gone left as {(hasOlder.Count == 1 ? "it is: it already has" : "they are: they already have")} an older version than any Proton still keeps, put back before");
        }
        Add(shown.Count(RestoreStepKind.Move, RestoreStepKind.Rename), "item", "items", "moved or renamed back", "Moved or renamed back:");
        Add(shown.Count(RestoreStepKind.MakeFolder), "folder deleted for good", "folders deleted for good", "made again (without what was in them, unless that is still on the Drive)", "Made again:");
        Add(shown.Count(RestoreStepKind.Trash), "item made since", "items made since", "moved to the Drive's trash (with what is in them)", "To the trash:");
        if (shown.Count(RestoreStepKind.PutAside) is var aside and > 0)
        {
            parts.Add($"{Items(aside)} in the way renamed, with \"(put aside)\" in the name");
        }

        plan = shown;

        // Most of what is in the folder now to the trash: said first, plainly, as a moment chosen too early does it.
        var trashed = plan.Steps.Where(s => s.Kind == RestoreStepKind.Trash).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var going = trashed.Count == 0 ? 0 : now.Keys.Count(id => trashed.Contains(id) || RestorePlanner.Above(id, now).Any(trashed.Contains));
        if (going >= MostOfTheFolderAtLeast && going * 2 > now.Count)
        {
            var then = view.TreeOf(rootId).Count;
            warnings.Add($"Look carefully: this moves {going:N0} of the {now.Count:N0} items in the folder now to the Drive's trash. On {Shown(moment)} the folder held {(then == 0 ? "nothing" : Items(then))}, as far as the Drive history knows. If that is not the moment you meant, choose a later one.");
        }

        // What is done for a file whose version turns out gone only as it is put back: the user's choice too, at every
        // look that gives a file a version back.
        const string foundGone = "A file whose version from then turns out to be gone is left as it is, or given the oldest version Proton still keeps if you choose that.";
        string? foundOut = null;
        if (gone.Count > 0)
        {
            var choice = toOldest == 0
                ? $" {(gone.Count == 1 ? "It already has" : "They already have")} an older version, put back before, and {(gone.Count == 1 ? "is left as it is" : "are left as they are")}."
                : $" You can have {(toOldest == 1 && gone.Count == 1 ? "it" : "them")} given the oldest version Proton still keeps instead, or left as {(toOldest == 1 && gone.Count == 1 ? "it is" : "they are")}."
                    + (hasOlder.Count > 0 ? $" {hasOlder.Count:N0} of them already {(hasOlder.Count == 1 ? "has" : "have")} an older version, put back before, and {(hasOlder.Count == 1 ? "is left as it is" : "are left as they are")} either way." : string.Empty);
            warnings.Add($"For {gone.Count:N0} {(gone.Count == 1 ? "file" : "files")}, the version from then is likely no longer kept by Proton ({DescribeLimits(limits!)}).{choice}{(unforeseen > 0 ? $" {(toOldest == 0 ? "A" : "Any other")} file whose version from then turns out to be gone as it is put back is left as it is, or given the oldest version Proton still keeps if you choose that." : string.Empty)}");
            details.AddRange(gone.Where(s => !hasOlderIds.Contains(s.Id)).Take(10).Select(s => $"Version from then likely gone: {s.Path}"));
            details.AddRange(hasOlder.Take(10).Select(s => $"Version from then likely gone, left with the older one it has: {s.Path}"));
        }
        else if (limits is null && unforeseen > 0)
        {
            warnings.Add("Proton did not say how long it keeps old versions for your account, so whether each version from then is still kept is found out only as it is put back. " + foundGone);
        }
        else if (unforeseen > 0)
        {
            // Not a warning: nothing is foreseen gone. Said after what is done.
            foundOut = "Whether Proton still keeps each version from then is known for sure only as it is put back (the Drive history may have seen fewer of a file's versions than were made). " + foundGone;
        }

        var text = parts.Count == 0
            ? $"The folder on the Drive is as it was on {Shown(moment)}, as far as the Drive history knows: there is nothing to put back."
            : $"Putting the folder back as it was on {Shown(moment)}: {string.Join("; ", parts)}. Your folder here then follows, as it follows any change on the Drive.";

        var notes = new List<string>();
        if (plan.Lost.Count > 0)
        {
            notes.Add($"{Items(plan.Lost.Count)} deleted from the Drive for good cannot be put back.");
            details.AddRange(plan.Lost.Take(10).Select(p => $"Deleted for good: {p}"));
        }

        if (!plan.Complete)
        {
            notes.Add($"The Drive history did not know everything in this folder at that moment (it was turned on later, or changes may have been missed just before), so it cannot tell what was made since from what was there all along: what it does not know of is left as it is{(plan.LeftAsTheyAre.Count > 0 ? $" ({Items(plan.LeftAsTheyAre.Count)})" : string.Empty)}.");
        }
        else if (plan.LeftAsTheyAre.Count > 0)
        {
            notes.Add($"{Items(plan.LeftAsTheyAre.Count)} the Drive history never saw, or that came from elsewhere on the Drive, are left as they are.");
        }

        details.AddRange(plan.LeftAsTheyAre.Take(10).Select(p => $"Left as it is: {p}"));

        if (plan.Held.Count > 0)
        {
            notes.Add($"{Items(plan.Held.Count)} held by DA Drive's checks are left as they are.");
        }

        if (view.GapsAfter.Count > 0)
        {
            notes.Add("Changes may have been missed since then (DA Drive could not follow every change at times), so the history may not know of everything that changed.");
        }

        if (foundOut is not null)
        {
            notes.Add(foundOut);
        }

        if (parts.Count > 0)
        {
            // Not quite, where Proton keeps only so many versions of a file: the one put back is one more, and pushes the
            // oldest out (review of beta.2).
            notes.Add(versionSteps.Count == 0 || (limits is not null && limits.MaxVersions is null)
                ? "Nothing is deleted for good: the versions since stay in each file's history, and what goes to the trash can be brought back from it."
                : "What goes to the trash can be brought back from it, and the versions since stay in each file's history; but "
                    + (limits?.MaxVersions is { } most
                        ? $"Proton keeps at most {most:N0} old {(most == 1 ? "version" : "versions")} of a file, so for a file that has that many, the version put back pushes its oldest out for good."
                        : "where Proton keeps only so many old versions of a file, the version put back pushes its oldest out for good."));
        }

        text = string.Join(" ", [.. warnings, text]);

        return (notes.Count > 0 ? text + " " + string.Join(" ", notes) : text, details, gone.Count, unforeseen, parts.Count == 0);

        void Add(int count, string one, string many, string what, string label)
        {
            if (count > 0)
            {
                parts.Add($"{count:N0} {(count == 1 ? one : many)} {what}");
                details.AddRange(shown.Steps.Where(s => label switch
                {
                    "Version from then:" => s.Kind == RestoreStepKind.PutBackVersion && !goneIds.Contains(s.Id),
                    "Moved or renamed back:" => s.Kind is RestoreStepKind.Move or RestoreStepKind.Rename,
                    "Made again:" => s.Kind == RestoreStepKind.MakeFolder,
                    _ => s.Kind == RestoreStepKind.Trash,
                }).Select(s => s.Path).Distinct(StringComparer.Ordinal).Take(10).Select(p => $"{label} {p}"));
            }
        }
    }

    /// <summary>What is said of a file deleted from the Drive for good, which putting back cannot give back.</summary>
    private const string LostWhy = "deleted from the Drive for good, so it cannot be put back";

    /// <summary>The fewest items moving to the trash that are said to be most of a folder: one or two of three is not worth the alarm.</summary>
    private const int MostOfTheFolderAtLeast = 3;

    /// <summary>The account's version limits, in words.</summary>
    internal static string DescribeLimits(VersionLimits limits)
    {
        var said = new List<string>();
        if (limits.Days is { } days)
        {
            said.Add(days == 0 ? "it keeps no old versions" : $"it keeps old versions for {days:N0} {(days == 1 ? "day" : "days")}");
        }

        if (limits.MaxVersions is { } most)
        {
            said.Add($"at most {most:N0} old {(most == 1 ? "version" : "versions")} of a file");
        }

        return said.Count > 0 ? $"for your account, {string.Join(", ", said)}" : "for your account";
    }

    /// <param name="oldest">Files given the oldest version the Drive keeps, as the one from then is gone (counted in <paramref name="done"/>).</param>
    /// <param name="already">Files left as they are, as they already had the oldest version the Drive keeps, or an older one (not in <paramref name="done"/>).</param>
    private static string Summary(DateTime moment, Dictionary<RestoreStepKind, HashSet<string>> done, int comesBack, RestorePlan plan, int failures, bool stopped = false, int oldest = 0, int already = 0)
    {
        int Count(params RestoreStepKind[] kinds) => kinds.SelectMany(k => done.GetValueOrDefault(k) ?? []).Distinct(StringComparer.Ordinal).Count();

        var parts = new List<string>();
        if (Count(RestoreStepKind.BringBack) is var back and > 0)
        {
            parts.Add($"{Items(back)} brought back from the trash{(comesBack > 0 ? $" (with what was in them)" : string.Empty)}");
        }

        if (Count(RestoreStepKind.PutBackVersion) - oldest is var versions and > 0)
        {
            parts.Add($"{versions:N0} {(versions == 1 ? "file" : "files")} given back the version from then");
        }

        if (oldest > 0)
        {
            parts.Add($"{oldest:N0} {(oldest == 1 ? "file" : "files")} given the oldest version Proton still keeps, as the one from then is gone");
        }

        if (already > 0)
        {
            parts.Add($"{already:N0} {(already == 1 ? "file" : "files")} whose version from then is gone left as {(already == 1 ? "it is, as it already has" : "they are, as they already have")} the oldest version Proton still keeps, or an older one");
        }

        if (Count(RestoreStepKind.Move, RestoreStepKind.Rename) is var moved and > 0)
        {
            parts.Add($"{Items(moved)} moved or renamed back");
        }

        if (Count(RestoreStepKind.MakeFolder) is var made and > 0)
        {
            parts.Add($"{made:N0} {(made == 1 ? "folder" : "folders")} made again");
        }

        if (Count(RestoreStepKind.Trash) is var trashed and > 0)
        {
            parts.Add($"{Items(trashed)} made since moved to the Drive's trash");
        }

        var what = parts.Count > 0 ? string.Join("; ", parts) : "nothing changed";
        var head = stopped ? $"Done so far: {what}." : $"Put back as it was on {Shown(moment)}: {what}.";
        if (failures > 0)
        {
            head += $" {Items(failures)} could not be put back (listed below).";
        }

        if (!stopped && plan.LeftAsTheyAre.Count > 0)
        {
            head += $" {Items(plan.LeftAsTheyAre.Count)} the history did not know of were left as they are.";
        }

        return head + " Your folder here follows as it syncs.";
    }

    private static string Items(int count) => $"{count:N0} {(count == 1 ? "item" : "items")}";

    private static string Shown(DateTime utc) => utc.ToLocalTime().ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture);

    /// <summary>
    /// The Drive history was just turned on (or started afresh): it reads every sync folder on the Drive once, so that
    /// it knows each whole from now on, as it does a folder first synced while it is on.
    /// </summary>
    private async Task RecordHistoryStartingPointAsync()
    {
        try
        {
            if (_backend is not { } backend || _journal is not { } journal)
            {
                return;
            }

            await backend.WaitUntilReadyAsync(_stopping.Token).ConfigureAwait(false);
            foreach (var folder in _folders.Folders.ToList())
            {
                if (_journal != journal)
                {
                    return;
                }

                try
                {
                    await ReadSyncFolderAsync(folder, backend, journal, null, _stopping.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Known whole from its next full reading by sync instead.
                    _logger.LogInformation("The Drive history could not read sync folder {FolderId} through: {ExceptionType}", folder.Id, ex.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }
}
