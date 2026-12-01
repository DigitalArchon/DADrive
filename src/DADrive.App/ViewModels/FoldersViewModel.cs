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

    public string PauseLabel => Info.Paused ? "Resume" : "Pause";

    public string StatusText => Info.Status switch
    {
        FolderStatus.UpToDate => "Up to date",
        FolderStatus.Syncing => "Syncing…",
        FolderStatus.Starting => "Starting…",
        FolderStatus.Paused => "Paused",
        FolderStatus.Missing => "Missing",
        FolderStatus.Failed => "Problem",
        _ => "Stopped",
    };

    public string StatusIcon => Info.Status switch
    {
        FolderStatus.UpToDate => "CheckIcon",
        FolderStatus.Syncing or FolderStatus.Starting => "SyncIcon",
        FolderStatus.Paused => "PauseIcon",
        _ => "WarningIcon",
    };

    [ObservableProperty]
    public partial bool IsConfirmingRemove { get; set; }

    [RelayCommand]
    private void Open() => Desktop.Open(Info.LocalPath);

    [RelayCommand]
    private Task TogglePauseAsync() => owner.SetPausedAsync(Info.Id, !Info.Paused);

    [RelayCommand]
    private void AskToRemove() => IsConfirmingRemove = true;

    [RelayCommand]
    private void CancelRemove() => IsConfirmingRemove = false;

    [RelayCommand]
    private Task RemoveAsync() => owner.RemoveAsync(Info.Id);

    [RelayCommand]
    private Task AskAgainAsync() => owner.AskAgainAsync(Info.Id);
}

/// <summary>The sync folders, and adding one: a local folder, a Drive folder, and a look at what will happen.</summary>
public sealed partial class FoldersViewModel : PageViewModel
{
    public FoldersViewModel(IServiceClient service, Action<string> report)
        : base(service, report)
    {
        Picker = new RemoteFolderPickerViewModel(service, report);
    }

    public override string Title => "Folders";

    public override string Icon => "FolderIcon";

    public ObservableCollection<FolderItemViewModel> Folders { get; } = [];

    public RemoteFolderPickerViewModel Picker { get; }

    [ObservableProperty]
    public partial bool HasFolders { get; set; }

    /// <summary>0: not adding; 1: choose the local folder; 2: choose the Drive folder; 3: confirm.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAdding), nameof(IsStep1), nameof(IsStep2), nameof(IsStep3))]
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

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    public bool IsAdding => Step > 0;

    public bool IsStep1 => Step == 1;

    public bool IsStep2 => Step == 2;

    public bool IsStep3 => Step == 3;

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
        }

        var confirming = Folders.Where(f => f.IsConfirmingRemove).Select(f => f.Info.Id).ToHashSet();

        Folders.Clear();
        foreach (var folder in state.Folders)
        {
            Folders.Add(new FolderItemViewModel(folder, this) { IsConfirmingRemove = confirming.Contains(folder.Id) });
        }

        HasFolders = Folders.Count > 0;
    }

    internal Task AskAgainAsync(int id) => TryAsync(() => Service.CallAsync(Methods.AskAgain, new FolderIdRequest(id)));

    internal Task SetPausedAsync(int id, bool paused) => TryAsync(() => Service.CallAsync(Methods.SetFolderPaused, new FolderPausedRequest(id, paused)));

    internal Task RemoveAsync(int id) => TryAsync(() => Service.CallAsync(Methods.RemoveFolder, new FolderIdRequest(id)));

    [RelayCommand]
    private void StartAdding()
    {
        LocalPath = string.Empty;
        PreviewText = null;
        PreviewProblem = null;
        CanAdd = false;
        Step = 1;
    }

    [RelayCommand]
    private void CancelAdding() => Step = 0;

    [RelayCommand]
    private void Back() => Step = Math.Max(1, Step - 1);

    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private async Task NextAsync()
    {
        if (Step == 1)
        {
            Step = 2;
            await Picker.StartAsync();
        }
        else if (Step == 2)
        {
            Step = 3;
            await PreviewAsync();
        }
    }

    private bool CanGoNext() => Step != 1 || LocalPath.Trim().Length > 0;

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private async Task AddAsync()
    {
        IsBusy = true;
        try
        {
            if (await TryAsync(() => Service.CallAsync(Methods.AddFolder, new FolderRequest(LocalPath.Trim(), Picker.CurrentId, Picker.CurrentName), TimeSpan.FromSeconds(90))))
            {
                Step = 0;
            }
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
            var preview = await Service.CallAsync<FolderPreview>(Methods.PreviewFolder, new FolderRequest(LocalPath.Trim(), Picker.CurrentId, Picker.CurrentName), TimeSpan.FromSeconds(90));
            if (preview!.Problem is { } problem)
            {
                PreviewProblem = problem;

                return;
            }

            var local = preview.LocalItems == 0 ? "is empty" : $"has {(preview.LocalCountCapped ? "more than " : string.Empty)}{preview.LocalItems} item{(preview.LocalItems == 1 ? string.Empty : "s")}";
            var remote = preview.RemoteItems == 0 ? "is empty" : $"has {(preview.RemoteCountCapped ? "at least " : string.Empty)}{preview.RemoteItems} item{(preview.RemoteItems == 1 ? string.Empty : "s")} at its top level";

            PreviewText = $"The local folder {local}, and \"{DisplayText.Name(Picker.CurrentName)}\" on your Drive {remote}. "
                + (preview.LocalItems > 0 && preview.RemoteItems > 0
                    ? "They will be merged: nothing is deleted on either side, and where both have a file of the same name, both versions are kept."
                    : "Whatever is on one side will be copied to the other.")
                + (preview.SameNames > 0
                    ? $"\n\n{preview.SameNames} name{(preview.SameNames == 1 ? " is" : "s are")} on both sides already. A file in both places is taken for two different files even when it is the same one: the copy here is renamed, with \"Name clash\" in its name, and uploaded, and the Drive's is downloaded beside it. To sync files that are already on your Drive, start from an empty folder here (they are downloaded), or from an empty folder on your Drive (they are uploaded)."
                    : string.Empty);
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
