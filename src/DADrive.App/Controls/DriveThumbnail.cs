// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using DADrive.App.ViewModels;
using DADrive.App.Views;
using SkiaSharp;

namespace DADrive.App.Controls;

/// <summary>Requests a preview only while its row is visible. Recycled rows discard late replies.</summary>
public sealed class DriveThumbnail : Image
{
    private CancellationTokenSource? _request;
    private Bitmap? _bitmap;

    public DriveThumbnail()
    {
        AttachedToVisualTree += (_, _) => Load();
        DetachedFromVisualTree += (_, _) => Clear();
        DataContextChanged += (_, _) => Load();
    }

    private void Clear()
    {
        _request?.Cancel();
        Source = null;
        _bitmap?.Dispose();
        _bitmap = null;
    }

    private async void Load()
    {
        Clear();
        if (!this.IsAttachedToVisualTree() || DataContext is not DriveItemViewModel { MayHaveThumbnail: true } item ||
            (this.FindAncestorOfType<DriveView>()?.DataContext ?? this.FindAncestorOfType<PhotoViewer>()?.Drive) is not DriveViewModel drive) return;
        using var request = new CancellationTokenSource();
        _request = request;
        try
        {
            if (await drive.ReadThumbnailAsync(item, request.Token) is not { } bytes) return;
            var width = Width > 32 ? 128 : 64;
            var bitmap = await Task.Run(() => Decode(bytes, width), request.Token);
            if (request.IsCancellationRequested) bitmap?.Dispose();
            else Source = _bitmap = bitmap;
        }
        catch (Exception) { /* A missing or unreadable preview leaves the file icon in the row. */ }
        finally { if (ReferenceEquals(_request, request)) _request = null; }
    }

    internal static Bitmap? Decode(byte[] bytes, int width = 0)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.Info.Width is <= 0 or > 2048 || codec.Info.Height is <= 0 or > 2048 ||
            codec.EncodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png or SKEncodedImageFormat.Webp)) return null;
        using var stream = new MemoryStream(bytes, writable: false);
        if (width == 0 || Math.Max(codec.Info.Width, codec.Info.Height) <= width) return new Bitmap(stream);
        return codec.Info.Width > codec.Info.Height ? Bitmap.DecodeToWidth(stream, width) : Bitmap.DecodeToHeight(stream, width);
    }
}
