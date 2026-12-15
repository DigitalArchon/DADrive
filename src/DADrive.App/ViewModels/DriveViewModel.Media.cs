// SPDX-License-Identifier: GPL-3.0-or-later

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App.ViewModels;

public sealed partial class DriveViewModel
{
    private CancellationTokenSource? _playing;

    internal event Action? SignedOut;

    public bool CanPlay => !IsPlaying && (InOwnFolder || InPhotoList) && Selected is { IsVideo: true };
    public bool CanViewPicture => (InOwnFolder || InPhotoList) && Selected is { IsPicture: true };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPlay))]
    public partial bool IsPlaying { get; set; }

    [ObservableProperty]
    public partial string? PlayingText { get; set; }

    internal async Task<PrivatePhotoReply> PrivateAsync(PrivatePhotoRequest request, CancellationToken token) =>
        await Service.CallAsync<PrivatePhotoReply>(Methods.PrivatePhotos, request, TimeSpan.FromSeconds(110), token)
            ?? throw new ServiceException("No reply about private photos.");

    internal Task<string?> ExifAsync(DriveItemViewModel item, CancellationToken token) =>
        Service.CallAsync<string>(Methods.ReadExif, new RemoteIdRequest(item.Info.Id), TimeSpan.FromSeconds(30), token);

    internal async Task<byte[]?> PreviewAsync(DriveItemViewModel item, CancellationToken token)
    {
        if (!item.IsPicture) return null;
        var preview = await Service.CallAsync<byte[]>(Methods.DrivePreview, new RemoteIdRequest(item.Info.Id), TimeSpan.FromSeconds(20), token);
        if (preview is { Length: > 0 and <= 1048576 }) return preview;
        return await ReadThumbnailAsync(item, token);
    }

    [RelayCommand]
    private void StopVideo() => _ = _playing?.CancelAsync();

    [RelayCommand]
    private async Task PlayVideoAsync()
    {
        if (!CanPlay || Selected is not { } item) return;
        using var playing = _playing = new CancellationTokenSource();
        IsPlaying = true;
        PlayingText = $"Streaming {DisplayText.Safe(item.Name)}";
        try
        {
            await Task.Run(() => VideoPlayer.PlayAsync(Service, item.Info.Id, playing.Token), playing.Token);
        }
        catch (OperationCanceledException) when (playing.IsCancellationRequested) { }
        catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException) { Report(ex.Message); }
        catch (Exception) { Report("Playback stopped. Try downloading the video instead."); }
        finally
        {
            _playing = null;
            PlayingText = null;
            IsPlaying = false;
        }
    }
}
