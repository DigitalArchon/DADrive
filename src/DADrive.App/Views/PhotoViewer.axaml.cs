// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using DADrive.App.Controls;
using DADrive.App.Services;
using DADrive.App.ViewModels;

namespace DADrive.App.Views;

public sealed partial class PhotoViewer : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private CancellationTokenSource? _load;
    private Bitmap? _picture;
    private bool _playing;
    private bool _closed;

    internal DriveViewModel Drive { get; } = null!;

    public PhotoViewer() => InitializeComponent();

    internal PhotoViewer(DriveViewModel drive, List<DriveItemViewModel> photos, DriveItemViewModel first) : this()
    {
        Drive = drive;
        _timer.Tick += (_, _) => Step(1);
        Strip.ItemsSource = photos;
        Strip.SelectionChanged += (_, _) => ShowSelection();
        Slide.IsEnabled = Previous.IsEnabled = Next.IsEnabled = photos.Count > 1;
        Opened += (_, _) => Strip.SelectedItem = first;
        drive.SignedOut += Close;
        Closed += (_, _) =>
        {
            _closed = true;
            drive.SignedOut -= Close;
            _timer.Stop();
            _load?.Cancel();
            Picture.Source = null;
            _picture?.Dispose();
        };
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: Close(); break;
            case Key.Left: Step(-1); break;
            case Key.Right: Step(1); break;
            case Key.Space: Toggle(null, e); break;
            case Key.F11: WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen; break;
            default: return;
        }
        e.Handled = true;
    }

    private void CloseViewer(object? sender, RoutedEventArgs e) => Close();
    private void GoBack(object? sender, RoutedEventArgs e) => Step(-1);
    private void GoForward(object? sender, RoutedEventArgs e) => Step(1);

    private void Step(int delta)
    {
        var count = Strip.ItemCount;
        if (count > 1) Strip.SelectedIndex = (Strip.SelectedIndex + count + delta) % count;
    }

    private void Toggle(object? sender, RoutedEventArgs e)
    {
        if (!Slide.IsEnabled) return;
        _playing = !_playing;
        Slide.Content = _playing ? "Pause slideshow" : "Slideshow";
        if (_playing && _load is null) _timer.Start();
        else _timer.Stop();
    }

    private async void ShowSelection()
    {
        if (_closed || Strip.SelectedItem is not DriveItemViewModel item) return;
        _timer.Stop();
        _load?.Cancel();
        using var load = _load = new CancellationTokenSource();
        Picture.Source = null;
        _picture?.Dispose();
        _picture = null;
        Caption.Text = DisplayText.Safe(item.Name);
        Details.Text = $"{Strip.SelectedIndex + 1:N0} / {Strip.ItemCount:N0}    ·    {item.ModifiedText}    ·    {item.SizeText}";
        Message.Text = "Loading preview…";
        Strip.ScrollIntoView(item);
        try
        {
            var bytes = await Drive.PreviewAsync(item, load.Token);
            var image = bytes is null ? null : await Task.Run(() => DriveThumbnail.Decode(bytes), load.Token);
            if (load.IsCancellationRequested) image?.Dispose();
            else Picture.Source = _picture = image;
        }
        catch (Exception) { /* Missing, invalid and unavailable previews never show the previous picture. */ }
        finally
        {
            if (_load == load && !_closed)
            {
                _load = null;
                Message.Text = _picture is null ? "No verified preview available. Download the original to view it." : null;
                if (_playing) _timer.Start();
            }
        }
    }
}
