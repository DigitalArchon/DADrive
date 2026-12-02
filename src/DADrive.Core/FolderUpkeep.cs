// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Core;

/// <summary>
/// One piece of upkeep per sync folder (looking at an encrypted folder's header, or at where it is on the Drive),
/// asked for at any time and from any thread. It runs once, a while after it was asked for; asked for again sooner, it
/// runs sooner; asked for many times, it still runs once; and it never runs twice at once for the same folder. What it
/// returns is when to run again by itself, if at all.
/// </summary>
/// <remarks>
/// However many times the Drive's change feed says something of a folder, one look is taken: a server cannot make
/// thousands of them queue, each holding what the others wait for.
/// </remarks>
internal sealed class FolderUpkeep(Func<int, Task<TimeSpan?>> run, CancellationToken stopping)
{
    private readonly object _gate = new();
    private readonly Dictionary<int, (long Due, CancellationTokenSource Cancel)> _pending = [];
    private readonly HashSet<int> _running = [];
    private readonly Dictionary<int, TimeSpan> _again = [];

    /// <summary>Whether a run is waiting for its time, or going on, for the folder.</summary>
    internal bool IsDue(int folderId)
    {
        lock (_gate)
        {
            return _pending.ContainsKey(folderId) || _running.Contains(folderId);
        }
    }

    public void Ask(int folderId, TimeSpan after)
    {
        if (stopping.IsCancellationRequested)
        {
            return;
        }

        if (after < TimeSpan.Zero)
        {
            after = TimeSpan.Zero;
        }

        var due = Environment.TickCount64 + (long)after.TotalMilliseconds;
        CancellationTokenSource cancel;
        lock (_gate)
        {
            if (_running.Contains(folderId))
            {
                // Something may have changed after the run going on looked: once more when it is done.
                _again[folderId] = _again.TryGetValue(folderId, out var asked) && asked < after ? asked : after;

                return;
            }

            if (_pending.TryGetValue(folderId, out var pending))
            {
                if (pending.Due <= due)
                {
                    return;
                }

                pending.Cancel.Cancel();
            }

            cancel = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            _pending[folderId] = (due, cancel);
        }

        _ = Task.Run(() => WaitAndRunAsync(folderId, after, cancel), CancellationToken.None);
    }

    private async Task WaitAndRunAsync(int folderId, TimeSpan after, CancellationTokenSource cancel)
    {
        try
        {
            await Task.Delay(after, cancel.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Asked for sooner (that run has taken this one's place), or stopping.
        }

        lock (_gate)
        {
            var mine = _pending.TryGetValue(folderId, out var pending) && ReferenceEquals(pending.Cancel, cancel);
            if (mine)
            {
                _pending.Remove(folderId);
            }

            if (!mine || cancel.IsCancellationRequested)
            {
                cancel.Dispose();

                return;
            }

            _running.Add(folderId);
        }

        cancel.Dispose();
        TimeSpan? next = null;
        try
        {
            next = await run(folderId).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // What is run says what went wrong itself; the next request runs it again.
        }

        lock (_gate)
        {
            _running.Remove(folderId);
            if (_again.Remove(folderId, out var asked) && (next is null || asked < next))
            {
                next = asked;
            }
        }

        if (next is { } then)
        {
            Ask(folderId, then);
        }
    }
}
