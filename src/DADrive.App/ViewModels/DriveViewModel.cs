// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App.ViewModels;

public sealed partial class DriveItemViewModel(DriveItemInfo info) : ViewModelBase
{
    public DriveItemInfo Info { get; } = info;

    public string Name => Info.Name;

    public bool IsFolder => Info.IsFolder;

    public string Icon => Info.IsFolder ? "FolderIcon" : "FileIcon";

    public string SizeText => Info.IsFolder ? (Info.Encrypted ? "Encrypted" : string.Empty) : Desktop.Bytes(Info.Size);

    public string ModifiedText => Info.Held
        ? "Held, not synced"
        : Info.NotEncrypted
            ? "Not encrypted, not synced"
            : Info.ContentNotOurs
                ? "Changed on the Drive, not synced"
                : Info.ModifiedUtc is { } modified ? modified.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture) : string.Empty;

    /// <summary>Could not be read, or did not check out: shown, marked, and not synced.</summary>
    public bool IsHeld => Info.Held;

    /// <summary>An encrypted folder: its own name is plain, what is in it is encrypted with a key Proton does not have.</summary>
    public bool IsEncrypted => Info.Encrypted;

    /// <summary>
    /// In an encrypted folder, and not made by DA Drive for it (put there in Proton's web app, most often): shown as
    /// the Drive has it, marked, and not synced until it is encrypted into the folder.
    /// </summary>
    public bool IsNotEncrypted => Info.NotEncrypted;

    /// <summary>
    /// In an encrypted folder under a name DA Drive made (one of the user's own files, by its name), with something
    /// else under it than DA Drive put there: shown, marked, not synced, and never taken into the folder.
    /// </summary>
    public bool IsContentNotOurs => Info.ContentNotOurs;

    /// <summary>Not an item DA Drive made for its encrypted folder, one way or the other: handled only by what is made for such items.</summary>
    public bool IsNotOurs => IsNotEncrypted || IsContentNotOurs;

    /// <summary>Marked with a warning: held, or not as DA Drive made it where everything else is.</summary>
    public bool IsMarked => IsHeld || IsNotOurs;

    public bool ShowsFolderIcon => IsFolder && !IsMarked;

    public bool ShowsFileIcon => !IsFolder && !IsMarked;
}

/// <summary>One of the versions the Drive keeps of a file, as a line of the versions list.</summary>
public sealed class VersionItemViewModel(DriveVersionInfo info, string fileName)
{
    public DriveVersionInfo Info { get; } = info;

    public bool IsCurrent => Info.Current;

    /// <summary>An earlier version can be made the newest again; the one the file is now cannot.</summary>
    public bool CanRestore => !Info.Current;

    public string WhenText => (Info.CreatedUtc is { } made ? made.ToLocalTime().ToString("f", System.Globalization.CultureInfo.CurrentCulture) : "Time not known")
        + (Info.Current ? " (the file as it is now)" : string.Empty);

    public string AgoText => Info.CreatedUtc is { } made ? Desktop.Ago(made) : string.Empty;

    public string SizeText => Info.StoredBytes is { } bytes ? Desktop.Bytes(bytes) + " on the Drive" : string.Empty;

    /// <summary>The name a download of this version gets: the file's, with the version's time in it, so that it stands beside the file.</summary>
    public string DownloadName
    {
        get
        {
            var stamp = Info.CreatedUtc is { } made
                ? made.ToLocalTime().ToString("yyyy-MM-dd HH.mm.ss", System.Globalization.CultureInfo.InvariantCulture)
                : "earlier version";
            var extension = System.IO.Path.GetExtension(fileName);
            var stem = System.IO.Path.GetFileNameWithoutExtension(fileName);
            var name = $"{stem} ({stamp}){extension}";

            // A name may be 255 bytes: the stem gives way, the time and the extension stay.
            while (System.Text.Encoding.UTF8.GetByteCount(name) > 255 && stem.Length > 1)
            {
                stem = stem[..^1];
                name = $"{stem.TrimEnd()} ({stamp}){extension}";
            }

            return name;
        }
    }
}

public sealed class TransferItemViewModel(TransferInfo info, IAsyncRelayCommand cancel)
{
    /// <summary>What the line was made from: while the service says the same, the line stays as it is.</summary>
    internal TransferInfo Info { get; } = info;

    public int Id { get; } = info.Id;

    public string Name { get; } = info.Name;

    public string Icon { get; } = info.Direction == TransferDirection.Upload ? "UploadIcon" : "DownloadIcon";

    public string What { get; } = info.Status switch
    {
        ActivityStatus.Done => info.Direction == TransferDirection.Upload ? "Uploaded" : "Downloaded",
        ActivityStatus.Failed => "Failed: " + info.Error,
        ActivityStatus.Cancelled => "Stopped",
        ActivityStatus.Waiting => "Waiting",
        _ => info.Direction == TransferDirection.Upload ? "Uploading…" : "Downloading…",
    };

    public double Progress { get; } = info.Progress * 100;

    public bool InProgress { get; } = info.Status == ActivityStatus.InProgress;

    public bool Failed { get; } = info.Status == ActivityStatus.Failed;

    /// <summary>Running or waiting: it can still be stopped.</summary>
    public bool CanCancel { get; } = info.Status is ActivityStatus.InProgress or ActivityStatus.Waiting;

    public IAsyncRelayCommand Cancel { get; } = cancel;
}

/// <summary>
/// Browsing the Drive without syncing it: open folders, make one, rename, move, move to the trash, upload and
/// download single files.
/// </summary>
public sealed partial class DriveViewModel : PageViewModel
{
    /// <summary>
    /// How long a change on the Drive is waited for: longer than the service gives it (a minute), so that one taking a
    /// while is never reported as failed and then done.
    /// </summary>
    internal static readonly TimeSpan ChangeLimit = TimeSpan.FromSeconds(75);

    public DriveViewModel(IServiceClient service, Action<string> report)
        : base(service, report)
    {
        MovePicker = new RemoteFolderPickerViewModel(service, report);
    }

    public override string Title => "Drive";

    public override string Icon => "CloudIcon";

    public ObservableCollection<Crumb> Path { get; } = [];

    public ObservableCollection<DriveItemViewModel> Items { get; } = [];

    public ObservableCollection<TransferItemViewModel> Transfers { get; } = [];

    public RemoteFolderPickerViewModel MovePicker { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(SelectedIsFile), nameof(SelectedIsNotEncrypted), nameof(SelectedIsOwnFile), nameof(SelectedIsOwn), nameof(SelectedCanMove), nameof(NotEncryptedText), nameof(ShowsNotEncrypted))]
    public partial DriveItemViewModel? Selected { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    /// <summary>How far reading the folder has got, while it is read.</summary>
    [ObservableProperty]
    public partial string LoadingText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial bool HasTransfers { get; set; }

    /// <summary>What the inline box at the top is for: "", "new-folder", "rename", "trash", "move" or "versions".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNaming), nameof(IsConfirmingTrash), nameof(IsMoving), nameof(IsShowingVersions), nameof(IsConfirmingEncrypt), nameof(IsPrompting), nameof(ShowsNotEncrypted))]
    public partial string Mode { get; set; } = string.Empty;

    /// <summary>The versions the Drive keeps of <see cref="Target"/>, the newest first.</summary>
    public ObservableCollection<VersionItemViewModel> Versions { get; } = [];

    [ObservableProperty]
    public partial bool IsLoadingVersions { get; set; }

    /// <summary>The version asked to be made the newest again, until that is confirmed or left.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConfirmingRestore), nameof(RestoreQuestion))]
    public partial VersionItemViewModel? RestoreCandidate { get; set; }

    public bool IsShowingVersions => Mode == "versions";

    public bool IsConfirmingRestore => RestoreCandidate is not null;

    public string VersionsHeading => Target is { } item ? $"Versions of \"{DisplayText.Safe(item.Name)}\"" : "Versions";

    public string RestoreQuestion => RestoreCandidate is { } version && Target is { } item
        ? $"Make the version of {version.WhenText} the newest version of \"{DisplayText.Safe(item.Name)}\" again? It is put on your Drive as a new version: the ones since stay, so this can be undone. In a synced folder the file on this computer changes too."
        : string.Empty;

    /// <summary>
    /// The item the open prompt is about, taken when it opened: what is confirmed is what the prompt named, whatever
    /// is selected by then.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TrashQuestion), nameof(MoveHeading), nameof(VersionsHeading), nameof(RestoreQuestion), nameof(EncryptQuestion))]
    public partial DriveItemViewModel? Target { get; set; }

    /// <summary>The folder a new folder goes into: the one shown when it was asked for.</summary>
    private string _targetFolderId = string.Empty;

    public bool IsPrompting => Mode.Length > 0;

    public string TrashQuestion => Target switch
    {
        null => string.Empty,
        { IsNotOurs: true } item => $"Move \"{DisplayText.Safe(item.Name)}\" to your Drive's trash? It can be restored from there. It was never synced, so nothing changes on your computers.",
        var item => $"Move \"{DisplayText.Safe(item.Name)}\" to your Drive's trash? It can be restored from there. If it is in a synced folder, it is also moved to this computer's Trash.",
    };

    public string MoveHeading => Target switch
    {
        null => "Move to:",
        { IsNotEncrypted: true } item => $"Move \"{DisplayText.Safe(item.Name)}\" out of the encrypted folder, as it is, to a folder that is not encrypted:",
        var item => $"Move \"{DisplayText.Safe(item.Name)}\" to:",
    };

    /// <summary>What the folder to be taken in holds, counted on the Drive when the question was asked; null for a file.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EncryptQuestion))]
    public partial NotEncryptedSurvey? EncryptSurvey { get; set; }

    /// <summary>Asked before an item DA Drive did not make is taken into the encrypted folder: from then on it is synced to every computer.</summary>
    public string EncryptQuestion => Target is { } item
        ? $"Encrypt \"{DisplayText.Safe(item.Name)}\" into this folder? DA Drive reads it as it is on your Drive, puts it here encrypted under the same name"
            + (item.IsFolder && EncryptSurvey is { } holds
                ? $", with everything in it ({Counted(holds.Files, "file")} and {Counted(holds.Folders - 1, "folder")}, {Desktop.Bytes(holds.Bytes)}),"
                : string.Empty)
            + " and moves what is not encrypted to your Drive's trash. From then on it is synced to every computer that syncs this folder. Do this only for something you put there yourself: it is how something DA Drive did not make gets into the folder."
        : string.Empty;

    private static string Counted(int count, string what) => count == 1 ? $"1 {what}" : $"{count} {what}s";

    /// <summary>What the selected item is, when it is one DA Drive did not make, and what can be done about it.</summary>
    public string NotEncryptedText => Selected switch
    {
        { IsContentNotOurs: true } item =>
            $"\"{DisplayText.Safe(item.Name)}\" has the name of one of your files, but what is on the Drive under it is not what DA Drive put there: it does not open with the folder's key. "
            + "It is not synced, and your copies on your computers stay as they are. It cannot be taken into the folder. Download what is there to look at it, or move it to the trash.",
        { IsNotEncrypted: true } item =>
            $"\"{DisplayText.Safe(item.Name)}\" was not made by DA Drive: it was put into this encrypted folder some other way (uploaded or renamed in Proton's web app, most likely). "
            + "It is here as Proton has it, not encrypted with the folder's key like the rest, and it is not synced to any computer. "
            + (item.IsFolder
                ? "Encrypt it into the folder to have it synced, move it out to a folder that is not encrypted, or move it to the trash."
                : "Encrypt it into the folder to have it synced, download it, move it out to a folder that is not encrypted, or move it to the trash."),
        _ => string.Empty,
    };

    /// <summary>The words above are shown while such an item is selected and nothing else is being asked.</summary>
    public bool ShowsNotEncrypted => Selected is { IsNotOurs: true } && !IsPrompting;

    [ObservableProperty]
    public partial string NameInput { get; set; } = string.Empty;

    public bool HasSelection => Selected is not null;

    public bool SelectedIsFile => Selected is { IsFolder: false };

    /// <summary>The selected item is in an encrypted folder and was not made by DA Drive for it.</summary>
    public bool SelectedIsNotEncrypted => Selected is { IsNotEncrypted: true };

    /// <summary>An item like any other: one that can be renamed. (One DA Drive did not make is renamed where it was made.)</summary>
    public bool SelectedIsOwn => Selected is { IsNotOurs: false };

    /// <summary>A file like any other: one whose versions DA Drive can read.</summary>
    public bool SelectedIsOwnFile => Selected is { IsFolder: false, IsNotOurs: false };

    /// <summary>Anything but an item with one of the user's own names and something else under it: that one stays where it is.</summary>
    public bool SelectedCanMove => Selected is { IsContentNotOurs: false };

    public bool IsConfirmingEncrypt => Mode == "encrypt";

    public bool IsNaming => Mode is "new-folder" or "rename";

    public bool IsConfirmingTrash => Mode == "trash";

    public bool IsMoving => Mode == "move";

    public string CurrentId => Path.Count > 0 ? Path[^1].Id : string.Empty;

    public override async Task ShownAsync()
    {
        if (Path.Count == 0)
        {
            try
            {
                var root = await Service.CallAsync<string>(Methods.DriveRoot);

                // Unless the page was opened at a place meanwhile (ShowAsync).
                if (Path.Count == 0)
                {
                    Path.Add(new Crumb(root!, "My files"));
                }
            }
            catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
            {
                Report(ex.Message);

                return;
            }
        }

        await LoadAsync();
    }

    public override void Update(ServiceState state)
    {
        if (!state.Account.SignedIn)
        {
            // Signed out: nothing of the account before is left for the next, a question half asked included.
            _loading?.Cancel();
            Path.Clear();
            Items.Clear();
            Selected = null;
            CancelMode();
        }

        // Running and failed ones first, so that a failure is never pushed out of sight by those after it.
        var shown = state.Transfers
            .OrderBy(t => t.Status switch { ActivityStatus.InProgress => 0, ActivityStatus.Waiting => 1, ActivityStatus.Failed => 2, _ => 3 })
            .ThenByDescending(t => t.Id)
            .Take(TransfersShown)
            .ToList();
        ListSync.Update(
            Transfers,
            shown,
            line => line.Info,
            transfer => new TransferItemViewModel(transfer, new AsyncRelayCommand(() => TryAsync(() => Service.CallAsync(Methods.CancelTransfer, new TransferIdRequest(transfer.Id))))));

        // An item taken into its encrypted folder is under another name on the Drive now (and the old one gone): shown.
        if (_takingIn.Count > 0)
        {
            var ended = _takingIn.Where(id => state.Transfers.FirstOrDefault(t => t.Id == id) is not { Status: ActivityStatus.InProgress or ActivityStatus.Waiting }).ToList();
            _takingIn.ExceptWith(ended);
            if (ended.Count > 0 && Path.Count > 0 && !IsPrompting)
            {
                _ = LoadAsync();
            }
        }

        HasTransfers = Transfers.Count > 0;
        MoreTransfers = state.Transfers.Count > TransfersShown ? $"and {state.Transfers.Count - TransfersShown} more" : null;
        CanClearTransfers = state.Transfers.Any(t => t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting));
    }

    private const int TransfersShown = 8;

    [ObservableProperty]
    public partial string? MoreTransfers { get; set; }

    [ObservableProperty]
    public partial bool CanClearTransfers { get; set; }

    [RelayCommand]
    private Task ClearTransfersAsync() => TryAsync(() => Service.CallAsync(Methods.ClearTransfers));

    /// <summary>Uploads a file chosen in the file dialog into the folder that was shown when the dialog opened.</summary>
    public Task UploadAsync(string localPath, string folderId) =>
        TryAsync(() => Service.CallAsync(Methods.Upload, new UploadRequest(localPath, folderId)));

    /// <summary>
    /// Downloads a file to the place and under the name chosen in the save dialog. The file is the one that was
    /// selected when the dialog opened: the page may have moved on by the time it closes.
    /// </summary>
    public Task DownloadAsync(DriveItemViewModel item, string localPath) => item is { IsFolder: false } && PlaceOf(localPath) is var (folder, name)
        ? TryAsync(() => Service.CallAsync(item.IsNotOurs ? Methods.DownloadNotEncrypted : Methods.Download, new DownloadRequest(item.Info.Id, name, folder)))
        : Task.CompletedTask;

    /// <summary>
    /// Opens the page at a folder on the Drive, with an item in it selected: where a sync folder's card sends the user
    /// to see an item it tells of.
    /// </summary>
    public async Task ShowAsync(string folderId, string itemId)
    {
        DrivePathInfo? path = null;
        if (!await TryAsync(async () => path = await Service.CallAsync<DrivePathInfo>(Methods.DrivePath, new RemoteIdRequest(folderId), ChangeLimit)) || path is not { Folders.Count: > 0 })
        {
            return;
        }

        CancelMode();
        Path.Clear();
        foreach (var place in path.Folders)
        {
            Path.Add(new Crumb(place.Id, place.Name));
        }

        if (await LoadAsync() && CurrentId == folderId)
        {
            Selected = Items.FirstOrDefault(i => i.Info.Id == itemId);
            if (Selected is null)
            {
                Report("That item is no longer in this folder.");
            }
        }
    }

    /// <summary>The transfers that take an item into its encrypted folder: when one ends, the folder shown is read again.</summary>
    private readonly HashSet<int> _takingIn = [];

    [RelayCommand]
    private async Task StartEncryptAsync()
    {
        if (Selected is not { IsNotEncrypted: true } item)
        {
            return;
        }

        // A folder is counted on the Drive first: the question says how much the yes is for, and only that is taken in.
        NotEncryptedSurvey? survey = null;
        if (item.IsFolder
            && (!await TryAsync(async () => survey = await Service.CallAsync<NotEncryptedSurvey>(Methods.SurveyNotEncrypted, new RemoteIdRequest(item.Info.Id), ChangeLimit)) || survey is null))
        {
            return;
        }

        if (survey is { TooMany: true })
        {
            Report($"\"{DisplayText.Safe(item.Name)}\" holds too much to be taken into the encrypted folder on one yes. Move it out to a folder that is not encrypted instead.");

            return;
        }

        if (!ReferenceEquals(Selected, item) || IsPrompting)
        {
            return;
        }

        Target = item;
        EncryptSurvey = survey;
        Mode = "encrypt";
    }

    [RelayCommand]
    private async Task ConfirmEncryptAsync()
    {
        if (Target is not { IsNotEncrypted: true } item)
        {
            return;
        }

        int? transfer = null;
        if (await TryAsync(async () => transfer = await Service.CallAsync<int>(Methods.EncryptIntoFolder, new NotEncryptedRequest(item.Info.Id, item.Name, EncryptSurvey), ChangeLimit)))
        {
            if (transfer is { } id)
            {
                _takingIn.Add(id);
            }

            CancelMode();
        }
    }

    /// <summary>The folder and the name of a path chosen in the save dialog; nothing if it is not a file's path.</summary>
    private static (string Folder, string Name)? PlaceOf(string localPath)
    {
        var folder = System.IO.Path.GetDirectoryName(localPath);
        var name = System.IO.Path.GetFileName(localPath);

        return string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(name) ? null : (folder, name);
    }

    [RelayCommand]
    private async Task OpenAsync(DriveItemViewModel? item)
    {
        if (item is { IsFolder: true })
        {
            var crumb = new Crumb(item.Info.Id, item.Name);
            Path.Add(crumb);

            // A folder that cannot be read is not left shown, empty: an upload or a move would go into it.
            if (!await LoadAsync() && Path.Count > 1 && Path[^1] == crumb)
            {
                Path.RemoveAt(Path.Count - 1);
                await LoadAsync();
            }
        }
    }

    [RelayCommand]
    private async Task GoToAsync(Crumb crumb)
    {
        while (Path.Count > 1 && Path[^1] != crumb)
        {
            Path.RemoveAt(Path.Count - 1);
        }

        await LoadAsync();
    }

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync();

    [RelayCommand]
    private void StartNewFolder()
    {
        NameInput = string.Empty;
        _targetFolderId = CurrentId;
        Mode = "new-folder";
    }

    [RelayCommand]
    private void StartRename()
    {
        if (Selected is { IsNotOurs: false } item)
        {
            Target = item;
            NameInput = item.Name;
            Mode = "rename";
        }
    }

    [RelayCommand]
    private void StartTrash()
    {
        if (Selected is { } item)
        {
            Target = item;
            Mode = "trash";
        }
    }

    [RelayCommand]
    private async Task StartMoveAsync()
    {
        if (Selected is { IsContentNotOurs: false } item)
        {
            Target = item;
            Mode = "move";
            await MovePicker.StartAsync();
        }
    }

    /// <summary>Shows the versions the Drive keeps of the selected file.</summary>
    [RelayCommand]
    private async Task StartVersionsAsync()
    {
        if (Selected is not { IsFolder: false, IsNotOurs: false } item)
        {
            return;
        }

        Target = item;
        Versions.Clear();
        RestoreCandidate = null;
        Mode = "versions";
        IsLoadingVersions = true;
        try
        {
            IReadOnlyList<DriveVersionInfo>? listed = null;
            if (await TryAsync(async () => listed = await Service.CallAsync<List<DriveVersionInfo>>(Methods.ListVersions, new RemoteIdRequest(item.Info.Id), ChangeLimit)) && listed is not null)
            {
                // Still the same question: the prompt may have been closed, or opened for another file, meanwhile.
                if (Mode == "versions" && ReferenceEquals(Target, item))
                {
                    foreach (var version in listed)
                    {
                        Versions.Add(new VersionItemViewModel(version, item.Name));
                    }
                }
            }
            else if (Mode == "versions" && ReferenceEquals(Target, item))
            {
                CancelMode();
            }
        }
        finally
        {
            IsLoadingVersions = false;
        }
    }

    /// <summary>
    /// Downloads one version of a file to the place and under the name chosen in the save dialog (which offers
    /// <see cref="VersionItemViewModel.DownloadName"/>). The file is the one whose versions were shown when the dialog opened.
    /// </summary>
    public Task DownloadVersionAsync(DriveItemViewModel item, VersionItemViewModel version, string localPath) => PlaceOf(localPath) is var (folder, name)
        ? TryAsync(() => Service.CallAsync(Methods.DownloadVersion, new VersionDownloadRequest(item.Info.Id, version.Info.Id, name, folder)))
        : Task.CompletedTask;

    [RelayCommand]
    private void AskToRestore(VersionItemViewModel? version) => RestoreCandidate = version is { CanRestore: true } ? version : null;

    [RelayCommand]
    private void CancelRestore() => RestoreCandidate = null;

    [RelayCommand]
    private async Task ConfirmRestoreAsync()
    {
        if (Target is { } item && RestoreCandidate is { } version
            && await TryAsync(() => Service.CallAsync(Methods.RestoreVersion, new VersionRestoreRequest(item.Info.Id, version.Info.Id, item.Name))))
        {
            CancelMode();
        }
    }

    [RelayCommand]
    private void CancelMode()
    {
        Mode = string.Empty;
        Target = null;
        EncryptSurvey = null;
        RestoreCandidate = null;
        Versions.Clear();
    }

    [RelayCommand]
    private async Task ConfirmNameAsync()
    {
        var name = NameInput.Trim();
        if (name.Length == 0)
        {
            return;
        }

        var folderId = _targetFolderId;
        var ok = Mode == "new-folder"
            ? await TryAsync(() => Service.CallAsync(Methods.CreateDriveFolder, new CreateFolderRequest(folderId, name), ChangeLimit))
            : Target is { } item && await TryAsync(() => Service.CallAsync(Methods.RenameDriveItem, new RenameRequest(item.Info.Id, name), ChangeLimit));

        if (ok)
        {
            CancelMode();
            await LoadAsync();
        }
    }

    [RelayCommand]
    private async Task ConfirmTrashAsync()
    {
        if (Target is { } item && await TryAsync(() => Service.CallAsync(item.IsNotOurs ? Methods.TrashNotEncrypted : Methods.TrashDriveItem, new RemoteIdRequest(item.Info.Id), ChangeLimit)))
        {
            CancelMode();
            await LoadAsync();
        }
    }

    [RelayCommand]
    private async Task ConfirmMoveAsync()
    {
        if (Target is { } item && await TryAsync(() => Service.CallAsync(item.IsNotEncrypted ? Methods.MoveNotEncryptedOut : Methods.MoveDriveItem, new MoveRequest(item.Info.Id, MovePicker.CurrentId), ChangeLimit)))
        {
            CancelMode();
            await LoadAsync();
        }
    }

    /// <summary>Stops reading the folder shown; what came so far stays.</summary>
    [RelayCommand]
    private void StopLoading()
    {
        _loading?.Cancel();
        IsLoading = false;
    }

    private CancellationTokenSource? _loading;

    /// <summary>
    /// Reads the folder shown, showing items as they come. A folder left before it is read is let go of, and nothing it
    /// sends after that is shown. False if it could not be read.
    /// </summary>
    private async Task<bool> LoadAsync()
    {
        if (Path.Count == 0)
        {
            return true;
        }

        _loading?.Cancel();
        var loading = _loading = new CancellationTokenSource();

        IsLoading = true;
        IsEmpty = false;
        LoadingText = "Reading the folder…";
        OnPropertyChanged(nameof(CurrentId));
        Items.Clear();
        Selected = null;

        try
        {
            var problem = await DriveListing.ReadAsync(
                Service,
                CurrentId,
                items =>
                {
                    if (loading != _loading)
                    {
                        return;
                    }

                    foreach (var item in items)
                    {
                        Items.Add(new DriveItemViewModel(item));
                    }

                    LoadingText = $"Reading the folder… {Items.Count} items so far";
                },
                loading.Token);

            if (loading != _loading)
            {
                return true;
            }

            // Folders first, then by name, once all has come: sorting as items come would move the list under the pointer.
            var sorted = Items.OrderByDescending(i => i.IsFolder).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            Items.Clear();
            foreach (var item in sorted)
            {
                Items.Add(item);
            }

            IsEmpty = Items.Count == 0 && problem is null;
            if (problem is not null)
            {
                Report(problem);
            }
        }
        catch (OperationCanceledException)
        {
            // Left, or stopped.
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            if (loading == _loading)
            {
                Report(ex.Message);
            }

            return false;
        }
        finally
        {
            if (loading == _loading)
            {
                IsLoading = false;
            }
        }

        return true;
    }
}
