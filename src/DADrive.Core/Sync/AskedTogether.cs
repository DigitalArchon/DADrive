// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Core.Sync;

/// <summary>
/// Something asked for many times in a moment, done once for them all: the first asking waits a little, what is asked
/// meanwhile is answered by the same doing, and what is asked once it has begun is done again.
/// </summary>
internal sealed class AskedTogether(TimeSpan wait, Action then)
{
    private readonly Lock _gate = new();
    private Task? _pending;

    /// <summary>What was last asked for, being waited for or done; completed when there is nothing.</summary>
    public Task Pending
    {
        get
        {
            lock (_gate)
            {
                return _pending ?? Task.CompletedTask;
            }
        }
    }

    public void Ask()
    {
        lock (_gate)
        {
            _pending ??= DoAsync();
        }
    }

    private async Task DoAsync()
    {
        await Task.Delay(wait).ConfigureAwait(false);

        // Let go of first: what is asked from here on is done again.
        lock (_gate)
        {
            _pending = null;
        }

        then();
    }
}
