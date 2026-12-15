// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Backend;

/// <summary>A single file can say how many bytes it holds. Combined transfers still report a fraction.</summary>
internal interface IFileProgress : IProgress<double>
{
    TransferPause? Pause => null;
    void StartFile(long size, bool checking = false);
}

/// <summary>
/// Limit updates before they reach the service's state and IPC. The download stall timer still sees every write.
/// Reading the upload for its checksum is a separate pass and never counts as sending bytes to Proton.
/// </summary>
internal sealed class FileTransferProgress(Action<double, FileProgress?> publish, TimeProvider clock) : IFileProgress
{
    public TransferPause? Pause { get; init; }
    private long _pausedAtStart;
    private readonly Lock _lock = new();
    private long _total;
    private bool _checking;
    private long _start;
    private long _last;
    private double _reported;

    public void StartFile(long size, bool checking = false)
    {
        if (size <= 0) return;
        lock (_lock)
        {
            _total = size;
            _pausedAtStart = Pause?.PausedTicks ?? 0;
            _checking = checking;
            _start = _last = clock.GetTimestamp();
            _reported = 0;
            publish(0, new FileProgress(size, checking, 0));
        }
    }

    public void Report(double value)
    {
        if (!double.IsFinite(value)) return;
        value = Math.Clamp(value, 0, 1);
        lock (_lock)
        {
            if (_total == 0)
            {
                publish(value, null);
                return;
            }

            var now = clock.GetTimestamp();
            if (value <= _reported || (value < 1 && _reported > 0 && clock.GetElapsedTime(_last, now).TotalMilliseconds < 250)) return;
            _last = now;
            _reported = value;
            if (!_checking && value is > 0 and < 1) Pause?.Progress();
            var paused = TimeSpan.FromTicks((Pause?.PausedTicks ?? 0) - _pausedAtStart);
            var seconds = (clock.GetElapsedTime(_start, now) - paused).TotalSeconds;
            var speed = seconds < 1 || value >= 1 ? 0 : (long)(value * _total / seconds);
            publish(value, new FileProgress(_total, _checking, speed));
        }
    }
}
