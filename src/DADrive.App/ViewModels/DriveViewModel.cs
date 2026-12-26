// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App.ViewModels;

/// <param name="inTrash">The item is shown as one in the Drive's trash: when it went there and where it was, not its state in a folder.</param>
public sealed partial class DriveItemViewModel(DriveItemInfo info, bool inTrash = false) : ViewModelBase
{
    public DriveItemInfo Info { get; } = info;

    public bool InTrash { get; } = inTrash;

    public bool MayHaveThumbnail => !InTrash && !IsFolder && !IsHeld && !IsEncrypted && !IsNotOurs && !Info.InsideEncrypted &&
        System.IO.Path.GetExtension(Name).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".bmp" or ".tiff" or ".tif" or ".avif" or ".heic"
            or ".dng" or ".arw" or ".cr2" or ".cr3" or ".nef" or ".orf" or ".raf" or ".rw2" or ".heif"
            or ".ts" or ".mp4" or ".m4v" or ".mov" or ".mkv" or ".avi" or ".webm" or ".mpeg" or ".mpg" or ".ogv";

    public bool IsVideo => MayHaveThumbnail && System.IO.Path.GetExtension(Name).ToLowerInvariant() is
        ".mp4" or ".m4v" or ".mov" or ".mkv" or ".webm" or ".ts";

    public bool IsPicture => MayHaveThumbnail && !IsVideo &&
        System.IO.Path.GetExtension(Name).ToLowerInvariant() is not (".avi" or ".mpeg" or ".mpg" or ".ogv");

    public bool IsRaw => IsPicture && System.IO.Path.GetExtension(Name).ToLowerInvariant() is
        ".dng" or ".arw" or ".cr2" or ".cr3" or ".nef" or ".orf" or ".raf" or ".rw2";

    [ObservableProperty] public partial bool Picked { get; set; }
    public string? ReviewGroup { get; init; }
    public string TileInfo => ReviewGroup ?? (IsHeld ? "Unreadable" : System.IO.Path.GetExtension(Name).TrimStart('.').ToUpperInvariant());

    internal bool MissingThumbnail { get; set; }
    internal WeakReference<byte[]>? CachedThumbnail { get; set; }

    /// <summary>The user shares it (a link, or people): marked so in the list.</summary>
    [ObservableProperty]
    public partial bool IsShared { get; set; }


    public string Name => Info.Name;

    public bool IsFolder => Info.IsFolder;

    public string Icon => Info.IsFolder ? "FolderIcon" : "FileIcon";

    /// <summary>
    /// A Proton Doc or Sheet: it has no content to download, and opens in the browser. Listed by how it looks (an ending
    /// of the two and no size); once the Drive has said it is not one, it is a file like any other.
    /// </summary>
    public bool IsDocument => Info.Document is not null && !_notADocument;

    private bool _notADocument;

    /// <summary>Whether the Drive has been asked what the item is, or is being asked (<see cref="DriveViewModel"/>).</summary>
    internal bool DocumentAsked { get; set; }

    /// <summary>The Drive says it is not a Proton Doc or Sheet: a file of the user's with a name like one's.</summary>
    internal void TakeAsNotADocument()
    {
        _notADocument = true;
        OnPropertyChanged(nameof(IsDocument));
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(CanBeDownloaded));
    }

    public string SizeText => Info.IsFolder ? (Info.Locked ? "Encrypted, locked" : Info.Encrypted ? "Encrypted" : string.Empty)
        : !IsDocument ? Desktop.Bytes(Info.Size)
        : Info.Document == "sheet" ? "Proton Sheet" : "Proton Doc";

    public string ModifiedText => InTrash
        ? Info.Held
            ? "Cannot be read here"
            : Info.TrashedUtc is { } trashed ? "In the trash since " + trashed.ToLocalTime().ToString("d", System.Globalization.CultureInfo.CurrentCulture) : "In the trash"
        : Info.Held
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

    /// <summary>
    /// A file, or a folder that can be downloaded with everything in it: not one that cannot be read here, and not one
    /// DA Drive did not make for its encrypted folder (whose items are downloaded one by one, as Proton has them).
    /// </summary>
    public bool CanBeDownloaded => (!IsFolder || !IsMarked) && !IsDocument;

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

/// <summary>
/// One upload or download started from the Drive page. The line stays the same line for as long as the transfer is
/// shown, and is changed in place as it goes: its Cancel was made anew at every change of progress, so a press and its
/// release either side of one were lost.
/// </summary>
public sealed partial class TransferItemViewModel : ObservableObject
{
    private readonly Func<Task> _cancel;
    private readonly Func<Task>? _resume;
    private readonly Func<bool, Task>? _pause;

    /// <param name="resume">Starts a folder's download or upload that did not get to its end again from where it got to.</param>
    public TransferItemViewModel(TransferInfo info, Func<Task> cancel, Func<Task>? resume = null, Func<bool, Task>? pause = null)
    {
        _cancel = cancel;
        _resume = resume;
        _pause = pause;
        Id = info.Id;
        Icon = info.Direction == TransferDirection.Upload ? "UploadIcon" : "DownloadIcon";
        Update(info);
    }

    /// <summary>What the line shows now.</summary>
    internal TransferInfo Info { get; private set; } = null!;

    public int Id { get; }

    /// <summary>What it is called: for an import of photos, how far it is too, so it changes as that goes on.</summary>
    [ObservableProperty]
    public partial string Name { get; private set; } = string.Empty;

    public string Icon { get; }

    [ObservableProperty]
    public partial string What { get; private set; } = string.Empty;

    [ObservableProperty]
    public partial double Progress { get; private set; }

    [ObservableProperty]
    public partial bool InProgress { get; private set; }

    [ObservableProperty]
    public partial bool Failed { get; private set; }

    /// <summary>Running or waiting: it can still be stopped.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCancel))]
    public partial bool CanCancel { get; private set; }

    /// <summary>
    /// Cancel was pressed once: the line asks whether to stop, with Stop and Keep. One press stopped it at once, and with
    /// several downloads under way the line under the pointer could be another's, a whole folder's included.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCancel))]
    public partial bool IsConfirmingCancel { get; private set; }

    public bool ShowCancel => CanCancel && !IsConfirmingCancel;

    /// <summary>A folder's download or upload that did not get to its end, and kept what it did: Resume goes on from there.</summary>
    [ObservableProperty]
    public partial bool CanResume { get; private set; }

    [ObservableProperty]
    public partial string? PauseButton { get; private set; }

    [RelayCommand]
    private async Task PauseOrContinueAsync()
    {
        if (_pause is not null && PauseButton is not null)
        {
            PauseButton = null;
            await _pause(Info.Pause == PauseState.Running);
            UpdatePauseButton();
        }
    }

    private void UpdatePauseButton() => PauseButton = _pause is null || !InProgress ? null : Info.Pause switch
    {
        PauseState.Running => "Pause",
        PauseState.Paused => "Resume",
        _ => null,
    };

    private static string DescribeFile(TransferInfo info, FileProgress file)
    {
        var uploading = info.Direction == TransferDirection.Upload;
        if (info.Progress >= 1 && !file.Checking) return uploading ? "Finishing upload…" : "Saving to disk…";
        var action = file.Checking ? "Checking" : uploading ? "Uploading" : "Downloading";
        var done = (long)(info.Progress * file.TotalBytes);
        var status = $"{action} {Desktop.Bytes(done)} of {Desktop.Bytes(file.TotalBytes)}";
        if (file.BytesPerSecond <= 0) return status;
        var seconds = (file.TotalBytes - done) / file.BytesPerSecond;
        var left = seconds >= 3600 ? $"{seconds / 3600} h {seconds / 60 % 60} min" : seconds >= 60 ? $"{seconds / 60} min" : $"{seconds} s";
        return $"{status} · {Desktop.Bytes(file.BytesPerSecond)}/s" + (seconds > 0 ? $" · ~{left} left" : "");
    }

    /// <summary>Takes in what the service says of the transfer now.</summary>
    internal void Update(TransferInfo info)
    {
        if (info == Info)
        {
            return;
        }

        Info = info;
        Name = info.Name;
        What = info.Status switch
        {
            ActivityStatus.Done => info.Outcome ?? info.Direction switch { TransferDirection.Upload => "Uploaded", TransferDirection.Other => "Done", _ => "Downloaded" },
            ActivityStatus.Failed => "Failed: " + info.Error,
            ActivityStatus.Cancelled => info.Error is { Length: > 0 } note ? "Stopped. " + note : "Stopped",
            ActivityStatus.Waiting => "Waiting",
            _ when info.Pause == PauseState.Pausing => "Pausing…",
            _ when info.Pause == PauseState.Paused => $"Paused at {info.Progress:P0}",
            _ when info.Pause == PauseState.Resuming => $"Paused at {info.Progress:P0}: goes on as soon as another transfer ends",
            _ when info.File is { TotalBytes: >= 262144 } file => DescribeFile(info, file),
            _ when info.Doing is { Length: > 0 } doing => doing,
            _ => info.Direction switch { TransferDirection.Upload => "Uploading…", TransferDirection.Other => "Reading…", _ => "Downloading…" },
        };
        Progress = info.Progress * 100;
        InProgress = info.Status == ActivityStatus.InProgress;
        UpdatePauseButton();
        Failed = info.Status == ActivityStatus.Failed;
        CanCancel = info.Status is ActivityStatus.InProgress or ActivityStatus.Waiting;
        CanResume = info.CanResume && info.Status is ActivityStatus.Failed or ActivityStatus.Cancelled && _resume is not null;
        if (!CanCancel)
        {
            IsConfirmingCancel = false;
        }
    }

    [RelayCommand]
    private void Cancel() => IsConfirmingCancel = CanCancel;

    [RelayCommand]
    private void KeepGoing() => IsConfirmingCancel = false;

    [RelayCommand]
    private async Task StopAsync()
    {
        IsConfirmingCancel = false;
        await _cancel();
    }

    [RelayCommand]
    private async Task ResumeAsync()
    {
        if (CanResume && _resume is not null)
        {
            CanResume = false;
            await _resume();
        }
    }
}

/// <summary>Someone an item is shared with, or invited to it, as the share box lists them.</summary>
public sealed class PersonItemViewModel(DrivePersonInfo info)
{
    public DrivePersonInfo Info { get; } = info;

    public string Email => Info.Email;

    public string What => (Info.Editor ? "Can edit" : "Can view") + (Info.Pending ? ", invited" : string.Empty);

    /// <summary>What the role button makes them.</summary>
    public string OtherRole => Info.Editor ? "Make viewer" : "Make editor";

    /// <summary>An invitation not accepted yet: its email can be sent again.</summary>
    public bool CanResend => Info.Pending;
}

/// <summary>An invitation to an item someone shares with the user.</summary>
public sealed class InvitationItemViewModel(InvitationInfo info)
{
    public InvitationInfo Info { get; } = info;

    public string Text => !Info.Readable
        ? $"An invitation{(Info.From.Length > 0 ? " from " + Info.From : string.Empty)} that cannot be read here: decline it, or ask whoever sent it to send it again."
        : $"{Info.From} shares {(Info.IsFolder ? "the folder" : "the file")} \"{DisplayText.Safe(Info.Name)}\" with you ({(Info.Editor ? "can edit" : "can view")}).";

    /// <summary>Said when its signature is not that of whom it says it is from: it may not be from them.</summary>
    public string? Warning => Info.Verified || !Info.Readable ? null : "Its signature is not that of the address it says it is from, by the keys DA Drive keeps for that address: it may not be from them.";

    public bool HasWarning => Warning is not null;

    /// <summary>Only one that could be read can be accepted.</summary>
    public bool CanAccept => Info.Readable;
}

/// <summary>
/// Browsing the Drive without syncing it: open folders, make one, rename, move, move to the trash, upload and
/// download files and whole folders; and the Drive's trash, where an item is put back or deleted for good.
/// </summary>
public sealed partial class DriveViewModel : PageViewModel
{
    /// <summary>
    /// How long a change on the Drive is waited for: longer than the service gives it (a minute), so that one taking a
    /// while is never reported as failed and then done.
    /// </summary>
    internal static readonly TimeSpan ChangeLimit = TimeSpan.FromSeconds(75);

    private readonly SemaphoreSlim _thumbnailSlots = new(3);

    internal async Task<byte[]?> ReadThumbnailAsync(DriveItemViewModel item, CancellationToken cancellationToken)
    {
        if (!item.MayHaveThumbnail || item.MissingThumbnail) return null;
        if (item.CachedThumbnail?.TryGetTarget(out var kept) == true) return kept;
        await _thumbnailSlots.WaitAsync(cancellationToken);
        try
        {
            var content = await Service.CallAsync<byte[]>(Methods.DriveThumbnail, new RemoteIdRequest(item.Info.Id), TimeSpan.FromSeconds(10), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (content is { Length: > 0 and <= 1048576 }) item.CachedThumbnail = new(content);
            else item.MissingThumbnail = true;
            return item.MissingThumbnail ? null : content;
        }
        finally { _thumbnailSlots.Release(); }
    }

    /// <param name="photos">
    /// The Photos page: the same page, kept to the user's Proton Photos (the timeline, favourites and albums). The Drive
    /// page then leads nowhere near them, and the Photos page nowhere else.
    /// </param>
    public DriveViewModel(IServiceClient service, Action<string> report, bool photos = false)
        : base(service, report)
    {
        IsPhotosPage = photos;
        MovePicker = new RemoteFolderPickerViewModel(service, report);
        MovePicker.PropertyChanged += (_, _) => MoveChosenChanged();
        MovePicker.Path.CollectionChanged += (_, _) => MoveChosenChanged();
        Path.CollectionChanged += (_, _) =>
        {
            foreach (var name in (string[])[nameof(AtComputers), nameof(InComputers), nameof(InPhotos), nameof(InAlbums), nameof(InAlbum), nameof(InPhotoList), nameof(DateColumn), nameof(CanPlay), nameof(CanViewPicture), nameof(CanImportPhotos), nameof(InShared), nameof(InSharedTop), nameof(InOwnFolder), nameof(CanLeaveShared), nameof(InSharedByMe), nameof(AwayFromMyFiles), nameof(CanShareHere), nameof(CanWriteHere), nameof(ShowsWriteActions), nameof(SelectedCanRename), nameof(CanUploadSharedVersion), nameof(InLockedFolder), nameof(CanCopyAsItWas)])
            {
                OnPropertyChanged(name);
            }

            if (!InSharedTop)
            {
                LeaveTarget = null;
            }
        };
        Invitations.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasInvitations));

        // The item the question is about went from the list (read again, left elsewhere): the question goes too.
        Items.CollectionChanged += (_, _) =>
        {
            if (LeaveTarget is { } target && !Items.Contains(target))
            {
                LeaveTarget = null;
            }
        };
    }

    // --- Proton Photos: the timeline, favourites and albums, listed as folders are.

    /// <summary>This is the Photos page, not the Drive page.</summary>
    public bool IsPhotosPage { get; }

    /// <summary>This is the Drive page: what leads about the Drive (Shared with me, the trash and so on) is offered.</summary>
    public bool IsDrivePage => !IsPhotosPage;

    /// <summary>Proton Photos are shown: the timeline, favourites, the albums, or an album.</summary>
    public bool InPhotos => Path.Count > 0 && Path[0].Id is PhotosIds.Timeline or PhotosIds.Favourites or PhotosIds.Albums;

    /// <summary>The list of albums is shown.</summary>
    public bool InAlbums => InPhotos && CurrentId == PhotosIds.Albums;

    /// <summary>An album's photos are shown.</summary>
    public bool InAlbum => InPhotos && CurrentId.StartsWith(PhotosIds.AlbumPrefix, StringComparison.Ordinal);

    /// <summary>Photos are shown (the timeline, favourites or an album), not the list of albums.</summary>
    public bool InPhotoList => InPhotos && !InAlbums;

    public string DateColumn => InPhotoList ? "Taken" : "Modified";

    /// <summary>Photos can be imported here: into the timeline, or into the album shown.</summary>
    public bool CanImportPhotos => InPhotoList && CurrentId != PhotosIds.Favourites;

    private IReadOnlyList<DriveItemViewModel> SelectedPhotos =>
        [.. Selection.Where(item => item.Info.Id.StartsWith(PhotosIds.PhotoPrefix, StringComparison.Ordinal) && !item.IsHeld)];

    public bool CanFavourite => InPhotoList && SelectedPhotos.Any(photo => !photo.Info.Favourite);

    public bool CanUnfavourite => InPhotoList && SelectedPhotos.Any(photo => photo.Info.Favourite);

    public bool CanRemoveFromAlbum => InAlbum && SelectedPhotos.Count > 0;

    public bool HasSelectedPhotos => InPhotoList && SelectedPhotos.Count > 0;

    /// <summary>The one album selected in the list of albums, if one is.</summary>
    public DriveItemViewModel? SelectedAlbum => InAlbums && !HasSeveralSelected && Selected is { IsHeld: false } album && album.Info.Id.StartsWith(PhotosIds.AlbumPrefix, StringComparison.Ordinal) ? album : null;

    public bool IsChoosingAlbum => Mode == "album-pick";

    public bool IsConfirmingDeleteAlbum => Mode == "delete-album";

    /// <summary>The albums to put photos into, while one is being chosen.</summary>
    public ObservableCollection<DriveItemInfo> AlbumChoices { get; } = [];

    [ObservableProperty]
    public partial DriveItemInfo? ChosenAlbum { get; set; }

    public string DeleteAlbumQuestion => Target is { } album ? $"Delete the album \"{DisplayText.Safe(album.Name)}\"? Its photos stay in your Photos." : string.Empty;

    [RelayCommand]
    private Task ShowPhotosAsync() => ShowPhotosViewAsync(PhotosIds.Timeline, "Photos");

    [RelayCommand]
    private Task ShowFavouritesAsync() => ShowPhotosViewAsync(PhotosIds.Favourites, "Favourites");

    [RelayCommand]
    private Task ShowAlbumsAsync() => ShowPhotosViewAsync(PhotosIds.Albums, "Albums");

    private async Task ShowPhotosViewAsync(string id, string name)
    {
        if (!IsPhotosPage || Path.Count == 0 || IsDeleting)
        {
            return;
        }

        CancelMode();
        InTrash = false;
        if (!AwayFromMyFiles)
        {
            _ownPath = [.. Path];
        }

        Path.Clear();
        Path.Add(new Crumb(id, name));
        await LoadAsync();
    }

    [RelayCommand]
    private Task FavouriteAsync() => SetFavouriteAsync(true);

    [RelayCommand]
    private Task UnfavouriteAsync() => SetFavouriteAsync(false);

    private async Task SetFavouriteAsync(bool favourite)
    {
        var photos = SelectedPhotos.Where(photo => photo.Info.Favourite != favourite).Select(photo => photo.Info.Id).ToList();
        if (photos.Count == 0)
        {
            return;
        }

        IReadOnlyList<string>? failed = null;
        if (await TryAsync(async () => failed = await Service.CallAsync<IReadOnlyList<string>>(Methods.SetPhotosFavourite, new PhotosFavouriteRequest(photos, favourite), ChangeLimit)))
        {
            if (failed is { Count: > 0 })
            {
                Report($"{failed.Count:N0} of {photos.Count:N0} could not be changed. Try again in a moment.");
            }

            await LoadAsync();
        }
    }

    [RelayCommand]
    private async Task StartAddToAlbumAsync()
    {
        var visit = _pageVisit;
        var photos = SelectedPhotos;
        if (!InPhotoList || photos.Count == 0 || IsPrompting)
        {
            return;
        }

        IReadOnlyList<DriveItemInfo>? albums = null;
        if (!await TryAsync(async () => albums = await Service.CallAsync<IReadOnlyList<DriveItemInfo>>(Methods.ListDrive, new RemoteIdRequest(PhotosIds.Albums), ChangeLimit)) || albums is null)
        {
            return;
        }

        // The list stays interactive while Proton looks up the albums. Do not offer to add
        // a different selection from the one now shown, or replace a newer question.
        if (visit != _pageVisit || !InPhotoList || IsPrompting || !photos.SequenceEqual(SelectedPhotos)) return;
        CancelMode();
        _targets = [.. photos];
        foreach (var album in albums.Where(album => !album.Held && album.Id != CurrentId))
        {
            AlbumChoices.Add(album);
        }

        if (AlbumChoices.Count == 0)
        {
            Report("You have no albums to put them in yet. Make one under Albums first.");
            return;
        }

        Mode = "album-pick";
    }

    [RelayCommand]
    private async Task ConfirmAddToAlbumAsync()
    {
        if (!IsChoosingAlbum || ChosenAlbum is not { } album || _targets.Count == 0)
        {
            return;
        }

        var photos = _targets.Select(photo => photo.Info.Id).ToList();
        IReadOnlyList<string>? failed = null;
        if (await TryAsync(async () => failed = await Service.CallAsync<IReadOnlyList<string>>(Methods.AddToAlbum, new AlbumPhotosRequest(album.Id, photos), ChangeLimit)))
        {
            CancelMode();
            Report(failed is { Count: > 0 }
                ? $"{photos.Count - failed.Count:N0} of {photos.Count:N0} are in \"{DisplayText.Safe(album.Name)}\" now; the rest could not be put there."
                : $"{Counted(photos.Count, "photo")} in \"{DisplayText.Safe(album.Name)}\" now.");
        }
    }

    [RelayCommand]
    private async Task RemoveFromAlbumAsync()
    {
        var photos = SelectedPhotos.Select(photo => photo.Info.Id).ToList();
        if (!InAlbum || photos.Count == 0)
        {
            return;
        }

        IReadOnlyList<string>? failed = null;
        if (await TryAsync(async () => failed = await Service.CallAsync<IReadOnlyList<string>>(Methods.RemoveFromAlbum, new AlbumPhotosRequest(CurrentId, photos), ChangeLimit)))
        {
            if (failed is { Count: > 0 })
            {
                Report($"{failed.Count:N0} of {photos.Count:N0} could not be removed from the album. Try again in a moment.");
            }

            await LoadAsync();
        }
    }

    [RelayCommand]
    private void StartNewAlbum()
    {
        if (!InAlbums)
        {
            return;
        }

        CancelMode();
        NameInput = string.Empty;
        Mode = "new-album";
    }

    [RelayCommand]
    private void StartRenameAlbum()
    {
        if (SelectedAlbum is not { } album)
        {
            return;
        }

        CancelMode();
        Target = album;
        NameInput = album.Name;
        Mode = "rename-album";
    }

    [RelayCommand]
    private void AskToDeleteAlbum()
    {
        if (SelectedAlbum is not { } album)
        {
            return;
        }

        CancelMode();
        Target = album;
        Mode = "delete-album";
        OnPropertyChanged(nameof(DeleteAlbumQuestion));
    }

    [RelayCommand]
    private async Task ConfirmDeleteAlbumAsync()
    {
        if (!IsConfirmingDeleteAlbum || Target is not { } album)
        {
            return;
        }

        if (await TryAsync(() => Service.CallAsync(Methods.DeleteAlbum, new RemoteIdRequest(album.Info.Id), ChangeLimit)))
        {
            CancelMode();
            await LoadAsync();
        }
    }

    /// <summary>Imports files and folders of this computer into Photos, or into the album shown; it runs as a transfer.</summary>
    public async Task ImportPhotosAsync(IReadOnlyList<string> paths)
    {
        if (!CanImportPhotos || paths.Count == 0)
        {
            return;
        }

        var album = InAlbum ? CurrentId : null;
        if (await TryAsync(() => Service.CallAsync<int>(Methods.ImportPhotos, new PhotosImportRequest([.. paths], album), ChangeLimit)))
        {
            Report("Importing into Photos; it shows among the transfers below. Photos already there are not uploaded again.");
        }
    }

    // --- What others share with the user: read and downloaded only

    /// <summary>What stands for "Shared with me" at the start of the path: no item of a Drive has this ID.</summary>
    internal const string SharedRoot = "shared-with-me";

    /// <summary>The page shows what others share with the user, or a folder of it: it is read and downloaded, nothing else.</summary>
    public bool InShared => Path.Count > 0 && Path[0].Id == SharedRoot;

    public bool InSharedTop => InShared && Path.Count == 1;

    /// <summary>A folder of the user's own Drive is shown: everything can be done in it.</summary>
    public bool InOwnFolder => !InTrash && !InShared && !InSharedByMe && !InPhotos && !AtComputers;

    /// <summary>What stands for "Shared by me" at the start of the path: no item of a Drive has this ID.</summary>
    internal const string SharedByMeRoot = "shared-by-me";

    /// <summary>The page lists what the user shares: shared, downloaded, or opened where it is in "My files".</summary>
    public bool InSharedByMe => Path.Count > 0 && Path[0].Id == SharedByMeRoot;

    /// <summary>"Shared with me" or "Shared by me" is shown: "My files" leads back.</summary>
    public bool AwayFromMyFiles => InShared || InSharedByMe || InPhotos || InComputers;

    /// <summary>Share… is offered: in a folder of the user's own, and in "Shared by me".</summary>
    public bool CanShareHere => InOwnFolder && !InComputers || InSharedByMe;

    /// <summary>The IDs of what the user shares, as last read: what the list marks as shared.</summary>
    private HashSet<string> _sharedIds = new(StringComparer.Ordinal);

    [RelayCommand]
    private async Task ShowSharedByMeAsync()
    {
        if (Path.Count == 0 || IsDeleting)
        {
            return;
        }

        CancelMode();
        InTrash = false;
        if (!AwayFromMyFiles)
        {
            _ownPath = [.. Path];
        }

        Path.Clear();
        Path.Add(new Crumb(SharedByMeRoot, "Shared by me"));
        await LoadAsync();
    }

    /// <summary>What the user shares, by link or with people: read whole (there are few), each item with its name.</summary>
    private async Task<string?> ReadSharedByMeAsync(Action<IReadOnlyList<DriveItemInfo>> take, CancellationToken cancellationToken)
    {
        List<DriveItemInfo> shared;
        try
        {
            shared = await Service.CallAsync<List<DriveItemInfo>>(Methods.ListShared, timeout: ChangeLimit, cancellationToken: cancellationToken) ?? [];
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            return ex.Message;
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            _sharedIds = shared.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
            take(shared);
        }

        return null;
    }

    /// <summary>
    /// Marks what the user shares in the folder shown, once it is listed: read in the background, and left unmarked if
    /// it cannot be (the list is the folder's all the same).
    /// </summary>
    private async Task MarkSharedAsync(CancellationTokenSource loading)
    {
        List<string>? ids = null;
        try
        {
            ids = await Service.CallAsync<List<string>>(Methods.ListSharedIds, timeout: ChangeLimit, cancellationToken: loading.Token);
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException or OperationCanceledException)
        {
            return;
        }

        if (loading != _loading || ids is null)
        {
            return;
        }

        _sharedIds = ids.ToHashSet(StringComparer.Ordinal);
        foreach (var item in Items)
        {
            item.IsShared = _sharedIds.Contains(item.Info.Id);
        }

        OnPropertyChanged(nameof(MoveSharedNote));
    }

    /// <summary>Where the page was in "My files" when "Shared with me" was opened: where "My files" leads back to.</summary>
    private List<Crumb> _ownPath = [];

    /// <summary>Called with the IDs of the invitations shown: they are not said on the desktop as well.</summary>
    public Action<IReadOnlyList<string>>? InvitationsShown { get; set; }

    /// <summary>Invitations to items others share with the user, shown above what they share.</summary>
    public ObservableCollection<InvitationItemViewModel> Invitations { get; } = [];

    public bool HasInvitations => Invitations.Count > 0;

    /// <summary>One item of those others share is selected, at the top of "Shared with me": it can be removed from there.</summary>
    public bool CanLeaveShared => InSharedTop && Selected is not null && !HasSeveralSelected;

    /// <summary>
    /// The item the question "Remove from Shared with me?" is about: taken when it is asked, and the one removed. The
    /// selection was read again when the user said yes, and another item than the one asked about could go (review of
    /// 6 December, finding 8).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConfirmingLeave), nameof(LeaveQuestion))]
    public partial DriveItemViewModel? LeaveTarget { get; set; }

    public bool IsConfirmingLeave => LeaveTarget is not null;

    public string LeaveQuestion => LeaveTarget is { } target
        ? $"Remove \"{DisplayText.Safe(target.Name)}\" from Shared with me? You can no longer open it, until it is shared with you again."
        : string.Empty;

    /// <summary>The invitations could not be read: said above what others share, which is shown all the same.</summary>
    [ObservableProperty]
    public partial string? InvitationsProblem { get; set; }

    /// <summary>
    /// Others' addresses whose keys, as Proton lists them now, are not those DA Drive first saw for them: what they
    /// sign with the new ones is not taken for theirs until the user says so.
    /// </summary>
    public ObservableCollection<string> ChangedKeys { get; } = [];

    public bool HasChangedKeys => ChangedKeys.Count > 0;

    public string ChangedKeysText => ChangedKeys.Count == 0 ? string.Empty
        : $"The keys Proton lists for {string.Join(", ", ChangedKeys.Select(DisplayText.Safe))} are not those DA Drive first saw for {(ChangedKeys.Count == 1 ? "that address" : "those addresses")}. Until you say they are theirs, what is signed with the new keys is not taken for theirs, and nothing is shared with them. Check with them (in person, or another way than Proton) that they changed their keys, then trust the new ones.";

    /// <summary>
    /// With roles checked (Settings): addresses Proton says are editors of what the user shares, though DA Drive did not
    /// make them so. What they make is held until the user says whether they are.
    /// </summary>
    public ObservableCollection<string> EditorsToConfirm { get; } = [];

    public bool HasEditorsToConfirm => EditorsToConfirm.Count > 0;

    public string EditorsToConfirmText => EditorsToConfirm.Count == 0 ? string.Empty
        : $"Proton says {string.Join(", ", EditorsToConfirm.Select(DisplayText.Safe))} can edit something you share, but DA Drive did not make {(EditorsToConfirm.Count == 1 ? "them an editor" : "them editors")}, and nothing signed says who is one. Until you say, what {(EditorsToConfirm.Count == 1 ? "they make" : "each makes")} in your Drive is held. Say they are an editor only if you made them one, on Proton's website or in another app.";

    [RelayCommand]
    private Task ConfirmEditorAsync(string? email) => AnswerAboutEditorAsync(email, editor: true);

    [RelayCommand]
    private Task NotAnEditorAsync(string? email) => AnswerAboutEditorAsync(email, editor: false);

    private async Task AnswerAboutEditorAsync(string? email, bool editor)
    {
        if (email is { Length: > 0 } && await TryAsync(() => Service.CallAsync(Methods.AnswerAboutEditor, new EditorAnswer(email, editor), ChangeLimit)))
        {
            Report(editor
                ? $"What {DisplayText.Safe(email)} makes in what you share is read from now on."
                : $"What {DisplayText.Safe(email)} makes in what you share stays held. You will not be asked again.");
        }
    }

    [RelayCommand]
    private async Task TrustChangedKeysAsync(string? email)
    {
        if (email is { Length: > 0 } && await TryAsync(() => Service.CallAsync(Methods.TrustChangedKeys, new AddressRequest(email), ChangeLimit)))
        {
            Report($"The new keys of {DisplayText.Safe(email)} are trusted from now on.");
            if (InShared)
            {
                await LoadAsync();
            }
        }
    }

    /// <summary>Opens the page at Shared with me, from wherever it was, or from nothing yet (the window just opened).</summary>
    public async Task ShowSharedWithMeAsync()
    {
        if (await EnsureLocationAsync()) await ShowSharedAsync();
    }

    [RelayCommand]
    private async Task ShowSharedAsync()
    {
        if (Path.Count == 0 || IsDeleting)
        {
            return;
        }

        CancelMode();
        InTrash = false;
        if (!InShared)
        {
            // Moving between Computers and the sharing views must preserve the way back to My files.
            if (!AwayFromMyFiles)
            {
                _ownPath = [.. Path];
            }
            Path.Clear();
            Path.Add(new Crumb(SharedRoot, "Shared with me"));
        }
        else
        {
            while (Path.Count > 1)
            {
                Path.RemoveAt(Path.Count - 1);
            }
        }

        await LoadAsync();
    }

    [RelayCommand]
    private async Task ShowMyFilesAsync()
    {
        CancelMode();
        InTrash = false;
        ReturnToMyFiles();
        if (Path.Count == 0)
        {
            await ShownAsync();

            return;
        }

        await LoadAsync();
    }

    private void ReturnToMyFiles()
    {
        if (!AwayFromMyFiles)
        {
            return;
        }

        Path.Clear();
        foreach (var crumb in _ownPath)
        {
            Path.Add(crumb);
        }
    }

    /// <summary>
    /// What others share with the user, and the invitations to more: read whole (there are few), each by itself, so that
    /// one that cannot be read leaves the other shown (one failure hid both; review of 6 December, finding 3).
    /// </summary>
    private async Task<string?> ReadSharedAsync(Action<IReadOnlyList<DriveItemInfo>> take, CancellationToken cancellationToken)
    {
        List<DriveItemInfo>? shared = null;
        List<InvitationInfo>? invitations = null;
        string? invitationsProblem = null;
        string? sharedProblem = null;
        try
        {
            invitations = await Service.CallAsync<List<InvitationInfo>>(Methods.ListInvitations, timeout: ChangeLimit, cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            invitationsProblem = $"The invitations to you could not be read: {ex.Message}";
        }

        try
        {
            shared = await Service.CallAsync<List<DriveItemInfo>>(Methods.ListSharedWithMe, timeout: ChangeLimit, cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            sharedProblem = ex.Message;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        Invitations.Clear();
        foreach (var invitation in invitations ?? [])
        {
            Invitations.Add(new InvitationItemViewModel(invitation));
        }

        InvitationsShown?.Invoke([.. Invitations.Select(i => i.Info.Id)]);

        InvitationsProblem = invitationsProblem;
        if (sharedProblem is not null)
        {
            return sharedProblem;
        }

        take(shared ?? []);

        return null;
    }

    [RelayCommand]
    private async Task AcceptInvitationAsync(InvitationItemViewModel? invitation)
    {
        if (invitation is { CanAccept: true } && await TryAsync(() => Service.CallAsync(Methods.AcceptInvitation, new InvitationAnswer(invitation.Info.Id, invitation.Info.Token), ChangeLimit)))
        {
            Report($"\"{DisplayText.Safe(invitation.Info.Name)}\" is in Shared with me now.");
            await LoadAsync();
        }
    }

    [RelayCommand]
    private async Task DeclineInvitationAsync(InvitationItemViewModel? invitation)
    {
        if (invitation is not null && await TryAsync(() => Service.CallAsync(Methods.DeclineInvitation, new RemoteIdRequest(invitation.Info.Id), ChangeLimit)))
        {
            Invitations.Remove(invitation);
        }
    }

    [RelayCommand]
    private void AskToLeave() => LeaveTarget = CanLeaveShared ? Selected : null;

    [RelayCommand]
    private void CancelLeave() => LeaveTarget = null;

    /// <summary>Removes the item the question was about (not whatever is selected now), if it is still listed.</summary>
    [RelayCommand]
    private async Task LeaveSharedAsync()
    {
        var target = LeaveTarget;
        LeaveTarget = null;
        if (target is not null && InSharedTop && Items.Contains(target)
            && await TryAsync(() => Service.CallAsync(Methods.LeaveShared, new RemoteIdRequest(target.Info.Id), ChangeLimit)))
        {
            await LoadAsync();
        }
    }

    public override string Title => IsPhotosPage ? "Photos" : "Drive";

    public override string Icon => IsPhotosPage ? "PhotosIcon" : "CloudIcon";

    public ObservableCollection<Crumb> Path { get; } = [];

    public ObservableCollection<DriveItemViewModel> Items { get; } = [];

    public ObservableCollection<TransferItemViewModel> Transfers { get; } = [];

    public RemoteFolderPickerViewModel MovePicker { get; }

    /// <summary>
    /// The one item selected; null when none is, or several are (see <see cref="Selection"/>). Setting it selects that
    /// item alone. What is done to one item only (a new name, its versions) goes by this.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(SelectedIsFile), nameof(CanDownload), nameof(SelectedIsNotEncrypted), nameof(SelectedIsOwnFile), nameof(SelectedCanShare), nameof(SelectedIsOwn), nameof(SelectedCanRename), nameof(CanUploadSharedVersion), nameof(SelectedCanMove), nameof(NotEncryptedText), nameof(ShowsNotEncrypted), nameof(CanActOnTrashed), nameof(SelectedIsDocument), nameof(SelectedCanExport), nameof(CanFavourite), nameof(CanUnfavourite), nameof(CanRemoveFromAlbum), nameof(HasSelectedPhotos), nameof(SelectedAlbum), nameof(SelectedIsLocked), nameof(CanCopyAsItWas))]
    [NotifyPropertyChangedFor(nameof(CanPlay), nameof(CanViewPicture))]
    public partial DriveItemViewModel? Selected { get; set; }

    /// <summary>
    /// The items selected in the list: one, or several (Ctrl or Shift with a click, as in a file manager). Moving,
    /// moving to the trash, downloading, and in the trash restoring and deleting for good, are for all of them.
    /// </summary>
    public IReadOnlyList<DriveItemViewModel> Selection { get; private set; } = [];

    /// <summary>How many are selected, said where several are; empty for none or one.</summary>
    public string SelectionText => Selection.Count > 1 ? $"{Selection.Count:N0} items selected" : string.Empty;

    public bool HasSeveralSelected => Selection.Count > 1;

    private bool _selecting;

    /// <summary>Takes the list's selection as the user made it.</summary>
    public void SetSelection(IReadOnlyList<DriveItemViewModel> items)
    {
        _selecting = true;
        try
        {
            foreach (var old in Selection) old.Picked = false;
            foreach (var item in items) item.Picked = true;
            Selection = items;
            Selected = items.Count == 1 ? items[0] : null;
        }
        finally
        {
            _selecting = false;
        }

        // Also where the one item selected stays what it was (none before, several now): what goes by all of them changes.
        foreach (var name in (string[])[nameof(Selection), nameof(SelectionText), nameof(HasSeveralSelected), nameof(HasSelection), nameof(SelectedIsFile), nameof(CanDownload), nameof(SelectedCanMove), nameof(CanActOnTrashed), nameof(SelectedIsDocument), nameof(SelectedCanExport), nameof(SelectedCanShare), nameof(CanLeaveShared), nameof(CanUploadSharedVersion), nameof(CanFavourite), nameof(CanUnfavourite), nameof(CanRemoveFromAlbum), nameof(HasSelectedPhotos), nameof(SelectedAlbum), nameof(SelectedIsLocked), nameof(CanCopyAsItWas)])
        {
            OnPropertyChanged(name);
        }
    }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    /// <summary>How far reading the folder has got, while it is read.</summary>
    [ObservableProperty]
    public partial string LoadingText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial bool HasTransfers { get; set; }

    /// <summary>What the inline box at the top is for: "", "new-folder", "rename", "trash", "move", "versions", "share", "encrypt", "delete", "empty" or "visit" (a public link someone gave).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVisiting), nameof(IsNaming), nameof(IsConfirmingTrash), nameof(IsMoving), nameof(IsShowingVersions), nameof(IsSharing), nameof(IsConfirmingEncrypt), nameof(IsPrompting), nameof(ShowsNotEncrypted), nameof(IsConfirmingDelete), nameof(IsConfirmingEmpty), nameof(CanActOnTrashed), nameof(CanEmptyTrash), nameof(IsChoosingAlbum), nameof(IsConfirmingDeleteAlbum), nameof(IsUnlockingFolder), nameof(UnlockQuestion), nameof(IsPickingAsItWas), nameof(CanCopyAsItWas))]
    public partial string Mode { get; set; } = string.Empty;

    // --- A copy of a folder as it was at an earlier moment, from the versions and the trash Proton keeps.

    /// <summary>
    /// Called once a look for such a copy has begun: what it finds, the copy's progress and its list are shown where
    /// every put-back and copy is, on the Folders page.
    /// </summary>
    internal Action? CopyLookBegun { get; set; }

    /// <summary>The moment is being chosen for a copy of a folder as it was (<see cref="StartAsItWasCommand"/>).</summary>
    public bool IsPickingAsItWas => Mode == "as-it-was";

    /// <summary>
    /// A copy as it was can be made of the folder selected, or with nothing selected of the folder shown: one of the
    /// user's own Drive that can be read here. (The service says more where it cannot: a locked folder, a file.)
    /// </summary>
    public bool CanCopyAsItWas => InOwnFolder && !IsPrompting && Path.Count > 0
        && (Selection.Count == 0 ? !InLockedFolder : !HasSeveralSelected && Selected is { IsFolder: true, IsHeld: false, IsNotOurs: false, Info.Locked: false });

    /// <summary>The folder the copy is of, taken when the moment began to be chosen: its ID on the Drive and its name.</summary>
    private (string Id, string Name) _asItWasOf;

    public string AsItWasHeading =>
        $"A copy of \"{DisplayText.Name(_asItWasOf.Name ?? string.Empty)}\" as it was at an earlier moment, in a folder on this computer. "
        + "DA Drive works it out from the versions and the trash Proton keeps: it needs no Drive history and no sync folder, so it can be done from any computer. "
        + "Nothing on your Drive is changed, and you see what the copy would hold before it is made.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AsItWasWarning))]
    public partial DateTime? AsItWasDate { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AsItWasWarning))]
    public partial TimeSpan? AsItWasTime { get; set; }

    /// <summary>The folder on this computer the copy is made in, once chosen.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AsItWasToText))]
    public partial string? AsItWasTo { get; set; }

    public string AsItWasToText => AsItWasTo is { } place ? $"Into a new folder in {DisplayText.Safe(place)}" : "Choose the folder to make the copy in.";

    /// <summary>What Proton keeps of old versions for the account, as it said; null if it did not.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AsItWasLimitsText), nameof(AsItWasWarning))]
    public partial VersionLimitsInfo? AsItWasLimits { get; set; }

    public string? AsItWasLimitsText => AsItWasLimits is { } limits && (limits.Days is not null || limits.MaxVersions is not null)
        ? "Proton keeps " + string.Join(", ", new[]
        {
            limits.Days is { } days ? days == 0 ? "no old versions" : $"old versions for {days:N0} {(days == 1 ? "day" : "days")}" : null,
            limits.MaxVersions is { } most ? $"at most {most:N0} old {(most == 1 ? "version" : "versions")} of a file" : null,
        }.Where(p => p is not null)) + " for your account. A file changed since the moment you choose can be copied as it was only while Proton still keeps a version from before."
        : null;

    /// <summary>Said when the moment chosen is longer ago than Proton keeps old versions; null otherwise.</summary>
    public string? AsItWasWarning => AsItWasLimits?.Days is { } days && AsItWasDate is { } date && date.Date + (AsItWasTime ?? TimeSpan.Zero) < UtcNow().ToLocalTime() - TimeSpan.FromDays(days)
        ? $"That is longer ago than Proton keeps old versions ({days:N0} {(days == 1 ? "day" : "days")}): files changed since then may have no version from then left. The look says which."
        : null;

    [RelayCommand]
    private async Task StartAsItWasAsync()
    {
        if (!CanCopyAsItWas)
        {
            return;
        }

        _asItWasOf = Selected is { } folder ? (folder.Info.Id, folder.Name) : (CurrentId, Path[^1].Name);
        var now = UtcNow().ToLocalTime();
        AsItWasDate = now.Date;
        AsItWasTime = new TimeSpan(now.Hour, now.Minute, 0);
        AsItWasLimits = null;
        OnPropertyChanged(nameof(AsItWasHeading));
        Mode = "as-it-was";

        // What Proton keeps of old versions: said, not needed; a look goes on without it.
        VersionLimitsInfo? limits = null;
        await TryAsync(async () => limits = await Service.CallAsync<VersionLimitsInfo?>(Methods.VersionLimits));
        if (IsPickingAsItWas)
        {
            AsItWasLimits = limits;
        }
    }

    [RelayCommand]
    private async Task LookAsItWasAsync()
    {
        if (!IsPickingAsItWas)
        {
            return;
        }

        if (AsItWasDate is not { } date)
        {
            Report("Choose the day the copy is to be of.");

            return;
        }

        if (AsItWasTo is not { } place)
        {
            Report("Choose the folder to make the copy in.");

            return;
        }

        var local = DateTime.SpecifyKind(date.Date + (AsItWasTime ?? TimeSpan.Zero), DateTimeKind.Local);
        var of = _asItWasOf.Id;
        if (await TryAsync(() => Service.CallAsync(Methods.LookForDriveCopy, new DriveCopyRequest(of, local.ToUniversalTime(), place))))
        {
            CancelMode();
            CopyLookBegun?.Invoke();
        }
    }

    // --- An encrypted folder that does not open with the DA Drive code here (an archive with a code of its own).

    /// <summary>The one folder selected is an encrypted folder whose key this computer does not have: it can be opened with its own code.</summary>
    public bool SelectedIsLocked => !HasSeveralSelected && InOwnFolder && Selected is { IsFolder: true, Info.Locked: true };

    /// <summary>The folder at the top of the path was locked when it was opened: what is in it shows held until it is opened with its code.</summary>
    public bool InLockedFolder => InOwnFolder && Path.Count >= 2 && _lockedFolders.ContainsKey(Path[1].Id);

    /// <summary>Encrypted folders listed as locked, by ID, with how they were listed: what "Open with its code" is offered for once inside.</summary>
    private readonly Dictionary<string, DriveItemViewModel> _lockedFolders = new(StringComparer.Ordinal);

    public bool IsUnlockingFolder => Mode == "unlock-folder";

    public string UnlockQuestion => Target is { } folder
        ? $"\"{DisplayText.Safe(folder.Name)}\" is locked. Enter its code here. If it uses your DA Drive code, you can also enter that code in Account."
        : string.Empty;

    /// <summary>The folder's own code as typed. Not kept once used.</summary>
    [ObservableProperty]
    public partial string UnlockCode { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool UnlockIsPassphrase { get; set; }

    [RelayCommand]
    private void StartUnlockFolder()
    {
        var folder = SelectedIsLocked ? Selected : InLockedFolder ? _lockedFolders[Path[1].Id] : null;
        if (folder is null)
        {
            return;
        }

        CancelMode();
        Target = folder;
        UnlockCode = string.Empty;
        UnlockIsPassphrase = false;
        Mode = "unlock-folder";
    }

    [RelayCommand]
    private async Task ConfirmUnlockFolderAsync()
    {
        if (!IsUnlockingFolder || Target is not { } folder || UnlockCode.Length == 0)
        {
            return;
        }

        var code = UnlockCode;
        if (await TryAsync(() => Service.CallAsync(Methods.UnlockDriveFolder, new UnlockDriveFolderRequest(folder.Info.Id, code, UnlockIsPassphrase), TimeSpan.FromMinutes(2))))
        {
            _lockedFolders.Remove(folder.Info.Id);
            CancelMode();
            OnPropertyChanged(nameof(InLockedFolder));
            await LoadAsync();
        }
    }

    /// <summary>The Drive's trash is shown, not a folder.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(InFolder), nameof(InOwnFolder), nameof(AtComputers), nameof(EmptyText), nameof(CanActOnTrashed), nameof(CanEmptyTrash), nameof(ShowsNotEncrypted))]
    public partial bool InTrash { get; set; }

    public bool InFolder => !InTrash;

    public string EmptyText => InTrash ? "The trash is empty." : InSharedTop ? "Nobody shares anything with you yet." : InAlbums ? "You have no albums yet." : InPhotos ? "No photos here yet." : "This folder is empty.";

    /// <summary>What is being deleted for good and how far it has got, while it is; null otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDeleting), nameof(CanActOnTrashed), nameof(CanEmptyTrash))]
    public partial string? DeletingText { get; set; }

    public bool IsDeleting => DeletingText is not null;

    /// <summary>
    /// Where the item selected in the trash was, and so where Restore puts it; null while nothing is selected or it is
    /// not known yet. Asked of the Drive when an item is selected, not for every item of the trash: a trash of
    /// thousands would take minutes to show.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTrashedPlace))]
    public partial string? TrashedPlaceText { get; set; }

    public bool HasTrashedPlace => TrashedPlaceText is not null;

    /// <summary>The folders items in the trash were in, by the folder's ID, as far as asked: its path, or null if it is gone.</summary>
    private readonly Dictionary<string, string?> _trashedPlaces = [];

    partial void OnSelectedChanged(DriveItemViewModel? value)
    {
        // Set from here (a page opened at an item, a list read anew), not by the list: that item alone is selected.
        if (!_selecting)
        {
            SetSelection(value is null ? [] : [value]);
        }

        _ = ShowTrashedPlaceAsync(value);
        _ = AskWhetherDocumentAsync(value);
    }

    /// <summary>
    /// The page lists a Proton Doc or Sheet by how it looks: an ending of the two, and no size (a document has no signed
    /// details). A file of the user's that looks the same had Download and its versions withheld, and "Open in browser"
    /// then said it is not a document: its content could be had only by downloading its folder. The Drive is asked what
    /// it is, once, when it is selected; one it does not call a document is a file like any other.
    /// </summary>
    private async Task AskWhetherDocumentAsync(DriveItemViewModel? item)
    {
        if (item is null || InTrash || !item.IsDocument || item.IsHeld || item.DocumentAsked)
        {
            return;
        }

        item.DocumentAsked = true;
        string? kind;
        try
        {
            kind = await Service.CallAsync<string>(Methods.DocumentKind, new RemoteIdRequest(item.Info.Id), TimeSpan.FromSeconds(30));
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException or OperationCanceledException)
        {
            // Not known: shown as it looks, and asked again when it is next selected.
            item.DocumentAsked = false;

            return;
        }

        if (kind is null)
        {
            item.TakeAsNotADocument();
            foreach (var name in (string[])[nameof(CanDownload), nameof(SelectedIsDocument), nameof(SelectedCanExport), nameof(SelectedIsOwnFile), nameof(SelectedIsFile)])
            {
                OnPropertyChanged(name);
            }
        }
    }

    private async Task ShowTrashedPlaceAsync(DriveItemViewModel? item)
    {
        TrashedPlaceText = null;
        if (!InTrash || item is null || item.IsHeld)
        {
            return;
        }

        var place = item.Info.Location;
        if (place is not { Length: > 0 })
        {
            var parent = item.Info.ParentId;
            if (parent.Length == 0)
            {
                return;
            }

            if (!_trashedPlaces.TryGetValue(parent, out place))
            {
                try
                {
                    var path = await Service.CallAsync<DrivePathInfo>(Methods.DrivePath, new RemoteIdRequest(parent), ChangeLimit);
                    place = path is { Folders.Count: > 0 } ? string.Join("/", path.Folders.Select(f => f.Name)) : null;
                }
                catch (ServiceException)
                {
                    // The folder cannot be read where it was: it is gone, or in the trash itself.
                    place = null;
                }
                catch (ServiceUnavailableException)
                {
                    return;
                }

                _trashedPlaces[parent] = place;
            }
        }

        // Still the same item: another may have been selected while the Drive was asked.
        if (InTrash && ReferenceEquals(Selected, item))
        {
            TrashedPlaceText = place is { Length: > 0 }
                ? $"\"{DisplayText.Safe(item.Name)}\" was in {DisplayText.Safe(place)}. Restore puts it back there."
                : $"The folder \"{DisplayText.Safe(item.Name)}\" was in is gone, or in the trash itself. Restore that folder first: this item then goes back into it.";
        }
    }

    public bool IsConfirmingDelete => Mode == "delete";

    public bool IsConfirmingEmpty => Mode == "empty";

    /// <summary>An item in the trash is selected, and nothing is being asked or done.</summary>
    public bool CanActOnTrashed => InTrash && Selection.Count > 0 && !IsPrompting && !IsDeleting && !IsReadingToEmpty;

    /// <summary>
    /// The trash can be emptied whenever there may be something in it: also while it is still being read, or after
    /// the reading was stopped. Emptying is of the whole trash, and reads it to the end first if that was not done.
    /// </summary>
    public bool CanEmptyTrash => InTrash && !(_listedWhole && Items.Count == 0) && !IsPrompting && !IsDeleting && !IsReadingToEmpty;

    /// <summary>Whether the list shown is the whole of the folder or the trash: read to the end, without a problem.</summary>
    private bool _listedWhole;

    /// <summary>The trash is being read to the end because it is to be emptied.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanActOnTrashed), nameof(CanEmptyTrash))]
    public partial bool IsReadingToEmpty { get; set; }

    /// <summary>
    /// The items "Empty the trash" is for, when the whole trash was listed as the question was asked: those, and no
    /// others. Null when it was not all listed yet: then the whole trash is read first, and all of it is deleted.
    /// </summary>
    private IReadOnlyList<DriveItemViewModel>? _toEmpty;

    public string DeleteQuestion => Target switch
    {
        null => string.Empty,
        _ when _targets.Count > 1 => $"Delete these {_targets.Count:N0} items for good, folders with everything in them: {Named(_targets)}? This cannot be undone: they are gone from your Drive, with every earlier version of them, and Proton cannot bring them back.",
        { IsHeld: true } => "Delete this item for good? It cannot be read on this computer, so DA Drive cannot say what it is. This cannot be undone: it is gone from your Drive, and Proton cannot bring it back.",
        { IsFolder: true } item => $"Delete the folder \"{DisplayText.Safe(item.Name)}\" for good, with everything in it? This cannot be undone: it is gone from your Drive, with every earlier version of its files, and Proton cannot bring it back.",
        var item => $"Delete \"{DisplayText.Safe(item.Name)}\" for good? This cannot be undone: it is gone from your Drive, with every earlier version of it, and Proton cannot bring it back.",
    } + (Target is null || _staying == 0 ? string.Empty : $" ({(_staying == 1 ? "1 other item you selected" : $"{_staying:N0} other items you selected")} went to the trash less than {TrashRules.DeleteForGoodAfterWords} ago and {(_staying == 1 ? "stays" : "stay")} there.)");

    public string EmptyQuestion => _toEmpty switch
    {
        null => $"Delete everything in the trash for good, folders with everything in them? The trash has not been read to the end yet ({Counted(Items.Count, "item")} so far): DA Drive reads all of it first, then deletes all of it, also what is not listed here yet. This cannot be undone: it is gone from your Drive, and Proton cannot bring it back. What went to the trash less than {TrashRules.DeleteForGoodAfterWords} ago stays there.",
        var some when _staying > 0 =>
            $"Delete for good the {Counted(some.Count, "item")} that {(some.Count == 1 ? "has" : "have")} been in the trash for {TrashRules.DeleteForGoodAfterWords} or more, folders with everything in them? This cannot be undone: {(some.Count == 1 ? "it is" : "they are")} gone from your Drive, and Proton cannot bring {(some.Count == 1 ? "it" : "them")} back. "
            + $"The {Counted(_staying, "item")} that went to the trash more recently {(_staying == 1 ? "stays" : "stay")} there.",
        { Count: 1 } => "Delete the 1 item in the trash for good? This cannot be undone: it is gone from your Drive, and Proton cannot bring it back.",
        var all => $"Delete all {all.Count:N0} items in the trash for good, folders with everything in them? This cannot be undone: they are gone from your Drive, and Proton cannot bring them back.",
    };

    /// <summary>What the trash is, said above its list.</summary>
    public static string TrashIntro =>
        "What was removed from your Drive, on any of your devices. It stays here, and counts against your Drive's space, until it is deleted for good. "
        + $"DA Drive deletes for good only what has been here for {TrashRules.DeleteForGoodAfterWords}, so that nothing is destroyed before you can notice it is gone. "
        + "Select an item to see where it was. Restore puts it back there; in a synced folder it then comes back to your computers too.";

    /// <summary>The time now. A test's own clock stands in for it.</summary>
    internal Func<DateTime> UtcNow { get; set; } = static () => DateTime.UtcNow;

    /// <summary>
    /// How many of the items chosen are left out of the question that is open, because they have not been in the trash
    /// long enough to be deleted for good (<see cref="StaysForNow"/>).
    /// </summary>
    private int _staying;

    /// <summary>
    /// Whether DA Drive does not delete the item for good as yet: it has not been in the trash for three days, or when
    /// it went there is not known. The service is what refuses (whatever asks, and by its own reading of the trash);
    /// this is so that a question names only what a yes deletes, and nothing is asked that would be refused.
    /// </summary>
    private bool StaysForNow(DriveItemViewModel item) => DeletableFrom(item) is not { } from || from > UtcNow();

    /// <summary>From when an item in the trash can be deleted for good; null if when it went there is not known.</summary>
    private static DateTime? DeletableFrom(DriveItemViewModel item) => item.Info.TrashedUtc switch
    {
        null => null,
        { } trashed when trashed > DateTime.MaxValue - TrashRules.DeleteForGoodAfter => DateTime.MaxValue,
        { } trashed => trashed + TrashRules.DeleteForGoodAfter,
    };

    /// <summary>What is said instead of a question when nothing chosen can be deleted for good yet.</summary>
    private string StaysText(IReadOnlyList<DriveItemViewModel> items, bool wholeTrash)
    {
        if (items.All(item => item.Info.TrashedUtc is null))
        {
            // Proton gave no time for it (seen only of an item that cannot be read, when its details could not be had).
            return $"When {(items.Count == 1 ? "this item" : "these items")} went to the trash could not be read, and DA Drive deletes for good only what is known to have been in the trash for {TrashRules.DeleteForGoodAfterWords}. "
                + $"Open the trash again later, or delete {(items.Count == 1 ? "it" : "them")} in Proton's web app.";
        }

        var first = items.Select(DeletableFrom).OfType<DateTime>().DefaultIfEmpty().Min();
        var from = first == default ? string.Empty : $" {(items.Count == 1 ? "It" : "The first")} can be deleted here from {first.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)}.";
        var what = items.Count == 1
            ? $"{(items[0].IsHeld ? "This item" : $"\"{DisplayText.Safe(items[0].Name)}\"")} went to the trash less than {TrashRules.DeleteForGoodAfterWords} ago, and stays there for now"
            : wholeTrash
                ? $"Nothing in the trash has been there for {TrashRules.DeleteForGoodAfterWords} yet, so all of it stays for now"
                : $"None of these {items.Count:N0} items has been in the trash for {TrashRules.DeleteForGoodAfterWords} yet, so they stay there for now";

        return $"{what}: DA Drive deletes for good only what has been in the trash that long, so that nothing is destroyed before you can notice it is gone.{from} "
            + $"If {(items.Count == 1 ? "it" : "something")} should not be in the trash, restore it. To free the space sooner, delete {(items.Count == 1 ? "it" : "them")} in Proton's web app.";
    }

    /// <summary>The versions the Drive keeps of <see cref="Target"/>, the newest first.</summary>
    public ObservableCollection<VersionItemViewModel> Versions { get; } = [];

    [ObservableProperty]
    public partial bool IsLoadingVersions { get; set; }

    /// <summary>
    /// Proton's list of the file's versions could not be taken whole (more than are shown, an entry that could not be
    /// read, or the version the file has now missing from it): <see cref="Versions"/> may not be all the Drive keeps.
    /// </summary>
    [ObservableProperty]
    public partial bool VersionsNotWhole { get; set; }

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
    [NotifyPropertyChangedFor(nameof(TrashQuestion), nameof(MoveHeading), nameof(VersionsHeading), nameof(ShareHeading), nameof(RestoreQuestion), nameof(EncryptQuestion), nameof(DeleteQuestion))]
    public partial DriveItemViewModel? Target { get; set; }

    /// <summary>
    /// The items the open prompt is about, where it can be about several (moving, the trash, deleting for good): taken
    /// when it opened, like <see cref="Target"/>, which is the first of them.
    /// </summary>
    private IReadOnlyList<DriveItemViewModel> _targets = [];

    /// <summary>The folder a new folder goes into: the one shown when it was asked for.</summary>
    private string _targetFolderId = string.Empty;

    public bool IsPrompting => Mode.Length > 0;

    public string TrashQuestion => Target switch
    {
        null => string.Empty,
        _ when _targets.Count > 1 => $"Move these {_targets.Count:N0} items to your Drive's trash: {Named(_targets)}? They can be restored from there. Those in a synced folder are also moved to this computer's Trash.",
        { IsNotOurs: true } item => $"Move \"{DisplayText.Safe(item.Name)}\" to your Drive's trash? It can be restored from there. It was never synced, so nothing changes on your computers.",
        var item => $"Move \"{DisplayText.Safe(item.Name)}\" to your Drive's trash? It can be restored from there. If it is in a synced folder, it is also moved to this computer's Trash.",
    };

    /// <summary>The first few of the items a question is about, by name, so that it says which it means and not only how many.</summary>
    private static string Named(IReadOnlyList<DriveItemViewModel> items)
    {
        const int Shown = 3;
        var names = items.Take(Shown).Select(item => item.IsHeld ? "an item that cannot be read" : $"\"{DisplayText.Safe(item.Name)}\"").ToList();

        return items.Count > Shown
            ? $"{string.Join(", ", names)} and {Counted(items.Count - Shown, "other")}"
            : $"{string.Join(", ", names.SkipLast(1))} and {names[^1]}";
    }

    /// <summary>What "Move here" will do, said on the button: the folder clicked in the list is where the items go, not the folder the list is of.</summary>
    public string MoveHereText => MovePicker.Path.Count == 0
        ? "Move here"
        : $"Move to \"{DisplayText.Safe(MovePicker is { IsAtTop: true, HasChosenInList: false } ? MovePicker.Path[0].Name : MovePicker.ChosenName)}\"";

    /// <summary>
    /// Said under the move picker when the folder the items would go to is one the user shares, or is in one (as last
    /// read): what is moved there can then be seen by those it is shared with, which a move does not otherwise say
    /// (review of 16 December, B3). Not where the items are in that folder already, nor where it is not known what is
    /// shared: nothing is said then. It asks nothing: the move is the user's to make.
    /// </summary>
    public string? MoveSharedNote
    {
        get
        {
            if (!IsMoving || MovePicker.Path.Count == 0 || _sharedIds.Count == 0)
            {
                return null;
            }

            // The folder chosen, then those it is in, nearest first.
            var chosen = MovePicker.Selected is { } picked ? [new Crumb(picked.Id, picked.Name)] : Array.Empty<Crumb>();
            var shared = chosen.Concat(MovePicker.Path.Reverse()).FirstOrDefault(c => _sharedIds.Contains(c.Id));
            if (shared is null || Path.Any(c => c.Id == shared.Id))
            {
                return null;
            }

            var why = "so those it is shared with can see what you move into it.";

            return shared.Id == MovePicker.ChosenId
                ? $"\"{DisplayText.Safe(shared.Name)}\" is shared, {why}"
                : $"\"{DisplayText.Safe(MovePicker.ChosenName)}\" is in \"{DisplayText.Safe(shared.Name)}\", which is shared, {why}";
        }
    }

    private void MoveChosenChanged()
    {
        OnPropertyChanged(nameof(MoveHereText));
        OnPropertyChanged(nameof(MoveSharedNote));
    }

    /// <summary>The Drive folders synced on this computer, with what they are called here: kept from the latest state.</summary>
    private IReadOnlyList<FolderInfo> _syncFolders = [];

    /// <summary>
    /// The sync folder the page is in (the one nearest the folder shown, along its path), or null. What is in one is
    /// moved only within it: the move panel starts at its top and goes no higher.
    /// </summary>
    private Crumb? SyncFolderShown()
    {
        for (var i = Path.Count - 1; i >= 0; i--)
        {
            if (_syncFolders.FirstOrDefault(f => f.RemoteFolderId == Path[i].Id) is { } folder)
            {
                return new Crumb(folder.RemoteFolderId, Path[i].Name);
            }
        }

        return null;
    }



    public string MoveHeading => Target switch
    {
        null => "Move to:",
        _ when _targets.Count > 1 => $"Move these {_targets.Count:N0} items ({Named(_targets)}) to:",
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
    public bool ShowsNotEncrypted => Selected is { IsNotOurs: true } && !IsPrompting && !InTrash;

    [ObservableProperty]
    public partial string NameInput { get; set; } = string.Empty;

    public bool HasSelection => Selection.Count > 0 && !InTrash;

    /// <summary>A file is selected, or among those selected.</summary>
    public bool SelectedIsFile => !InTrash && Selection.Any(item => !item.IsFolder);

    /// <summary>There is something to download in what is selected: a file, or a folder that can be read here.</summary>
    public bool CanDownload => !AtComputers && !InTrash && Selection.Any(item => item.CanBeDownloaded);

    /// <summary>The one item selected is a Proton Doc or Sheet: it can be opened in the browser.</summary>
    public bool SelectedIsDocument => !InTrash && Selected is { IsDocument: true, IsHeld: false };

    /// <summary>
    /// Opens the selected Proton Doc or Sheet in the browser, at the address the service gives for it. The address
    /// carries the Drive's IDs for the item, so it goes the way the sign-in page does: not on a command line.
    /// </summary>
    [RelayCommand]
    private async Task OpenDocumentAsync()
    {
        if (!SelectedIsDocument || Selected is not { } item)
        {
            return;
        }

        string? address = null;
        if (await TryAsync(async () => address = await Service.CallAsync<string>(Methods.DocumentAddress, new RemoteIdRequest(item.Info.Id), TimeSpan.FromSeconds(70))) && address is not null)
        {
            OpenAddress(address);
        }
    }

    /// <summary>How an address is opened in the browser; a test sees what would be opened instead.</summary>
    internal Action<string> OpenAddress { get; set; } = Desktop.OpenDocument;

    /// <summary>The one item selected is a Proton Doc of the user's own Drive: it can be written as Markdown here.</summary>
    public bool SelectedCanExport => SelectedIsDocument && InOwnFolder && Selected is { Info.Document: "doc" };

    /// <summary>The name offered for a document written as Markdown: its own, with ".md" in place of ".protondoc".</summary>
    public static string MarkdownName(string name)
    {
        var stem = name.EndsWith(".protondoc", StringComparison.OrdinalIgnoreCase) ? name[..^".protondoc".Length] : name;
        return (stem.Length > 0 ? stem : "Document") + ".md";
    }

    /// <summary>
    /// Writes the selected Proton Doc as Markdown into a new file, read and checked by the service; says what it could
    /// not check of it.
    /// </summary>
    public async Task ExportDocumentAsync(DriveItemViewModel item, string path)
    {
        DocumentExportInfo? result = null;
        if (!await TryAsync(async () => result = await Service.CallAsync<DocumentExportInfo>(Methods.ExportDocument, new DocumentExportRequest(item.Info.Id, path), TimeSpan.FromSeconds(110))) || result is null)
        {
            return;
        }

        var said = new List<string> { $"\"{DisplayText.Safe(item.Name)}\" is written as Markdown to {DisplayText.Safe(System.IO.Path.GetFileName(path))}." };
        if (result.Unchecked.Count > 0)
        {
            said.Add($"It holds changes by {string.Join(", ", result.Unchecked.Select(DisplayText.Safe))} that DA Drive could not check: it has no key of theirs it trusts (only people proven editors of what you share are).");
        }

        if (result.Anonymous > 0)
        {
            said.Add($"{(result.Anonymous == 1 ? "One change was" : $"{result.Anonymous:N0} changes were")} made by someone without a Proton account, through a public link: unsigned.");
        }

        if (result.Incomplete)
        {
            said.Add("Some changes build on others Proton's Docs service did not hand out, so what they wrote is missing. Open the document in the browser for a moment and export it again.");
        }

        Report(string.Join(" ", said));
    }

    /// <summary>The selected item is in an encrypted folder and was not made by DA Drive for it.</summary>
    public bool SelectedIsNotEncrypted => Selected is { IsNotEncrypted: true };

    /// <summary>An item like any other: one that can be renamed. (One DA Drive did not make is renamed where it was made.)</summary>
    public bool SelectedIsOwn => Selected is { IsNotOurs: false };

    /// <summary>Renamed here: not while the folder at the top it is under waits for the user's word (<see cref="TopQuestion"/>).</summary>
    public bool SelectedCanRename => TopQuestion is null && (InOwnFolder && SelectedIsOwn ||
        InShared && !InSharedTop && Selected is { Info.SharedEditor: true, IsHeld: false });

    public bool CanUploadSharedVersion => InShared && Selected is { Info.SharedEditor: true, IsFolder: false, IsHeld: false, IsDocument: false } && !HasSeveralSelected;

    /// <summary>
    /// The question about the folder at the top of the Drive that the page is in, when this computer cannot tell whether
    /// it is plain or one of the user's encrypted folders (one not set up here, with no header to be seen): asked once,
    /// before anything is put into it or changed there from this page. Null when there is none.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanWriteHere), nameof(SelectedCanRename), nameof(TopQuestionText))]
    public partial TopFolderQuestionInfo? TopQuestion { get; set; }

    /// <summary>Something can be put into the folder shown, or made there: one of the user's own, placed.</summary>
    public bool ShowsWriteActions => InOwnFolder || InShared && Path.Count > 1 && Path[^1].SharedEditor;
    public bool CanWriteHere => ShowsWriteActions && TopQuestion is null;

    public string TopQuestionText => TopQuestion is { } question
        ? $"Is \"{DisplayText.Safe(question.Name)}\" a plain folder, or one of your encrypted folders? DA Drive cannot tell from this computer (the folder is not set up here, and the Drive shows no header in it), and asks once before anything is put into it or changed there from this page: an encrypted folder whose header the Drive left out would otherwise take files without DA Drive's encryption."
        : string.Empty;

    [RelayCommand]
    private async Task AnswerTopFolderAsync(string? encrypted)
    {
        if (TopQuestion is not { } question)
        {
            return;
        }

        var isEncrypted = encrypted == "encrypted";
        if (await TryAsync(() => Service.CallAsync(Methods.AnswerTopFolder, new TopFolderAnswer(question.Id, isEncrypted), ChangeLimit)) && TopQuestion == question)
        {
            TopQuestion = null;
            Report(isEncrypted
                ? $"\"{DisplayText.Safe(question.Name)}\" is kept as one of your encrypted folders: nothing is put into it from this computer until its header can be read here (set it up as a sync folder here, or let a computer that syncs it put the header back)."
                : $"\"{DisplayText.Safe(question.Name)}\" is kept as a plain folder on this computer.");
        }
    }

    /// <summary>Asks the service whether the folder at the top the page is in needs the user's word, once the folder is listed.</summary>
    private async Task AskAboutTopFolderAsync(CancellationTokenSource loading)
    {
        if (Path.Count < 2 || !InOwnFolder || InComputers)
        {
            return;
        }

        var top = Path[1].Id;
        TopFolderQuestionInfo? question = null;
        try
        {
            question = await Service.CallAsync<TopFolderQuestionInfo>(Methods.TopFolderQuestion, new RemoteIdRequest(top), timeout: ChangeLimit, cancellationToken: loading.Token);
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException or OperationCanceledException)
        {
            return;
        }

        if (loading == _loading && Path.Count >= 2 && Path[1].Id == top)
        {
            TopQuestion = question;
        }
    }

    /// <summary>A file like any other: one whose versions DA Drive can read.</summary>
    public bool SelectedIsOwnFile => Selected is { IsFolder: false, IsNotOurs: false, IsDocument: false };

    /// <summary>One item of the user's own is selected, in a folder: it can be shared (one in an encrypted folder is refused, and says why).</summary>
    public bool SelectedCanShare => Selected is { IsNotOurs: false, IsHeld: false } && CanShareHere && !HasSeveralSelected;

    // --- Sharing: a public link to the selected item

    public bool IsSharing => Mode == "share";

    public string ShareHeading => Target is { } item ? $"Share \"{DisplayText.Safe(item.Name)}\"" : "Share";

    /// <summary>The link to the item the share box is open for; null while it has none, or before it is known.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLink), nameof(HasNoLink), nameof(LinkText), nameof(LinkDetails))]
    public partial DriveLinkInfo? Link { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoLink))]
    public partial bool IsLoadingLink { get; set; }

    public bool HasLink => Link is not null;

    public bool HasNoLink => Link is null && !IsLoadingLink;

    /// <summary>The whole address, the part after <c>#</c> included: what opens the item. Shown to be copied; never logged.</summary>
    public string LinkText => Link?.Url ?? string.Empty;

    public string LinkDetails => Link is not { } link ? string.Empty
        : (link.ExpiresUtc is { } expires ? $"Works until {expires.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)}." : "Does not expire.")
          + (link.HasPassword ? " Asks for your password too." : string.Empty);

    /// <summary>How long a link works: chosen when it is made or changed.</summary>
    public IReadOnlyList<string> ExpiryChoices { get; } = ["Never expires", "Expires in a day", "Expires in a week", "Expires in 30 days"];

    [ObservableProperty]
    public partial int ExpiryChoice { get; set; }

    /// <summary>A password of the user's, asked for besides the link; empty for none.</summary>
    [ObservableProperty]
    public partial string LinkPassword { get; set; } = string.Empty;

    /// <summary>Changing a link: its expiry kept as it is (the first), or set anew.</summary>
    public IReadOnlyList<string> ChangeExpiryChoices { get; } = ["Expiry as it is", "Never expires", "Expires in a day", "Expires in a week", "Expires in 30 days"];

    [ObservableProperty]
    public partial int ChangeExpiryChoice { get; set; }

    /// <summary>Changing a link: its password kept as it is (the first), taken away, or a new one (typed beside it).</summary>
    public IReadOnlyList<string> ChangePasswordChoices { get; } = ["Password as it is", "No password", "A new password"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TakesNewPassword))]
    public partial int ChangePasswordChoice { get; set; }

    public bool TakesNewPassword => ChangePasswordChoice == 2;

    [ObservableProperty]
    public partial bool IsConfirmingStopSharing { get; set; }

    /// <summary>Copies a text to the clipboard of the window the page is in; set by the view.</summary>
    public Func<string, Task>? CopyText { get; set; }

    [ObservableProperty]
    public partial string? CopiedText { get; set; }

    private DateTime? ExpiresFor(int choice) => choice switch
    {
        1 => DateTime.UtcNow.AddDays(1),
        2 => DateTime.UtcNow.AddDays(7),
        3 => DateTime.UtcNow.AddDays(30),
        _ => null,
    };

    /// <summary>Opens the share box for the selected item, with its link if it has one.</summary>
    [RelayCommand]
    private async Task StartShareAsync()
    {
        if (!SelectedCanShare || Selected is not { } item)
        {
            return;
        }

        Target = item;
        Link = null;
        LinkPassword = string.Empty;
        ExpiryChoice = 0;
        ChangeExpiryChoice = 0;
        ChangePasswordChoice = 0;
        CopiedText = null;
        People.Clear();
        InviteEmail = string.Empty;
        InviteRole = 0;
        Mode = "share";
        IsLoadingLink = true;
        _ = LoadPeopleAsync(item);
        try
        {
            DriveLinkInfo? link = null;
            if (await TryAsync(async () => link = await Service.CallAsync<DriveLinkInfo>(Methods.GetDriveLink, new RemoteIdRequest(item.Info.Id), ChangeLimit))
                && Mode == "share" && ReferenceEquals(Target, item))
            {
                Link = link;
            }
        }
        finally
        {
            IsLoadingLink = false;
        }
    }

    [RelayCommand]
    private async Task MakeLinkAsync()
    {
        if (Target is not { } item || Link is not null)
        {
            return;
        }

        DriveLinkInfo? made = null;
        if (await TryAsync(async () => made = await Service.CallAsync<DriveLinkInfo>(Methods.CreateDriveLink, new DriveLinkRequest(item.Info.Id, ExpiresFor(ExpiryChoice), Password()), ChangeLimit))
            && Mode == "share" && ReferenceEquals(Target, item))
        {
            Link = made;
            LinkPassword = string.Empty;
            item.IsShared = true;
        }
    }

    [RelayCommand]
    private async Task ChangeLinkAsync()
    {
        if (Target is not { } item || Link is null)
        {
            return;
        }

        // Each setting kept as it is unless it is changed: one left out was dropped before (review of 6 December, finding 5).
        if (ChangePasswordChoice == 2 && LinkPassword.Length == 0)
        {
            Report("Type the new password first.");

            return;
        }

        var request = new DriveLinkRequest(
            item.Info.Id,
            ExpiresFor(ChangeExpiryChoice - 1),
            ChangePasswordChoice == 2 ? Password() : null,
            KeepExpiry: ChangeExpiryChoice == 0,
            KeepPassword: ChangePasswordChoice == 0);
        DriveLinkInfo? changed = null;
        if (await TryAsync(async () => changed = await Service.CallAsync<DriveLinkInfo>(Methods.UpdateDriveLink, request, ChangeLimit))
            && Mode == "share" && ReferenceEquals(Target, item))
        {
            Link = changed;
            LinkPassword = string.Empty;
            ChangeExpiryChoice = 0;
            ChangePasswordChoice = 0;
        }
    }

    [RelayCommand]
    private async Task RemoveLinkAsync()
    {
        if (Target is { } item && await TryAsync(() => Service.CallAsync(Methods.RemoveDriveLink, new RemoteIdRequest(item.Info.Id), ChangeLimit)) && ReferenceEquals(Target, item))
        {
            Link = null;
        }
    }

    [RelayCommand]
    private void AskToStopSharing() => IsConfirmingStopSharing = true;

    [RelayCommand]
    private void KeepSharing() => IsConfirmingStopSharing = false;

    [RelayCommand]
    private async Task StopSharingAsync()
    {
        IsConfirmingStopSharing = false;
        if (Target is { } item && await TryAsync(() => Service.CallAsync(Methods.StopSharing, new RemoteIdRequest(item.Info.Id), ChangeLimit)) && ReferenceEquals(Target, item))
        {
            Link = null;
            People.Clear();
            item.IsShared = false;
        }
    }

    [RelayCommand]
    private async Task CopyLinkAsync()
    {
        if (Link is { } link && CopyText is { } copy && await TryAsync(() => copy(link.Url)))
        {
            CopiedText = "Copied. Whoever has the link can open it: send it only to whom it is for.";
        }
    }

    private string? Password() => LinkPassword.Length == 0 ? null : LinkPassword;

    /// <summary>Whom the item in the share box is shared with, and who is invited to it.</summary>
    public ObservableCollection<PersonItemViewModel> People { get; } = [];

    /// <summary>The address of a Proton user to share the item with.</summary>
    [ObservableProperty]
    public partial string InviteEmail { get; set; } = string.Empty;

    /// <summary>"Can view" (0) or "Can edit" (1), for whom is invited next.</summary>
    [ObservableProperty]
    public partial int InviteRole { get; set; }

    public IReadOnlyList<string> RoleChoices { get; } = ["Can view", "Can edit"];

    private async Task LoadPeopleAsync(DriveItemViewModel item)
    {
        List<DrivePersonInfo>? people = null;
        if (await TryAsync(async () => people = await Service.CallAsync<List<DrivePersonInfo>>(Methods.ListPeople, new RemoteIdRequest(item.Info.Id), ChangeLimit))
            && Mode == "share" && ReferenceEquals(Target, item))
        {
            People.Clear();
            foreach (var person in people ?? [])
            {
                People.Add(new PersonItemViewModel(person));
            }
        }
    }

    [RelayCommand]
    private async Task InviteAsync()
    {
        if (Target is not { } item || InviteEmail.Trim().Length == 0)
        {
            return;
        }

        DrivePersonInfo? invited = null;
        if (await TryAsync(async () => invited = await Service.CallAsync<DrivePersonInfo>(Methods.ShareWith, new ShareWithRequest(item.Info.Id, InviteEmail.Trim(), InviteRole == 1), ChangeLimit))
            && invited is not null && Mode == "share" && ReferenceEquals(Target, item))
        {
            People.Add(new PersonItemViewModel(invited));
            InviteEmail = string.Empty;
        }
    }

    [RelayCommand]
    private async Task RemovePersonAsync(PersonItemViewModel? person)
    {
        if (Target is { } item && person is not null
            && await TryAsync(() => Service.CallAsync(Methods.RemovePerson, new PersonRequest(item.Info.Id, person.Info.Id, person.Info.Pending), ChangeLimit))
            && ReferenceEquals(Target, item))
        {
            People.Remove(person);
        }
    }

    /// <summary>Makes someone a viewer where they can edit, or an editor where they can view.</summary>
    [RelayCommand]
    private async Task ChangeRoleAsync(PersonItemViewModel? person)
    {
        if (Target is { } item && person is not null
            && await TryAsync(() => Service.CallAsync(Methods.ChangeRole, new RoleRequest(item.Info.Id, person.Info.Id, person.Info.Pending, !person.Info.Editor, person.Info.Email), ChangeLimit))
            && ReferenceEquals(Target, item))
        {
            var at = People.IndexOf(person);
            if (at >= 0)
            {
                People[at] = new PersonItemViewModel(person.Info with { Editor = !person.Info.Editor });
            }
        }
    }

    /// <summary>Has Proton send an invitation's email once more.</summary>
    [RelayCommand]
    private async Task ResendInvitationAsync(PersonItemViewModel? person)
    {
        if (Target is { } item && person is { CanResend: true }
            && await TryAsync(() => Service.CallAsync(Methods.ResendInvitation, new PersonRequest(item.Info.Id, person.Info.Id, Pending: true), ChangeLimit)))
        {
            Report($"The invitation's email was sent to {DisplayText.Safe(person.Email)} again.");
        }
    }

    /// <summary>Anything but an item with one of the user's own names and something else under it: that one stays where it is.</summary>
    public bool SelectedCanMove => !InComputers && Selection.Count > 0 && Selection.All(item => !item.IsContentNotOurs);

    public bool IsConfirmingEncrypt => Mode == "encrypt";

    public bool IsNaming => Mode is "new-folder" or "rename" or "new-album" or "rename-album";

    // --- A public link someone gave: opened as a visitor, and what it gives downloaded.

    public bool IsVisiting => Mode == "visit";

    /// <summary>The link's address, as pasted.</summary>
    [ObservableProperty]
    public partial string VisitAddress { get; set; } = string.Empty;

    /// <summary>Its owner's password, where it needs one.</summary>
    [ObservableProperty]
    public partial string VisitPassword { get; set; } = string.Empty;

    /// <summary>What the link gives, once opened; null until then, or after the address or password changed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisitText), nameof(CanDownloadVisit), nameof(VisitNeedsPassword))]
    public partial PublicLinkInfo? Visit { get; set; }

    /// <summary>The link needs its owner's password besides its address (asked for once it said so).</summary>
    public bool VisitNeedsPassword => Visit is { NeedsPassword: true } || _visitAskedPassword;

    private bool _visitAskedPassword;
    private int _visitRevision;

    public bool CanDownloadVisit => Visit is { NeedsPassword: false, Name: not null };

    public string VisitText => Visit switch
    {
        null => "Paste a Proton Drive link someone gave you (it begins with https://drive.proton.me/urls/), then Open. It is opened as a visitor would open it: Proton is not told that it is you.",
        { NeedsPassword: true } => "This link needs the password its owner gave it, besides its address.",
        { IsFolder: true } => $"The link gives the folder \"{DisplayText.Safe(Visit.Name ?? "")}\", with everything in it.",
        _ => $"The link gives the file \"{DisplayText.Safe(Visit.Name ?? "")}\"{(Visit.Size is { } size ? $" ({Desktop.Bytes(size)})" : "")}.",
    };

    partial void OnVisitAddressChanged(string value)
    {
        _visitRevision++;
        _visitAskedPassword = false;
        VisitPassword = string.Empty;
        Visit = null;
        OnPropertyChanged(nameof(VisitNeedsPassword));
    }

    partial void OnVisitPasswordChanged(string value)
    {
        _visitRevision++;
        if (Visit is { NeedsPassword: false })
        {
            Visit = null;
        }
    }

    [RelayCommand]
    private void StartVisit()
    {
        CancelMode();
        Mode = "visit";
    }

    /// <summary>Opens the link to say what it gives (nothing is downloaded yet).</summary>
    [RelayCommand]
    private async Task OpenVisitAsync()
    {
        if (VisitAddress.Trim().Length == 0)
        {
            return;
        }

        // The text boxes stay editable while Proton answers. Only the exact request still on screen can enable Download.
        var revision = _visitRevision;
        var request = new PublicLinkRequest(VisitAddress.Trim(), VisitPassword.Length > 0 ? VisitPassword : null);
        PublicLinkInfo? info = null;
        if (await TryAsync(async () => info = await Service.CallAsync<PublicLinkInfo>(Methods.OpenPublicLink, request, TimeSpan.FromSeconds(75)))
            && info is not null && IsVisiting && revision == _visitRevision)
        {
            _visitAskedPassword |= info.NeedsPassword;
            Visit = info;
        }
    }

    /// <summary>Downloads what the opened link gives into a local folder, under its own name.</summary>
    public async Task DownloadVisitAsync(string localFolder)
    {
        if (!CanDownloadVisit || Visit is not { } visit)
        {
            return;
        }

        var request = new PublicLinkDownloadRequest(VisitAddress.Trim(), VisitPassword.Length > 0 ? VisitPassword : null, localFolder);
        if (await TryAsync(() => Service.CallAsync<int>(Methods.DownloadPublicLink, request, TimeSpan.FromSeconds(75))))
        {
            CancelMode();
            Report($"\"{DisplayText.Safe(visit.Name ?? "")}\" is being downloaded from the link; it shows among the transfers below.");
        }
    }

    public bool IsConfirmingTrash => Mode == "trash";

    public bool IsMoving => Mode == "move";

    public string CurrentId => Path.Count > 0 ? Path[^1].Id : string.Empty;

    /// <summary>
    /// The folder shown, as the activity list says it: its path without "My files", which is where everything is. Taken
    /// when a dialog opens, as <see cref="CurrentId"/> is: the page may have moved on by the time it closes.
    /// </summary>
    public DrivePlace CurrentPlace => new(
        string.Join('/', Path.Skip(AwayFromMyFiles ? 0 : 1).Select(crumb => crumb.Name)),
        [.. Path.Select(crumb => crumb.Id)]);

    private int _pageVisit;

    // ShownAsync reads this location afresh. Keep the path, layout and filters,
    // but release a hidden listing unless a pending operation still needs it.
    internal void LeavePage()
    {
        _pageVisit++;
        if (IsPrompting || IsDeleting || IsReadingToEmpty || (!IsLoading && !FindingPhotos && Items.Count == 0)) return;
        var loading = _loading;
        _loading = null;
        loading?.Cancel();
        IsLoading = false;
        Items.Clear();
        _listedWhole = false;
        _trashedPlaces.Clear();
        if (IsPhotosPage) ResetPhotoView(CurrentId);
        else SetSelection([]);
    }

    public override async Task ShownAsync()
    {
        if (IsPhotosPage)
        {
            // The timeline, the first time and after a sign-out; otherwise where the page was.
            if (Path.Count == 0)
            {
                Path.Add(new Crumb(PhotosIds.Timeline, "Photos"));
            }

            await LoadAsync();

            return;
        }

        if (await EnsureLocationAsync()) await LoadAsync();
    }

    // Opening the page and showing a specific file (from the file manager) can overlap. A late
    // root lookup must not restart that file's listing, clear its selection or reopen a hidden page.
    private async Task<bool> EnsureLocationAsync()
    {
        if (Path.Count > 0) return true;
        _loading?.Cancel();
        var loading = _loading = new CancellationTokenSource();
        IsLoading = true;
        LoadingText = "Reading the folder…";
        try
        {
            var root = await Service.CallAsync<string>(Methods.DriveRoot, cancellationToken: loading.Token);
            if (loading != _loading || loading.IsCancellationRequested || Path.Count > 0) return false;
            Path.Add(new Crumb(root!, "My files"));
            return true;
        }
        catch (OperationCanceledException) when (loading.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            if (loading == _loading) Report(ex.Message);
            return false;
        }
        finally
        {
            if (loading == _loading) IsLoading = false;
        }
    }

    public override void Update(ServiceState state)
    {
        _syncFolders = state.Folders;

        // Said on the Drive page, where what they are about is: not twice.
        var changedKeys = IsPhotosPage ? [] : state.ChangedKeys ?? [];
        if (!changedKeys.SequenceEqual(ChangedKeys, StringComparer.Ordinal))
        {
            ChangedKeys.Clear();
            foreach (var email in changedKeys)
            {
                ChangedKeys.Add(email);
            }

            OnPropertyChanged(nameof(HasChangedKeys));
            OnPropertyChanged(nameof(ChangedKeysText));
        }

        var editorsToConfirm = IsPhotosPage ? [] : state.EditorsToConfirm ?? [];
        if (!editorsToConfirm.SequenceEqual(EditorsToConfirm, StringComparer.Ordinal))
        {
            EditorsToConfirm.Clear();
            foreach (var email in editorsToConfirm)
            {
                EditorsToConfirm.Add(email);
            }

            OnPropertyChanged(nameof(HasEditorsToConfirm));
            OnPropertyChanged(nameof(EditorsToConfirmText));
        }

        if (!state.Account.SignedIn)
        {
            ComputerName = "";
            _ownPath.Clear();
            StopVideo();
            SignedOut?.Invoke();
            ResetPhotoView();
            // Signed out: nothing of the account before is left for the next, a question half asked included.
            _pageVisit++;
            _loading?.Cancel();
            _loading = null;
            IsLoading = false;
            _deleting?.Cancel();
            _sharedIds.Clear();
            Invitations.Clear();
            InvitationsProblem = null;
            _lockedFolders.Clear();
            Path.Clear();
            Items.Clear();
            SetSelection([]);
            InTrash = false;
            CancelMode();
        }

        if (!_latestTransfers.SequenceEqual(state.Transfers))
        {
            _latestTransfers = state.Transfers.ToArray();
            if (_latestTransfers.Count <= TransfersShown) _showAllTransfers = false;
            RefreshTransfers();
        }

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
    }

    private IReadOnlyList<TransferInfo> _latestTransfers = [];
    private bool _showAllTransfers;

    [RelayCommand]
    private void ToggleTransfers()
    {
        _showAllTransfers = !_showAllTransfers;
        RefreshTransfers();
    }

    private void RefreshTransfers()
    {
        // Which are shown: running and failed ones first, so that a failure is never pushed out of sight by those after
        // it. In what order: newest first, whatever each is doing, so that a line never changes places with another
        // under the pointer as one ends or starts (they did, at every change of state).
        var shown = _latestTransfers
            .OrderBy(t => t.Status switch { ActivityStatus.InProgress => 0, ActivityStatus.Waiting => 1, ActivityStatus.Failed => 2, _ => 3 })
            .ThenByDescending(t => t.Id)
            .Take(_showAllTransfers ? _latestTransfers.Count : TransfersShown)
            .OrderByDescending(t => t.Id)
            .ToList();
        var byId = shown.ToDictionary(t => t.Id);
        ListSync.Update(
            Transfers,
            [.. shown.Select(t => t.Id)],
            line => line.Id,
            id => new TransferItemViewModel(
                byId[id],
                () => TryAsync(() => Service.CallAsync(Methods.CancelTransfer, new TransferIdRequest(id))),
                () => TryAsync(() => Service.CallAsync<int>(Methods.ResumeTransfer, new TransferIdRequest(id))),
                paused => TryAsync(() => Service.CallAsync(Methods.PauseTransfer, new PauseTransferRequest(id, paused)))));
        foreach (var line in Transfers)
        {
            line.Update(byId[line.Id]);
        }

        HasTransfers = Transfers.Count > 0;
        MoreTransfers = _latestTransfers.Count <= TransfersShown ? null
            : _showAllTransfers ? "Show fewer" : $"Show all {_latestTransfers.Count:N0} transfers";
        CanClearTransfers = _latestTransfers.Any(t => t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting));
    }

    private const int TransfersShown = 8;

    [ObservableProperty]
    public partial string? MoreTransfers { get; set; }

    [ObservableProperty]
    public partial bool CanClearTransfers { get; set; }

    [RelayCommand]
    private Task ClearTransfersAsync() => TryAsync(() => Service.CallAsync(Methods.ClearTransfers));

    /// <summary>Uploads a file chosen in the file dialog into the folder that was shown when the dialog opened.</summary>
    public Task UploadSharedVersionAsync(string localPath, string id, DrivePlace? place = null) =>
        TryAsync(() => Service.CallAsync(Methods.UploadSharedVersion, new UploadSharedVersionRequest(localPath, id, place)));

    public Task UploadAsync(string localPath, string folderId, DrivePlace? place = null) =>
        TryAsync(() => Service.CallAsync(Methods.Upload, new UploadRequest(localPath, folderId, place)));

    /// <summary>Uploads a folder chosen in the folder dialog, with everything in it, into the folder that was shown when the dialog opened: one transfer.</summary>
    public Task UploadFolderAsync(string localFolder, string folderId, DrivePlace? place = null) =>
        TryAsync(() => Service.CallAsync(Methods.UploadFolder, new UploadRequest(localFolder, folderId, place)));

    /// <summary>
    /// Downloads a file to the place and under the name chosen in the save dialog. The file is the one that was
    /// selected when the dialog opened: the page may have moved on by the time it closes.
    /// </summary>
    public Task DownloadAsync(DriveItemViewModel item, string localPath, DrivePlace? place = null) => item is { IsFolder: false } && PlaceOf(localPath) is var (folder, name)
        ? TryAsync(() => Service.CallAsync(item.IsNotOurs ? Methods.DownloadNotEncrypted : Methods.Download, new DownloadRequest(item.Info.Id, name, folder, place)))
        : Task.CompletedTask;

    /// <summary>
    /// Downloads what was selected when the folder dialog opened into the folder chosen there, each item under its own
    /// name: a file as a file, a folder with everything in it. Each becomes a transfer of its own: one that cannot be
    /// written (something of that name is there) fails by itself, and says so in the list of transfers, where nothing
    /// is written over. A folder that cannot be read here, or that DA Drive did not make for its encrypted folder, is
    /// left out, and said to be.
    /// </summary>
    public async Task DownloadManyAsync(IReadOnlyList<DriveItemViewModel> items, string localFolder, DrivePlace? place = null)
    {
        var wanted = items.Where(item => item.CanBeDownloaded).ToList();
        if (wanted.Count == 0 || string.IsNullOrEmpty(localFolder))
        {
            return;
        }

        var started = 0;
        foreach (var item in wanted)
        {
            var method = item.IsFolder ? Methods.DownloadFolder : item.IsNotOurs ? Methods.DownloadNotEncrypted : Methods.Download;
            if (!await TryAsync(() => Service.CallAsync(method, new DownloadRequest(item.Info.Id, item.Name, localFolder, WithItself(place, item)))))
            {
                // Said already: the service refused, or does not answer. The rest are not asked for.
                return;
            }

            started++;
        }

        if (wanted.Count < items.Count)
        {
            var left = items.Count - wanted.Count;
            Report($"{Counted(started, "download")} started. {Counted(left, "folder")} among what was selected {(left == 1 ? "was" : "were")} left out: a folder that is held, or that DA Drive did not make for its encrypted folder, is not downloaded whole.");
        }
    }

    /// <summary>A folder downloaded may be an archive itself: it is one of the folders its line is about.</summary>
    private static DrivePlace? WithItself(DrivePlace? place, DriveItemViewModel item) =>
        place is not null && item.IsFolder ? place with { Folders = [.. place.Folders, item.Info.Id] } : place;

    /// <summary>
    /// Opens the page at a folder on the Drive, with an item in it selected: where a sync folder's card sends the user
    /// to see an item it tells of, and where "Show in DA Drive" in a file manager does. With no item, the folder alone.
    /// </summary>
    public async Task ShowAsync(string folderId, string? itemId)
    {
        var visit = ++_pageVisit;
        DrivePathInfo? path = null;
        if (!await TryAsync(async () => path = await Service.CallAsync<DrivePathInfo>(Methods.DrivePath, new RemoteIdRequest(folderId), ChangeLimit))
            || visit != _pageVisit || path is not { Folders.Count: > 0 })
        {
            return;
        }

        CancelMode();
        InTrash = false;
        Path.Clear();
        foreach (var place in path.Folders)
        {
            Path.Add(new Crumb(place.Id, place.Name));
        }

        if (await LoadAsync() && visit == _pageVisit && CurrentId == folderId && itemId is not null)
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
        if (Selected is not { IsNotEncrypted: true } item || InTrash)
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
        // A folder the user shares opens where it is, in "My files".
        if (item is { IsFolder: true } && InSharedByMe)
        {
            await ShowAsync(item.Info.Id, null);

            return;
        }

        // A folder in the trash is not opened: it is put back, or deleted, as a whole.
        if (item is { IsFolder: true } && !InTrash)
        {
            var crumb = new Crumb(item.Info.Id, item.Name, item.Info.SharedEditor);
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
        InTrash = false;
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
        if (!CanWriteHere)
        {
            return;
        }

        NameInput = string.Empty;
        _targetFolderId = CurrentId;
        Mode = "new-folder";
    }

    [RelayCommand]
    private void StartRename()
    {
        if (SelectedCanRename && Selected is { } item)
        {
            Target = item;
            NameInput = item.Name;
            Mode = "rename";
        }
    }

    [RelayCommand]
    private void StartTrash()
    {
        if (Selection.Count > 0 && !InTrash)
        {
            _targets = [.. Selection];
            Target = _targets[0];
            OnPropertyChanged(nameof(TrashQuestion));
            Mode = "trash";
        }
    }

    [RelayCommand]
    private async Task StartMoveAsync()
    {
        if (SelectedCanMove && !InTrash)
        {
            _targets = [.. Selection];
            Target = _targets[0];
            OnPropertyChanged(nameof(MoveHeading));
            Mode = "move";

            // What is in a sync folder is moved only within it (the owner, 2026-12-05): moved out on the Drive, it would be
            // removed from this computer. Items DA Drive did not make, moved out of an encrypted folder, are not synced.
            await MovePicker.StartAsync(Target.IsNotEncrypted ? null : SyncFolderShown());
        }
    }

    /// <summary>Shows the versions the Drive keeps of the selected file.</summary>
    [RelayCommand]
    private async Task StartVersionsAsync()
    {
        if (Selected is not { IsFolder: false, IsNotOurs: false, IsDocument: false } item || InTrash)
        {
            return;
        }

        Target = item;
        Versions.Clear();
        VersionsNotWhole = false;
        RestoreCandidate = null;
        Mode = "versions";
        IsLoadingVersions = true;
        try
        {
            DriveVersionsInfo? listed = null;
            if (await TryAsync(async () => listed = await Service.CallAsync<DriveVersionsInfo>(Methods.ListVersions, new RemoteIdRequest(item.Info.Id), ChangeLimit)) && listed is not null)
            {
                // Still the same question: the prompt may have been closed, or opened for another file, meanwhile.
                if (Mode == "versions" && ReferenceEquals(Target, item))
                {
                    foreach (var version in listed.Versions)
                    {
                        Versions.Add(new VersionItemViewModel(version, item.Name));
                    }

                    VersionsNotWhole = !listed.Complete;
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
    public Task DownloadVersionAsync(DriveItemViewModel item, VersionItemViewModel version, string localPath, DrivePlace? place = null) => PlaceOf(localPath) is var (folder, name)
        ? TryAsync(() => Service.CallAsync(Methods.DownloadVersion, new VersionDownloadRequest(item.Info.Id, version.Info.Id, name, folder, place)))
        : Task.CompletedTask;

    [RelayCommand]
    private void AskToRestore(VersionItemViewModel? version) => RestoreCandidate = version is { CanRestore: true } ? version : null;

    [RelayCommand]
    private void CancelRestore() => RestoreCandidate = null;

    [RelayCommand]
    private async Task ConfirmRestoreAsync()
    {
        if (Target is { } item && RestoreCandidate is { } version
            && await TryAsync(() => Service.CallAsync(Methods.RestoreVersion, new VersionRestoreRequest(item.Info.Id, version.Info.Id, item.Name, CurrentPlace))))
        {
            CancelMode();
        }
    }

    /// <summary>Shows the Drive's trash in place of the folder (which is where "Back" leads).</summary>
    [RelayCommand]
    private async Task ShowTrashAsync()
    {
        if (Path.Count == 0 || IsDeleting)
        {
            return;
        }

        CancelMode();
        // Trash belongs to My files. Leaving a sharing view or Computers also clears its controls and invitations.
        if (_ownPath.Count > 0) ReturnToMyFiles();
        InTrash = true;
        await LoadAsync();
    }

    [RelayCommand]
    private async Task LeaveTrashAsync()
    {
        _deleting?.Cancel();
        await ShowMyFilesAsync();
    }

    /// <summary>Puts the selected items back where they were. Nothing is lost by it, so nothing is asked.</summary>
    [RelayCommand]
    private async Task RestoreFromTrashAsync()
    {
        if (!CanActOnTrashed)
        {
            return;
        }

        IReadOnlyList<DriveItemViewModel> items = [.. Selection];
        var done = 0;
        var failed = new List<TrashFailureInfo>();
        foreach (var batch in items.Chunk(DeletedAtOnce))
        {
            TrashActionResult? result = null;
            if (!await TryAsync(async () => result = await Service.CallAsync<TrashActionResult>(Methods.RestoreFromTrash, new RemoteIdsRequest([.. batch.Select(i => i.Info.Id)]), ChangeLimit)) || result is null)
            {
                // The trash may have changed since it was shown (the service says so): shown as it is now.
                await LoadAsync();

                return;
            }

            done += result.Done;
            failed.AddRange(result.Failed);
        }

        if (failed.Count > 0)
        {
            var first = items.FirstOrDefault(i => i.Info.Id == failed[0].Id) ?? items[0];
            Report(items.Count == 1
                ? $"\"{DisplayText.Safe(first.Name)}\" was not put back. {failed[0].Problem}"
                : $"{failed.Count:N0} of {items.Count:N0} items were not put back. The first, \"{DisplayText.Safe(first.Name)}\": {failed[0].Problem}");
            if (done == 0)
            {
                return;
            }
        }
        else if (items.Count == 1)
        {
            var place = items[0].Info.Location ?? _trashedPlaces.GetValueOrDefault(items[0].Info.ParentId);
            Report(place is { Length: > 0 } ? $"\"{DisplayText.Safe(items[0].Name)}\" is back in {DisplayText.Safe(place)}." : $"\"{DisplayText.Safe(items[0].Name)}\" is back where it was.");
        }
        else
        {
            Report($"{done:N0} items are back where they were.");
        }

        await LoadAsync();
    }

    [RelayCommand]
    private void StartDelete()
    {
        if (CanActOnTrashed)
        {
            // Asked about what a yes deletes: not about what DA Drive leaves in the trash for now.
            var chosen = Selection.ToList();
            var deletable = chosen.Where(item => !StaysForNow(item)).ToList();
            if (deletable.Count == 0)
            {
                Report(StaysText(chosen, wholeTrash: false));

                return;
            }

            _targets = deletable;
            _staying = chosen.Count - deletable.Count;
            Target = _targets[0];
            OnPropertyChanged(nameof(DeleteQuestion));
            Mode = "delete";
        }
    }

    [RelayCommand]
    private void StartEmpty()
    {
        if (CanEmptyTrash)
        {
            _toEmpty = null;
            _staying = 0;
            if (_listedWhole && !IsLoading)
            {
                var all = Items.ToList();
                var deletable = all.Where(item => !StaysForNow(item)).ToList();
                if (deletable.Count == 0)
                {
                    Report(StaysText(all, wholeTrash: true));

                    return;
                }

                _toEmpty = deletable;
                _staying = all.Count - deletable.Count;
            }

            OnPropertyChanged(nameof(EmptyQuestion));
            Mode = "empty";
        }
    }

    [RelayCommand]
    private Task ConfirmDeleteAsync() => Target is not null && IsConfirmingDelete ? DeleteForGoodAsync(_targets, _staying) : Task.CompletedTask;

    /// <summary>
    /// Empties the trash: all of it. If the trash was not listed to the end when the question was asked (it was still
    /// being read, or the reading was stopped), it is read to the end first, and only then is anything deleted; a
    /// reading that does not get to the end deletes nothing.
    /// </summary>
    [RelayCommand]
    private async Task ConfirmEmptyAsync()
    {
        if (!IsConfirmingEmpty)
        {
            return;
        }

        var all = _toEmpty;
        var staying = _staying;
        CancelMode();
        if (all is null)
        {
            IsReadingToEmpty = true;
            try
            {
                await LoadAsync();
            }
            finally
            {
                IsReadingToEmpty = false;
            }

            if (!InTrash)
            {
                return;
            }

            if (!_listedWhole)
            {
                Report("The trash was not emptied: it was not read to the end, and DA Drive empties it only when it has all of it. Nothing was deleted.");

                return;
            }

            var whole = Items.ToList();
            if (whole.Count == 0)
            {
                Report("The trash is empty.");

                return;
            }

            all = [.. whole.Where(item => !StaysForNow(item))];
            staying = whole.Count - all.Count;
            if (all.Count == 0)
            {
                Report(StaysText(whole, wholeTrash: true));

                return;
            }
        }

        await DeleteForGoodAsync(all, staying);
    }

    /// <summary>Stops deleting; what was deleted so far is gone, the rest stays in the trash.</summary>
    [RelayCommand]
    private void StopDeleting() => _deleting?.Cancel();

    private CancellationTokenSource? _deleting;

    /// <summary>Said when several items are to be dealt with while others still are.</summary>
    internal const string OneAtATimeText = "Another is under way: wait for it to finish, or stop it, then try again. Nothing was done.";

    /// <summary>How many items one request deletes: each is answered well within its time, and the next can be held back.</summary>
    private const int DeletedAtOnce = 100;

    /// <summary>Deletes for good the items the question named, a request at a time, saying how far it has got.</summary>
    /// <param name="staying">How many more were chosen and left out, as not yet in the trash long enough: said at the end.</param>
    private async Task DeleteForGoodAsync(IReadOnlyList<DriveItemViewModel> items, int staying = 0)
    {
        CancelMode();
        if (items.Count == 0)
        {
            return;
        }

        if (IsDeleting)
        {
            Report(OneAtATimeText);

            return;
        }

        var deleting = _deleting = new CancellationTokenSource();
        var done = 0;
        var failed = new List<TrashFailureInfo>();
        string? gaveUp = null;
        var stoppedUnderWay = false;
        DeletingText = items.Count == 1 ? "Deleting…" : $"Deleting… 0 of {items.Count:N0}";
        try
        {
            foreach (var batch in items.Chunk(DeletedAtOnce))
            {
                if (deleting.IsCancellationRequested)
                {
                    break;
                }

                TrashActionResult? result;
                try
                {
                    // Stop gives the request that is out up too (the service is told): it is not waited for to its
                    // end, up to a minute and more, with Stop pressed and nothing happening.
                    result = await Service.CallAsync<TrashActionResult>(Methods.DeleteFromTrash, new RemoteIdsRequest([.. batch.Select(i => i.Info.Id)]), ChangeLimit, deleting.Token);
                }
                catch (OperationCanceledException) when (deleting.IsCancellationRequested)
                {
                    stoppedUnderWay = true;

                    break;
                }
                catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
                {
                    // The service refused, or does not answer: no further request is made on it.
                    gaveUp = ex.Message;

                    break;
                }

                if (result is null)
                {
                    gaveUp = "The sync service did not say what it deleted.";

                    break;
                }

                done += result.Done;
                failed.AddRange(result.Failed);
                if (items.Count > 1)
                {
                    DeletingText = $"Deleting… {done + failed.Count:N0} of {items.Count:N0}";
                }
            }
        }
        finally
        {
            DeletingText = null;
            if (_deleting == deleting)
            {
                _deleting = null;
            }
        }

        // What is gone for good is said whichever way it ended: it cannot be found out afterwards.
        if (gaveUp is not null)
        {
            Report(items.Count == 1 ? gaveUp : $"{gaveUp} {done:N0} of {items.Count:N0} items had been deleted for good before that; what is still in the trash is listed below.");
        }
        else if (stoppedUnderWay)
        {
            Report($"Stopped: {done:N0} of {items.Count:N0} items were deleted for good. Of those being deleted when you pressed Stop, some may be gone as well; what is still in the trash is listed below.");
        }
        else if (failed.Count > 0)
        {
            var first = items.FirstOrDefault(i => i.Info.Id == failed[0].Id);
            Report(failed.Count == 1
                ? $"{(first is null ? "One item" : $"\"{DisplayText.Safe(first.Name)}\"")} was not deleted. {failed[0].Problem}"
                : $"{failed.Count:N0} items were not deleted. The first: {failed[0].Problem}");
        }
        else if (done > 0)
        {
            Report((done == 1 ? "Deleted for good." : done < items.Count ? $"Stopped: {done:N0} of {items.Count:N0} items were deleted for good; the rest are still in the trash." : $"{done:N0} items deleted for good.")
                + (staying == 0 ? string.Empty : $" {Counted(staying, "item")} that went to the trash less than {TrashRules.DeleteForGoodAfterWords} ago {(staying == 1 ? "is" : "are")} still there."));
        }

        if (InTrash)
        {
            await LoadAsync();
        }
    }

    /// <summary>
    /// Stops what one item's question set going, if its one request is still out: Cancel closed the question and the
    /// rename, move or trash went on all the same, with nothing said (third review, U19). The request is given up (the
    /// service is told), and what may have happened is said.
    /// </summary>
    private CancellationTokenSource? _oneOut;

    /// <summary>What is said when Cancel gave up one item's request that was out.</summary>
    internal const string OneStoppedText = "Stopped. It may have been done on the Drive all the same: the list shows how things are now.";

    /// <summary>Makes one item's request, which Cancel gives up. Whether it was done.</summary>
    private async Task<bool> OneAsync(Func<CancellationToken, Task> request)
    {
        var stop = _oneOut = new CancellationTokenSource();
        try
        {
            return await TryAsync(() => request(stop.Token));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            Report(OneStoppedText);
            await LoadAsync();

            return false;
        }
        finally
        {
            if (_oneOut == stop)
            {
                _oneOut = null;
            }

            stop.Dispose();
        }
    }

    [RelayCommand]
    private void CancelMode()
    {
        _oneOut?.Cancel();
        Mode = string.Empty;
        UnlockCode = string.Empty;
        Target = null;
        _toEmpty = null;
        _targets = [];
        _staying = 0;
        EncryptSurvey = null;
        RestoreCandidate = null;
        Versions.Clear();
        Link = null;
        LinkPassword = string.Empty;
        ExpiryChoice = 0;
        ChangeExpiryChoice = 0;
        ChangePasswordChoice = 0;
        IsConfirmingStopSharing = false;
        People.Clear();
        InviteEmail = string.Empty;
        LeaveTarget = null;
        VisitAddress = string.Empty;
        VisitPassword = string.Empty;
        _visitAskedPassword = false;
        Visit = null;
        AlbumChoices.Clear();
        ChosenAlbum = null;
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
        var ok = Mode switch
        {
            "new-folder" => await OneAsync(stop => Service.CallAsync(Methods.CreateDriveFolder, new CreateFolderRequest(folderId, name), ChangeLimit, stop)),
            "new-album" => await OneAsync(stop => Service.CallAsync(Methods.CreateAlbum, new AlbumNameRequest(null, name), ChangeLimit, stop)),
            "rename-album" => Target is { } album && await OneAsync(stop => Service.CallAsync(Methods.RenameAlbum, new AlbumNameRequest(album.Info.Id, name), ChangeLimit, stop)),
            _ => Target is { } item && await OneAsync(stop => Service.CallAsync(Methods.RenameDriveItem, new RenameRequest(item.Info.Id, name), ChangeLimit, stop)),
        };

        if (ok)
        {
            CancelMode();
            await LoadAsync();
        }
    }

    [RelayCommand]
    private Task ConfirmTrashAsync() => !IsConfirmingTrash || _targets.Count == 0
        ? Task.CompletedTask
        : ForEachAsync(
            _targets,
            "Moving to the trash…",
            "moved to the trash",
            (item, stop) => Service.CallAsync(item.IsNotOurs ? Methods.TrashNotEncrypted : Methods.TrashDriveItem, new RemoteIdRequest(item.Info.Id), ChangeLimit, stop));

    [RelayCommand]
    private Task ConfirmMoveAsync()
    {
        if (!IsMoving || _targets.Count == 0)
        {
            return Task.CompletedTask;
        }

        // Into the folder the button named when it was pressed, for every one of them: the folder clicked in the list,
        // or else the folder the list is of. (It was the latter whatever was clicked: a folder clicked once and not
        // gone into had the items moved to the folder above it.)
        var into = MovePicker.ChosenId;
        if (into.Length == 0)
        {
            return Task.CompletedTask;
        }

        var where = MovePicker is { IsAtTop: true, HasChosenInList: false } ? MovePicker.Path[0].Name : MovePicker.ChosenName;

        return ForEachAsync(
            _targets,
            "Moving…",
            $"moved to \"{DisplayText.Safe(where)}\"",
            (item, stop) => Service.CallAsync(item.IsNotEncrypted ? Methods.MoveNotEncryptedOut : Methods.MoveDriveItem, new MoveRequest(item.Info.Id, into, item.Info.IsFolder), ChangeLimit, stop));
    }

    /// <summary>
    /// Does one thing to each of the items a question named, one request at a time, saying how far it has got where
    /// there are several; it can be stopped between two of them. One item: as it always was (said only if it failed,
    /// and the question stays open then). Several: the question closes, and what was not done is said at the end, with
    /// the first reason.
    /// </summary>
    /// <param name="act">What is done to one item; given what Stop cancels, so that the request that is out is given up too.</param>
    private async Task ForEachAsync(IReadOnlyList<DriveItemViewModel> items, string doing, string done, Func<DriveItemViewModel, CancellationToken, Task> act)
    {
        if (items.Count == 1)
        {
            if (await OneAsync(stop => act(items[0], stop)))
            {
                CancelMode();
                await LoadAsync();
            }

            return;
        }

        CancelMode();
        if (IsDeleting)
        {
            // It was dropped with nothing said: the question closed, and nothing happened.
            Report(OneAtATimeText);

            return;
        }

        var working = _deleting = new CancellationTokenSource();
        var succeeded = 0;
        var failed = new List<(DriveItemViewModel Item, string Problem)>();
        string? gaveUp = null;
        var stoppedUnderWay = false;
        DeletingText = $"{doing} 0 of {items.Count:N0}";
        try
        {
            foreach (var item in items)
            {
                if (working.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    await act(item, working.Token);
                    succeeded++;
                }
                catch (OperationCanceledException) when (working.IsCancellationRequested)
                {
                    // Stopped while this one was out: given up, and not waited for.
                    stoppedUnderWay = true;

                    break;
                }
                catch (ServiceException ex)
                {
                    // This one could not be done; the others may well be.
                    failed.Add((item, ex.Message));
                }
                catch (ServiceUnavailableException ex)
                {
                    // The service does not answer: nothing more is asked of it.
                    gaveUp = ex.Message;

                    break;
                }

                DeletingText = $"{doing} {succeeded + failed.Count:N0} of {items.Count:N0}";
            }
        }
        finally
        {
            DeletingText = null;
            if (_deleting == working)
            {
                _deleting = null;
            }
        }

        var left = items.Count - succeeded - failed.Count;
        if (gaveUp is not null)
        {
            Report($"{gaveUp} {succeeded:N0} of {items.Count:N0} items were {done} before that.");
        }
        else if (failed.Count > 0)
        {
            Report($"{failed.Count:N0} of {items.Count:N0} items were not {done}. The first, \"{DisplayText.Safe(failed[0].Item.Name)}\": {failed[0].Problem}");
        }
        else if (left > 0)
        {
            Report(stoppedUnderWay
                ? $"Stopped: {succeeded:N0} of {items.Count:N0} items were {done}. The one under way when you pressed Stop may have been as well; the rest are as they were."
                : $"Stopped: {succeeded:N0} of {items.Count:N0} items were {done}; the rest are as they were.");
        }
        else
        {
            Report($"{succeeded:N0} items {done}.");
        }

        await LoadAsync();
    }

    /// <summary>Stops reading the folder shown; what came so far stays.</summary>
    [RelayCommand]
    private void StopLoading()
    {
        _loading?.Cancel();
        IsLoading = false;
        OnPropertyChanged(nameof(CanEmptyTrash));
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

        var inTrash = InTrash;
        var reading = inTrash ? (IsReadingToEmpty ? "Reading the whole trash before it is emptied…" : "Reading the trash…")
            : CurrentId == SharedRoot ? "Reading what others share with you…"
            : CurrentId == SharedByMeRoot ? "Reading what you share…"
            : "Reading the folder…";
        if (CurrentId != SharedRoot)
        {
            Invitations.Clear();
        }

        _listedWhole = false;
        if (TopQuestion is { } asked && !(Path.Count >= 2 && Path[1].Id == asked.Id && InOwnFolder))
        {
            TopQuestion = null;
        }

        IsLoading = true;
        Items.Clear();
        ResetPhotoView(CurrentId);
        IsEmpty = false;
        LoadingText = reading;
        OnPropertyChanged(nameof(CurrentId));

        // What was selected was selected in the list that is gone: several items too (which "the one selected" being
        // none already says nothing of). They stayed selected, unseen, with every button for them live.
        SetSelection([]);
        _trashedPlaces.Clear();
        OnPropertyChanged(nameof(CanEmptyTrash));

        try
        {
            void Take(IReadOnlyList<DriveItemInfo> items)
            {
                if (loading != _loading)
                {
                    return;
                }

                foreach (var item in items)
                {
                    var row = new DriveItemViewModel(item, inTrash) { IsShared = !inTrash && _sharedIds.Contains(item.Id) };
                    if (item.Locked)
                    {
                        _lockedFolders[item.Id] = row;
                    }
                    else
                    {
                        _lockedFolders.Remove(item.Id);
                    }

                    Items.Add(row);
                }

                LoadingText = $"{reading} {Items.Count} items so far";
            }

            var problem = inTrash
                ? await DriveListing.ReadTrashAsync(Service, Take, loading.Token)
                : CurrentId == SharedRoot
                ? await ReadSharedAsync(Take, loading.Token)
                : CurrentId == SharedByMeRoot
                ? await ReadSharedByMeAsync(Take, loading.Token)
                : await DriveListing.ReadAsync(Service, CurrentId, Take, loading.Token);

            if (loading != _loading)
            {
                return true;
            }

            // Once all has come (sorting as items come would move the list under the pointer). A folder: folders first,
            // then by name. The trash: what went there last first.
            var sorted = inTrash
                ? Items.OrderByDescending(i => i.Info.TrashedUtc ?? DateTime.MinValue).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList()
                : InPhotoList
                ? Items.OrderByDescending(i => i.Info.ModifiedUtc ?? DateTime.MinValue).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList()
                : Items.OrderByDescending(i => i.IsFolder).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            // (Only if that changes anything: a list that came in its order, as a photo timeline does, is not taken out
            // and put back item by item, each with its own change of the screen.)
            if (!sorted.SequenceEqual(Items))
            {
                Items.Clear();
                foreach (var item in sorted)
                {
                    Items.Add(item);
                }
            }

            // The list was made anew, and shows nothing selected: nor is anything here. What was picked during the
            // reading stayed selected with nothing highlighted, and "Delete for good…" stayed live for it.
            if (Selection.Count > 0)
            {
                SetSelection([]);
            }

            IsEmpty = Items.Count == 0 && problem is null;
            _listedWhole = problem is null;
            if (problem is null && InOwnFolder)
            {
                _ = MarkSharedAsync(loading);
                _ = AskAboutTopFolderAsync(loading);
            }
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
                OnPropertyChanged(nameof(CanEmptyTrash));
                if (InPhotoList) RefreshPhotoView();
            }
        }

        return true;
    }
}
