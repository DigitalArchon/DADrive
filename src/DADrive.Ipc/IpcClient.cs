// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace DADrive.Ipc;

/// <summary>The sync service did not answer in time, or the connection to it is gone.</summary>
public sealed class ServiceUnavailableException : Exception
{
    public ServiceUnavailableException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// The app's end of the connection to the sync service. Every call has a time limit, so the app never waits on
/// the service without end; the service's state arrives as events whenever it changes.
/// </summary>
public sealed class IpcClient : IAsyncDisposable
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    /// <summary>How long a call waits for its answer when it names no limit of its own: <see cref="DefaultTimeout"/>.</summary>
    public TimeSpan AnswerLimit { get; set; } = DefaultTimeout;

    private readonly NetworkStream _stream;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly CancellationTokenSource _closing = new();
    private readonly Task _readLoop;
    private long _nextId;
    private int _closed;

    private IpcClient(Socket socket)
    {
        PeerProcessId = PeerProcessIdOf(socket);
        _stream = new NetworkStream(socket, ownsSocket: true);
        _readLoop = Task.Run(ReadLoopAsync);
    }

    /// <summary>
    /// The process at the other end, as the kernel vouches for it (SO_PEERCRED); null if that could not be read. Lets the
    /// app end a service that no longer answers.
    /// </summary>
    public int? PeerProcessId { get; }

    /// <summary>The service's state, each time it changes. Raised on a background thread.</summary>
    public event EventHandler<ServiceState>? StateReceived;

    /// <summary>The connection ended (the service stopped or crashed). Raised once.</summary>
    public event EventHandler? Disconnected;

    public bool IsConnected => Volatile.Read(ref _closed) == 0;

    private static int? PeerProcessIdOf(Socket socket)
    {
        const int SolSocket = 1;
        const int SoPeerCred = 17;

        try
        {
            // struct ucred { pid_t pid; uid_t uid; gid_t gid; }
            var credentials = new byte[12];

            return socket.GetRawSocketOption(SolSocket, SoPeerCred, credentials) >= 4
                && System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(credentials) is > 0 and var pid
                ? pid
                : null;
        }
        catch (SocketException)
        {
            return null;
        }
    }

    /// <exception cref="ServiceUnavailableException">Nothing is listening, or the connection was not made in time.</exception>
    public static async Task<IpcClient> ConnectAsync(string socketPath, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);

        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), limit.Token).ConfigureAwait(false);

            return new IpcClient(socket);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            socket.Dispose();

            throw new ServiceUnavailableException("The sync service is not running");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <exception cref="ServiceException">The service refused, with a message for the user.</exception>
    /// <exception cref="ServiceUnavailableException">No answer in time, or the connection is gone.</exception>
    public async Task<T?> CallAsync<T>(string method, object? parameters = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var result = await CallAsync(method, parameters, timeout, cancellationToken).ConfigureAwait(false);

        return Protocol.FromNode<T>(result);
    }

    public async Task<JsonNode?> CallAsync(string method, object? parameters = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
        {
            throw new ServiceUnavailableException("The connection to the sync service is gone");
        }

        var id = Interlocked.Increment(ref _nextId);
        var reply = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = reply;

        try
        {
            var request = new JsonObject
            {
                ["id"] = id,
                ["method"] = method,
                ["params"] = parameters is null ? null : Protocol.ToNode(parameters),
            };

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout ?? AnswerLimit);

            try
            {
                await _sending.WaitAsync(limit.Token).ConfigureAwait(false);
                try
                {
                    await _stream.WriteAsync(Protocol.Encode(request), limit.Token).ConfigureAwait(false);
                }
                finally
                {
                    _sending.Release();
                }

                return await reply.Task.WaitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Given up here: the service is told, so that it gives the request up too. Without that, a request the
                // user was told had failed would be carried out later, once whatever held it up was over.
                _ = TellGivenUpAsync(id);
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }

                throw new ServiceUnavailableException("The sync service did not answer in time");
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // Lost on the way, or closed meanwhile by a disconnect.
                Close();

                throw new ServiceUnavailableException("The connection to the sync service is gone");
            }
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Tells the service a request is no longer waited for. Briefly, and never an error: the connection may be gone.</summary>
    private async Task TellGivenUpAsync(long id)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _sending.WaitAsync(limit.Token).ConfigureAwait(false);
            try
            {
                await _stream.WriteAsync(Protocol.Encode(new JsonObject { [Protocol.GivenUp] = id }), limit.Token).ConfigureAwait(false);
            }
            finally
            {
                _sending.Release();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Nothing to tell it by: with the connection gone, it gives up everything asked over it anyway.
        }
    }

    public async ValueTask DisposeAsync()
    {
        Close();
        await _readLoop.WaitAsync(TimeSpan.FromSeconds(2)).ContinueWith(_ => { }, TaskScheduler.Default).ConfigureAwait(false);
    }

    private async Task ReadLoopAsync()
    {
        var reader = new LineReader(_stream);

        try
        {
            while (await reader.ReadLineAsync(_closing.Token).ConfigureAwait(false) is { } line)
            {
                var message = JsonNode.Parse(line.Span)?.AsObject();
                if (message is null)
                {
                    continue;
                }

                if (message["event"]?.GetValue<string>() is Protocol.StateEvent)
                {
                    if (Protocol.FromNode<ServiceState>(message["data"]) is { } state)
                    {
                        StateReceived?.Invoke(this, state);
                    }

                    continue;
                }

                if (message["id"]?.GetValue<long>() is { } id && _pending.TryGetValue(id, out var reply))
                {
                    if (message["error"]?.GetValue<string>() is { } error)
                    {
                        reply.TrySetException(new ServiceException(error));
                    }
                    else
                    {
                        // This reply has a single owner. Detach even large video responses without cloning.
                        message.Remove("result", out var result);
                        reply.TrySetResult(result);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidDataException or System.Text.Json.JsonException)
        {
        }
        finally
        {
            Close();
        }
    }

    private void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        _closing.Cancel();
        _stream.Dispose();

        foreach (var pending in _pending.Values)
        {
            pending.TrySetException(new ServiceUnavailableException("The connection to the sync service is gone"));
        }

        Disconnected?.Invoke(this, EventArgs.Empty);
    }
}
