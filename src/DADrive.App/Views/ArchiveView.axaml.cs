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

    /// <summary>Where to download an archive: a folder of the user's choosing, which it appears in under its name.</summary>
    private async void DownloadArchive(object? sender, RoutedEventArgs e)
    {
        var context = (sender as Control)?.DataContext;
        if (context is not (ArchiveItemViewModel or FoundArchiveViewModel) || TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } storage)
        {
            return;
        }

        var name = context is ArchiveItemViewModel card ? card.Name : ((FoundArchiveViewModel)context).Name;
        var chosen = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = $"Choose where to put the archive \"{name}\"", AllowMultiple = false });
        if (chosen.Count == 1 && chosen[0].TryGetLocalPath() is { } path)
        {
            await (context is ArchiveItemViewModel mine ? mine.DownloadAsync(path) : ((FoundArchiveViewModel)context).DownloadAsync(path));
        }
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
