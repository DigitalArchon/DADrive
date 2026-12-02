// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DADrive.App.ViewModels;
using DADrive.Ipc;

namespace DADrive.App.Views;

public sealed partial class DriveView : UserControl
{
    public DriveView()
    {
        InitializeComponent();
    }

    private DriveViewModel? Model => DataContext as DriveViewModel;

    private void OpenItem(object? sender, RoutedEventArgs e)
    {
        if (Model is { Selected: { IsFolder: true } folder } model)
        {
            model.OpenCommand.Execute(folder);
        }
    }

    private void OpenMoveFolder(object? sender, RoutedEventArgs e)
    {
        if (Model is { } model && MoveList.SelectedItem is DriveItemInfo folder)
        {
            model.MovePicker.OpenCommand.Execute(folder);
        }
    }

    private async void Upload(object? sender, RoutedEventArgs e)
    {
        if (Model is not { } model || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
        {
            return;
        }

        // Into the folder shown when the dialog opened: the page may have moved on by the time it closes.
        var folderId = model.CurrentId;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Choose files to upload", AllowMultiple = true });
        foreach (var file in files)
        {
            if (file.TryGetLocalPath() is { } path)
            {
                await model.UploadAsync(path, folderId);
            }
        }
    }

    private async void DownloadVersion(object? sender, RoutedEventArgs e)
    {
        if (Model is not { } model || (sender as Control)?.DataContext is not VersionItemViewModel version || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
        {
            return;
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Download this version into which folder?" });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path)
        {
            await model.DownloadVersionAsync(version, path);
        }
    }

    private async void Download(object? sender, RoutedEventArgs e)
    {
        if (Model is not { } model || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
        {
            return;
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Download into which folder?" });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path)
        {
            await model.DownloadAsync(path);
        }
    }
}
