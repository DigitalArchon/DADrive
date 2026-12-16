// SPDX-License-Identifier: GPL-3.0-or-later

using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace DADrive.Ipc;

/// <summary>Carries out one request. Throws <see cref="ServiceException"/> for a refusal meant for the user.</summary>
public delegate Task<JsonNode?> RequestHandler(string method, JsonNode? parameters, CancellationToken cancellationToken);

/// <summary>
/// The sync service's end: a Unix socket in a folder only the user can enter, answering only processes that
/// run as the same user. There is no network port.
/// </summary>
public sealed partial class IpcServer : IAsyncDisposable
{
    private const int SolSocket = 1;
    private const int SoPeerCred = 17;

    private readonly string _socketPath;
    private readonly RequestHandler _handler;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<Connection> _connections = [];
    private readonly Lock _lock = new();
    private Socket? _listener;
    private Task? _acceptLoop;

    public IpcServer(string socketPath, RequestHandler handler, ILogger logger)
    {
        _socketPath = socketPath;
        _handler = handler;
        _logger = logger;
    }

    /// <summary>Starts listening. The caller has made sure no other service is running (see <see cref="SingleInstanceLock"/>).</summary>
    public void Start()
    {
        // A socket file left by a service that did not stop cleanly.
        File.Delete(_socketPath);

        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
        File.SetUnixFileMode(_socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        listener.Listen(16);

        _listener = listener;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    /// <summary>
    /// Sends an event to every connected app; <see cref="Protocol.ItemsEvent"/> only to the connections that asked for
    /// it (file managers' extensions), and every other event only to those that did not. Never waits on a slow one for long.
    /// </summary>
    public void Broadcast(string eventName, JsonNode? data)
    {
        var line = Protocol.Encode(new JsonObject { ["event"] = eventName, ["data"] = data });
        var items = eventName == Protocol.ItemsEvent;

        Connection[] connections;
        lock (_lock)
        {
            connections = [.. _connections.Where(c => c.WatchesItems == items)];
        }

        foreach (var connection in connections)
        {
            _ = connection.SendAsync(line);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        _listener?.Dispose();

        Connection[] connections;
        lock (_lock)
        {
            connections = [.. _connections];
        }

        foreach (var connection in connections)
        {
            connection.Close();
        }

        if (_acceptLoop is not null)
        {
            await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ContinueWith(_ => { }, TaskScheduler.Default).ConfigureAwait(false);
        }

        File.Delete(_socketPath);
    }

    [LibraryImport("libc", EntryPoint = "getuid")]
    private static partial uint GetUid();

    /// <summary>The user ID of the process at the other end of a connection, as the kernel knows it.</summary>
    private static uint? PeerUid(Socket socket)
    {
        Span<byte> credentials = stackalloc byte[12]; // pid, uid, gid
        try
        {
            if (socket.GetRawSocketOption(SolSocket, SoPeerCred, credentials) < 12)
            {
                return null;
            }
        }
        catch (SocketException)
        {
            return null;
        }

        return BitConverter.ToUInt32(credentials[4..8]);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await _listener!.AcceptAsync(_stopping.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            if (PeerUid(socket) != GetUid())
            {
                _logger.LogWarning("Refused a connection from another user");
                socket.Dispose();
                continue;
            }

            var connection = new Connection(socket, this);
            lock (_lock)
            {
                _connections.Add(connection);
            }

            _ = Task.Run(() => connection.RunAsync(_stopping.Token));
        }
    }

    private void Forget(Connection connection)
    {
        lock (_lock)
        {
            _connections.Remove(connection);
        }
    }

    private sealed class Connection(Socket socket, IpcServer server)
    {
        /// <summary>A reply or event that cannot be sent within this time means the app is stuck; it is disconnected.</summary>
        private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);

        private readonly NetworkStream _stream = new(socket, ownsSocket: true);
        private readonly SemaphoreSlim _sending = new(1, 1);

        /// <summary>Whether it asked for <see cref="Protocol.ItemsEvent"/> (and so is sent no other event).</summary>
        public bool WatchesItems { get; private set; }

        /// <summary>The requests being handled, by ID, each with what gives it up.</summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource> _handling = new(StringComparer.Ordinal);

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            var reader = new LineReader(_stream);

            // A request is given up when its connection closes (the app quit or lost it): nobody is waiting for the answer.
            var open = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try
            {
                while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
                {
                    Dispatch(line.Span, open.Token);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidDataException)
            {
            }
            finally
            {
                await open.CancelAsync().ConfigureAwait(false);
                Close();
            }
        }

        public async Task SendAsync(byte[] line)
        {
            using var timeout = new CancellationTokenSource(SendTimeout);
            try
            {
                await _sending.WaitAsync(timeout.Token).ConfigureAwait(false);
                try
                {
                    await _stream.WriteAsync(line, timeout.Token).ConfigureAwait(false);
                }
                finally
                {
                    _sending.Release();
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                Close();
            }
        }

        public void Close()
        {
            server.Forget(this);
            _stream.Dispose();
        }

        /// <summary>
        /// Takes a line from the app: a request, which is handled beside the others (a long one, an upload say, does not
        /// hold up the rest), or word that the app has given a request up. A request is known by its ID before it starts
        /// to be handled, so that giving it up cannot arrive first and be lost.
        /// </summary>
        private void Dispatch(ReadOnlySpan<byte> line, CancellationToken open)
        {
            JsonObject? request = null;
            try
            {
                request = JsonNode.Parse(line)?.AsObject();
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // Answered as not understood, below.
            }

            if (request?[Protocol.GivenUp] is { } givenUp)
            {
                if (_handling.TryGetValue(givenUp.ToJsonString(), out var handled))
                {
                    try
                    {
                        handled.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Answered meanwhile.
                    }
                }

                return;
            }

            var given = CancellationTokenSource.CreateLinkedTokenSource(open);
            var key = request?["id"]?.ToJsonString();
            if (key is not null && !_handling.TryAdd(key, given))
            {
                key = null;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleAsync(request, given.Token).ConfigureAwait(false);
                }
                finally
                {
                    if (key is not null)
                    {
                        _handling.TryRemove(key, out _);
                    }

                    given.Dispose();
                }
            });
        }

        private async Task HandleAsync(JsonObject? request, CancellationToken cancellationToken)
        {
            JsonNode? id = null;
            JsonObject reply;

            string method;
            JsonNode? parameters;
            try
            {
                id = (request ?? throw new InvalidDataException("Empty request"))["id"]?.DeepClone();
                method = request["method"]?.GetValue<string>() ?? throw new InvalidDataException("No method");
                parameters = request["params"];
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException or FormatException)
            {
                await SendAsync(Protocol.Encode(new JsonObject { ["id"] = id, ["error"] = "The request was not understood" })).ConfigureAwait(false);

                return;
            }

            if (method == Protocol.WatchItems)
            {
                // Answered here: it is about this connection, not a request to the service.
                WatchesItems = true;
                await SendAsync(Protocol.Encode(new JsonObject { ["id"] = id, ["result"] = null })).ConfigureAwait(false);

                return;
            }

            if (WatchesItems && !Protocol.AllowedWhileWatchingItems.Contains(method))
            {
                await SendAsync(Protocol.Encode(new JsonObject { ["id"] = id, ["error"] = Protocol.NotForFileManagersText })).ConfigureAwait(false);

                return;
            }

            try
            {
                var result = await server._handler(method, parameters, cancellationToken).ConfigureAwait(false);
                reply = new JsonObject { ["id"] = id, ["result"] = result };
            }
            catch (ServiceException ex)
            {
                reply = new JsonObject { ["id"] = id, ["error"] = ex.Message };
            }
            catch (Exception ex) when (ex is JsonException or FormatException)
            {
                // Parameters of the wrong shape.
                reply = new JsonObject { ["id"] = id, ["error"] = "The request was not understood" };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The connection is gone, or the app gave this request up: nobody waits for the answer.
                return;
            }
            catch (OperationCanceledException)
            {
                // Stopped by its own time limit: the app is told so, not left to guess.
                reply = new JsonObject { ["id"] = id, ["error"] = "This took too long, so the sync service stopped it." };
            }
            catch (Exception ex)
            {
                server._logger.LogError(ex, "A request failed unexpectedly");
                reply = new JsonObject { ["id"] = id, ["error"] = "Something went wrong in the sync service; details are in its log" };
            }

            // An answer longer than the app reads is not sent: the app would drop the connection over it, and every
            // request it has out with it. It is told so instead, and goes on (second review of 10 December).
            var line = Protocol.Encode(reply);
            if (!Protocol.Fits(line))
            {
                server._logger.LogWarning("The answer to {Method} is {Length} bytes, longer than a line may be: not sent", method, line.Length);
                line = Protocol.Encode(new JsonObject { ["id"] = id?.DeepClone(), ["error"] = Protocol.AnswerTooLongText });
            }

            await SendAsync(line).ConfigureAwait(false);
        }
    }
}
