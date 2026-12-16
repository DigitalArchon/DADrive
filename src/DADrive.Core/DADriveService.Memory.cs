// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using Microsoft.Extensions.Logging;
using DADrive.Ipc;

namespace DADrive.Core;

/// <summary>
/// Gives back the memory that work left behind, once everything has been quiet for a while. Transfers and scans leave
/// the .NET heap with gaps it does not close by itself (its large-object part is never compacted unless asked), and the
/// C library keeps what it freed for reuse: measured on the lab VM, 407 MB of private memory at idle after an upload of
/// 8,000 files, of which compacting gave back 137 MB; 190 MB after a download, of which compacting and trimming gave back
/// 71 MB (2026-12-07). The owner's desktop showed 358 MiB for the service at idle, against Seafile's 27 MiB.
/// </summary>
public sealed partial class DADriveService
{
    private static readonly TimeSpan TrimAfterQuiet = TimeSpan.FromMinutes(1);

    /// <summary>How much must have been allocated since the last time before memory is given back again: there was work.</summary>
    private const long TrimAfterAllocating = 32L << 20;

    // A stream bypasses the transfer queue. Keep blocking collections out of playback.
    private long _lastVideoRead;

    private void NoteVideoRead() => Volatile.Write(ref _lastVideoRead, Stopwatch.GetTimestamp());

    private async Task GiveBackMemoryWhenQuietAsync()
    {
        var quietFor = _folderOptions.TrimAfterQuiet ?? TrimAfterQuiet;
        var allocatedAtTrim = GC.GetTotalAllocatedBytes();
        long? quietSince = null;
        var droppedBlocks = false;
        try
        {
            while (true)
            {
                await Task.Delay(quietFor / 2, _stopping.Token).ConfigureAwait(false);
                droppedBlocks |= ReleaseIdleVideoBlocks(quietFor);
                CheckChangedCaches(_stopping.Token);
                // Also reap abandoned pages when there is no next listing (a closed window).
                lock (_lock) ForgetUnwantedListings(starting: false);
                var lastRead = Volatile.Read(ref _lastVideoRead);
                if ((lastRead != 0 && Stopwatch.GetElapsedTime(lastRead) < quietFor) || !IsQuiet())
                {
                    quietSince = null;
                    continue;
                }

                var now = Stopwatch.GetTimestamp();
                quietSince ??= now;
                if (Stopwatch.GetElapsedTime(quietSince.Value, now) < quietFor || (!droppedBlocks && GC.GetTotalAllocatedBytes() - allocatedAtTrim < TrimAfterAllocating))
                {
                    continue;
                }

                // Off the loop's own thread: a full compaction pauses the process for a moment, and the trim walks the
                // C library's arenas. Neither waits on anything else.
                var report = await Task.Run(() => MemoryUse.Report(compact: true, trim: true), _stopping.Token).ConfigureAwait(false);
                allocatedAtTrim = GC.GetTotalAllocatedBytes();
                droppedBlocks = false;
                if (report.BeforeCompacting is { } before)
                {
                    _logger.LogInformation(
                        "Quiet for a while: memory given back, {Before} MB to {After} MB private",
                        before.PrivateBytes >> 20,
                        report.PrivateBytes >> 20);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    /// <summary>
    /// Nothing syncing, transferring or on its way in any folder, no download or upload of the Drive page running, and
    /// no folder being looked at, put back or copied as it was, nor its list being saved: a copy runs beside the
    /// transfers and counted for nothing here, so that with all else idle the two blocking collections and the trim
    /// came in the middle of it (review of the changes since 1.0.0-beta.3, performance).
    /// </summary>
    private bool IsQuiet()
    {
        lock (_lock)
        {
            if (_checkingCaches.Count != 0 || _restore is { Stage: "looking" or "running" } || Volatile.Read(ref _savingReport) != 0)
            {
                return false;
            }

            if (_transfers.Values.Any(t => t.Status is ActivityStatus.InProgress or ActivityStatus.Waiting)
                || _activity.Any(a => a.Status is ActivityStatus.InProgress or ActivityStatus.Waiting))
            {
                return false;
            }

            return !_engines.Values.Any(e => e.Status is not (Proton.Drive.Sdk.Sync.Shared.SyncActivity.SyncStatus.Idle or Proton.Drive.Sdk.Sync.Shared.SyncActivity.SyncStatus.Paused));
        }
    }
}
