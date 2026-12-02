// SPDX-License-Identifier: GPL-3.0-or-later

using System.Threading.Tasks;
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
        if (Model is not { Target: { } file } model || (sender as Control)?.DataContext is not VersionItemViewModel version)
        {
            return;
        }

        if (await SaveAsAsync("Save this version as", version.DownloadName) is { } path)
        {
            await model.DownloadVersionAsync(file, version, path);
        }
    }

    private async void Download(object? sender, RoutedEventArgs e)
    {
        if (Model is not { Selected: { IsFolder: false } file } model)
        {
            return;
        }

        if (await SaveAsAsync("Save as", file.Name) is { } path)
        {
            await model.DownloadAsync(file, path);
        }
    }

    /// <summary>
    /// Asks where to save a download and under what name, offering <paramref name="name"/>. The dialog is asked not to
    /// offer to replace a file that is there: DA Drive writes over nothing, and the service says so if the name is taken.
    /// </summary>
    private async Task<string?> SaveAsAsync(string title, string name)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanSave: true } storage)
        {
            return null;
        }

        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions { Title = title, SuggestedFileName = name, ShowOverwritePrompt = false });

        return file?.TryGetLocalPath();
    }
}
