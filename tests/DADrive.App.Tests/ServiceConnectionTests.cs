// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.App.Services;
using DADrive.Ipc;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.App.Tests;

/// <summary>The app's connection to a service that does not behave: it must never leave the app stuck.</summary>
public sealed class ServiceConnectionTests : IAsyncDisposable
{
    // A socket path must be short (108 bytes), so the folder goes in /tmp.
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "dat-" + Guid.NewGuid().ToString("N")[..10]);
    private IpcServer? _server;

    private string SocketPath => Path.Combine(_folder, "daemon.sock");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
        {
            await _server.DisposeAsync();
        }

        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public async Task A_service_that_takes_the_connection_but_never_answers_is_let_go_and_trying_again_tries_again()
    {
        var asked = 0;
        Serve(async (method, ct) =>
        {
            if (method == Methods.GetState)
            {
                Interlocked.Increment(ref asked);
                await Task.Delay(Timeout.Infinite, ct);
            }

            return null;
        });

        var connection = new ServiceConnection(SocketPath, daemon: null, onUiThread: Inline);
        await connection.ConnectAsync();
        Assert.Equal(ConnectionStatus.Unavailable, connection.Status);
        Assert.NotNull(connection.Problem);

        // Trying again really tries again: the connection that never answered was let go of.
        await connection.ConnectAsync();
        Assert.Equal(2, asked);
        Assert.Equal(ConnectionStatus.Unavailable, connection.Status);
    }

    [Fact]
    public async Task A_service_that_stops_answering_later_is_shown_as_not_answering()
    {
        var answering = true;
        Serve(async (method, ct) =>
        {
            if (method == Methods.GetState)
            {
                return Protocol.ToNode(FakeService.Busy());
            }

            if (!Volatile.Read(ref answering))
            {
                await Task.Delay(Timeout.Infinite, ct);
            }

            return null;
        });

        var connection = new ServiceConnection(SocketPath, daemon: null, onUiThread: Inline);
        await connection.ConnectAsync();
        Assert.Equal(ConnectionStatus.Connected, connection.Status);

        Volatile.Write(ref answering, false);
        var start = Stopwatch.GetTimestamp();
        while (connection.Status != ConnectionStatus.Unavailable)
        {
            Assert.True(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(40), "the service not answering was not noticed");
            await Task.Delay(200, Ct);
        }

        Assert.Contains("not answering", connection.Problem, StringComparison.Ordinal);
    }

    /// <summary>The window's thread, as far as these tests go: here and now.</summary>
    private static void Inline(Action action) => action();

    private void Serve(Func<string, CancellationToken, Task<System.Text.Json.Nodes.JsonNode?>> handle)
    {
        Directory.CreateDirectory(_folder);
        _server = new IpcServer(SocketPath, (method, _, ct) => handle(method, ct), NullLogger.Instance);
        _server.Start();
    }
}
