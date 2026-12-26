// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json.Nodes;
using DADrive.Ipc;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.App.Tests;

/// <summary>"dadrive status", "pause" and "resume": how syncing stands, and pausing or resuming it, from a terminal.</summary>
public sealed class ControlCommandTests : IAsyncDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "dad-control-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();
    private readonly List<(string Method, JsonNode? Parameters)> _asked = [];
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
    public async Task Status_says_how_the_whole_and_each_folder_stand()
    {
        Serve(FakeService.Busy());

        Assert.Equal(0, await RunAsync("status"));
        var said = _output.ToString();
        Assert.StartsWith("Syncing.", said, StringComparison.Ordinal);
        Assert.Contains("/home/jamie/Documents: syncing, 2,340 left", said, StringComparison.Ordinal);
        Assert.Contains("/home/jamie/Pictures/Camera: up to date", said, StringComparison.Ordinal);
        Assert.Equal([Methods.GetState], _asked.Select(a => a.Method));
    }

    /// <summary>Review of 16 December, A1: with one folder paused and the others up to date, it said "Up to date."</summary>
    [Fact]
    public async Task Status_with_a_folder_paused_and_the_others_up_to_date_says_so()
    {
        var busy = FakeService.Busy();
        Serve(busy with { Status = OverallStatus.UpToDate, Folders = [.. busy.Folders.Select(f => f.Status == FolderStatus.Paused ? f : f with { Status = FolderStatus.UpToDate, ItemsLeft = null })] });

        Assert.Equal(0, await RunAsync("status"));
        var said = _output.ToString();
        Assert.StartsWith("2 folders up to date, 1 paused.", said, StringComparison.Ordinal);
        Assert.Contains("/mnt/data/Music: paused", said, StringComparison.Ordinal);
    }

    /// <summary>Before sign-in, and before the first sync folder, the answer is in words: it was the state's name, "NotSyncing".</summary>
    [Fact]
    public async Task Status_before_sign_in_and_before_the_first_folder_is_said_in_words()
    {
        Serve(FakeService.SignedOut());
        Assert.Equal(0, await RunAsync("status"));
        Assert.Equal("Not signed in.", _output.ToString().Trim());

        var signedIn = FakeService.Busy() with { Status = OverallStatus.NotSyncing, Folders = [] };
        Assert.Equal("No folders are being synced yet.", ControlCommand.Describe(signedIn));

        // Whatever the state, a sentence: a state added later must be given words too.
        Assert.All(Enum.GetValues<OverallStatus>(), status => Assert.Matches(@"^[A-Z][a-z]+[ :.].*(?<=\.)$", ControlCommand.Describe(signedIn with { Status = status })));
    }

    [Fact]
    public async Task Pause_and_resume_take_every_folder_or_the_one_a_path_is_in()
    {
        Serve(FakeService.Busy());

        Assert.Equal(0, await RunAsync("pause", "/home/jamie/Pictures/Camera/2026/a.jpg"));
        Assert.Equal((Methods.SetFolderPaused, 2, true), Paused(_asked[^1]));
        Assert.Contains("Paused: /home/jamie/Pictures/Camera.", _output.ToString(), StringComparison.Ordinal);

        _asked.Clear();
        Assert.Equal(0, await RunAsync("pause"));
        Assert.Equal([1, 2], _asked.Where(a => a.Method == Methods.SetFolderPaused).Select(a => Paused(a).Id));

        // A folder whose name begins as another's is not that one.
        Assert.Equal(3, await RunAsync("resume", "/home/jamie/Documents-old/x.txt"));
        Assert.Contains("not in one of your sync folders", _error.ToString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Review of 16 December, A7: a failure on the second folder skipped the summary, so what was done to the first was
    /// not said; and a pause that took longer than five seconds (the engine is given ten to stop) was "not answered" though
    /// it was made.
    /// </summary>
    [Fact]
    public async Task A_folder_that_fails_is_said_beside_those_done_and_the_command_fails()
    {
        Serve((method, parameters) => method == Methods.SetFolderPaused && parameters!["folderId"]!.GetValue<int>() == 2
            ? throw new ServiceException("That sync folder is being removed.")
            : Task.FromResult(method == Methods.GetState ? Protocol.ToNode(FakeService.Busy()) : null));

        Assert.Equal(1, await RunAsync("pause"));
        Assert.Equal("", _output.ToString());
        Assert.Equal(
            $"Paused: /home/jamie/Documents.{Environment.NewLine}Not paused: /home/jamie/Pictures/Camera (That sync folder is being removed.).",
            _error.ToString().Trim());
    }

    [Fact]
    public async Task A_pause_answered_too_late_is_looked_at_again_and_said_as_it_turned_out()
    {
        var state = FakeService.Busy();
        Serve(async (method, parameters) =>
        {
            if (method == Methods.GetState)
            {
                return Protocol.ToNode(state);
            }

            // The pause is made at once, and the answer comes after the engine has stopped: too late for this caller.
            var id = parameters!["folderId"]!.GetValue<int>();
            if (id == 2)
            {
                state = state with { Folders = [.. state.Folders.Select(f => f.Id == id ? f with { Paused = true, Status = FolderStatus.Paused } : f)] };
            }

            await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

            return null;
        });

        // Asked once before, under the command's own limit: the first question of a run takes up to a second or more while
        // its code is compiled, and the short limit below is for the pause, not for that.
        Assert.Equal(0, await RunAsync("status"));

        Assert.Equal(1, await ControlCommand.RunAsync(["pause"], SocketPath, _output, _error, TimeSpan.FromMilliseconds(300)));
        Assert.Equal(
            $"Paused: /home/jamie/Pictures/Camera.{Environment.NewLine}Not known whether paused (DA Drive did not answer in time; see dadrive status): /home/jamie/Documents.",
            _error.ToString().Trim());
    }

    [Fact]
    public async Task Without_the_service_it_says_so_at_once()
    {
        Directory.CreateDirectory(_folder);
        Assert.Equal(1, await RunAsync("status"));
        Assert.Contains("not running", _error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("status now")]
    [InlineData("pause /a /b")]
    public async Task A_wrong_command_says_how_it_is_used(string given)
    {
        Assert.Equal(2, await RunAsync(given.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
        Assert.Contains("Usage: dadrive status", _error.ToString(), StringComparison.Ordinal);
    }

    private static (string Method, int Id, bool Paused) Paused((string Method, JsonNode? Parameters) asked) =>
        (asked.Method, asked.Parameters!["folderId"]!.GetValue<int>(), asked.Parameters["paused"]!.GetValue<bool>());

    private void Serve(Func<string, JsonNode?, Task<JsonNode?>> answer)
    {
        Directory.CreateDirectory(_folder);
        _server = new IpcServer(SocketPath, (method, parameters, _) =>
        {
            lock (_asked) _asked.Add((method, parameters?.DeepClone()));
            return answer(method, parameters);
        }, NullLogger.Instance);
        _server.Start();
    }

    private void Serve(ServiceState state)
    {
        Directory.CreateDirectory(_folder);
        _server = new IpcServer(SocketPath, (method, parameters, _) =>
        {
            _asked.Add((method, parameters?.DeepClone()));

            return Task.FromResult(method == Methods.GetState ? Protocol.ToNode(state) : null);
        }, NullLogger.Instance);
        _server.Start();
    }

    private Task<int> RunAsync(params string[] arguments) => ControlCommand.RunAsync(arguments, SocketPath, _output, _error);
}
