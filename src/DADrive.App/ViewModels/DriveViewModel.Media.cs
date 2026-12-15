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

    internal async Task SavePrivateAsync(PrivatePhotoRequest request, Action<double> progress, CancellationToken token)
    {
        var limit = TimeSpan.FromSeconds(5);
        var session = await Service.CallAsync<Guid>(Methods.StartPrivateSave, request, limit, token);
        var complete = false;
        try
        {
            var changed = Environment.TickCount64;
            (ActivityStatus, double)? previous = null;
            while (true)
            {
                var state = await Service.CallAsync<TransferInfo>(Methods.PrivateSaveStatus, new PrivateSaveRequest(session), limit, token)
                    ?? throw new ServiceException("No reply about the private copy.");
                token.ThrowIfCancellationRequested();
                if (state.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting))
                {
                    complete = true;
                    if (state.Status == ActivityStatus.Done) return;
                    if (state.Status == ActivityStatus.Cancelled) throw new OperationCanceledException();
                    throw new ServiceException(state.Error ?? "The private copy could not be saved.");
                }
                if (previous != (state.Status, state.Progress))
                {
                    previous = (state.Status, state.Progress);
                    changed = Environment.TickCount64;
                    progress(state.Progress);
                }
                else if (Environment.TickCount64 - changed > TimeSpan.FromMinutes(6).TotalMilliseconds)
                {
                    throw new ServiceException("The private copy stopped making progress. Reopen the album to check it.");
                }
                await Task.Delay(500, token);
            }
        }
        finally
        {
            if (!complete)
            {
                try { await Service.CallAsync<TransferInfo>(Methods.PrivateSaveStatus, new PrivateSaveRequest(session, Stop: true), TimeSpan.FromSeconds(2)); }
                catch (Exception ex) when (ex is ServiceException or ServiceUnavailableException or OperationCanceledException) { }
            }
        }
    }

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
