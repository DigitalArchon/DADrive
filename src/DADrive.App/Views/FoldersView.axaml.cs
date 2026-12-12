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

    /// <summary>
    /// Where to save the full list of a restore or copy. The dialog is asked not to offer to replace a file: DA Drive
    /// writes over nothing, and the service says so if the name is taken.
    /// </summary>
    private async void SaveRestoreReport(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not FolderItemViewModel card || TopLevel.GetTopLevel(this)?.StorageProvider is not { CanSave: true } storage)
        {
            return;
        }

        // The list on show now: the card is made again when the folder's state changes, and another restore may have
        // ended by the time a place is chosen.
        var reportId = card.ReportId;
        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save the full list",
            SuggestedFileName = card.ReportFileName,
            DefaultExtension = "csv",
            ShowOverwritePrompt = false,
            FileTypeChoices = [new FilePickerFileType("CSV for a spreadsheet") { Patterns = ["*.csv"] }],
        });
        if (file?.TryGetLocalPath() is { } path)
        {
            await card.SaveReportAsync(path, reportId);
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
