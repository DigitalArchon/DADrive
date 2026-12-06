// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;
using DADrive.Core.Configuration;
using DADrive.Core.Sync;
using DADrive.Ipc;
using Proton.Drive.Sdk.Sync.Shared.SyncActivity;

namespace DADrive.Core;

/// <summary>
/// How much a syncing folder has left. Proton's engine says what it is doing now (a dozen transfers at a time, however
/// many wait behind them) and what it has done, not what is left: that is counted here, from the engine's own lists of
/// changes it has found and not yet carried over, every few seconds while a folder syncs.
/// </summary>
public sealed partial class DADriveService
{
    private static readonly TimeSpan ProgressEvery = TimeSpan.FromSeconds(3);

    /// <summary>How long an engine is given to say how much it has left; one that is busy is asked again at the next turn.</summary>
    private static readonly TimeSpan ProgressAskLimit = TimeSpan.FromSeconds(2);

    /// <summary>
    /// What each folder has left, and the most it has had since it last had nothing left. Guarded by <see cref="_lock"/>.
    /// </summary>
    private readonly Dictionary<int, (int Left, int Most)> _itemsLeft = [];

    /// <summary>What a folder has left, while it is syncing; called under the lock.</summary>
    private (int Left, int Most)? ItemsLeftIn(SyncFolder folder) =>
        _itemsLeft.TryGetValue(folder.Id, out var left) && left.Left > 0 && FolderStatusOf(folder) == FolderStatus.Syncing ? left : null;

    private static bool PassStillPending(FolderSync engine) => engine.Status switch
    {
        SyncStatus.DetectingUpdates or SyncStatus.Synchronizing => true,
        SyncStatus.Idle => engine.LeftWhenIdle || engine.IsScanning,
        _ => false,
    };

    private async Task WatchProgressAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(_folderOptions.ProgressEvery ?? ProgressEvery, _stopping.Token).ConfigureAwait(false);

                // The folders syncing now, and those that had something left when last asked (an engine rests between
                // two passes with work still to do; the count goes on until it says nothing is left).
                List<(int Id, FolderSync Engine)> asked;
                lock (_lock)
                {
                    asked = [.. _engines
                        .Where(e => e.Value.Status is SyncStatus.DetectingUpdates or SyncStatus.Synchronizing || _itemsLeft.ContainsKey(e.Key))
                        .Select(e => (e.Key, e.Value))];
                    if (asked.Count == 0 && _itemsLeft.Count == 0)
                    {
                        continue;
                    }
                }

                var answers = new Dictionary<int, (FolderSync Engine, int? Left)>();
                foreach (var (id, engine) in asked)
                {
                    try
                    {
                        answers[id] = (engine, await engine.CountLeftAsync(FolderInfo.MostItemsCounted, ProgressAskLimit).ConfigureAwait(false));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !_stopping.IsCancellationRequested)
                    {
                        // An engine that cannot say (it is stopping, or failed): nothing is said for it this time. Not
                        // caught, anything thrown here ended the saying of progress for every folder, for good.
                        _logger.LogInformation("A sync folder could not say how much it has left ({ExceptionType})", ex.GetType().Name);
                        answers[id] = (engine, null);
                    }
                }

                var changed = false;
                lock (_lock)
                {
                    // A folder whose engine is gone (paused, removed, stopped) has nothing to say.
                    foreach (var id in _itemsLeft.Keys.Where(id => !answers.ContainsKey(id) || !_engines.ContainsKey(id)).ToList())
                    {
                        changed |= _itemsLeft.Remove(id);
                    }

                    foreach (var (id, answer) in answers)
                    {
                        if (answer.Left is not { } left || _engines.GetValueOrDefault(id) != answer.Engine)
                        {
                            // Not answered in time: what was said before stands.
                            continue;
                        }

                        var before = _itemsLeft.GetValueOrDefault(id);

                        // A pass can briefly have zero counted items between detection and propagation.
                        // Hide the count then, keeping its high-water mark until the engine settles.
                        if (left == 0 && !PassStillPending(answer.Engine))
                        {
                            changed |= _itemsLeft.Remove(id);
                        }
                        else if (before.Left != left)
                        {
                            _itemsLeft[id] = (left, Math.Max(before.Most, left));
                            changed = true;
                        }
                    }
                }

                if (changed)
                {
                    OnChanged();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }
}
