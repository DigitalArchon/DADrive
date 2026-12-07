// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using DADrive.Ipc;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.App.Services;

internal sealed record WindowRequest(string? Path = null, bool Share = false, bool CopyLink = false, bool AskToQuit = false)
{
    internal static WindowRequest FromArgs(string[] args)
    {
        foreach (var option in new[] { ShowCommand.CopyLinkOption, ShowCommand.ShareOption, ShowCommand.Option })
        {
            var index = Array.IndexOf(args, option);
            if (index >= 0 && index + 1 < args.Length)
            {
                return new(args[index + 1], option != ShowCommand.Option, option == ShowCommand.CopyLinkOption);
            }
        }

        return new();
    }
}

/// <summary>The same front door for the small tray process and the window, including while the window is opening.</summary>
internal sealed class DesktopInstance : IAsyncDisposable
{
    private readonly SingleInstanceLock _instance;
    private readonly IpcServer _server;
    private readonly Lock _lock = new();
    private readonly Queue<WindowRequest> _waiting = new();
    private Action<WindowRequest>? _show;
    private bool _closing;
    private int _disposed;
    private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task DesktopMaintenance { get; set; } = Task.CompletedTask;
    internal Task OpenRequested => _open.Task;

    private DesktopInstance(SingleInstanceLock instance, string socket)
    {
        _instance = instance;
        _server = new IpcServer(socket, (method, parameters, _) =>
        {
            if (method == "show")
            {
                var path = parameters?["path"]?.GetValueKind() == JsonValueKind.String ? parameters["path"]!.GetValue<string>() : null;
                if (!Request(new(path, parameters?["share"]?.GetValueKind() == JsonValueKind.True,
                    parameters?["copyLink"]?.GetValueKind() == JsonValueKind.True)))
                {
                    throw new ServiceException("The window is closing.");
                }
            }
            return Task.FromResult<JsonNode?>(null);
        }, NullLogger.Instance);
        _server.Start();
    }

    internal bool Request(WindowRequest request)
    {
        lock (_lock)
        {
            if (_closing)
            {
                return false;
            }
            if (_show is null)
            {
                _waiting.Enqueue(request);
            }
            else
            {
                _show(request);
            }

            _open.TrySetResult();
            return true;
        }
    }

    internal void OnWindowReady(Action<WindowRequest> post)
    {
        lock (_lock)
        {
            _show = post;
            while (_waiting.TryDequeue(out var request))
            {
                post(request);
            }
        }
    }

    internal bool CloseUnlessRequested()
    {
        lock (_lock)
        {
            if (_open.Task.IsCompleted)
            {
                return false;
            }

            _closing = true;
            return true;
        }
    }

    internal void Closing()
    {
        lock (_lock)
        {
            _closing = true;
        }
    }

    internal static async Task<DesktopInstance?> StartAsync(string runtime, bool tray, WindowRequest request)
    {
        Directory.CreateDirectory(runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var socket = Path.Combine(runtime, "app.sock");
        var watch = Stopwatch.StartNew();
        do
        {
            var instance = SingleInstanceLock.TryAcquire(Path.Combine(runtime, "app.lock"));
            if (instance is not null)
            {
                try
                {
                    return new DesktopInstance(instance, socket);
                }
                catch
                {
                    instance.Dispose();
                    throw;
                }
            }

            if (tray)
            {
                return null;
            }

            try
            {
                await using var other = await IpcClient.ConnectAsync(socket, TimeSpan.FromSeconds(2), CancellationToken.None);
                await other.CallAsync("show", request.Path is null ? null : new ShowRequest(request.Path, request.Share, request.CopyLink),
                    timeout: TimeSpan.FromSeconds(2));
                return null;
            }
            catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or ServiceUnavailableException or ServiceException or TimeoutException or OperationCanceledException)
            {
                await Task.Delay(100);
            }
        } while (watch.Elapsed < TimeSpan.FromSeconds(10));
        await SessionDesktop.NotifyAsync("DA Drive", "DA Drive is already running, but did not answer. Try again in a moment.");
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Closing();
        try
        {
            await _server.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _instance.Dispose();
        }
    }
}
