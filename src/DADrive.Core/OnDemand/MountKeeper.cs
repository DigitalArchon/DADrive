// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;
using DADrive.Ipc;
using DADrive.Sync.Linux.FileSystem.OnDemand;

namespace DADrive.Core.OnDemand;

/// <summary>How the mount of a folder with files on demand stands.</summary>
public enum MountStatus
{
    /// <summary>Not mounted yet, or being mounted.</summary>
    Starting,
    Mounted,

    /// <summary>Unmounted from outside (ejected in a file manager): mounted again only when the user asks.</summary>
    Ejected,

    /// <summary>Could not be mounted, or kept ending: mounted again only when the user asks. <see cref="MountKeeper.Problem"/> says why.</summary>
    Failed,

    /// <summary>Unmounted by DA Drive (the folder is being removed, or DA Drive is quitting).</summary>
    Stopped,
}

/// <summary>
/// Keeps one folder's mount up: mounts it, and mounts it again when its program ends by itself, after 1, 5 and 30
/// seconds; when it ends a fourth time within five minutes it is left unmounted and the user asked (Mount again). An
/// unmount from outside is the user's own doing and is never undone unasked.
/// </summary>
internal sealed class MountKeeper : IAsyncDisposable
{
    private static readonly TimeSpan[] AgainAfter = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)];
    private static readonly TimeSpan EndingsCounted = TimeSpan.FromMinutes(5);

    private readonly OnDemandStore _store;
    private readonly string _mountPath;
    private readonly ILogger _logger;
    private readonly Func<MountOpen, CancellationToken, Task<string?>> _refuse;
    private readonly Action<MountOpen, string?> _opened;
    private readonly Action _changed;
    private readonly string? _helperPath;
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly List<DateTime> _endings = [];
    private readonly CancellationTokenSource _stopping = new();
    private OnDemandMount? _mount;

    internal OpenMountedVideo? OpenVideo { get; init; }

    /// <summary>See <see cref="OnDemandMount.StreamLimit"/> and <see cref="OnDemandMount.TooSlow"/>.</summary>
    internal TimeSpan StreamLimit { get; init; } = MountedVideo.Limit;

    internal Func<string>? TooSlow { get; init; }

    public MountKeeper(OnDemandStore store, string mountPath, ILogger logger, Func<MountOpen, CancellationToken, Task<string?>> refuse, Action<MountOpen, string?> opened, Action changed, string? helperPath = null)
    {
        _store = store;
        _mountPath = mountPath;
        _logger = logger;
        _refuse = refuse;
        _opened = opened;
        _changed = changed;
        _helperPath = helperPath;
    }

    public MountStatus Status { get; private set; } = MountStatus.Starting;

    /// <summary>A file could not be fetched for a program: the open, and why.</summary>
    public event Action<MountOpen, string>? Failed;

    /// <summary>Why it is not mounted, in words for the user; null while it is, or while it is being mounted.</summary>
    public string? Problem { get; private set; }

    public string MountPath => _mountPath;

    internal bool ReleaseIdleBlocks(TimeSpan idle) => Volatile.Read(ref _mount)?.ReleaseIdleBlocks(idle) == true;

    /// <summary>How its mount is doing (see <see cref="OnDemandMount.Report"/>); without a mount, only how it stands.</summary>
    public MountReport Report(int folderId) => Volatile.Read(ref _mount) is { } mount
        ? mount.Report(folderId, Status.ToString())
        : new MountReport(folderId, Status.ToString(), null, null, null, null, null, 0, null, 0, null, null, null, 0, 0, null, null, 0);

    /// <summary>Mounts it, unless it is mounted, or the user is to be asked first (ejected, failed).</summary>
    public async Task EnsureAsync(CancellationToken cancellationToken)
    {
        if (Status is MountStatus.Mounted or MountStatus.Ejected or MountStatus.Failed or MountStatus.Stopped)
        {
            return;
        }

        await MountAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The user's "Mount again" retries a failed or ejected mount and leaves a working one alone.</summary>
    public Task MountAgainAsync(CancellationToken cancellationToken) => MountAsync(cancellationToken, requested: true);

    private async Task MountAsync(CancellationToken cancellationToken, bool requested = false)
    {
        await _turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Status is MountStatus.Mounted or MountStatus.Stopped || (!requested && Status != MountStatus.Starting))
            {
                return;
            }

            if (requested)
            {
                _endings.Clear();
                Status = MountStatus.Starting;
                Problem = null;
                _changed();
            }

            var mount = new OnDemandMount(_store, _mountPath, _logger, _helperPath) { Refuse = _refuse, OpenVideo = OpenVideo, StreamLimit = StreamLimit, TooSlow = TooSlow };
            mount.Opened += _opened;
            mount.Failed += (open, why) => Failed?.Invoke(open, why);
            try
            {
                await mount.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (MountException ex)
            {
                await mount.DisposeAsync().ConfigureAwait(false);
                Status = MountStatus.Failed;
                Problem = ex.Message;
                _logger.LogWarning("A folder with files on demand could not be mounted");
                _changed();

                return;
            }

            _mount = mount;
            Status = MountStatus.Mounted;
            Problem = null;
            _ = WatchAsync(mount);
            _changed();
        }
        finally
        {
            _turn.Release();
        }
    }

    private async Task WatchAsync(OnDemandMount mount)
    {
        var stopping = _stopping.Token;
        await mount.Ended.ConfigureAwait(false);
        if (!mount.EndedByItself || stopping.IsCancellationRequested)
        {
            return;
        }

        TimeSpan delay;
        await _turn.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_mount != mount)
            {
                return;
            }

            _mount = null;
            await mount.DisposeAsync().ConfigureAwait(false);
            if (mount.Ejected)
            {
                Status = MountStatus.Ejected;
                Problem = "It was unmounted outside DA Drive.";
                _changed();

                return;
            }

            var now = DateTime.UtcNow;
            _endings.RemoveAll(at => now - at > EndingsCounted);
            _endings.Add(now);
            if (_endings.Count > AgainAfter.Length)
            {
                Status = MountStatus.Failed;
                Problem = "Its mount kept ending, so it is not mounted again by itself.";
                _changed();

                return;
            }

            delay = AgainAfter[_endings.Count - 1];
            Status = MountStatus.Starting;
            _changed();
        }
        finally
        {
            _turn.Release();
        }

        try
        {
            await Task.Delay(delay, stopping).ConfigureAwait(false);
            await MountAsync(stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Unmounts it for good: the folder is being removed, or DA Drive quits.</summary>
    public async Task StopAsync()
    {
        _stopping.Cancel();
        await _turn.WaitAsync().ConfigureAwait(false);
        try
        {
            Status = MountStatus.Stopped;
            if (Interlocked.Exchange(ref _mount, null) is { } mount)
            {
                await mount.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                MountPoint.Protect(_mountPath);
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _stopping.Dispose();
    }
}
