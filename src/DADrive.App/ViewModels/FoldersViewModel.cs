// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App.ViewModels;

public sealed partial class FolderItemViewModel(FolderInfo info, FoldersViewModel owner) : ViewModelBase
{
    public FolderInfo Info { get; } = info;

    public string LocalPath => Info.LocalPath;

    public string LocalName => System.IO.Path.GetFileName(Info.LocalPath);

    public string RemoteName => Info.RemoteFolderName;

    public string? Problem => Info.Problem;

    public bool HasProblem => Info.Problem is not null;

    /// <summary>The removals the user said no to that are still wanted, as a sentence; null if none.</summary>
    public string? Declined => Info.Declined switch
    {
        0 => null,
        1 => "You chose to keep 1 item that is gone from the other side. It is left as it is, and not synced, until you put it back or ask again.",
        var count => $"You chose to keep {count} items that are gone from the other side. They are left as they are, and not synced, until you put them back or ask again.",
    };

    public bool HasDeclined => Info.Declined > 0;

    /// <summary>What in the folder is not synced (folders that cannot be read, names that are not valid text); null if nothing.</summary>
    public string? NotSynced => Info.NotSynced;

    public bool HasNotSynced => Info.NotSynced is not null;

    /// <summary>The Drive folder is an encrypted one: Proton holds its names and content encrypted with a key it does not have.</summary>
    public bool IsEncrypted => Info.Encrypted;

    /// <summary>What there is to say of the folder's encryption (items DA Drive did not make, a header put back, an encrypted folder inside a plain one); null if nothing.</summary>
    public string? EncryptionNote => Info.EncryptionNote;

    private string? _confirmedRemoteId;

    public bool CanForgetFound => Info.FoundEncryptedId is not null;
    [ObservableProperty]
    public partial string? ForgetQuestion { get; set; }
    [RelayCommand]
    private async Task AskForgetFoundAsync()
    {
        if (Info.FoundEncryptedId is { } id && await owner.FoundPathAsync(id) is { } path)
        {
            _confirmedRemoteId = id;
            ForgetQuestion = $"Forget that {path} is encrypted? This computer will sync its contents as ordinary files. Files you add there will go to Proton without DA Drive’s extra encryption.";
        }
    }
    [RelayCommand]
    private void CancelForgetFound()
    {
        ForgetQuestion = null;
        _confirmedRemoteId = null;
    }
    [RelayCommand]
    private async Task ForgetFoundAsync()
    {
        if (ForgetQuestion is not null && _confirmedRemoteId is { } id)
            await owner.ForgetFoundAsync(Info.Id, id);
        ForgetQuestion = null;
    }

    /// <summary>The question asked and the folder it is about, to carry over to this folder's card when it is made anew.</summary>
    internal (string Question, string Id)? PendingForget => ForgetQuestion is { } question && _confirmedRemoteId is { } id ? (question, id) : null;

    /// <summary>Asks again on a new card what the old one asked, while it is about the same folder.</summary>
    internal void KeepForget((string Question, string Id)? pending)
    {
        if (pending is { } asked && Info.FoundEncryptedId == asked.Id)
        {
            _confirmedRemoteId = asked.Id;
            ForgetQuestion = asked.Question;
        }
    }

    public bool HasEncryptionNote => Info.EncryptionNote is not null;

    /// <summary>What is said beside the Drive folder's name: that it is encrypted.</summary>
    public string EncryptedLabel => "Encrypted";

    /// <summary>
    /// The encrypted folder's four check letters, once this computer has its key, with what they are for: on their own
    /// ("check 50PE") they told nobody anything.
    /// </summary>
    public string? CheckLettersText => Info is { Encrypted: true, EncryptionCheck: { Length: > 0 } check }
        ? $"Check letters: {check}. Every computer that syncs this folder shows the same four."
        : null;

    public bool HasCheckLetters => CheckLettersText is not null;

    /// <summary>Said when the pointer rests on the check letters: what to make of letters that differ.</summary>
    public string CheckLettersHelp =>
        "The check letters come from this encrypted folder's key. Compare them with this folder's card on your other computers: the same letters mean every computer opened the same folder with the same key. "
        + "If a computer shows other letters for it, that computer has a different key for the folder: stop syncing the folder there, and see \"Encrypted folders\" in the manual. The letters say nothing of the key or of your code.";

    /// <summary>The first of the items in the encrypted folder that DA Drive did not make: what "Show" opens the Drive page at.</summary>
    public NotEncryptedItemInfo? NotEncrypted => Info.NotEncrypted is { Count: > 0 } items ? items[0] : null;

    public bool HasNotEncrypted => NotEncrypted is not null;

    public string ShowNotEncryptedLabel => Info.NotEncrypted is { Count: > 1 } ? "Show them on the Drive page" : "Show it on the Drive page";

    public string RemoveQuestion => Info.OnDemand is not null
        ? KeepFetched
            ? "Stop syncing this folder? It is unmounted, and nothing on your Drive changes."
            : "Stop syncing and delete what was downloaded of this folder? It is unmounted, and nothing on your Drive changes. Files changed or made here that have not reached your Drive yet are not deleted: they are kept where the folder was shown, as ordinary files."
        : Info.Encrypted
        ? "Stop syncing this folder? Its files stay where they are: plain on this computer, encrypted on your Drive. This computer forgets the folder's key: after that it is your DA Drive code, with the folder's header file on your Drive, that opens the folder again, here or anywhere. Save the recovery sheet first if you have not (Account, DA Drive code): it holds both. To sync it here again later, add it into an empty folder: its files come down from your Drive again."
        : "Stop syncing this folder? Its files stay where they are, on this computer and on your Drive.";

    public string PauseLabel => Info.Paused ? "Resume" : "Pause";

    /// <summary>
    /// The check for damage, said as it stands: "Checking every file for damage: 1,234 read so far", or when the last
    /// whole check ended, or that none has yet.
    /// </summary>
    public string DamageCheckText
    {
        get
        {
            var last = Info.DamageCheckedUtc is { } time
                ? $"Last checked for damage: {time.ToLocalTime():d MMM yyyy, HH:mm}."
                : "No full damage check has finished yet.";
            if (Info.Paused)
            {
                return $"{last} Checks resume with sync.";
            }

            var checkedCount = Info.DamageCheckRead;
            return $"{last} Checked {checkedCount:N0} of {Math.Max(checkedCount, Info.DamageCheckTotal):N0} files in the {(Info.CheckingForDamage ? "current" : "last")} pass.";
        }
    }

    /// <summary>Whether "Check for damage now" can be pressed: the folder syncs, and no check is under way.</summary>
    public bool CanCheckForDamage => !Info.Paused && !Info.CheckingForDamage && Info.Status is FolderStatus.UpToDate or FolderStatus.Syncing or FolderStatus.Incomplete;

    /// <summary>Whether "Compare with the Drive" can be pressed: the folder syncs, and no comparison is under way.</summary>
    public bool CanCompareWithDrive => !Info.Paused && !Info.ComparingWithDrive && Info.Status is FolderStatus.UpToDate or FolderStatus.Syncing or FolderStatus.Incomplete;

    public string StatusText => Info.Status switch
    {
        FolderStatus.UpToDate => "Up to date",
        FolderStatus.Syncing when Info.ComparingWithDrive => "Comparing with the Drive…",
        FolderStatus.Syncing when Info.Checking => "Checking for changes…",
        FolderStatus.Syncing => "Syncing…",
        FolderStatus.Starting => "Starting…",
        FolderStatus.Paused when Info.PausedSinceUtc is { } since && (DateTime.UtcNow - since).TotalDays >= 1 => $"Paused for {(int)(DateTime.UtcNow - since).TotalDays} day{((int)(DateTime.UtcNow - since).TotalDays == 1 ? string.Empty : "s")}",
        FolderStatus.Paused => "Paused",
        FolderStatus.Missing => "Missing",
        FolderStatus.Incomplete => "Not all synced",
        FolderStatus.Failed => "Problem",
        _ => "Stopped",
    };

    /// <summary>How many items the folder still has to sync, while it syncs; set on the card as it changes (see <see cref="SetProgress"/>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProgress), nameof(ProgressText), nameof(ProgressPercent), nameof(ShowsProgressBar))]
    public partial int? ItemsLeft { get; set; }

    /// <summary>The most it has had left since it last had nothing left: what the bar is a part of.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressPercent), nameof(ShowsProgressBar))]
    public partial int? ItemsToSync { get; set; }

    public bool HasProgress => Info.Status == FolderStatus.Syncing && ItemsLeft is > 0;

    public string ProgressText => ItemsLeft is { } left ? SyncProgress.Left(left, capital: true) + " to sync" : string.Empty;

    public double ProgressPercent => SyncProgress.Percent(ItemsLeft, ItemsToSync);

    /// <summary>A bar only where there is a whole to be part of: not while more is left than is counted.</summary>
    public bool ShowsProgressBar => HasProgress && SyncProgress.IsCounted(ItemsLeft, ItemsToSync);

    /// <summary>
    /// What the folder has left changes every few seconds while it syncs: it is set on the card that is there, so that
    /// the card and its buttons are not replaced under the pointer each time.
    /// </summary>
    internal void SetProgress(int? left, int? toSync)
    {
        ItemsLeft = left;
        ItemsToSync = toSync;
    }

    /// <summary>How the folder stands, for the colour of its status (see <see cref="Tone"/>).</summary>
    public string StatusTone => StatusTones.Of(Info.Status);

    public string StatusIcon => Info.Status switch
    {
        FolderStatus.UpToDate => "CheckIcon",
        FolderStatus.Syncing or FolderStatus.Starting => "SyncIcon",
        FolderStatus.Paused => "PauseIcon",
        _ => "WarningIcon",
    };

    [ObservableProperty]
    public partial bool IsConfirmingRemove { get; set; }

    /// <summary>
    /// Files of the folder wait for the program writing them to close them, long enough to be named (in
    /// <see cref="NotSynced"/>): "Upload now" is offered, which sends them as they are, after a question.
    /// </summary>
    public bool CanUploadWhileOpen => Info.WaitingForWriters > 0;

    [ObservableProperty]
    public partial bool IsConfirmingUploadNow { get; set; }

    public string UploadNowQuestion => Info.WaitingForWriters == 1
        ? "Upload it as it is now, while the program still has it open? What the program has not saved yet is not in it, and a file it is part way through writing (a database, say) may not open from your Drive. It goes up again each time it changes, until the program closes it."
        : "Upload them as they are now, while programs still have them open? What the programs have not saved yet is not in them, and a file a program is part way through writing (a database, say) may not open from your Drive. Each goes up again each time it changes, until it is closed.";

    [RelayCommand]
    private void AskUploadNow() => IsConfirmingUploadNow = true;

    [RelayCommand]
    private void CancelUploadNow() => IsConfirmingUploadNow = false;

    [RelayCommand]
    private Task UploadNowAsync()
    {
        IsConfirmingUploadNow = false;

        return owner.UploadWhileOpenAsync(Info.Id);
    }

    [RelayCommand]
    private void Open() => Desktop.Open(Info.LocalPath);

    [RelayCommand]
    private Task TogglePauseAsync() => owner.SetPausedAsync(Info.Id, !Info.Paused);

    [RelayCommand]
    private void AskToRemove() => IsConfirmingRemove = true;

    [RelayCommand]
    private void CancelRemove()
    {
        IsConfirmingRemove = false;
        KeepFetched = true;
    }

    [RelayCommand]
    private Task RemoveAsync() => owner.RemoveAsync(Info.Id, KeepFetched);

    // --- A folder with files on demand

    /// <summary>A folder with files on demand: the Drive's files are listed in it, and downloaded when opened.</summary>
    public string? ExclusionsText => Info.Exclusions is { } rules ? DisplayText.Lines(rules) : null;
    public bool HasExclusions => Info.Exclusions is not null;
    public bool IsOnDemand => Info.OnDemand is not null;

    /// <summary>How its mount stands, in words.</summary>
    public string? OnDemandText => Info.OnDemand switch
    {
        null => null,
        { Mount: MountState.Mounted } => "All files are listed here and download when you open them. Supported videos can play directly from your Drive.",
        { Mount: MountState.Starting } => "Files on demand: being mounted…",
        { Mount: MountState.Ejected } => "Files on demand: unmounted outside DA Drive. Mount it again to see its files here.",
        { Mount: MountState.Failed, Problem: { } problem } => $"Files on demand: not mounted. {problem}",
        _ => "Files on demand: not mounted.",
    };

    /// <summary>Ejected, or its mount failed: "Mount again" is offered.</summary>
    public bool CanMountAgain => Info.OnDemand?.Mount is MountState.Ejected or MountState.Failed;

    /// <summary>When it is removed: what was downloaded stays, as ordinary files where it was shown.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemoveQuestion))]
    public partial bool KeepFetched { get; set; } = true;

    public string KeepFetchedLabel => $"Keep downloaded files as ordinary files in {LocalName}";

    [RelayCommand]
    private Task MountAgainAsync() => owner.MountAgainAsync(Info.Id);

    public bool CanCheckSpace => Info is { OnDemand.Mount: MountState.Mounted, Status: FolderStatus.UpToDate, Paused: false };

    [ObservableProperty]
    public partial string? SpaceText { get; set; }

    [ObservableProperty]
    public partial bool CanTrim { get; set; }

    [ObservableProperty]
    public partial bool CheckingSpace { get; set; }

    [RelayCommand]
    private Task CheckSpaceAsync() => ShowCacheAsync(trim: false);

    [RelayCommand]
    private Task TrimCacheAsync() => ShowCacheAsync(trim: true);

    private async Task ShowCacheAsync(bool trim)
    {
        if (CheckingSpace || !CanCheckSpace || (trim && !CanTrim)) return;
        CheckingSpace = true;
        CanTrim = false;
        SpaceText = trim ? "Checking and freeing verified downloads…" : "Checking space…";
        try
        {
            var usage = await owner.CheckCacheAsync(Info.Id, trim);
            if (usage is null) { SpaceText = null; return; }
            var limit = usage.TargetBytes > 0
                ? $"{Desktop.Bytes(usage.ManagedBytes)} of {Desktop.Bytes(usage.TargetBytes)} cache target"
                : "Cache limit off";
            CanTrim = usage.TargetBytes > 0 && usage.ManagedBytes > usage.TargetBytes;
            SpaceText = (usage.Partial ? "Partial count · " : "Last check · ") +
                $"{Desktop.Bytes(usage.LocalBytes)} here ({Desktop.Bytes(usage.KeptBytes)} kept offline) · " +
                $"{Desktop.Bytes(usage.OnlineBytes)} online only · {limit}" +
                (trim ? $" · {Desktop.Bytes(usage.FreedBytes)} freed" : "");
        }
        finally { CheckingSpace = false; }
    }

    /// <summary>Everything in the folder downloaded, and kept, as in an ordinary sync folder.</summary>
    [RelayCommand]
    private Task KeepAllAsync() => owner.SetAvailabilityAsync(Info.LocalPath, "keep");

    /// <summary>Every file in the folder that is as synced, and not open, emptied again: on the Drive only.</summary>
    [RelayCommand]
    private Task FreeUpSpaceAsync() => owner.SetAvailabilityAsync(Info.LocalPath, "free");

    [RelayCommand]
    private Task AskAgainAsync() => owner.AskAgainAsync(Info.Id);

    /// <summary>Every file in the folder read and compared with what was synced, now, at full speed.</summary>
    [RelayCommand]
    private Task CheckForDamageNowAsync() => owner.CheckForDamageNowAsync(Info.Id);

    /// <summary>The whole folder listed on the Drive again and compared with what the engine knows: what it missed is synced.</summary>
    [RelayCommand]
    private Task CompareWithDriveAsync() => owner.CompareWithDriveAsync(Info.Id);

    [RelayCommand]
    private Task ShowNotEncryptedAsync() => NotEncrypted is { } item ? owner.ShowOnDriveAsync(item) : Task.CompletedTask;

    // --- An earlier copy of the folder at its path (a snapshot brought back): what is to be done with it

    /// <summary>What is at the folder's path is an earlier copy of it, and nothing is being done with it yet: the three ways are offered.</summary>
    public bool OffersEarlierCopyChoice => Info.EarlierCopy is { Working: false, FilesToTrash: null };

    /// <summary>"Keep both": not for an encrypted folder.</summary>
    public bool OffersKeepBoth => Info.EarlierCopy is { KeepBothOffered: true };

    /// <summary>Bringing the folder up to date from the Drive waits for "Go ahead" with the number of files it puts in the Trash.</summary>
    public bool AsksToGoAhead => Info.EarlierCopy is { Working: false, FilesToTrash: not null };

    [RelayCommand]
    private Task BringUpToDateFromDriveAsync() => owner.AnswerEarlierCopyAsync(Info.Id, EarlierCopyChoice.FromDrive);

    [RelayCommand]
    private Task PutDriveBackAsync() => owner.AnswerEarlierCopyAsync(Info.Id, EarlierCopyChoice.ToDrive);

    [RelayCommand]
    private Task KeepBothAsync() => owner.AnswerEarlierCopyAsync(Info.Id, EarlierCopyChoice.KeepBoth);

    [RelayCommand]
    private Task GoAheadFromDriveAsync() => Info.EarlierCopy?.FilesToTrash is { } files
        ? owner.AnswerEarlierCopyAsync(Info.Id, EarlierCopyChoice.FromDrive, files)
        : Task.CompletedTask;

    // --- Putting the folder back as it was, from the Drive history

    /// <summary>The Drive history is on: the folder can be put back as it was at a moment it recorded.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPutBack))]
    public partial bool HistoryOn { get; set; }

    /// <summary>The restore the service says is for this folder (looked at, running or done), or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRestore), nameof(CanPutBack), nameof(RestoreText), nameof(RestoreDetails), nameof(HasRestoreDetails), nameof(IsRestoreBusy), nameof(IsRestoreReady), nameof(IsRestoreRunning), nameof(IsRestoreFinished), nameof(RestorePercent), nameof(IsPickingMoment), nameof(OffersOldest), nameof(OldestIfGone), nameof(CanStartRestore), nameof(StartRestoreLabel), nameof(OldestIfGoneText), nameof(CanResumeCopy), nameof(HasCopy), nameof(CanSaveReport))]
    public partial RestoreInfo? Restore { get; set; }

    public bool HasRestore => Restore is not null;

    public bool CanPutBack => HistoryOn && Restore is null && !IsPickingMoment;

    /// <summary>The moment is being chosen, on this card.</summary>
    public bool IsPickingMoment => owner.PickingFor == Info.Id && Restore is null;

    public string? HistoryBeginsText => owner.HistoryBeginsText;

    /// <summary>The first day the history knows of: the picker offers none before it.</summary>
    public DateTime? EarliestDate => owner.HistoryBeginsDate;

    /// <summary>What Proton keeps of old versions for the account, said beside the moment; null if it did not say.</summary>
    public string? VersionLimitsText => owner.VersionLimitsText;

    /// <summary>Said when the moment chosen is longer ago than Proton keeps old versions; null otherwise.</summary>
    public string? MomentWarning => owner.MomentWarning();

    public DateTime? RestoreDate
    {
        get => owner.RestoreDate;
        set
        {
            owner.RestoreDate = value;
            OnPropertyChanged(nameof(MomentWarning));
        }
    }

    public TimeSpan? RestoreTime
    {
        get => owner.RestoreTime;
        set
        {
            owner.RestoreTime = value;
            OnPropertyChanged(nameof(MomentWarning));
        }
    }

    /// <summary>
    /// The look gives at least one file a version back: likely gone, or found gone only as it is put back (which may be
    /// so for any of them), the oldest kept can be put back instead. Offered at every such look (review of beta.3: with
    /// Proton's limits read and nothing foreseen gone it was not, and a file found gone could never be given the oldest).
    /// </summary>
    public bool OffersOldest => Restore is { Stage: "ready", NothingToPutBack: false } ready && (ready.VersionsGone > 0 || ready.VersionsUnforeseen > 0);

    /// <summary>
    /// The user's word: a file whose version from then is gone gets the oldest Proton still keeps. Kept by the page, for
    /// the look it was given for: the card is made again when the folder's status changes (review of beta.2, P6).
    /// </summary>
    public bool OldestIfGone
    {
        get => owner.OldestIfGone(Info.Id, Restore);
        set
        {
            owner.SetOldestIfGone(Info.Id, Restore, value);
            OnPropertyChanged();
        }
    }

    /// <summary>The look found something to put back.</summary>
    public bool CanStartRestore => Restore is { Stage: "ready", NothingToPutBack: false };

    /// <summary>
    /// The choice beside the moment: a copy of the folder as it was, made in a folder on this computer (nothing on the
    /// Drive or here changes), rather than the folder itself put back.
    /// </summary>
    public bool MakesCopy
    {
        get => owner.MakesCopy;
        set
        {
            if (owner.MakesCopy == value)
            {
                return;
            }

            owner.MakesCopy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PutsBack));
        }
    }

    /// <summary>The other choice: the folder itself put back (on the Drive, and so here).</summary>
    public bool PutsBack
    {
        get => !MakesCopy;
        set => MakesCopy = !value;
    }

    /// <summary>The folder on this computer the copy is made in; null until one is chosen.</summary>
    public string? CopyTo
    {
        get => owner.CopyTo;
        set => owner.SetCopyTo(Info.Id, value);
    }

    public string CopyToText => CopyTo is { } place ? $"Into a new folder in {DisplayText.Safe(place)}" : "Choose the folder to make the copy in.";

    public string StartRestoreLabel => Restore?.CopyTo is null ? "Put back" : "Make the copy";

    public string OldestIfGoneText => Restore?.CopyTo is null
        ? "Where the version from then is no longer kept, give the file the oldest version Proton still keeps (otherwise it is left as it is)"
        : "Where the version from then is no longer kept, copy the oldest version Proton still keeps (otherwise the file is left out of the copy)";

    /// <summary>A copy that was stopped, or did not all arrive, can go on from what arrived.</summary>
    public bool CanResumeCopy => Restore is { CanResume: true, CopyTo: not null };

    /// <summary>The copy is made: it can be opened.</summary>
    public bool HasCopy => Restore is { Stage: "done", CopyPath: not null };

    /// <summary>It has ended with items it did not do as asked, or did otherwise: the full list of them can be saved (the panel lists the first).</summary>
    public bool CanSaveReport => Restore is { Stage: "done" or "stopped" or "failed", Reported: > 0 };

    /// <summary>What the saved list is called to begin with: the folder and the moment, as a copy's own folder is named.</summary>
    internal string ReportFileName
    {
        get
        {
            var moment = (Restore?.MomentUtc ?? DateTime.UtcNow).ToLocalTime();
            var name = new System.Globalization.StringInfo(DisplayText.Safe(Path.GetFileName(Path.TrimEndingDirectorySeparator(Info.LocalPath))));
            var suffix = $" as it was on {moment.ToString("d MMM yyyy", System.Globalization.CultureInfo.CurrentCulture)} at {moment.ToString("HH.mm", System.Globalization.CultureInfo.InvariantCulture)} - {(Restore?.CopyTo is null ? "put back" : "copy")}, the full list.csv";
            // Keep the moment and extension, shortening only the folder name and only at a character boundary.
            for (var length = name.LengthInTextElements; length > 0; length--)
            {
                var suggestion = name.SubstringByTextElements(0, length) + suffix;
                if (System.Text.Encoding.UTF8.GetByteCount(suggestion) <= 255)
                {
                    return suggestion;
                }
            }

            return "Sync folder" + suffix;
        }
    }

    /// <summary>Saves the full list where the user chose; the service writes it.</summary>
    /// <param name="reportId">The list on show when the place was asked for: see <see cref="ReportId"/>.</param>
    internal Task SaveReportAsync(string path, string? reportId) => owner.SaveReportAsync(path, reportId);

    /// <summary>
    /// The list on show now. Taken before the place to save it is asked for: by the time the user has chosen one, another
    /// restore or copy may have ended, and the name chosen was for this list.
    /// </summary>
    internal string? ReportId => Restore?.ReportId;

    public string RestoreText => Restore?.Text ?? string.Empty;

    public IReadOnlyList<string> RestoreDetails => Restore?.Details ?? [];

    public bool HasRestoreDetails => Restore?.Details is { Count: > 0 };

    public bool IsRestoreBusy => Restore?.Stage is "looking" or "running";

    public bool IsRestoreReady => Restore?.Stage == "ready";

    public bool IsRestoreRunning => Restore?.Stage == "running";

    public bool IsRestoreFinished => Restore?.Stage is "done" or "failed" or "stopped";

    public double RestorePercent => (Restore?.Progress ?? 0) * 100;

    /// <summary>
    /// The copies the engine kept in this folder under names of its own (review of 16 December, B4), newest first, one a
    /// line: where, why and when. Null for none.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasKeptCopies), nameof(KeptCopiesHeader))]
    public partial string? KeptCopiesText { get; set; }

    public bool HasKeptCopies => KeptCopiesText is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(KeptCopiesHeader))]
    public partial int KeptCopiesCount { get; set; }

    public string KeptCopiesHeader => KeptCopiesCount == 1 ? "1 copy kept under a new name" : $"{KeptCopiesCount} copies kept under new names";

    internal void SetKeptCopies(IEnumerable<KeptCopyInfo> kept)
    {
        var lines = kept.Select(k => $"{DisplayText.Safe(k.Path)}: {WhyKept(k.Why)} ({k.AtUtc.ToLocalTime():g})").ToList();
        KeptCopiesCount = lines.Count;
        KeptCopiesText = lines.Count == 0 ? null : string.Join('\n', lines);
    }

    internal static string WhyKept(string why) => why switch
    {
        "name clash" => "two items of this name met, one here and one on the Drive",
        "delete conflict" => "it was removed on one side while it changed on the other",
        "edit conflict" => "it changed here while the Drive had a newer version; this is this computer's",
        _ => why,
    };

    internal void SetRestore(bool historyOn, RestoreInfo? restore)
    {
        HistoryOn = historyOn;
        Restore = restore;
    }

    internal void PickingChanged()
    {
        OnPropertyChanged(nameof(IsPickingMoment));
        OnPropertyChanged(nameof(CanPutBack));
        OnPropertyChanged(nameof(HistoryBeginsText));
        OnPropertyChanged(nameof(EarliestDate));
        OnPropertyChanged(nameof(VersionLimitsText));
        OnPropertyChanged(nameof(MomentWarning));
        OnPropertyChanged(nameof(RestoreDate));
        OnPropertyChanged(nameof(RestoreTime));
        OnPropertyChanged(nameof(MakesCopy));
        OnPropertyChanged(nameof(PutsBack));
        OnPropertyChanged(nameof(CopyTo));
        OnPropertyChanged(nameof(CopyToText));
    }

    [RelayCommand]
    private Task PickMomentAsync() => owner.PickMomentAsync(Info.Id);

    [RelayCommand]
    private void CancelPick() => owner.CancelPick();

    [RelayCommand]
    private Task LookAsync() => owner.LookForRestoreAsync(Info.Id);

    [RelayCommand]
    private Task StartRestoreAsync() => Restore?.CopyTo is not null
        ? StartCopyAsync(OffersOldest && OldestIfGone)
        : owner.CallRestoreAsync(Methods.StartRestore, new RestoreStartRequest(Info.Id, OffersOldest && OldestIfGone));

    [RelayCommand]
    private Task StopRestoreAsync() => owner.CallRestoreAsync(Methods.StopRestore, null);

    [RelayCommand]
    private Task DismissRestoreAsync() => owner.CallRestoreAsync(Methods.DismissRestore, null);

    /// <summary>Goes on with a copy that was stopped or did not all arrive, with the word given for it at first.</summary>
    [RelayCommand]
    private Task ResumeCopyAsync() => StartCopyAsync(false);

    private Task StartCopyAsync(bool oldestIfGone) => Restore is { CopyTo: { } place } preview
        ? owner.CallRestoreAsync(Methods.StartCopy, new CopyStartRequest(Info.Id, preview.MomentUtc, place, oldestIfGone))
        : Task.CompletedTask;

    [RelayCommand]
    private void OpenCopy()
    {
        if (Restore?.CopyPath is { } path)
        {
            Desktop.Open(path);
        }
    }
}

/// <summary>The sync folders, and adding one: a local folder, a Drive folder, and a look at what will happen.</summary>
public sealed partial class FoldersViewModel : PageViewModel
{
    private readonly Func<NotEncryptedItemInfo, Task>? _showOnDrive;

    /// <param name="showOnDrive">Opens the Drive page at an item a folder's card tells of.</param>
    public FoldersViewModel(IServiceClient service, Action<string> report, Func<NotEncryptedItemInfo, Task>? showOnDrive = null)
        : base(service, report)
    {
        Picker = new RemoteFolderPickerViewModel(service, report);

        // Which Drive folder is chosen changes with every click in the list, and with it what is named beside "Sync
        // with" and whether "Next" has something to go on with.
        Picker.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(RemoteFolderPickerViewModel.ChosenId) or nameof(RemoteFolderPickerViewModel.ChosenName) or nameof(RemoteFolderPickerViewModel.IsAtTop))
            {
                OnPropertyChanged(nameof(ChosenLabel));
                OnPropertyChanged(nameof(RemoteSummary));
                NextCommand.NotifyCanExecuteChanged();
            }
        };
        _showOnDrive = showOnDrive;
    }

    internal Task ShowOnDriveAsync(NotEncryptedItemInfo item) => _showOnDrive?.Invoke(item) ?? Task.CompletedTask;

    public override string Title => "Folders";

    public override string Icon => "FolderIcon";

    public ObservableCollection<FolderItemViewModel> Folders { get; } = [];

    /// <summary>
    /// The restore or copy of a folder that is no longer on the list, as a card of its own that shows only that: its
    /// panel was on the folder's card, and went with it, Stop included (review of the changes since 1.0.0-beta.3,
    /// finding 6). Null when there is none, or its folder is on the list.
    /// </summary>
    [ObservableProperty]
    public partial FolderItemViewModel? DetachedRestore { get; set; }

    /// <summary>What <see cref="DetachedRestore"/> is headed by: the folder's name, and that it is off the list.</summary>
    [ObservableProperty]
    public partial string DetachedRestoreTitle { get; set; } = string.Empty;

    public RemoteFolderPickerViewModel Picker { get; }

    [ObservableProperty]
    public partial bool HasFolders { get; set; }

    /// <summary>0: not adding; 1: choose the local folder; 2: choose the Drive folder; 3: confirm.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAdding), nameof(IsStep1), nameof(IsStep2), nameof(IsStep3), nameof(RemoteSummary))]
    public partial int Step { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NextCommand))]
    public partial string LocalPath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? PreviewText { get; set; }

    [ObservableProperty]
    public partial string? PreviewProblem { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    public partial bool CanAdd { get; set; }

    /// <summary>
    /// The first encrypted folder is about to be made: from then on the DA Drive code is the only way in to what goes
    /// to the Drive, so the user is asked whether it is kept somewhere other than this computer, and the folder is
    /// not made before they say so.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    public partial bool AsksKeptCode { get; set; }

    /// <summary>The user's word that the code is kept elsewhere (<see cref="AsksKeptCode"/>).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddCommand))]
    public partial bool KeptCode { get; set; }

    private bool CanAddNow() => CanAdd && (!AsksKeptCode || KeptCode);

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    /// <summary>What the folder being added is synced with: a Drive folder as it is, a new encrypted one, or an encrypted one another computer made.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlain), nameof(IsNewEncrypted), nameof(IsExistingEncrypted), nameof(PicksDriveFolder), nameof(NamesNewFolder), nameof(RemoteSummary), nameof(Step2Title), nameof(PickHint))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand))]
    public partial FolderKind Kind { get; set; }

    partial void OnKindChanged(FolderKind value)
    {
        if (value != FolderKind.Plain)
        {
            OnDemand = false;
        }
    }

    public bool IsPlain
    {
        get => Kind == FolderKind.Plain;
        set => Choose(value, FolderKind.Plain);
    }

    public bool IsNewEncrypted
    {
        get => Kind == FolderKind.NewEncrypted;
        set => Choose(value, FolderKind.NewEncrypted);
    }

    public bool IsExistingEncrypted
    {
        get => Kind == FolderKind.ExistingEncrypted;
        set => Choose(value, FolderKind.ExistingEncrypted);
    }

    /// <summary>This computer has the DA Drive code, which an encrypted folder's key is locked with.</summary>
    [ObservableProperty]
    public partial bool CanEncrypt { get; set; }

    /// <summary>The name of the new encrypted folder, which is made at the top of the Drive.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemoteSummary))]
    [NotifyCanExecuteChangedFor(nameof(NextCommand))]
    public partial string NewFolderName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? RecoveryHeader { get; set; }

    public bool PicksDriveFolder => Kind != FolderKind.NewEncrypted;

    public bool NamesNewFolder => Kind == FolderKind.NewEncrypted;

    public string Step2Title => Kind switch
    {
        FolderKind.NewEncrypted => "2. Name the new encrypted folder",
        FolderKind.ExistingEncrypted => "2. Choose the encrypted folder on your Drive",
        _ => "2. Choose where it goes on your Drive",
    };

    // Keep the destination being confirmed even if a pending folder creation or listing changes the picker.
    private FolderRequest? _choice;
    private string _choiceLabel = string.Empty;

    /// <summary>The Drive folder as the last step names it.</summary>
    public string RemoteSummary => Kind == FolderKind.NewEncrypted ? NewFolderName.Trim() : IsStep3 ? _choiceLabel : ChosenLabel;

    /// <summary>The Drive folder chosen, as it is named beside "Sync with": the whole Drive is said to be that.</summary>
    public string ChosenLabel => Picker is { IsAtTop: true, HasChosenInList: false, CurrentId: not ("" or Methods.Computers) }
        ? "My files (your whole Drive)" : Picker.ChosenName;

    /// <summary>What to do in the list of Drive folders, for the kind of folder being added.</summary>
    public string PickHint => Kind == FolderKind.ExistingEncrypted
        ? "Click the encrypted folder to choose it. It is at the top of your Drive, marked Encrypted in the list."
        : "Click a folder to choose it, or double-click to go into it. You can also make a new one here.";

    /// <summary>An encrypted folder from another computer is one of the folders in the list: with none chosen at the top, there is nothing to open.</summary>
    private bool HasChosenAnEncryptedFolder => !(Picker is { IsAtTop: true, HasChosenInList: false });

    public bool IsAdding => Step > 0;

    public bool IsStep1 => Step == 1;

    public bool IsStep2 => Step == 2;

    public bool IsStep3 => Step == 3;

    partial void OnStepChanged(int value)
    {
        if (value == 3) return;
        _choice = null;
        _choiceLabel = string.Empty;
    }

    public override void Update(ServiceState state)
    {
        if (!state.Account.SignedIn)
        {
            // Signed out: nothing half done for the account before is left for the next.
            Step = 0;
            LocalPath = string.Empty;
            PreviewText = null;
            PreviewProblem = null;
            CanAdd = false;
            RecoveryHeader = null;
            NewFolderName = string.Empty;
            Kind = FolderKind.Plain;
        }

        CanEncrypt = state.Code?.Held == true;
        if (!CanEncrypt && Step <= 1)
        {
            Kind = FolderKind.Plain;
        }

        var confirming = Folders.Where(f => f.IsConfirmingRemove)
            .ToDictionary(f => (f.Info.Id, f.Info.LocalPath, f.Info.RemoteFolderId), f => f.KeepFetched);
        var forgetting = Folders.Where(f => f.PendingForget is not null).ToDictionary(f => f.Info.Id, f => f.PendingForget);
        var askingUploadNow = Folders.Where(f => f.IsConfirmingUploadNow).Select(f => f.Info.Id).ToHashSet();

        // A card that has not changed stays: its buttons are not replaced under the pointer. How much a folder has
        // left to sync is not part of that: it is set on the card afterwards.
        IReadOnlyList<FolderInfo> steady = [.. state.Folders.Select(folder => folder with { ItemsLeft = null, ItemsToSync = null })];
        ListSync.Update(Folders, steady, card => card.Info, folder =>
        {
            var card = new FolderItemViewModel(folder, this);
            if (confirming.TryGetValue((folder.Id, folder.LocalPath, folder.RemoteFolderId), out var keep))
            {
                card.IsConfirmingRemove = true;
                card.KeepFetched = keep;
            }

            card.KeepForget(forgetting.GetValueOrDefault(folder.Id));
            card.IsConfirmingUploadNow = askingUploadNow.Contains(folder.Id) && folder.WaitingForWriters > 0;

            return card;
        });
        for (var i = 0; i < Folders.Count && i < state.Folders.Count; i++)
        {
            Folders[i].SetProgress(state.Folders[i].ItemsLeft, state.Folders[i].ItemsToSync);
        }

        // The user's word on the oldest kept is for the look it was given for: not for a new one.
        if (_oldestIfGone is { } ticked && (state.Restore is not { Stage: "ready" } ready || LookOf(ready) != ticked))
        {
            _oldestIfGone = null;
        }

        foreach (var card in Folders)
        {
            card.SetRestore(state.Settings.JournalEnabled, state.Restore is { } restore && restore.FolderId == card.Info.Id ? restore : null);
            card.SetKeptCopies((state.KeptCopies ?? []).Where(k => k.FolderId == card.Info.Id));
        }

        // One whose folder has been taken off the list since: it has no card to be shown on, and is shown by itself,
        // with its Stop (a copy goes on without its folder) and what it did, until it is taken away.
        if (state.Restore is { } detached && state.Folders.All(folder => folder.Id != detached.FolderId))
        {
            if (DetachedRestore?.Info.Id != detached.FolderId)
            {
                DetachedRestore = new FolderItemViewModel(new FolderInfo(detached.FolderId, detached.FolderName ?? "A folder", string.Empty, string.Empty, false, FolderStatus.Paused, null), this);
            }

            DetachedRestore.SetRestore(state.Settings.JournalEnabled, detached);
            DetachedRestoreTitle = detached.FromDrive
                ? detached.FolderName is { Length: > 0 } onDrive ? $"{onDrive}, on your Drive: a copy as it was, from Proton's versions and trash" : "A folder on your Drive: a copy as it was, from Proton's versions and trash"
                : detached.FolderName is { Length: > 0 } name
                    ? $"{name} (no longer on the sync list)"
                    : "A folder that is no longer on the sync list";
        }
        else
        {
            DetachedRestore = null;
        }

        if (state.Restore is not null || !state.Settings.JournalEnabled)
        {
            // Looked at (or no history to look in): the moment is no longer being chosen.
            CancelPick();
        }

        HasFolders = Folders.Count > 0;
    }

    internal async Task<string?> FoundPathAsync(string id)
    {
        DrivePathInfo? path = null;
        await TryAsync(async () => path = await Service.CallAsync<DrivePathInfo>(Methods.DrivePath, new RemoteIdRequest(id)));
        return path?.Folders.LastOrDefault()?.Id == id ? string.Join("/", path.Folders.Select(f => DisplayText.Name(f.Name))) : null;
    }

    internal Task ForgetFoundAsync(int folder, string id) => TryAsync(() => Service.CallAsync(Methods.ForgetEncryptedInside, new FoundEncryptedRequest(folder, id), TimeSpan.FromMinutes(2)));

    internal Task CheckForDamageNowAsync(int id) => TryAsync(() => Service.CallAsync(Methods.CheckForDamageNow, new FolderIdRequest(id)));

    internal Task CompareWithDriveAsync(int id) => TryAsync(() => Service.CallAsync(Methods.CompareWithDrive, new FolderIdRequest(id)));

    internal Task UploadWhileOpenAsync(int id) => TryAsync(() => Service.CallAsync(Methods.UploadWhileOpen, new FolderIdRequest(id)));

    internal Task AskAgainAsync(int id) => TryAsync(() => Service.CallAsync(Methods.AskAgain, new FolderIdRequest(id)));

    internal Task AnswerEarlierCopyAsync(int id, EarlierCopyChoice choice, int? filesToTrash = null) =>
        TryAsync(() => Service.CallAsync(Methods.AnswerEarlierCopy, new EarlierCopyAnswer(id, choice, filesToTrash), TimeSpan.FromSeconds(30)));

    /// <summary>The folder whose moment to go back to is being chosen, or null.</summary>
    internal int? PickingFor { get; private set; }

    /// <summary>How far back the Drive history goes, said beside the moment being chosen.</summary>
    internal string? HistoryBeginsText { get; private set; }

    /// <summary>The day the Drive history begins, here; null if not known.</summary>
    internal DateTime? HistoryBeginsDate { get; private set; }

    /// <summary>What Proton keeps of old versions for the account, as it said; null if it did not.</summary>
    internal VersionLimitsInfo? VersionLimits { get; private set; }

    internal string? VersionLimitsText => VersionLimits is { } limits && (limits.Days is not null || limits.MaxVersions is not null)
        ? "Proton keeps " + string.Join(", ", new[]
        {
            limits.Days is { } days ? days == 0 ? "no old versions" : $"old versions for {days:N0} {(days == 1 ? "day" : "days")}" : null,
            limits.MaxVersions is { } most ? $"at most {most:N0} old {(most == 1 ? "version" : "versions")} of a file" : null,
        }.Where(p => p is not null)) + " for your account. An older version than that cannot be put back."
        : null;

    /// <summary>Said when the moment chosen is longer ago than Proton keeps old versions; null otherwise.</summary>
    internal string? MomentWarning()
    {
        if (VersionLimits?.Days is not { } days || RestoreDate is not { } date)
        {
            return null;
        }

        var moment = date.Date + (RestoreTime ?? TimeSpan.Zero);

        return moment < DateTime.Now - TimeSpan.FromDays(days)
            ? $"That is longer ago than Proton keeps old versions ({days:N0} {(days == 1 ? "day" : "days")}): files changed since then may no longer have their version from then. The look says which, and you can choose to give them the oldest version Proton still keeps."
            : null;
    }

    internal DateTime? RestoreDate { get; set; }

    internal TimeSpan? RestoreTime { get; set; }

    /// <summary>A copy of the folder as it was is chosen, rather than putting it back (see <see cref="FolderItemViewModel.MakesCopy"/>).</summary>
    internal bool MakesCopy { get; set; }

    /// <summary>Where the copy is made: kept from one look to the next.</summary>
    internal string? CopyTo { get; private set; }

    internal void SetCopyTo(int folderId, string? path)
    {
        // A status update can replace the card while the system picker is open.
        if (PickingFor == folderId)
        {
            CopyTo = path;
            Folders.FirstOrDefault(card => card.Info.Id == folderId)?.PickingChanged();
        }
    }

    /// <summary>
    /// The look the user ticked "give the oldest" for, if any: by folder, moment and what it says. Here, not on the card,
    /// which is made again when the folder's status changes; let go of as soon as the look is no longer the one shown.
    /// </summary>
    private (int FolderId, DateTime MomentUtc, string Text)? _oldestIfGone;

    private static (int, DateTime, string) LookOf(RestoreInfo restore) => (restore.FolderId, restore.MomentUtc, restore.Text);

    internal bool OldestIfGone(int folderId, RestoreInfo? restore) =>
        restore is { Stage: "ready" } && restore.FolderId == folderId && _oldestIfGone == LookOf(restore);

    /// <remarks>
    /// Unticked from a card, only that card's folder's tick goes: every card has the tick box, shown or not, and "not
    /// ticked" from any of them took the tick away whichever folder's look it was given for (review of beta.3).
    /// </remarks>
    internal void SetOldestIfGone(int folderId, RestoreInfo? restore, bool value)
    {
        if (value && restore is { Stage: "ready" } && restore.FolderId == folderId)
        {
            _oldestIfGone = LookOf(restore);
        }
        else if (_oldestIfGone is { } ticked && ticked.FolderId == folderId)
        {
            _oldestIfGone = null;
        }
    }

    internal async Task PickMomentAsync(int folderId)
    {
        PickingFor = folderId;
        var now = DateTime.Now;
        RestoreDate = now.Date;
        RestoreTime = new TimeSpan(now.Hour, now.Minute, 0);
        HistoryBeginsText = null;
        HistoryBeginsDate = null;

        // Read again: what was said last time is not said if it cannot be now.
        VersionLimits = null;
        TellPicking();
        await TryAsync(async () =>
        {
            var begins = await Service.CallAsync<DateTime?>(Methods.HistoryBegins);
            HistoryBeginsDate = begins?.ToLocalTime().Date;
            HistoryBeginsText = begins is { } utc
                ? $"The Drive history goes back to {utc.ToLocalTime().ToString("d MMM yyyy, HH:mm", System.Globalization.CultureInfo.CurrentCulture)}."
                : "The Drive history has recorded nothing yet.";
        });
        TellPicking();

        // What Proton keeps of old versions: said, not needed; a look goes on without it.
        await TryAsync(async () => VersionLimits = await Service.CallAsync<VersionLimitsInfo?>(Methods.VersionLimits));
        TellPicking();
    }

    internal void CancelPick()
    {
        if (PickingFor is null)
        {
            return;
        }

        PickingFor = null;
        TellPicking();
    }

    internal Task LookForRestoreAsync(int folderId)
    {
        if (RestoreDate is not { } date)
        {
            Report("Choose a day to put the folder back to.");

            return Task.CompletedTask;
        }

        var local = DateTime.SpecifyKind(date.Date + (RestoreTime ?? TimeSpan.Zero), DateTimeKind.Local);
        if (MakesCopy && CopyTo is null)
        {
            Report("Choose the folder to make the copy in.");

            return Task.CompletedTask;
        }

        return TryAsync(() => Service.CallAsync(MakesCopy ? Methods.LookForCopy : Methods.LookForRestore, new RestoreRequest(folderId, local.ToUniversalTime(), MakesCopy ? CopyTo : null)));
    }

    internal Task CallRestoreAsync(string method, object? request) => TryAsync(() => Service.CallAsync(method, request));

    /// <summary>The full list of the last restore or copy, saved at <paramref name="path"/> by the service (within its own limit, which this waits a little past).</summary>
    /// <param name="reportId">The list that was on show when the place was chosen (<see cref="RestoreInfo.ReportId"/>): the service saves no other under that name.</param>
    internal Task SaveReportAsync(string path, string? reportId) => TryAsync(async () =>
    {
        var saved = await Service.CallAsync<ReportSavedInfo>(Methods.SaveRestoreReport, new ReportSaveRequest(path, reportId), TimeSpan.FromSeconds(30));
        var where = saved?.Path ?? path;
        Report(saved is { WrittenThrough: false }
            ? $"The full list was saved: {where}. The disk did not say it was written through: after a power cut it could be missing."
            : $"The full list was saved: {where}");
    });

    private void TellPicking()
    {
        foreach (var card in Folders)
        {
            card.PickingChanged();
        }
    }

    internal Task SetPausedAsync(int id, bool paused) => TryAsync(() => Service.CallAsync(Methods.SetFolderPaused, new FolderPausedRequest(id, paused)));

    internal Task RemoveAsync(int id, bool keepFetched = true) => TryAsync(() => Service.CallAsync(Methods.RemoveFolder, new FolderIdRequest(id, keepFetched)));

    internal async Task<CacheUsageInfo?> CheckCacheAsync(int id, bool trim)
    {
        CacheUsageInfo? result = null;
        await TryAsync(async () => result = await Service.CallAsync<CacheUsageInfo>(
            Methods.CheckCache, new CacheRequest(id, trim), TimeSpan.FromSeconds(100)));
        return result;
    }

    internal Task MountAgainAsync(int id) => TryAsync(() => Service.CallAsync(Methods.MountAgain, new FolderIdRequest(id)));

    internal Task SetAvailabilityAsync(string path, string availability) => TryAsync(() => Service.CallAsync(Methods.SetAvailability, new AvailabilityRequest([path], availability), TimeSpan.FromMinutes(3)));

    /// <summary>
    /// The folder being added is one with files on demand: everything on the Drive listed in it, a file downloaded when it
    /// is opened. Only for a Drive folder as it is (not an encrypted one, yet).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Step1Hint), nameof(LocalLabel))]
    public partial bool OnDemand { get; set; }

    [ObservableProperty] public partial string Exclusions { get; set; } = "";

    /// <summary>What step 1 says of the folder to choose.</summary>
    public string Step1Hint => OnDemand
        ? "Choose an empty folder, or name a new one: your Drive folder is shown there. Nothing is downloaded until you open a file."
        : "Files and folders at any depth will sync unless excluded. A folder of its own, such as one in your home folder, works best.";

    /// <summary>How the last step names the place on this computer.</summary>
    public string LocalLabel => OnDemand ? "Shown in" : "This computer";

    [RelayCommand]
    private void StartAdding()
    {
        LocalPath = string.Empty;
        PreviewText = null;
        PreviewProblem = null;
        CanAdd = false;
        AsksKeptCode = false;
        KeptCode = false;
        RecoveryHeader = null;
        NewFolderName = string.Empty;
        Kind = FolderKind.Plain;
        OnDemand = false;
        Exclusions = "";
        Step = 1;
    }

    private void Choose(bool chosen, FolderKind kind)
    {
        if (chosen)
        {
            Kind = kind;
        }
    }

    /// <summary>The request to add the folder, while it is out: Cancel and Back give it up.</summary>
    private CancellationTokenSource? _adding;

    /// <summary>
    /// Closes the wizard. While "Start syncing" is out, the request is given up too: the service then does not add the
    /// folder, or takes it off the list again if it had got as far as starting it. (Cancel only hid the wizard: the
    /// folder appeared a minute later all the same, and the merge of the two trees began.)
    /// </summary>
    [RelayCommand]
    private void CancelAdding()
    {
        _adding?.Cancel();
        Step = 0;
    }

    [RelayCommand]
    private void Back()
    {
        _adding?.Cancel();
        Step = Math.Max(1, Step - 1);
    }

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private async Task NextAsync()
    {
        if (Step == 1)
        {
            Step = 2;
            if (PicksDriveFolder)
            {
                await Picker.StartAsync();
            }
        }
        else if (Step == 2)
        {
            if (Kind == FolderKind.Plain && Picker.Path.FirstOrDefault()?.Id == Methods.Computers &&
                (Picker.Path.Count == 1 || Picker.Path.Count == 2 && Picker.Selected is null))
            {
                Report("Open a computer and choose or create a folder inside it.");
                return;
            }
            if (PicksDriveFolder)
            {
                if (Picker.ChosenId.Length == 0) return;
                _choiceLabel = ChosenLabel;
                _choice = Kind == FolderKind.ExistingEncrypted
                    ? new FolderRequest(LocalPath, Picker.ChosenId, Picker.ChosenName, RecoveryHeader)
                    : new FolderRequest(LocalPath, Picker.ChosenId, Picker.ChosenName, OnDemand: OnDemand, Exclusions: string.IsNullOrWhiteSpace(Exclusions) ? null : Exclusions);
            }
            Step = 3;
            KeptCode = false;
            AsksKeptCode = Kind == FolderKind.NewEncrypted && !Folders.Any(folder => folder.IsEncrypted);
            OnPropertyChanged(nameof(RemoteSummary));
            if (Kind == FolderKind.Plain && OnDemand)
            {
                // Nothing to compare: the place is empty, and the service says so when it is not.
                PreviewProblem = null;
                PreviewText = $"Included files in \"{DisplayText.Name(RemoteSummary)}\" appear here with their sizes and dates. Nothing is downloaded yet. "
                    + "Opening a file downloads it in full. Large videos can stream in supported formats on compatible systems. Choose Keep on this computer to watch offline. Only included items sync.\n\n"
                    + "Thumbnailers and search indexers are not given files that are not here, and a program that opens many of them at once waits for you to allow it. "
                    + "Showing the folder needs your distribution's fuse3 package.";
                CanAdd = true;
            }
            else if (Kind == FolderKind.Plain)
            {
                await PreviewAsync();
            }
            else if (Kind == FolderKind.NewEncrypted)
            {
                // Nothing to ask the service before it is done: what will happen is the same whatever is in the folders.
                PreviewProblem = null;
                PreviewText = Kind == FolderKind.NewEncrypted
                    ? $"A new folder \"{DisplayText.Name(NewFolderName.Trim())}\" is made at the top of your Drive, and everything in the local folder goes up into it encrypted, with a key Proton never has. "
                        + "Proton still sees the folder's own name, how many items it holds, how they nest, their sizes, roughly how long their names are, which of them have the same name, and when they change; it sees no name and no content inside it, and its own apps cannot open anything there.\n\n"
                        + "Opening the folder takes your DA Drive code. Keep the code and the recovery sheet (Account, DA Drive code) somewhere safe: without the code, nobody can open the folder, Proton included."
                    : string.Empty;
                CanAdd = true;
            }
            else
            {
                await PreviewEncryptedAsync();
            }
        }
    }

    private bool CanGoNext() => Step switch
    {
        1 => LocalPath.Trim().Length > 0,
        2 when Kind == FolderKind.NewEncrypted => NewFolderName.Trim().Length > 0,
        2 when Kind == FolderKind.ExistingEncrypted => HasChosenAnEncryptedFolder,
        2 => Picker.ChosenId.Length > 0,
        _ => true,
    };

    /// <summary>What is said when a new encrypted folder has been made: the recovery sheet has one more header from now on.</summary>
    internal static string NewEncryptedFolderMadeText(string name) =>
        $"\"{DisplayText.Name(name)}\" is made, and what is in the local folder goes up encrypted. Save your recovery sheet again (Account, DA Drive code, Recovery sheet…): "
        + "it now holds this folder's header as well, and a sheet you saved before does not. Should the header ever be gone from your Drive and from your computers, the code alone could not open the folder.";

    [RelayCommand(CanExecute = nameof(CanAddNow))]
    private async Task AddAsync()
    {
        var choice = _choice;
        if (PicksDriveFolder && choice is null) return;
        IsBusy = true;
        using var adding = _adding = new CancellationTokenSource();
        try
        {
            Func<Task> add = Kind switch
            {
                FolderKind.NewEncrypted => () => Service.CallAsync(Methods.AddNewEncryptedFolder, new NewEncryptedFolderRequest(LocalPath, NewFolderName.Trim()), TimeSpan.FromSeconds(120), adding.Token),
                FolderKind.ExistingEncrypted => () => Service.CallAsync(Methods.AddEncryptedFolder, choice, TimeSpan.FromSeconds(120), adding.Token),
                _ => () => Service.CallAsync(Methods.AddFolder, choice, Methods.AddFolderLimit, adding.Token),
            };
            var kind = Kind;
            var name = NewFolderName.Trim();
            if (await TryAsync(add) && !adding.IsCancellationRequested)
            {
                Step = 0;
                if (kind == FolderKind.NewEncrypted)
                {
                    // Said once the folder is made, and for every one: its header exists only from now on, and a
                    // sheet saved before does not hold it. Without the header the code alone opens nothing.
                    Report(NewEncryptedFolderMadeText(name));
                }
            }
        }
        catch (OperationCanceledException) when (adding.IsCancellationRequested)
        {
            // Given up by Cancel or Back: the service was told, and nothing is to be said.
        }
        finally
        {
            if (_adding == adding)
            {
                _adding = null;
            }

            IsBusy = false;
        }
    }

    /// <summary>
    /// Before an encrypted folder another computer made is added here, it is looked at: whether this computer's code
    /// opens it, and its four check letters, which are the same on every computer that syncs it.
    /// </summary>
    private async Task PreviewEncryptedAsync()
    {
        PreviewText = null;
        PreviewProblem = null;
        CanAdd = false;
        IsBusy = true;
        var choice = _choice!;
        var name = choice.RemoteFolderName;
        try
        {
            var preview = await Service.CallAsync<EncryptedFolderPreview>(Methods.PreviewEncryptedFolder, choice, TimeSpan.FromSeconds(90));
            if (!ReferenceEquals(_choice, choice))
            {
                return;
            }

            if (preview?.Check is not { } check)
            {
                PreviewProblem = preview?.Problem ?? "That folder could not be looked at. Try again.";

                return;
            }

            PreviewText = $"\"{DisplayText.Name(name)}\" is opened with your DA Drive code and synced here in plain: its files are decrypted as they come down, and what you put in the local folder goes up encrypted.\n\n"
                + $"This folder's check letters are {check}. They are on the folder's card on every computer that syncs it: if a card there shows other letters, this is not that folder as it was made, and it should not be added.\n\n"
                + "The local folder is empty, or this encrypted folder holds nothing yet: whatever is on one side is copied to the other. (An encrypted folder is never added with files on both sides: DA Drive does not compare them.)";
            CanAdd = true;
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            PreviewProblem = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }


    private async Task PreviewAsync()
    {
        PreviewText = null;
        PreviewProblem = null;
        CanAdd = false;
        IsBusy = true;

        try
        {
            var choice = _choice!;
            var preview = await Service.CallAsync<FolderPreview>(Methods.PreviewFolder, choice, TimeSpan.FromSeconds(90));
            if (!ReferenceEquals(_choice, choice)) return;
            if (preview!.Problem is { } problem)
            {
                PreviewProblem = problem;

                return;
            }

            var local = preview.LocalItems == 0 ? "is empty" : $"has {(preview.LocalCountCapped ? "more than " : string.Empty)}{preview.LocalItems} item{(preview.LocalItems == 1 ? string.Empty : "s")}";
            var remote = preview.RemoteItems == 0 ? "is empty" : $"has {(preview.RemoteCountCapped ? "at least " : string.Empty)}{preview.RemoteItems} item{(preview.RemoteItems == 1 ? string.Empty : "s")} at its top level";

            PreviewText = $"The local folder {local}, and \"{DisplayText.Name(RemoteSummary)}\" on your Drive {remote}. "
                + (preview.LocalItems > 0 && preview.RemoteItems > 0
                    ? "They will be merged: nothing is deleted on either side. A file that is on both sides and the same is left as it is, and not sent again; where the two differ, both are kept."
                    : "Whatever is on one side will be copied to the other.")
                + (preview.SameNames > 0
                    ? $"\n\n{preview.SameNames} name{(preview.SameNames == 1 ? " is" : "s are")} on both sides already. Before syncing starts, DA Drive compares the files that are on both sides, which means reading each of them here once. Those that are the same stay as they are. Of those that differ both are kept: the one here is renamed, with \"Name clash\" in its name, and uploaded, and the Drive's is downloaded beside it."
                    : string.Empty);
            if (!string.IsNullOrWhiteSpace(Exclusions))
                PreviewText = $"The local folder {local}, and \"{DisplayText.Name(RemoteSummary)}\" on your Drive {remote}. "
                    + "These counts are before exclusions. Only included items sync in either direction. A name conflict can result in two copies.";
            CanAdd = true;
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            PreviewProblem = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }
}

/// <summary>What a sync folder being added is synced with.</summary>
public enum FolderKind
{
    /// <summary>A Drive folder as it is: Proton's own encryption only.</summary>
    Plain,

    /// <summary>A new encrypted folder, made at the top of the Drive.</summary>
    NewEncrypted,

    /// <summary>An encrypted folder another of the user's computers made.</summary>
    ExistingEncrypted,
}
