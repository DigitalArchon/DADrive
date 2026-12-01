// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App.ViewModels;

/// <summary>A place in the Drive, for the path shown above a folder's contents.</summary>
public sealed record Crumb(string Id, string Name);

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

    public async Task StartAsync()
    {
        try
        {
            var root = await service.CallAsync<string>(Methods.DriveRoot);
            Path.Clear();
            Path.Add(new Crumb(root!, "My files"));
            await LoadAsync();
        }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException)
        {
            report(ex.Message);
        }
    }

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
        if (name.Length == 0)
        {
            return;
        }

        try
        {
            var id = await service.CallAsync<string>(Methods.CreateDriveFolder, new CreateFolderRequest(CurrentId, name), DriveViewModel.ChangeLimit);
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

    /// <summary>Lists the folders in the folder shown, as they come; a folder left before it is read is let go of.</summary>
    private async Task LoadAsync()
    {
        _loading?.Cancel();
        var loading = _loading = new CancellationTokenSource();

        IsLoading = true;
        OnPropertyChanged(nameof(CurrentId));
        OnPropertyChanged(nameof(CurrentName));
        OnPropertyChanged(nameof(IsAtTop));
        Folders.Clear();

        try
        {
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
                var sorted = Folders.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                Folders.Clear();
                foreach (var folder in sorted)
                {
                    Folders.Add(folder);
                }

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
