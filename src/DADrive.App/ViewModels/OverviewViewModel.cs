// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App.ViewModels;

/// <summary>One line of the activity list.</summary>
/// <param name="folder">The sync folder it is in, when known: to say where it came from and where it went.</param>
public sealed partial class ActivityItemViewModel(ActivityInfo info, FolderInfo? folder = null) : ObservableObject
{
    /// <summary>What the line was made from: while the service says the same, the line stays as it is.</summary>
    internal ActivityInfo Info { get; } = info;

    public string Name { get; } = info.Name;

    /// <summary>The folder it is in, beside what was done; for a move, where to is said with it, and this is empty.</summary>
    public string Folder { get; } = info.Direction is TransferDirection.MoveOnDrive or TransferDirection.MoveHere || string.IsNullOrEmpty(info.Folder) ? string.Empty : info.Folder;

    public string Icon { get; } = info.Direction switch
    {
        TransferDirection.Upload or TransferDirection.Download when info.IsFolder => "FolderIcon",
        TransferDirection.Upload => "UploadIcon",
        TransferDirection.Download => "DownloadIcon",
        TransferDirection.RemoveFromDrive or TransferDirection.RemoveHere => "TrashIcon",
        TransferDirection.MoveOnDrive or TransferDirection.MoveHere => "FolderIcon",
        TransferDirection.Matched or TransferDirection.Unchanged => "CheckIcon",
        _ => "SyncIcon",
    };

    /// <summary>For a folder under way from the Drive page: how far the large file in it is. Else empty.</summary>
    public string FileWhat { get; } = info.Status == ActivityStatus.InProgress ? TransferText.FileOf(info.Direction, info.Transfer?.Folder) : string.Empty;

    public string What { get; } = WhatOf(info) + (info is { IsFolder: false, Size: > 0 } && info.Transfer?.File is null && info.Direction is TransferDirection.Upload or TransferDirection.Download
        ? " · " + Desktop.Bytes(info.Size)
        : string.Empty);

    /// <summary>
    /// Where it came from and where it went: "~/Documents/Work/2019 → Drive: Work/2019" for one sent up, the other way for
    /// one brought down, the one place for a removal or a move (which says from where itself). The folder inside the sync
    /// folder alone where the sync folder is not known.
    /// </summary>
    public string Route { get; } = RouteOf(info, folder);

    internal static string RouteOf(ActivityInfo info, FolderInfo? folder)
    {
        if (info.Transfer is { } started)
        {
            var place = started.Here is { Length: > 0 } local ? Desktop.Home(local.Length > 1 ? local.TrimEnd('/') : local) : null;

            return place is null ? started.There
                : info.Direction == TransferDirection.Upload ? $"{place} → {started.There}"
                : $"{started.There} → {place}";
        }

        var inside = string.IsNullOrEmpty(info.Folder) ? string.Empty : "/" + info.Folder.Replace(System.IO.Path.DirectorySeparatorChar, '/');
        if (folder is null)
        {
            return info.Direction is TransferDirection.MoveOnDrive or TransferDirection.MoveHere ? string.Empty : info.Folder;
        }

        var here = Desktop.Home(folder.LocalPath.TrimEnd('/')) + inside;
        var drive = "Drive: " + folder.RemoteFolderName + inside;

        return info.Direction switch
        {
            TransferDirection.Upload => $"{here} → {drive}",
            TransferDirection.Download => $"{drive} → {here}",
            TransferDirection.RemoveFromDrive or TransferDirection.MoveOnDrive => drive,
            TransferDirection.RemoveHere or TransferDirection.MoveHere => here,
            TransferDirection.Matched or TransferDirection.Unchanged => $"{here} ⇄ {drive}",
            _ => here,
        };
    }

    private static string WhatOf(ActivityInfo info) => (info.Direction, info.Status) switch
    {
        (_, ActivityStatus.Failed) => "Failed: " + (info.Error ?? "unknown error"),
        (_, ActivityStatus.Cancelled) when info.Transfer is not null => info.Error is { Length: > 0 } note ? "Stopped. " + note : "Stopped",
        _ when info.Transfer?.Said is { Length: > 0 } said => said,
        (_, ActivityStatus.InProgress) when info.Transfer?.File is { TotalBytes: >= TransferText.SaidFrom } file => TransferText.File(info.Direction, info.Progress, file),
        (_, ActivityStatus.InProgress) when info.Transfer?.Folder is { } folder => TransferText.Folder(info.Direction, folder),
        (TransferDirection.Upload, ActivityStatus.Done) when info is { Transfer: not null, NewVersion: false } => "Uploaded",
        (TransferDirection.Download, ActivityStatus.Done) when info is { Transfer: not null, NewVersion: false } => "Downloaded",
        (TransferDirection.Matched, _) => "Already on the Drive and the same: nothing sent",
        (TransferDirection.Unchanged, _) => "Written over with the same content: nothing sent",
        (TransferDirection.Upload, ActivityStatus.Done) when info.IsFolder => "Folder created on the Drive",
        (TransferDirection.Download, ActivityStatus.Done) when info.IsFolder => "Folder created here",
        (_, ActivityStatus.Skipped) => "Skipped",
        (_, ActivityStatus.Cancelled) => "Cancelled",
        (TransferDirection.Download, ActivityStatus.Done) when info.ShownOnly => info.NewVersion ? "A new version on the Drive, shown here: not downloaded" : "New on the Drive, shown here: not downloaded",
        (TransferDirection.Download, _) when info.ShownOnly => "Showing here",
        (TransferDirection.Upload, ActivityStatus.Done) => info.NewVersion ? "Uploaded a new version" : "Uploaded, new on the Drive",
        (TransferDirection.Download, ActivityStatus.Done) => info.NewVersion ? "Downloaded a new version" : "Downloaded, new here",
        (TransferDirection.RemoveFromDrive, ActivityStatus.Done) => "Moved to the Drive's trash, as it was removed here",
        (TransferDirection.RemoveHere, ActivityStatus.Done) => "Moved to the Trash here: it is gone from this folder on the Drive",
        (TransferDirection.MoveOnDrive or TransferDirection.MoveHere, ActivityStatus.Done) => Moved(info, done: true),
        (_, ActivityStatus.Done) => "Done",
        (TransferDirection.Upload, ActivityStatus.Waiting) => info.NewVersion ? "Waiting to upload a new version" : "Waiting to upload",
        (TransferDirection.Download, ActivityStatus.Waiting) => info.NewVersion ? "Waiting to download a new version" : "Waiting to download",
        (TransferDirection.Upload, _) => info.NewVersion ? "Uploading a new version" : "Uploading",
        (TransferDirection.Download, _) => info.NewVersion ? "Downloading a new version" : "Downloading",
        (TransferDirection.RemoveFromDrive, _) => "Moving to the Drive's trash",
        (TransferDirection.RemoveHere, _) => "Moving to the Trash",
        (TransferDirection.MoveOnDrive or TransferDirection.MoveHere, _) => Moved(info, done: false),
        _ => "Working",
    };

    /// <summary>
    /// A move or a rename, said with where from and where to: "Moved here, as on the Drive: from “Documents” to
    /// “Archive”". (A move was "Done" beside its new folder, and what had happened was not clear.)
    /// </summary>
    internal static string Moved(ActivityInfo info, bool done)
    {
        var where = info.Direction == TransferDirection.MoveOnDrive ? "on the Drive, as here" : "here, as on the Drive";
        var renamed = info.OldName is { Length: > 0 } oldName && oldName != info.Name;
        var moved = info.OldFolder is { } oldFolder && oldFolder != info.Folder;
        var what = (moved, renamed) switch
        {
            (true, true) => done ? "Moved and renamed" : "Moving and renaming",
            (false, true) => done ? "Renamed" : "Renaming",
            _ => done ? "Moved" : "Moving",
        };

        return (moved, renamed) switch
        {
            (true, true) => $"{what} {where}: from “{FolderName(info.OldFolder)}/{info.OldName}” to “{FolderName(info.Folder)}”",
            (false, true) => $"{what} {where}: from “{info.OldName}”",
            (true, false) => $"{what} {where}: from “{FolderName(info.OldFolder)}” to “{FolderName(info.Folder)}”",
            _ => $"{what} {where}",
        };

        static string FolderName(string? folder) => string.IsNullOrEmpty(folder) ? "the folder's top" : folder;
    }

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

        // Of the sync folders' work alone: a transfer started on the Drive page is not being synced.
        var inProgress = state.Activity.Count(a => a.Transfer is null && a.Status is ActivityStatus.InProgress or ActivityStatus.Waiting);
        var missing = state.Folders.Count(f => f.Status is FolderStatus.Missing);
        var incomplete = state.Folders.Count(f => f.Status is FolderStatus.Incomplete);

        // What the folders that are syncing have left between them. (The transfers running now are a dozen at most,
        // however many items wait behind them: they say what is being done, not how much there is to do.)
        var syncing = state.Folders.Where(f => f is { Status: FolderStatus.Syncing, ItemsLeft: > 0 }).ToList();
        int? left = syncing.Count > 0 ? syncing.Sum(f => Math.Min(f.ItemsLeft!.Value, FolderInfo.MostItemsCounted)) : null;
        var uncounted = syncing.Any(f => f.ItemsLeft >= FolderInfo.MostItemsCounted);
        int? toSync = syncing.Count > 0 && !uncounted ? syncing.Sum(f => Math.Max(f.ItemsToSync ?? 0, f.ItemsLeft!.Value)) : null;
        var leftText = left is { } n ? SyncProgress.Left(uncounted ? FolderInfo.MostItemsCounted : n) : null;

        var paused = MainWindowViewModel.PausedAmongUpToDate(state);
        HeadlineTone = StatusTones.Of(paused > 0 ? OverallStatus.Paused : state.Status);
        (Headline, HeadlineIcon) = state.Status switch
        {
            OverallStatus.NotSyncing => ("No folders are being synced yet", "InfoIcon"),
            OverallStatus.Starting => ("Getting ready…", "SyncIcon"),
            OverallStatus.UpToDate when paused > 0 => (MainWindowViewModel.PartlyPaused(state.Folders.Count - paused, paused), "PauseIcon"),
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
            OverallStatus.NeedsAttention when state.Problem is null && state.Archives?.Any(a => a.Archive is { Copy: not ArchiveCopy.There }) == true => "The copy of an archive is no longer where it was on your Drive. See Archive.",
            OverallStatus.NeedsAttention => state.Problem ?? "Something needs your attention.",
            OverallStatus.Syncing when inProgress == 0 && MainWindowViewModel.IsOnlyChecking(state) => "Nothing to sync so far: DA Drive is reading your folders and the Drive's latest changes, and syncs whatever it finds.",
            OverallStatus.Syncing when inProgress > 0 => inProgress == 1 ? "1 item is being synced right now." : $"{inProgress} items are being synced right now.",
            OverallStatus.UpToDate when paused > 0 => paused == 1
                ? "Nothing in the paused folder is being synced. Resume it on the Folders page."
                : "Nothing in the paused folders is being synced. Resume them on the Folders page.",
            OverallStatus.Paused => state.Folders.Count == 1
                ? "Nothing in the folder is being synced. Resume it on the Folders page."
                : "Nothing in the folders is being synced. Resume them on the Folders page.",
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

        var folders = state.Folders.ToDictionary(f => f.Id);
        ListSync.Update(Activity, [.. state.Activity.Take(100)], line => line.Info, item => new ActivityItemViewModel(item, folders.GetValueOrDefault(item.FolderId)));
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
