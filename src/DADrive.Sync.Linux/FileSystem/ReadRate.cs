// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>
/// One limit on how fast background reads go, shared by everything that takes from it: four sync folders checked at
/// once read at the limit together, not four times over.
/// </summary>
internal sealed class ReadRate(long bytesPerSecond)
{
    private readonly Lock _lock = new();
    private long _nextFree = Stopwatch.GetTimestamp();

    public long BytesPerSecond => bytesPerSecond;

    /// <summary>No limit.</summary>
    public static ReadRate Unlimited { get; } = new(0);

    /// <summary>Waits until <paramref name="bytes"/> more may be read; returns at once without a limit.</summary>
    public void Take(long bytes, CancellationToken cancellationToken)
    {
        if (bytesPerSecond <= 0)
        {
            return;
        }

        long start;
        lock (_lock)
        {
            // Time not used is not saved up beyond a second, so a burst after a pause stays short.
            var now = Stopwatch.GetTimestamp();
            start = Math.Max(_nextFree, now - Stopwatch.Frequency);
            _nextFree = start + (long)((double)bytes / bytesPerSecond * Stopwatch.Frequency);
        }

        var wait = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), start);
        if (wait > TimeSpan.Zero)
        {
            cancellationToken.WaitHandle.WaitOne(wait);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
