// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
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
    private double _zoom = 1;
    private Vector _pan;
    private Point? _drag;
    private IPointer? _pointer;

    internal DriveViewModel Drive { get; } = null!;

    public PhotoViewer() => InitializeComponent();

    internal PhotoViewer(DriveViewModel drive, List<DriveItemViewModel> photos, DriveItemViewModel first) : this()
    {
        Drive = drive;
        Viewport.SizeChanged += (_, _) => UpdateZoom();
        Viewport.PointerWheelChanged += (_, e) =>
        {
            if (e.Delta.Y == 0) return;
            Zoom(_zoom * (e.Delta.Y > 0 ? 1.25 : 0.8), e.GetPosition(Viewport));
            e.Handled = true;
        };
        Viewport.DoubleTapped += (_, e) => Zoom(_zoom > 1 ? 1 : 2, e.GetPosition(Viewport));
        Viewport.PointerPressed += (_, e) =>
        {
            if (_zoom <= 1 || !e.GetCurrentPoint(Viewport).Properties.IsLeftButtonPressed) return;
            _drag = e.GetPosition(Viewport);
            _pointer = e.Pointer;
            e.Pointer.Capture(Viewport);
        };
        Viewport.PointerMoved += (_, e) =>
        {
            if (_pointer != e.Pointer || _drag is not { } last) return;
            var here = e.GetPosition(Viewport);
            _pan += here - last;
            _drag = here;
            UpdateZoom();
        };
        Viewport.PointerReleased += (_, e) => { if (_pointer == e.Pointer) StopDrag(); };
        Viewport.PointerCaptureLost += (_, _) => { _drag = null; _pointer = null; };
        _timer.Tick += (_, _) => Step(1);
        Strip.ItemsSource = photos;
        Strip.SelectionChanged += (_, _) => ShowSelection();
        Slide.IsEnabled = Previous.IsEnabled = Next.IsEnabled = photos.Count > 1;
        Opened += (_, _) => Strip.SelectedItem = first;
        drive.SignedOut += Close;
        Closed += (_, _) =>
        {
            _closed = true;
            _metadata?.Cancel();
            StopDrag();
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
            case Key.OemPlus or Key.Add: ZoomIn(null, e); break;
            case Key.OemMinus or Key.Subtract: ZoomOut(null, e); break;
            case Key.D0 or Key.NumPad0: FitPreview(null, e); break;
            case Key.F11: WindowState = WindowState == WindowState.FullScreen ? WindowState.Normal : WindowState.FullScreen; break;
            default: return;
        }
        e.Handled = true;
    }

    private void ZoomIn(object? sender, RoutedEventArgs e) => Zoom(_zoom * 1.25);
    private void ZoomOut(object? sender, RoutedEventArgs e) => Zoom(_zoom / 1.25);
    private void FitPreview(object? sender, RoutedEventArgs e) => Zoom(1);

    private void StopDrag()
    {
        _pointer?.Capture(null);
        _drag = null;
        _pointer = null;
    }

    // Only transform the decoded preview. Zooming never fetches more data or creates a larger bitmap.
    private void Zoom(double scale, Point? at = null)
    {
        if (_picture is null) return;
        var next = Math.Clamp(scale, 1, 8);
        var centre = new Point(Viewport.Bounds.Width / 2, Viewport.Bounds.Height / 2);
        var focus = (at ?? centre) - centre;
        _pan = focus + (_pan - focus) * (next / _zoom);
        _zoom = next;
        if (_zoom == 1) StopDrag();
        UpdateZoom();
    }

    private void UpdateZoom()
    {
        Larger.IsEnabled = _picture is not null && _zoom < 8;
        Smaller.IsEnabled = Fit.IsEnabled = _zoom > 1;
        Fit.Content = _zoom > 1 ? $"{_zoom:0.##}×" : "Fit";
        if (_picture is null || _zoom == 1)
        {
            _pan = default;
            Picture.RenderTransform = null;
            return;
        }

        // Exclude the letterbox margins from the draggable area.
        var size = _picture.Size;
        var area = Viewport.Bounds;
        var factor = Math.Min(area.Width / size.Width, area.Height / size.Height) * _zoom;
        var x = Math.Max(0, (size.Width * factor - area.Width) / 2);
        var y = Math.Max(0, (size.Height * factor - area.Height) / 2);
        _pan = new Vector(Math.Clamp(_pan.X, -x, x), Math.Clamp(_pan.Y, -y, y));
        Picture.RenderTransform = new MatrixTransform(new Matrix(_zoom, 0, 0, _zoom, _pan.X, _pan.Y));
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

    private CancellationTokenSource? _metadata;
    private void ToggleDetails(object? sender, RoutedEventArgs e)
    {
        Metadata.IsVisible = !Metadata.IsVisible;
        if (Strip.SelectedItem is DriveItemViewModel item) ShowDetails(item);
    }

    private async void ShowDetails(DriveItemViewModel item)
    {
        _metadata?.Cancel();
        Fields.Text = "";
        if (!Metadata.IsVisible) return;
        using var request = _metadata = new CancellationTokenSource();
        Fields.Text = "Reading verified metadata…";
        try
        {
            var text = await Drive.ExifAsync(item, request.Token);
            if (!request.IsCancellationRequested) Fields.Text = DisplayText.Lines(text ?? "No metadata.");
        }
        catch (Exception) { if (!request.IsCancellationRequested) Fields.Text = "Unable to verify or read this photo’s metadata."; }
        finally { if (_metadata == request) _metadata = null; }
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
        StopDrag();
        _zoom = 1;
        UpdateZoom();
        ShowDetails(item);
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
                UpdateZoom();
                Message.Text = _picture is null ? "No verified preview available. Download the original to view it." : null;
                if (_playing) _timer.Start();
            }
        }
    }
}
