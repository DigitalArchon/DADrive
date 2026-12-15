// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;
using Proton.Drive.Sdk.Sync.Client.Sdk;

namespace DADrive.Core.Backend;

/// <summary>
/// One single-file transfer. Only the worker touches the SDK controller. A pause is acknowledged
/// when that attempt has actually stopped. Cancellation, verification failures and ordinary SDK
/// retries must never be treated as the user's pause.
/// </summary>
internal sealed class TransferPause(Action<PauseState> changed, TimeProvider clock)
{
    private readonly Lock _lock = new();
    private TaskCompletionSource _request = Signal();
    private TaskCompletionSource _continue = Signal();
    private bool _ready;
    private bool _attached;
    private PauseState _state;
    private long _pausedTicks;

    public bool Expired { get; private set; }

    public long PausedTicks => Interlocked.Read(ref _pausedTicks);

    // Used by the download stall watch only after the SDK has finished the outstanding disk write.
    public Action<bool>? Watch { private get; set; }

    /// <summary>
    /// Called once the transfer has stopped for a pause: it gives up its place among the running transfers
    /// (<see cref="TransferSlots"/>). And what is waited for before it goes on after the pause: a place again.
    /// </summary>
    public Action? Parked { private get; set; }

    public Func<CancellationToken, Task>? Unparked { private get; set; }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Progress()
    {
        lock (_lock)
        {
            _ready = true;
            if (_attached && _state == PauseState.Unavailable) Set(PauseState.Running);
        }
    }

    private void Set(PauseState state)
    {
        if (_state == state) return;
        _state = state;
        changed(state);
    }

    public void Request(bool pause)
    {
        lock (_lock)
        {
            if (pause && _state == PauseState.Running)
            {
                Set(PauseState.Pausing);
                _request.TrySetResult();
            }
            else if (!pause && _state == PauseState.Paused)
            {
                _continue.TrySetResult();
            }
        }
    }

    public async Task WaitForCompletionAsync(Func<Task> completion, Func<bool> isPaused, Action pause, Action resume, CancellationToken token)
    {
        try
        {
            while (true)
            {
                var attempt = completion();
                lock (_lock)
                {
                    _attached = true;
                    if (_ready) Set(PauseState.Running);
                }

                await Task.WhenAny(attempt, _request.Task).WaitAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (attempt.IsCompleted || isPaused())
                {
                    await attempt.ConfigureAwait(false);
                    return;
                }

                pause();
                try
                {
                    await attempt.WaitAsync(token).ConfigureAwait(false);
                    return; // Finished just as Pause was pressed.
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && isPaused())
                {
                    // Proton has kept the draft or the downloaded block digests for this revision.
                }

                var began = clock.GetTimestamp();
                Watch?.Invoke(true);
                try
                {
                    lock (_lock) Set(PauseState.Paused);

                    // Paused, it holds no place: the transfers waiting their turn go on meanwhile.
                    Parked?.Invoke();
                    try
                    {
                        await _continue.Task.WaitAsync(TimeSpan.FromHours(1), token).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        Expired = true;
                        // Exit the SDK's retry loop too. The transfer line explains why it stopped.
                        throw new OperationCanceledException();
                    }

                    // Resumed: it takes a place again before it goes on, ahead of those that wait. Still counted as
                    // paused meanwhile (the stall watch too): nothing of it moves.
                    token.ThrowIfCancellationRequested();
                    if (Unparked is { } unparked)
                    {
                        lock (_lock) Set(PauseState.Resuming);
                        await unparked(token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    Interlocked.Add(ref _pausedTicks, clock.GetElapsedTime(began).Ticks);
                    Watch?.Invoke(false);
                }

                token.ThrowIfCancellationRequested();
                lock (_lock)
                {
                    _request = Signal();
                    _continue = Signal();
                }
                resume();
            }
        }
        finally
        {
            lock (_lock)
            {
                _attached = false;
                _request = Signal();
                _continue = Signal();
                Set(PauseState.Unavailable);
            }
        }
    }

    // The marker travels with this stream only. When another layer wraps the stream (e.g. encryption)
    // and does not support pausing, it never gets offered on the transfer line.
    public static TransferPause? ForFile(long size, IProgress<double>? progress) =>
        size > 4 * 1024 * 1024 && progress is IFileProgress file ? file.Pause : null;

    public static Stream For(Stream content, long size, IProgress<double>? progress) =>
        ForFile(size, progress) is { } gate ? new InteractiveStream(content, gate) : content;

    // Carry the control, never the bytes, around the change-records layer. Its hash still sees every read.
    public static Stream Through(Stream original, Stream hashing) =>
        original is InteractiveStream marked ? new InteractiveStream(hashing, marked.Gate) : hashing;

    private sealed class InteractiveStream(Stream inner, TransferPause gate) : Stream, IInteractiveTransfer
    {
        public TransferPause Gate { get; } = gate;

        public Task WaitForCompletionAsync(Func<Task> completion, Func<bool> isPaused, Action pause, Action resume, CancellationToken cancellationToken) =>
            Gate.WaitForCompletionAsync(completion, isPaused, pause, resume, cancellationToken);

        // Owned and disposed by the browser. Preserve the stream's capabilities and both I/O paths.
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken token) => inner.FlushAsync(token);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => inner.ReadAsync(buffer, token);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => inner.ReadAsync(buffer, offset, count, token);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) => inner.WriteAsync(buffer, token);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) => inner.WriteAsync(buffer, offset, count, token);
    }
}
