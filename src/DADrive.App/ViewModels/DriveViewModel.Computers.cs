// SPDX-License-Identifier: GPL-3.0-or-later

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App.ViewModels;

public sealed partial class DriveViewModel
{
    [ObservableProperty] public partial string ComputerName { get; set; } = "";
    public bool InComputers => Path.Count > 0 && Path[0].Id == Methods.Computers;
    public bool AtComputers => !InTrash && CurrentId == Methods.Computers;

    [RelayCommand]
    private async Task ShowComputersAsync()
    {
        if (IsDeleting || Path.Count == 0) return;
        CancelMode();
        InTrash = false;
        if (!AwayFromMyFiles) _ownPath = [.. Path];
        Path.Clear();
        Path.Add(new Crumb(Methods.Computers, "Computers"));
        await LoadAsync();
    }

    [RelayCommand]
    private async Task RegisterComputerAsync()
    {
        var name = ComputerName.Trim();
        if (!AtComputers || name.Length == 0) return;
        if (await TryAsync(() => Service.CallAsync<string>(Methods.RegisterComputer, new RemoteIdRequest(name), ChangeLimit)) && AtComputers)
        {
            ComputerName = "";
            await LoadAsync();
        }
    }
}
