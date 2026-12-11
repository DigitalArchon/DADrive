// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DADrive.App.ViewModels;
using DADrive.Ipc;

namespace DADrive.App.Views;

public sealed partial class FoldersView : UserControl
{
    public FoldersView()
    {
        InitializeComponent();
    }

    private async void ChooseLocalFolder(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not FoldersViewModel model || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
        {
            return;
        }

        var chosen = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose a folder to sync", AllowMultiple = false });
        if (chosen.Count > 0 && chosen[0].TryGetLocalPath() is { } path)
        {
            model.LocalPath = path;
        }
    }

    /// <summary>Where a copy of a folder as it was is made: a folder of the user's choosing (checked by the service).</summary>
    private async void ChooseCopyPlace(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not FolderItemViewModel card || TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } storage)
        {
            return;
        }

        var chosen = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose where to make the copy", AllowMultiple = false });
        if (chosen.Count == 1 && chosen[0].TryGetLocalPath() is { } path)
        {
            card.CopyTo = path;
        }
    }

    private void OpenPickedFolder(object? sender, RoutedEventArgs e)
    {
        if (DataContext is FoldersViewModel model && PickerList.SelectedItem is DriveItemInfo folder)
        {
            model.Picker.OpenCommand.Execute(folder);
        }
    }
}
