// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App.ViewModels;

/// <summary>A place in the Drive, for the path shown above a folder's contents.</summary>
public sealed record Crumb(string Id, string Name, bool SharedEditor = false);

/// <summary>Chooses a folder in the Drive: for a new sync folder, or as where to move something.</summary>
public sealed partial class RemoteFolderPickerViewModel(IServiceClient service, Action<string> report) : ViewModelBase
{
    public ObservableCollection<Crumb> Path { get; } = [];

    public ObservableCollection<DriveItemInfo> Folders { get; } = [];

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial string NewFolderName { get; set; } = string.Empty;

    public string CurrentId => Path.Count > 0 ? Path[^1].Id : string.Empty;

    public string CurrentName => Path.Count > 0 ? Path[^1].Name : string.Empty;

    public bool IsAtTop => Path.Count <= 1;

    /// <summary>
    /// The folder clicked in the list, if any. It is the one chosen: a folder that is clicked and not gone into is what
    /// the user means, not the folder the list is of. (Seen on a real account: the encrypted folder was clicked at the
    /// top of the Drive, and "My files" was what DA Drive then tried to open as one.)
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChosenId), nameof(ChosenName), nameof(HasChosenInList))]
    public partial DriveItemInfo? Selected { get; set; }

    /// <summary>The folder chosen: the one clicked in the list, or else the folder the list is of.</summary>
    public string ChosenId => Selected?.Id ?? CurrentId;

    public string ChosenName => Selected?.Name ?? CurrentName;

    public bool HasChosenInList => Selected is not null;

    /// <param name="within">
    /// The folder the choice is kept within, shown as the top: a sync folder, for what is moved out of it nowhere. Null
    /// for the whole Drive.
    /// </param>
    public Task StartAsync(Crumb? within = null)
    {
        // Nothing of the last use is shown while the top of the Drive is asked for, or if that fails: what it showed
        // was where the last items went, with the button to move there live.
        Path.Clear();
        if (within is not null) Path.Add(within);

        return LoadAsync();
    }

    [RelayCommand] private Task ComputersAsync() => StartAsync(new Crumb(Methods.Computers, "Computers"));
    [RelayCommand] private Task MyFilesAsync() => StartAsync();

    [RelayCommand]
    private async Task OpenAsync(DriveItemInfo folder)
    {
        Path.Add(new Crumb(folder.Id, folder.Name));
        await LoadAsync();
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
    private async Task CreateFolderAsync()
    {
        var name = NewFolderName.Trim();
        if (name.Length == 0 || CurrentId.Length == 0 || CurrentId == Methods.Computers)
        {
            return;
        }

        var here = _loading;
        try
        {
            var id = await service.CallAsync<string>(Methods.CreateDriveFolder, new CreateFolderRequest(CurrentId, name), DriveViewModel.ChangeLimit);
            if (here != _loading) return;
            NewFolderName = string.Empty;
            Path.Add(new Crumb(id!, name));
            await LoadAsync();
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            report(ex.Message);
        }
    }

    private CancellationTokenSource? _loading;

    private void LocationChanged()
    {
        OnPropertyChanged(nameof(CurrentId));
        OnPropertyChanged(nameof(CurrentName));
        OnPropertyChanged(nameof(IsAtTop));
        OnPropertyChanged(nameof(ChosenId));
        OnPropertyChanged(nameof(ChosenName));
    }

    /// <summary>Lists the folders in the folder shown, as they come; a folder left before it is read is let go of.</summary>
    private async Task LoadAsync()
    {
        _loading?.Cancel();
        var loading = _loading = new CancellationTokenSource();

        IsLoading = true;
        Selected = null;
        LocationChanged();
        Folders.Clear();

        try
        {
            // The root lookup belongs to this navigation too. Computers can be opened while it is out.
            if (Path.Count == 0)
            {
                var root = await service.CallAsync<string>(Methods.DriveRoot, cancellationToken: loading.Token);
                if (loading != _loading) return;
                Path.Add(new Crumb(root!, "My files"));
                LocationChanged();
            }

            var problem = await DriveListing.ReadAsync(
                service,
                CurrentId,
                items =>
                {
                    if (loading != _loading)
                    {
                        return;
                    }

                    foreach (var item in items.Where(i => i.IsFolder && !i.Held))
                    {
                        Folders.Add(item);
                    }
                },
                loading.Token);

            if (loading == _loading)
            {
                // Clearing a bound list clears its selection, including a folder clicked as the pages arrived.
                var selected = Selected;
                var sorted = Folders.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                Folders.Clear();
                foreach (var folder in sorted)
                {
                    Folders.Add(folder);
                }
                Selected = selected;

                if (problem is not null)
                {
                    report(problem);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Left for another folder.
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            if (loading == _loading)
            {
                report(ex.Message);
            }
        }
        finally
        {
            if (loading == _loading)
            {
                IsLoading = false;
            }
        }
    }
}
