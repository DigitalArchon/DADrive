// SPDX-License-Identifier: GPL-3.0-or-later

using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DADrive.App.ViewModels;
using DADrive.Ipc;

namespace DADrive.App.Views;

public sealed partial class DriveView : UserControl
{
    private DriveViewModel? _shown;
    private bool _selectingFromModel;

    public DriveView()
    {
        InitializeComponent();
        // Keep a usable, virtualised list between the controls and the transfer queue.
        // Either can grow independently as selections and transfers change.
        SizeChanged += (_, _) =>
        {
            TransferRows.MaxHeight = Math.Clamp(Bounds.Height / 6, 48, 180);
            FitActions();
        };
        TransferPanel.SizeChanged += (_, _) => FitActions();
        TransferPanel.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) FitActions();
        };
        DataContextChanged += (_, _) =>
        {
            if (_shown is not null)
            {
                _shown.PropertyChanged -= ModelChanged;
            }

            _shown = Model;
            if (_shown is not null)
            {
                _shown.PropertyChanged += ModelChanged;

                // The clipboard belongs to the window the page is in at the time.
                _shown.CopyText = text => TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard
                    ? clipboard.SetTextAsync(text)
                    : Task.FromException(new InvalidOperationException("No clipboard"));
            }
        };
    }

    private void FitActions()
    {
        var queue = TransferPanel.IsVisible ? TransferPanel.Bounds.Height + TransferPanel.Margin.Top : 0;
        var list = Math.Clamp(Bounds.Height / 4, 108, 160);
        Actions.MaxHeight = Math.Max(80, Bounds.Height - queue - Actions.Margin.Bottom - list);
    }

    private DriveViewModel? Model => DataContext as DriveViewModel;

    /// <summary>The list's selection, one item or several, is the page's: what the buttons act on.</summary>
    private ListBox ActiveList => Model?.ShowingGallery == true ? PhotoGrid : ItemList;

    private void SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender != ActiveList || Model?.ShowingTimeline == true) return;
        if (!_selectingFromModel && Model is { } model && ActiveList.SelectedItems is { } selected)
        {
            model.SetSelection([.. selected.OfType<DriveItemViewModel>()]);
        }
    }

    /// <summary>And the other way: an item the page selects itself (it was opened at that item) shows as selected in the list.</summary>
    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DriveViewModel.Mode) or nameof(DriveViewModel.CurrentId))
        {
            // A question just opened may be below the fold. Return to navigation when it closes.
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (Model?.IsPrompting == true) Actions.ScrollToEnd();
                else Actions.ScrollToHome();
            }, Avalonia.Threading.DispatcherPriority.Loaded);
        }
        if (Model?.ShowingTimeline == true)
        {
            if (e.PropertyName == nameof(DriveViewModel.Rows) && TimelineList.ItemCount > 0) TimelineList.ScrollIntoView(0);
            return;
        }
        if (e.PropertyName == nameof(DriveViewModel.PhotoTiles) && Model?.ShowingGallery == true)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (PhotoGrid.ItemCount > 0) PhotoGrid.ScrollIntoView(0);
            }, Avalonia.Threading.DispatcherPriority.Loaded);
        }
        if (e.PropertyName != nameof(DriveViewModel.Selection) || sender is not DriveViewModel model || ActiveList.SelectedItems is not { } selected)
        {
            return;
        }

        var inList = selected.OfType<DriveItemViewModel>().ToList();
        if (inList.Count == model.Selection.Count && inList.All(model.Selection.Contains))
        {
            return;
        }

        _selectingFromModel = true;
        try
        {
            selected.Clear();
            foreach (var item in model.Selection)
            {
                selected.Add(item);
            }

            if (model.Selection.Count > 0)
            {
                ActiveList.ScrollIntoView(model.Selection[0]);
            }
        }
        finally
        {
            _selectingFromModel = false;
        }
    }

    private void PickTimeline(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DriveItemViewModel item } || Model is not { ShowingTimeline: true } model) return;
        model.SetSelection(item.Picked ? [.. model.Selection.Where(i => i != item)] : [.. model.Selection, item]);
    }

    private void OpenItem(object? sender, RoutedEventArgs e)
    {
        if (Model is { Selected: { IsFolder: true } folder } model)
        {
            model.OpenCommand.Execute(folder);
        }
        else if (Model is { CanViewPicture: true }) ViewPictures(sender, e);
        else if (Model is { CanPlay: true } video) video.PlayVideoCommand.Execute(null);
    }

    private async void OpenPrivate(object? sender, RoutedEventArgs e)
    {
        if (Model is { InPhotos: true } drive && TopLevel.GetTopLevel(this) is Window window)
            await new PrivateAlbums(drive).ShowDialog(window);
    }

    private async void ViewPictures(object? sender, RoutedEventArgs e)
    {
        if (Model is not { CanViewPicture: true, Selected: { } item } drive || TopLevel.GetTopLevel(this) is not Window owner) return;
        var photos = drive.VisibleItems.Where(i => i.IsPicture).ToList();
        if (photos.Contains(item)) await new PhotoViewer(drive, photos, item).ShowDialog(owner);
    }

    private void OpenMoveFolder(object? sender, RoutedEventArgs e)
    {
        if (Model is { } model && MoveList.SelectedItem is DriveItemInfo folder)
        {
            model.MovePicker.OpenCommand.Execute(folder);
        }
    }

    private async void UploadSharedVersion(object? sender, RoutedEventArgs e)
    {
        if (Model is not { CanUploadSharedVersion: true, Selected: { } file } model ||
            TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var place = model.CurrentPlace;
        var picked = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = $"Choose a new version of {file.Name}" });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is { } path)
            await model.UploadSharedVersionAsync(path, file.Info.Id, place);
    }

    private async void Upload(object? sender, RoutedEventArgs e)
    {
        if (Model is not { } model || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
        {
            return;
        }

        // Into the folder shown when the dialog opened: the page may have moved on by the time it closes.
        var (folderId, place) = (model.CurrentId, model.CurrentPlace);
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Choose files to upload", AllowMultiple = true });
        foreach (var file in files)
        {
            if (file.TryGetLocalPath() is { } path)
            {
                await model.UploadAsync(path, folderId, place);
            }
        }
    }

    private async void UploadFolder(object? sender, RoutedEventArgs e)
    {
        if (Model is not { } model || TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } storage)
        {
            return;
        }

        // Into the folder shown when the dialog opened, as for files.
        var (folderId, place) = (model.CurrentId, model.CurrentPlace);
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose a folder to upload (with everything in it)", AllowMultiple = true });
        foreach (var folder in folders)
        {
            if (folder.TryGetLocalPath() is { } path)
            {
                await model.UploadFolderAsync(path, folderId, place);
            }
        }
    }

    private async void DownloadVersion(object? sender, RoutedEventArgs e)
    {
        if (Model is not { Target: { } file } model || (sender as Control)?.DataContext is not VersionItemViewModel version)
        {
            return;
        }

        var place = model.CurrentPlace;
        if (await SaveAsAsync("Save this version as", version.DownloadName) is { } path)
        {
            await model.DownloadVersionAsync(file, version, path, place);
        }
    }

    private async void ExportDocument(object? sender, RoutedEventArgs e)
    {
        // What was selected when the dialog opened: the page may have moved on by the time it closes.
        if (Model is not { SelectedCanExport: true, Selected: { } document } model)
        {
            return;
        }

        if (await SaveAsAsync("Export as Markdown", DriveViewModel.MarkdownName(document.Name)) is { } path)
        {
            await model.ExportDocumentAsync(document, path);
        }
    }

    /// <summary>Where a copy of a folder as it was is made: a folder on this computer, in which the copy is a new folder of its own.</summary>
    private async void ChooseAsItWasPlace(object? sender, RoutedEventArgs e)
    {
        if (Model is not { IsPickingAsItWas: true } model || TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } storage)
        {
            return;
        }

        var chosen = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose where to make the copy", AllowMultiple = false });
        if (chosen.Count == 1 && chosen[0].TryGetLocalPath() is { } path && model.IsPickingAsItWas)
        {
            model.AsItWasTo = path;
        }
    }

    private async void DownloadVisit(object? sender, RoutedEventArgs e)
    {
        if (Model is not { CanDownloadVisit: true } model || TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } storage)
        {
            return;
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose where to download what the link gives", AllowMultiple = false });
        if (folders.Count == 1 && folders[0].TryGetLocalPath() is { } folder)
        {
            await model.DownloadVisitAsync(folder);
        }
    }

    private async void ImportPhotos(object? sender, RoutedEventArgs e)
    {
        if (Model is not { CanImportPhotos: true } model || TopLevel.GetTopLevel(this)?.StorageProvider is not { CanOpen: true } storage)
        {
            return;
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Choose the photos and videos to import", AllowMultiple = true });
        var paths = files.Select(file => file.TryGetLocalPath()).OfType<string>().ToList();
        if (paths.Count > 0)
        {
            await model.ImportPhotosAsync(paths);
        }
    }

    private async void ImportPhotoFolder(object? sender, RoutedEventArgs e)
    {
        if (Model is not { CanImportPhotos: true } model || TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } storage)
        {
            return;
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose a folder of photos to import (with the folders in it)", AllowMultiple = false });
        if (folders.Count == 1 && folders[0].TryGetLocalPath() is { } folder)
        {
            await model.ImportPhotosAsync([folder]);
        }
    }

    private async void Download(object? sender, RoutedEventArgs e)
    {
        if (Model is not { } model || !model.CanDownload)
        {
            return;
        }

        // What was selected when the dialog opened: the page may have moved on by the time it closes.
        var (chosen, place) = (model.Selection.ToList(), model.CurrentPlace);
        if (chosen is [{ IsFolder: false } file])
        {
            // One file: where to save it, and under what name.
            if (await SaveAsAsync("Save as", file.Name) is { } path)
            {
                await model.DownloadAsync(file, path, place);
            }

            return;
        }

        // A folder, or several items: a folder to put them in, each under its own name.
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } storage)
        {
            return;
        }

        var title = chosen is [{ IsFolder: true } one] ? $"Choose where to put the folder \"{one.Name}\"" : "Choose a folder to download into";
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        if (folders.Count == 1 && folders[0].TryGetLocalPath() is { } folder)
        {
            await model.DownloadManyAsync(chosen, folder, place);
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
