// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json.Nodes;
using DADrive.Ipc;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.App.Tests;

/// <summary>"dadrive open": what the desktop runs when a Proton Doc or Sheet's file is double-clicked.</summary>
public sealed class OpenCommandTests : IAsyncDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "dad-open-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly List<string> _opened = [];
    private readonly List<string> _said = [];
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
    public async Task The_service_is_asked_which_document_the_file_is_and_its_address_is_opened()
    {
        var asked = new List<(string Method, string? Path)>();
        Serve((method, parameters) =>
        {
            asked.Add((method, parameters?["path"]?.GetValue<string>()));

            return JsonValue.Create("https://docs.proton.me/doc?type=doc&mode=open&volumeId=v1&linkId=d1");
        });

        Assert.Equal(0, await RunAsync("/home/jamie/Documents/Meeting notes.protondoc"));
        Assert.Equal([(Methods.DocumentAddressOfPath, (string?)"/home/jamie/Documents/Meeting notes.protondoc")], asked);
        Assert.Equal(["https://docs.proton.me/doc?type=doc&mode=open&volumeId=v1&linkId=d1"], _opened);
        Assert.Empty(_said);

        // A file manager may hand over an address in place of a path: it is the same file.
        Assert.Equal(0, await RunAsync("file:///home/jamie/Documents/Meeting%20notes.protondoc"));
        Assert.Equal("/home/jamie/Documents/Meeting notes.protondoc", asked[^1].Path);
    }

    [Fact]
    public async Task What_the_service_refuses_is_said_and_nothing_is_opened()
    {
        Serve((_, _) => throw new ServiceException("That is not a Proton Doc or Sheet on your Drive."));

        Assert.Equal(1, await RunAsync("/home/jamie/Downloads/From an email.protondoc"));
        Assert.Empty(_opened);
        Assert.Equal(["That is not a Proton Doc or Sheet on your Drive."], _said);
        Assert.Contains("not a Proton Doc or Sheet", _error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_the_service_it_says_so_at_once_and_ends()
    {
        // Nothing listens: no service is started for this, and nothing is waited for.
        Directory.CreateDirectory(_folder);
        var started = System.Diagnostics.Stopwatch.StartNew();

        Assert.Equal(1, await RunAsync("/home/jamie/Documents/Meeting notes.protondoc"));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(8), "it waited for a service that is not there");
        Assert.Empty(_opened);
        Assert.Contains("DA Drive is not running", Assert.Single(_said), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_service_that_is_running_and_slow_is_not_said_to_be_not_running()
    {
        var never = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Directory.CreateDirectory(_folder);
        _server = new IpcServer(SocketPath, (_, _, _) => never.Task, NullLogger.Instance);
        _server.Start();

        Assert.Equal(1, await OpenCommand.RunAsync(["/home/jamie/Documents/Meeting notes.protondoc"], SocketPath, Open, Say, _error, TimeSpan.FromMilliseconds(300)));
        Assert.Empty(_opened);
        Assert.Contains("did not answer in time", Assert.Single(_said), StringComparison.Ordinal);
        Assert.DoesNotContain("not running", _said[0], StringComparison.Ordinal);
        never.SetResult(null);
    }

    [Fact]
    public async Task A_path_with_a_percent_sign_is_the_path_as_given()
    {
        string? asked = null;
        Serve((_, parameters) =>
        {
            asked = parameters?["path"]?.GetValue<string>();

            return JsonValue.Create("https://docs.proton.me/doc?type=doc&mode=open&volumeId=v1&linkId=d1");
        });

        Assert.Equal(0, await RunAsync("/home/jamie/Documents/100%41 done.protondoc"));
        Assert.Equal("/home/jamie/Documents/100%41 done.protondoc", asked);
    }

    [Fact]
    public async Task Without_a_file_it_says_how_it_is_used()
    {
        Assert.Equal(2, await OpenCommand.RunAsync([], SocketPath, Open, Say, _error));
        Assert.Contains("Usage: dadrive open <file>", _error.ToString(), StringComparison.Ordinal);
        Assert.Empty(_opened);
    }

    private Task<int> RunAsync(string file) => OpenCommand.RunAsync([file], SocketPath, Open, Say, _error);

    private Task Open(string address)
    {
        _opened.Add(address);

        return Task.CompletedTask;
    }

    private Task Say(string message)
    {
        _said.Add(message);

        return Task.CompletedTask;
    }

    private void Serve(Func<string, JsonNode?, JsonNode?> handle)
    {
        Directory.CreateDirectory(_folder);
        _server = new IpcServer(SocketPath, (method, parameters, _) => Task.FromResult(handle(method, parameters)), NullLogger.Instance);
        _server.Start();
    }
}
