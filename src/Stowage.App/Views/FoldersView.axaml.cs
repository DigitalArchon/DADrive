// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Stowage.App.ViewModels;
using Stowage.Ipc;

namespace Stowage.App.Views;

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

    private void OpenPickedFolder(object? sender, RoutedEventArgs e)
    {
        if (DataContext is FoldersViewModel model && PickerList.SelectedItem is DriveItemInfo folder)
        {
            model.Picker.OpenCommand.Execute(folder);
        }
    }
}
