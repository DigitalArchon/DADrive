// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;

namespace DADrive.Core.OnDemand;

internal delegate Task<MountedVideo?> OpenMountedVideo(MountOpen open, ulong inode, CancellationToken token);

/// <summary>
/// One read-only FUSE handle. Keep the two most recently used verified blocks and at most one read ahead.
/// All reads (including speculative reads) use the same signed manifest. Nothing is written to the store.
/// </summary>
internal sealed class MountedVideo(MountOpen open, VideoReader reader, VideoBlock first, Func<bool> current, Action release, TimeSpan? limit = null) : IDisposable
{
    /// <summary>
    /// How long a part of the file is waited for: a block of 4 MiB that takes longer comes at under 80 KiB/s, which
    /// plays no video. Past it the read is given up, and the user is told why (<see cref="TooSlow"/>).
    /// </summary>
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(55);

    /// <summary>The limit for this one: <see cref="Limit"/> unless a test of the limit gives a shorter.</summary>
    private readonly TimeSpan _limit = limit ?? Limit;

    /// <summary>
    /// Why a video could not be played from the Drive when a part of it did not come in time, said after "It is on
    /// your Drive only, and": the program is given an error and would not say why (review of 15 December).
    /// </summary>
    /// <param name="downloadKiB">The user's own limit on downloads, in KiB/s; 0 for none.</param>
    internal static string TooSlow(TimeSpan limit, int downloadKiB) =>
        $"the Drive did not send a part of it within {limit.TotalSeconds:N0} seconds, which is too slow to play it from there. "
        + (downloadKiB > 0
            ? $"Your download limit is {downloadKiB:N0} KiB/s (Settings): raise it, or choose Keep on this computer to download the whole file first."
            : "Check the connection, or choose Keep on this computer to download the whole file first.");

    private readonly CancellationTokenSource _end = new();
    private readonly Lock _gate = new();
    private VideoBlock _recent = first;
    private VideoBlock? _previous;
    private sealed record Ahead(long Start, long End, CancellationTokenSource Stop, Task<VideoBlock> Read);
    private Ahead? _ahead;
    private long _next = -1;
    private long _sequential;
    private bool _reading;
    private long _lastRead = System.Diagnostics.Stopwatch.GetTimestamp();

    // A player can hold a paused handle for hours. Drop only the replaceable payloads.
    // The pinned revision, sequential checksum, and failures of speculative reads survive.
    internal bool ReleaseIdleBlocks(TimeSpan idle)
    {
        lock (_gate)
        {
            if (_reading || _cancelling is not null || _recent.Bytes.Length == 0 || _ahead is { Read.IsCompleted: false } ||
                System.Diagnostics.Stopwatch.GetElapsedTime(_lastRead) < idle) return false;
            if (_ahead is { Read.IsCompletedSuccessfully: true } ahead)
            {
                _ahead = null;
                ahead.Stop.Dispose();
            }
            _previous = null;
            _recent = _recent with { Bytes = [] };
            _next = -1;
            _sequential = 0;
            return true;
        }
    }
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
            limit.CancelAfter(_limit);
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
                var stop = CancellationTokenSource.CreateLinkedTokenSource(_end.Token);
                stop.CancelAfter(_limit);
                _ahead = new Ahead(boundary, reader.EndOfBlock(boundary), stop, reader.PrefetchAsync(boundary, stop.Token));
            }
            _next = end;
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !_end.IsCancellationRequested)
        {
            // Neither the program nor the closing of the file ended it: the part did not come in time.
            throw new TimeoutException();
        }
        finally
        {
            lock (_gate)
            {
                _lastRead = System.Diagnostics.Stopwatch.GetTimestamp();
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
            if (_ahead?.Read.IsFaulted == true || (!Contains(_recent, offset) && !Contains(_previous, offset)))
            {
                VideoBlock block;
                if (_ahead is { } pending)
                {
                    // The SDK reader is serial. Cancel an unrelated fetch and let it unwind
                    // before reusing the manifest. Never suppress a verification error.
                    var seek = offset < pending.Start || offset >= pending.End;
                    if (seek && !pending.Read.IsCompleted)
                        await pending.Stop.CancelAsync().WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        block = await pending.Read.WaitAsync(token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (seek && pending.Read.IsCanceled && !token.IsCancellationRequested)
                    {
                        continue;
                    }
                    finally
                    {
                        if (pending.Read.IsCompleted)
                        {
                            _ahead = null;
                            pending.Stop.Dispose();
                        }
                    }
                }
                else
                {
                    block = await reader.ReadAsync(offset, token).ConfigureAwait(false);
                }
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
        if (_ahead is { } pending)
        {
            _ = Task.WhenAll(cancelling, pending.Read).ContinueWith(task =>
            {
                _ = task.Exception;
                pending.Stop.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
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
