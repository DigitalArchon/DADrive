// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;

namespace DADrive.Core.OnDemand;

internal delegate Task<MountedVideo?> OpenMountedVideo(MountOpen open, ulong inode, CancellationToken token);

/// <summary>
/// One read-only FUSE handle. Keep the two most recently used verified blocks and at most one read ahead.
/// All reads (including speculative reads) use the same signed manifest. Nothing is written to the store.
/// </summary>
internal sealed class MountedVideo(MountOpen open, VideoReader reader, VideoBlock first, Func<bool> current, Action release) : IDisposable
{
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(55);

    private readonly CancellationTokenSource _end = new();
    private readonly Lock _gate = new();
    private VideoBlock _recent = first;
    private VideoBlock? _previous;
    private Task<VideoBlock>? _ahead;
    private long _next = -1;
    private long _sequential;
    private bool _reading;
    private Task? _cancelling;

    public MountOpen Open { get; } = open;
    public long Size { get; } = first.Size;

    public async Task<ReadOnlyMemory<byte>> ReadAsync(long offset, int count, CancellationToken token)
    {
        if (count is <= 0 or > 1024 * 1024 || offset < 0 || offset > Size - count) throw new IOException();
        lock (_gate)
        {
            if (_cancelling is not null || _reading) throw new IOException();
            _reading = true;
        }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_end.Token, token);
            limit.CancelAfter(Limit);
            if (!current()) throw new IOException();

            var block = await BlockAtAsync(offset, limit.Token).ConfigureAwait(false);
            var start = (int)(offset - block.Offset);
            ReadOnlyMemory<byte> result;
            if (count <= block.Bytes.Length - start)
            {
                result = block.Bytes.AsMemory(start, count);
            }
            else
            {
                // A FUSE request can straddle signed block boundaries. Never return a partial answer on failure.
                var bytes = new byte[count];
                var copied = 0;
                while (copied < count)
                {
                    var from = (int)(offset + copied - block.Offset);
                    var length = Math.Min(block.Bytes.Length - from, count - copied);
                    block.Bytes.AsSpan(from, length).CopyTo(bytes.AsSpan(copied));
                    copied += length;
                    if (copied < count) block = await BlockAtAsync(offset + copied, limit.Token).ConfigureAwait(false);
                }
                result = bytes;
            }

            limit.Token.ThrowIfCancellationRequested();
            if (!current()) throw new IOException();

            var end = offset + count;
            var boundary = block.Offset + block.Bytes.Length;
            // After a sustained read, start the next block earlier. Random seeks never start
            // prefetch, and there is only one speculative block even on a fast connection.
            _sequential = offset == _next ? _sequential + count : 0;
            var lead = _sequential >= 4194304 ? block.Bytes.Length * 3 / 4 : block.Bytes.Length / 2;
            if (offset == _next && end >= boundary - lead && boundary < Size && _ahead is null
                && !Contains(_previous, boundary))
            {
                _ahead = PrefetchAsync(boundary);
            }
            _next = end;
            return result;
        }
        finally
        {
            lock (_gate)
            {
                _reading = false;
                if (_cancelling is { } cancelling) Release(cancelling);
            }
        }
    }

    private static bool Contains(VideoBlock? block, long offset) =>
        block is not null && offset >= block.Offset && offset - block.Offset < block.Bytes.Length;

    private async Task<VideoBlock> BlockAtAsync(long offset, CancellationToken token)
    {
        while (true)
        {
            if (_ahead is { IsFaulted: true } or { IsCanceled: true } || (!Contains(_recent, offset) && !Contains(_previous, offset)))
            {
                var block = _ahead is { } pending
                    ? await pending.WaitAsync(token).ConfigureAwait(false)
                    : await reader.ReadAsync(offset, token).ConfigureAwait(false);
                _ahead = null;
                _previous = _recent;
                _recent = block;
            }
            if (Contains(_recent, offset)) return _recent;
            if (Contains(_previous, offset))
            {
                (_previous, _recent) = (_recent, _previous!);
                return _recent;
            }
        }
    }

    private async Task<VideoBlock> PrefetchAsync(long offset)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_end.Token);
        limit.CancelAfter(Limit);
        return await reader.ReadAsync(offset, limit.Token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_cancelling is not null) return;
            _cancelling = _end.CancelAsync();
            reader.Close();
            if (!_reading) Release(_cancelling);
        }
    }

    private void Release(Task cancelling)
    {
        if (_ahead is not null)
        {
            _ = _ahead.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        // Disposing the source before CancelAsync has run can discard the linked prefetch's callback.
        _ = cancelling.ContinueWith(task =>
        {
            _ = task.Exception;
            _end.Dispose();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        release();
    }
}
