// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using DADrive.Ipc;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.App.Services;

/// <param name="SharedWithMe">The Drive page, at Shared with me: where a notice that something was shared with the user leads.</param>
internal sealed record WindowRequest(string? Path = null, bool Share = false, bool CopyLink = false, bool AskToQuit = false, bool SharedWithMe = false)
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
/// <remarks>
/// A DA Drive started while another runs hands its request to the one running and ends. Not when the two are of
/// different builds (an updated AppImage opened while the old one runs): the one running then makes way, and the new
/// one starts in its place, which then replaces the sync service of the old build too. Before, the old window simply
/// came up, still of the old build, with its old service (public beta review of 7 December).
/// </remarks>
internal sealed class DesktopInstance : IAsyncDisposable
{
    /// <summary>The longest a running DA Drive of another build is waited for to make way.</summary>
    private static readonly TimeSpan MakeWayLimit = TimeSpan.FromSeconds(10);

    private readonly SingleInstanceLock _instance;
    private readonly IpcServer _server;
    private readonly Lock _lock = new();
    private readonly Queue<WindowRequest> _waiting = new();
    private Action<WindowRequest>? _show;
    private bool _closing;
    private int _disposed;
    private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _makeWay = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task DesktopMaintenance { get; set; } = Task.CompletedTask;
    internal Task OpenRequested => _open.Task;

    /// <summary>A DA Drive of another build was started: this one is to end, so that it can start in its place.</summary>
    internal Task MakeWayRequested => _makeWay.Task;

    private DesktopInstance(SingleInstanceLock instance, string socket, string version)
    {
        _instance = instance;
        _server = new IpcServer(socket, (method, parameters, _) =>
        {
            if (method == "show")
            {
                var other = parameters?["version"]?.GetValueKind() == JsonValueKind.String ? parameters["version"]!.GetValue<string>() : null;
                if (other is not null && other != version)
                {
                    // Never shown again once it is to go: what the window was asked for goes to the one starting.
                    MakeWay();

                    return Task.FromResult<JsonNode?>(new JsonObject { ["makingWay"] = true });
                }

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

    private void MakeWay()
    {
        lock (_lock)
        {
            _closing = true;
        }

        _makeWay.TrySetResult();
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

    /// <param name="version">This build; another in tests.</param>
    internal static async Task<DesktopInstance?> StartAsync(string runtime, bool tray, WindowRequest request, string? version = null)
    {
        version ??= BuildInfo.Version;
        Directory.CreateDirectory(runtime, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var socket = Path.Combine(runtime, "app.sock");
        var watch = Stopwatch.StartNew();
        Stopwatch? makingWay = null;
        do
        {
            var instance = SingleInstanceLock.TryAcquire(Path.Combine(runtime, "app.lock"));
            if (instance is not null)
            {
                try
                {
                    return new DesktopInstance(instance, socket, version);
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

            if (makingWay is not null)
            {
                // The one running said it would go: its lock is waited for, which it gives up as it ends.
                if (makingWay.Elapsed >= MakeWayLimit)
                {
                    await SessionDesktop.NotifyAsync("DA Drive", "Another version of DA Drive is running and did not close to make way for this one. Quit it (Quit DA Drive, in its window or tray menu), then start DA Drive again.");
                    return null;
                }

                await Task.Delay(100);
                continue;
            }

            try
            {
                await using var other = await IpcClient.ConnectAsync(socket, TimeSpan.FromSeconds(2), CancellationToken.None);
                var answer = await other.CallAsync("show", new ShowRequest(request.Path, request.Share, request.CopyLink, version),
                    timeout: TimeSpan.FromSeconds(2));
                if (answer?["makingWay"]?.GetValueKind() == JsonValueKind.True)
                {
                    makingWay = Stopwatch.StartNew();
                    continue;
                }

                return null;
            }
            catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or ServiceUnavailableException or ServiceException or TimeoutException or OperationCanceledException)
            {
                await Task.Delay(100);
            }
        } while (makingWay is not null || watch.Elapsed < TimeSpan.FromSeconds(10));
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
