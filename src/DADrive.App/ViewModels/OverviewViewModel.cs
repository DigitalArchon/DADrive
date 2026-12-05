// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App.ViewModels;

/// <summary>One line of the activity list.</summary>
public sealed partial class ActivityItemViewModel(ActivityInfo info) : ObservableObject
{
    /// <summary>What the line was made from: while the service says the same, the line stays as it is.</summary>
    internal ActivityInfo Info { get; } = info;

    public string Name { get; } = info.Name;

    public string Folder { get; } = string.IsNullOrEmpty(info.Folder) ? string.Empty : info.Folder;

    public string Icon { get; } = info.Direction switch
    {
        TransferDirection.Upload or TransferDirection.Download when info.IsFolder => "FolderIcon",
        TransferDirection.Upload => "UploadIcon",
        TransferDirection.Download => "DownloadIcon",
        TransferDirection.RemoveFromDrive or TransferDirection.RemoveHere => "TrashIcon",
        _ => "SyncIcon",
    };

    public string What { get; } = (info.Direction, info.Status) switch
    {
        (_, ActivityStatus.Failed) => "Failed: " + (info.Error ?? "unknown error"),
        (TransferDirection.Upload, ActivityStatus.Done) when info.IsFolder => "Folder created on the Drive",
        (TransferDirection.Download, ActivityStatus.Done) when info.IsFolder => "Folder created here",
        (_, ActivityStatus.Skipped) => "Skipped",
        (_, ActivityStatus.Cancelled) => "Cancelled",
        (TransferDirection.Upload, ActivityStatus.Done) => "Uploaded",
        (TransferDirection.Download, ActivityStatus.Done) => "Downloaded",
        (TransferDirection.RemoveFromDrive, ActivityStatus.Done) => "Moved to the Drive's trash",
        (TransferDirection.RemoveHere, ActivityStatus.Done) => "Moved to the Trash",
        (_, ActivityStatus.Done) => "Done",
        (TransferDirection.Upload, _) => "Uploading",
        (TransferDirection.Download, _) => "Downloading",
        (TransferDirection.RemoveFromDrive, _) => "Moving to the Drive's trash",
        (TransferDirection.RemoveHere, _) => "Moving to the Trash",
        _ => "Working",
    };

    /// <summary>How long ago, in words: brought up to date with <see cref="RefreshWhen"/>, as the line itself stays.</summary>
    [ObservableProperty]
    public partial string When { get; private set; } = Desktop.Ago(info.UpdatedUtc);

    public void RefreshWhen(DateTime? now = null) => When = Desktop.Ago(Info.UpdatedUtc, now);

    public double Progress { get; } = info.Progress * 100;

    public bool ShowProgress { get; } = info.Status is ActivityStatus.InProgress && info.Direction is TransferDirection.Upload or TransferDirection.Download;

    public bool IsFailed { get; } = info.Status is ActivityStatus.Failed;

    /// <summary>How it went, for the colour of its icon (see <see cref="Tone"/>).</summary>
    public string IconTone { get; } = StatusTones.Of(info);
}

public sealed partial class OverviewViewModel(IServiceClient service, Action<string> report, Action<PageViewModel> navigate) : PageViewModel(service, report)
{
    public override string Title => "Overview";

    public override string Icon => "OverviewIcon";

    public IReadOnlyList<PageViewModel> Pages { get; set; } = [];

    public ObservableCollection<ActivityItemViewModel> Activity { get; } = [];

    [ObservableProperty]
    public partial string Headline { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Detail { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string HeadlineIcon { get; set; } = "CheckIcon";

    /// <summary>How everything stands, for the colour of the headline's icon (see <see cref="Tone"/>).</summary>
    [ObservableProperty]
    public partial string HeadlineTone { get; set; } = Tone.Good;

    [ObservableProperty]
    public partial bool HasFolders { get; set; }

    [ObservableProperty]
    public partial bool HasActivity { get; set; }

    [ObservableProperty]
    public partial string StorageText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial double StoragePercent { get; set; }

    [ObservableProperty]
    public partial bool HasStorage { get; set; }

    /// <summary>How much of what there was to sync is done, in percent, while folders sync and it can be said.</summary>
    [ObservableProperty]
    public partial double SyncPercent { get; set; }

    [ObservableProperty]
    public partial bool ShowsSyncProgress { get; set; }

    public override void Update(ServiceState state)
    {
        HasFolders = state.Folders.Count > 0;
        var inProgress = state.Activity.Count(a => a.Status is ActivityStatus.InProgress or ActivityStatus.Waiting);
        var missing = state.Folders.Count(f => f.Status is FolderStatus.Missing);
        var incomplete = state.Folders.Count(f => f.Status is FolderStatus.Incomplete);

        // What the folders that are syncing have left between them. (The transfers running now are a dozen at most,
        // however many items wait behind them: they say what is being done, not how much there is to do.)
        var syncing = state.Folders.Where(f => f is { Status: FolderStatus.Syncing, ItemsLeft: > 0 }).ToList();
        int? left = syncing.Count > 0 ? syncing.Sum(f => Math.Min(f.ItemsLeft!.Value, FolderInfo.MostItemsCounted)) : null;
        var uncounted = syncing.Any(f => f.ItemsLeft >= FolderInfo.MostItemsCounted);
        int? toSync = syncing.Count > 0 && !uncounted ? syncing.Sum(f => Math.Max(f.ItemsToSync ?? 0, f.ItemsLeft!.Value)) : null;
        var leftText = left is { } n ? SyncProgress.Left(uncounted ? FolderInfo.MostItemsCounted : n) : null;

        HeadlineTone = StatusTones.Of(state.Status);
        (Headline, HeadlineIcon) = state.Status switch
        {
            OverallStatus.NotSyncing => ("No folders are being synced yet", "InfoIcon"),
            OverallStatus.Starting => ("Getting ready…", "SyncIcon"),
            OverallStatus.UpToDate => ("Everything is up to date", "CheckIcon"),
            OverallStatus.Syncing when leftText is null && MainWindowViewModel.IsOnlyChecking(state) => ("Checking for changes…", "SyncIcon"),
            OverallStatus.Syncing => (leftText is null ? "Syncing…" : $"Syncing: {leftText}", "SyncIcon"),
            OverallStatus.Paused => ("Syncing is paused", "PauseIcon"),
            OverallStatus.NeedsAttention when state.ProtonChange is { SyncAnyway: false } => ("Update DA Drive: syncing has stopped", "WarningIcon"),
            OverallStatus.NeedsAttention => ("Something needs your attention", "WarningIcon"),
            OverallStatus.Offline => ("Offline: changes will sync when the connection is back", "WarningIcon"),
            _ => ("Syncing has run into a problem", "WarningIcon"),
        };

        Detail = state.Status switch
        {
            OverallStatus.NotSyncing => "Add a folder to keep it in sync with your Drive.",
            OverallStatus.NeedsAttention when state.ProtonChange is { SyncAnyway: false } change => MainWindowViewModel.ProtonChangeWords(change).Message + " Syncing has stopped on this computer, and nothing here was changed; see above.",
            OverallStatus.NeedsAttention when missing > 0 => "A sync folder is missing or has been replaced. See Folders.",
            OverallStatus.NeedsAttention when state.HeldFolderRemovals.Count + state.HeldMassRemovals.Count > 0 => "Sync is holding back changes until you say so; see above.",
            OverallStatus.NeedsAttention when state.DamagedFiles is { Count: > 0 } => "A file is damaged on this computer; see above.",
            OverallStatus.NeedsAttention when incomplete > 0 && state.Problem is null => "Not everything in a sync folder is synced. See Folders: the folder says what, and why.",
            OverallStatus.NeedsAttention => state.Problem ?? "Something needs your attention.",
            OverallStatus.Syncing when inProgress == 0 && MainWindowViewModel.IsOnlyChecking(state) => "Nothing to sync so far: DA Drive is reading your folders and the Drive's latest changes, and syncs whatever it finds.",
            OverallStatus.Syncing when inProgress > 0 => inProgress == 1 ? "1 item is being synced right now." : $"{inProgress} items are being synced right now.",
            _ => $"{state.Folders.Count} folder{(state.Folders.Count == 1 ? string.Empty : "s")} synced",
        };

        ShowsSyncProgress = state.Status == OverallStatus.Syncing && SyncProgress.IsCounted(left, toSync);
        SyncPercent = ShowsSyncProgress ? SyncProgress.Percent(left, toSync) : 0;

        HasStorage = state.Account.TotalBytes is > 0;
        if (state.Account is { UsedBytes: { } used, TotalBytes: { } total } && total > 0)
        {
            StoragePercent = Math.Clamp(100.0 * used / total, 0, 100);
            StorageText = $"{Desktop.Bytes(used)} of {Desktop.Bytes(total)} used";
        }

        ListSync.Update(Activity, [.. state.Activity.Take(100)], line => line.Info, item => new ActivityItemViewModel(item));
        RefreshTimes();

        HasActivity = Activity.Count > 0;
    }

    /// <summary>
    /// "Just now" does not stay true: the lines' times are brought up to date with every state, and by the page once
    /// a minute while it shows (an idle service sends no state).
    /// </summary>
    public void RefreshTimes()
    {
        foreach (var line in Activity)
        {
            line.RefreshWhen();
        }
    }

    [RelayCommand]
    private Task SyncNowAsync() => TryAsync(() => Service.CallAsync(Methods.SyncNow));

    [RelayCommand]
    private void GoToFolders()
    {
        if (Pages.OfType<FoldersViewModel>().FirstOrDefault() is { } folders)
        {
            navigate(folders);
            folders.StartAddingCommand.Execute(null);
        }
    }
}
