// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using DADrive.App.Controls;
using DADrive.App.Services;
using DADrive.App.ViewModels;
using DADrive.Ipc;

namespace DADrive.App.Views;

public sealed partial class PrivateAlbums : Window
{
    private readonly DriveViewModel _drive = null!;
    private readonly string[] _chosen = [];
    private PrivatePhoto[] _photos = [];
    private string _passphrase = "";
    private CancellationTokenSource? _work;
    private Bitmap? _image;
    private string? _removing;
    private bool _closed;
    private PrivatePhoto? Current => Photos.SelectedIndex is var index && index >= 0 && index < _photos.Length ? _photos[index] : null;

    public PrivateAlbums() => InitializeComponent();

    internal PrivateAlbums(DriveViewModel drive) : this()
    {
        _drive = drive;
        _chosen = [.. drive.Selection.Where(i => i.IsPicture && i.Info.Id.StartsWith(PhotosIds.PhotoPrefix, StringComparison.Ordinal))
            .Select(i => i.Info.Id)];
        Adding.IsVisible = _chosen.Length != 0;
        SourceInfo.Text = _chosen.Length == 0 ? "Select pictures in Photos before opening this window to save private copies."
            : $"Save {_chosen.Length:N0} selected pictures for offline use. The originals stay on Proton Drive.";
        drive.SignedOut += Close;
        Closed += (_, _) =>
        {
            _closed = true;
            drive.SignedOut -= Close;
            _work?.Cancel();
            _passphrase = "";
            Password.Text = Repeat.Text = Album.Text = Details.Text = null;
            Photos.ItemsSource = null;
            _photos = [];
            ClearImage();
        };
    }

    private void Dismiss(object? sender, RoutedEventArgs args) => Close();
    private void Cancel(object? sender, RoutedEventArgs args) => _work?.Cancel();

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_work is not null || _closed) return;
        using var work = _work = new CancellationTokenSource();
        Gate.IsEnabled = Library.IsEnabled = false;
        Stop.IsVisible = true;
        Status.Text = "Working…";
        try
        {
            await action(work.Token);
            if (Status.Text == "Working…") Status.Text = "";
        }
        catch (OperationCanceledException) { Status.Text = "Stopped. Reopen to check which copies were saved."; }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException) { Status.Text = DisplayText.Safe(ex.Message); }
        catch (Exception) { Status.Text = "Could not complete the private album operation."; }
        finally
        {
            _work = null;
            Stop.IsVisible = false;
            Gate.IsEnabled = Library.IsEnabled = true;
        }
    }

    private void ClearImage()
    {
        Preview.Source = null;
        _image?.Dispose();
        _image = null;
        Details.Text = "";
    }

    private void RefreshList(PrivatePhotoReply reply)
    {
        ClearImage();
        _photos = [.. reply.Photos.OrderBy(i => i.Album).ThenBy(i => i.Name)];
        Photos.SelectedIndex = -1;
        Photos.ItemsSource = _photos.Select(p => $"{DisplayText.Safe(p.Album)}  /  {DisplayText.Safe(p.Name)}").ToList();
        Actions.IsVisible = false;
    }

    private async void OpenAlbums(object? sender, RoutedEventArgs args)
    {
        var password = Password.Text ?? "";
        var create = Creating.IsChecked == true;
        if (create && password != Repeat.Text) { Status.Text = "The passphrases differ."; return; }
        Password.Text = Repeat.Text = "";
        await RunAsync(async token =>
        {
            var reply = await _drive.PrivateAsync(new(create ? "create" : "open", password), token);
            token.ThrowIfCancellationRequested();
            _passphrase = password;
            Gate.IsVisible = false;
            Library.IsVisible = true;
            RefreshList(reply);
        });
    }

    private async void SaveCopies(object? sender, RoutedEventArgs args) => await RunAsync(async token =>
    {
        var count = 0;
        foreach (var id in _chosen)
        {
            Status.Text = $"Saving {count + 1:N0} of {_chosen.Length:N0}…";
            await _drive.SavePrivateAsync(new("save", _passphrase, id, Album.Text),
                fraction => Status.Text = $"Saving {count + 1:N0} of {_chosen.Length:N0}… {fraction:P0}", token);
            token.ThrowIfCancellationRequested();
            var reply = await _drive.PrivateAsync(new("open", _passphrase), token);
            token.ThrowIfCancellationRequested();
            RefreshList(reply);
            count++;
        }
        Status.Text = $"Saved {count:N0} private copies on this computer.";
    });

    private async void Choose(object? sender, SelectionChangedEventArgs args)
    {
        ClearImage();
        _removing = null;
        Remove.Content = "Remove local copy…";
        Actions.IsVisible = Current is not null;
        if (Current is not { } photo) return;
        await RunAsync(async token =>
        {
            var reply = await _drive.PrivateAsync(new("preview", _passphrase, photo.Id), token);
            token.ThrowIfCancellationRequested();
            Details.Text = DisplayText.Lines(reply.Exif ?? "");
            if (reply.Preview is { } bytes)
            {
                var image = await Task.Run(() => DriveThumbnail.Decode(bytes), token);
                if (token.IsCancellationRequested) image?.Dispose();
                else Preview.Source = _image = image;
            }
            if (_image is null) Status.Text = "No preview saved. Export to view the original.";
        });
    }

    private async void Export(object? sender, RoutedEventArgs args) => await RunAsync(async token =>
    {
        if (Current is not { } photo) return;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export an unencrypted copy", SuggestedFileName = DisplayText.Name(Path.GetFileName(photo.Name)), ShowOverwritePrompt = false,
        });
        token.ThrowIfCancellationRequested();
        if (file?.TryGetLocalPath() is not { } path) return;
        await _drive.PrivateAsync(new("export", _passphrase, photo.Id, Path: path), token);
        Status.Text = "Exported an unencrypted copy.";
    });

    private async void RemoveCopy(object? sender, RoutedEventArgs args)
    {
        if (Current is not { } photo) return;
        if (_removing != photo.Id)
        {
            _removing = photo.Id;
            Remove.Content = "Confirm removal from this computer";
            return;
        }
        await RunAsync(async token =>
        {
            var reply = await _drive.PrivateAsync(new("remove", _passphrase, photo.Id), token);
            token.ThrowIfCancellationRequested();
            RefreshList(reply);
            Status.Text = "Removed this private copy.";
        });
    }
}
