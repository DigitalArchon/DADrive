// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json.Nodes;
using DADrive.Ipc;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.App.Tests;

/// <summary>"dadrive state": what DA Drive knows of one item, as a file manager's "Is it synced?" asks it.</summary>
public sealed class StateCommandTests : IAsyncDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "dad-state-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly List<(string Title, string Message)> _notified = [];
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();
    private IpcServer? _server;

    private string SocketPath => Path.Combine(_folder, "daemon.sock");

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
    public async Task The_item_s_folder_is_asked_as_a_file_manager_asks_it_and_the_reason_is_said()
    {
        var asked = new List<(string Method, string? Path)>();
        Serve((method, parameters) =>
        {
            asked.Add((method, parameters?["path"]?.GetValue<string>()));

            return Protocol.ToNode(new ItemStatesInfo("/home/jamie/Sync", new Dictionary<string, ItemStateInfo>
            {
                ["tax.txt"] = new(ItemState.Problem, "Not synced: the Drive refused it. It is tried again every minute or so."),
                ["notes.txt"] = new(ItemState.Synced),
                ["Papers"] = new(ItemState.Syncing),
            }));
        });

        Assert.Equal(0, await RunAsync("--notify", "/home/jamie/Sync/tax.txt"));
        Assert.Equal([(Methods.ItemStates, (string?)"/home/jamie/Sync")], asked);
        Assert.Equal([("tax.txt", "Not synced: the Drive refused it. It is tried again every minute or so.")], _notified);

        // Without a reason, its state in words; without --notify, only on the terminal. A folder given with a slash at
        // its end is the folder.
        _notified.Clear();
        Assert.Equal(0, await RunAsync("/home/jamie/Sync/notes.txt"));
        Assert.Equal(0, await RunAsync("file:///home/jamie/Sync/Papers/"));
        Assert.Empty(_notified);
        Assert.Equal("/home/jamie/Sync", asked[^1].Path);
        Assert.Contains("Synced: it is the same here and on your Drive.", _output.ToString(), StringComparison.Ordinal);
        Assert.Contains("Syncing: a change to it is on its way.", _output.ToString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Review of 16 December, A2: in a folder with files on demand, where an item's content is was left out, and a file on
    /// the Drive only was "the same here and on your Drive"; one marked to be kept was never said to be waiting for its
    /// download.
    /// </summary>
    [Fact]
    public void In_a_folder_with_files_on_demand_where_the_content_is_is_said()
    {
        Assert.Equal(
            "Synced: it is on your Drive, and not downloaded to this computer. It is downloaded when a program opens it.",
            StateCommand.Describe(new ItemStateInfo(ItemState.Synced, Availability: "away")));
        Assert.Equal(
            "Synced: it is on your Drive, and not downloaded to this computer. Keep on this computer is chosen for it, and it is not here yet: it is downloaded as soon as it can be. Until then it opens only with a connection.",
            StateCommand.Describe(new ItemStateInfo(ItemState.Synced, Availability: "away", Keep: true)));
        Assert.Equal(
            "Synced: it is the same here and on your Drive. It is kept on this computer, and opens without a connection.",
            StateCommand.Describe(new ItemStateInfo(ItemState.Synced, Availability: "kept", Keep: true)));
        Assert.Equal(
            "Synced: it is the same here and on your Drive. It is downloaded; its space can be freed.",
            StateCommand.Describe(new ItemStateInfo(ItemState.Synced, Availability: "here")));
        Assert.Equal("Synced: it is the same here and on your Drive.", StateCommand.Describe(new ItemStateInfo(ItemState.Synced)));
    }

    [Fact]
    public async Task What_the_service_says_nothing_of_is_said_to_be_unknown_never_synced()
    {
        // Outside every sync folder the service names no items.
        Serve((_, _) => Protocol.ToNode(new ItemStatesInfo("/home/jamie/Elsewhere", new Dictionary<string, ItemStateInfo>())));

        Assert.Equal(3, await RunAsync("--notify", "/home/jamie/Elsewhere/a.txt"));
        var (title, message) = Assert.Single(_notified);
        Assert.Equal("a.txt", title);
        Assert.StartsWith("DA Drive has nothing to say about it", message, StringComparison.Ordinal);
        Assert.DoesNotContain("Synced", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_the_service_it_says_so_at_once_and_ends()
    {
        Directory.CreateDirectory(_folder);
        var started = System.Diagnostics.Stopwatch.StartNew();

        Assert.Equal(1, await RunAsync("--notify", "/home/jamie/Sync/tax.txt"));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(8), "it waited for a service that is not there");
        Assert.Contains("DA Drive is not running", Assert.Single(_notified).Message, StringComparison.Ordinal);
        Assert.Contains("DA Drive is not running", _error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_service_that_is_running_and_slow_is_given_up_on_and_not_said_to_be_not_running()
    {
        var never = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Directory.CreateDirectory(_folder);
        _server = new IpcServer(SocketPath, (_, _, _) => never.Task, NullLogger.Instance);
        _server.Start();

        Assert.Equal(1, await StateCommand.RunAsync([StateCommand.Notify, "/home/jamie/Sync/tax.txt"], SocketPath, Notify, _output, _error, TimeSpan.FromMilliseconds(300)));
        Assert.Contains("did not answer in time", Assert.Single(_notified).Message, StringComparison.Ordinal);
        never.SetResult(null);
    }

    [Theory]
    [InlineData("")]
    [InlineData("--notify")]
    [InlineData("/a /b")]
    public async Task Without_one_path_it_says_how_it_is_used(string given)
    {
        var arguments = given.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, await StateCommand.RunAsync(arguments, SocketPath, Notify, _output, _error));
        Assert.Contains("Usage: dadrive state", _error.ToString(), StringComparison.Ordinal);
        Assert.Empty(_notified);
    }

    private Task<int> RunAsync(params string[] arguments) => StateCommand.RunAsync(arguments, SocketPath, Notify, _output, _error);

    private Task Notify(string title, string message)
    {
        _notified.Add((title, message));

        return Task.CompletedTask;
    }

    private void Serve(Func<string, JsonNode?, JsonNode?> handle)
    {
        Directory.CreateDirectory(_folder);
        _server = new IpcServer(SocketPath, (method, parameters, _) => Task.FromResult(handle(method, parameters)), NullLogger.Instance);
        _server.Start();
    }
}
