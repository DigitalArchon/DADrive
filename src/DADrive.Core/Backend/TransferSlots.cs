// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Core.Backend;

/// <summary>
/// The places the Drive page's transfers run in: so many at once, the rest waiting their turn in the order they came.
/// A transfer that is paused gives its place up (see <see cref="TransferPause"/>), and when it is resumed it goes to the
/// front of those waiting: it was running already, and is not put behind what was started since. (A paused transfer
/// kept its place for up to an hour, so three of them left every other transfer waiting with no reason given: review of
/// 15 December.)
/// </summary>
internal sealed class TransferSlots(int count)
{
    private readonly Lock _lock = new();
    private readonly LinkedList<TaskCompletionSource> _waiting = new();
    private int _free = count;

    /// <summary>Waits for a place. Ended through <paramref name="cancellationToken"/>, it has none.</summary>
    /// <param name="first">Ahead of all that wait: for a transfer resumed after a pause.</param>
    public Task WaitAsync(CancellationToken cancellationToken, bool first = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TaskCompletionSource waiter;
        LinkedListNode<TaskCompletionSource> node;
        lock (_lock)
        {
            // (Nobody waits while a place is free.)
            if (_free > 0)
            {
                _free--;

                return Task.CompletedTask;
            }

            waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            node = first ? _waiting.AddFirst(waiter) : _waiting.AddLast(waiter);
        }

        return WaitAsync(waiter, node, cancellationToken);
    }

    private async Task WaitAsync(TaskCompletionSource waiter, LinkedListNode<TaskCompletionSource> node, CancellationToken cancellationToken)
    {
        // Given up only while it still waits: one that was given the place at that moment has it, and gives it back.
        await using var giveUp = cancellationToken.Register(() =>
        {
            bool waited;
            lock (_lock)
            {
                waited = node.List is not null;
                if (waited)
                {
                    _waiting.Remove(node);
                }
            }

            if (waited)
            {
                waiter.TrySetCanceled(cancellationToken);
            }
        });

        await waiter.Task.ConfigureAwait(false);
    }

    /// <summary>Gives a place back: to the first of those waiting, if any.</summary>
    public void Release()
    {
        TaskCompletionSource? next = null;
        lock (_lock)
        {
            if (_waiting.First is { } node)
            {
                _waiting.RemoveFirst();
                next = node.Value;
            }
            else
            {
                _free++;
            }
        }

        next?.TrySetResult();
    }
}
