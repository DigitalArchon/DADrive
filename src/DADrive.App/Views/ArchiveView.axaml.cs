// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DADrive.App.ViewModels;

namespace DADrive.App.Views;

public sealed partial class ArchiveView : UserControl
{
    public ArchiveView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is ArchiveViewModel model)
            {
                // The clipboard belongs to the window the page is in at the time.
                model.CopyText = text => TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard
                    ? clipboard.SetTextAsync(text)
                    : Task.FromException(new InvalidOperationException("No clipboard"));
            }
        };
    }

    private async void ChooseLocalFolder(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ArchiveViewModel model || TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } storage)
        {
            return;
        }

        var chosen = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose a folder to archive", AllowMultiple = false });
        if (chosen.Count > 0 && chosen[0].TryGetLocalPath() is { } path)
        {
            model.LocalPath = path;
        }
    }
}
