// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.App.Services;
using DADrive.Ipc;
using System.Text.Json.Nodes;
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

        // Its own answer limit: the service's fifteen seconds, waited out twice, were most of this suite's time.
        var connection = new ServiceConnection(SocketPath, daemon: null, onUiThread: Inline) { RetryAfter = null, AnswerLimit = TimeSpan.FromSeconds(1) };
        await connection.ConnectAsync();
        Assert.Equal(ConnectionStatus.Unavailable, connection.Status);
        Assert.NotNull(connection.Problem);

        // Trying again really tries again: the connection that never answered was let go of.
        await connection.ConnectAsync();
        Assert.Equal(2, asked);
        Assert.Equal(ConnectionStatus.Unavailable, connection.Status);
    }

    [Fact]
    public async Task A_service_that_was_only_slow_is_found_again_without_anyone_pressing_Try_again()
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

        var connection = new ServiceConnection(SocketPath, daemon: null, onUiThread: Inline) { RetryAfter = [TimeSpan.FromMilliseconds(200)], PingEvery = TimeSpan.FromMilliseconds(300), PingLimit = TimeSpan.FromMilliseconds(300) };
        await connection.ConnectAsync();
        Assert.Equal(ConnectionStatus.Connected, connection.Status);

        // Frozen for a while (seen on a real account: a minute): the next ping goes unanswered, and it is said.
        Volatile.Write(ref answering, false);
        await UntilAsync(() => connection.Status == ConnectionStatus.Unavailable, "the service not answering was not noticed");

        // It answers again: found again by itself, and connected.
        Volatile.Write(ref answering, true);
        await UntilAsync(() => connection.Status == ConnectionStatus.Connected && connection.State is not null, "the service that answers again was not found again");
        Assert.Null(connection.Problem);

        static async Task UntilAsync(Func<bool> condition, string otherwise)
        {
            var start = Stopwatch.GetTimestamp();
            while (!condition())
            {
                Assert.True(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(40), otherwise);
                await Task.Delay(100, Ct);
            }
        }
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

        var connection = new ServiceConnection(SocketPath, daemon: null, onUiThread: Inline) { RetryAfter = null, PingEvery = TimeSpan.FromMilliseconds(300), PingLimit = TimeSpan.FromMilliseconds(300) };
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

    /// <summary>
    /// After an update the old service can still be running. It is asked to quit, and the one of the app's own build is
    /// started in its place (here the test plays both: the old one goes, and one of this build answers after it).
    /// </summary>
    [Fact]
    public async Task A_request_is_given_up_when_its_connection_closes()
    {
        var givenUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Serve(async (method, ct) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                givenUp.TrySetResult();
            }

            return null;
        });

        var client = await IpcClient.ConnectAsync(SocketPath, TimeSpan.FromSeconds(5), Ct);
        _ = client.CallAsync<object>("slow", timeout: TimeSpan.FromSeconds(30), cancellationToken: Ct).ContinueWith(_ => { }, Ct, TaskContinuationOptions.None, TaskScheduler.Default);
        await Task.Delay(300, Ct);

        // The app quit, or lost the connection: nobody waits for the answer, so the service stops working on it.
        await client.DisposeAsync();
        await givenUp.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [Fact]
    public async Task Quit_ends_a_service_that_has_not_answered_yet_and_ignores_being_asked_to_stop()
    {
        Directory.CreateDirectory(_folder);

        // A service still starting (no socket yet), stuck so that it ignores SIGTERM; known only by the ID it wrote.
        using var stuck = Process.Start(new ProcessStartInfo("bash", ["-c", "trap '' TERM; exec -a dadrive-daemon sleep 120"]) { UseShellExecute = false })!;

        // Once it has become the "service" (the shell has set its trap and put the other program in its place): on a
        // busy machine that takes longer than any fixed wait, and until then it is not a process Quit would end.
        var became = Stopwatch.StartNew();
        while (!File.ReadAllText($"/proc/{stuck.Id}/cmdline").StartsWith("dadrive-daemon", StringComparison.Ordinal))
        {
            Assert.True(became.Elapsed < TimeSpan.FromSeconds(20), "the stand-in service did not start");
            await Task.Delay(20, Ct);
        }

        await WriteProcessFileAsync(ProcessIdentity.Of(stuck.Id)!);
        try
        {
            // Half a second before a service that will not stop is made to: this connection's own setting.
            var connection = new ServiceConnection(SocketPath, daemon: null, onUiThread: Inline) { RetryAfter = null, KillAfter = TimeSpan.FromMilliseconds(500) };
            var quitting = Stopwatch.StartNew();

            await connection.QuitServiceAsync();

            // Ended before Quit returned, as the app is gone right after: within a few seconds, killed in the end.
            var took = quitting.Elapsed;

            // Ended, as the kernel has it. (This process is its parent here, and hears of the end a moment later: asking
            // it at once whether its child "has exited" says no on a busy machine.)
            // (Quit takes a process whose memory is gone for ended, which it is: killed, it gives its memory back a
            // moment before the kernel marks it as ended. On a busy machine that moment showed; so the mark is given
            // a second to appear.)
            var marked = Stopwatch.StartNew();
            while (!EndedInTheKernel(stuck.Id) && marked.Elapsed < TimeSpan.FromSeconds(1))
            {
                await Task.Delay(5, Ct);
            }

            Assert.True(EndedInTheKernel(stuck.Id), "still running when Quit returned");
            Assert.True(took < TimeSpan.FromSeconds(5), $"Quit took {took}");
            Assert.True(stuck.WaitForExit(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            if (!stuck.HasExited)
            {
                stuck.Kill();
            }
        }
    }

    /// <summary>Whether the process has ended: gone, or ended and waiting for its parent to take note (a zombie).</summary>
    private static bool EndedInTheKernel(int pid)
    {
        try
        {
            // "pid (name) state ...": the name may hold spaces and brackets, so the state is found after the last one.
            var stat = File.ReadAllText($"/proc/{pid}/stat");

            return stat[stat.LastIndexOf(')') + 2] is 'Z' or 'X';
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    [Fact]
    public async Task Quit_leaves_alone_a_process_that_took_a_services_id_since()
    {
        Directory.CreateDirectory(_folder);

        // The file names a process that is not the service: its ID was given to another since. Written as the service
        // writes it, with the start time and program of the service that had the ID.
        using var other = Process.Start(new ProcessStartInfo("sleep", ["30"]) { UseShellExecute = false })!;
        var now = await BecameAsync(other, "sleep");
        try
        {
            // Another start time: an earlier process with that ID. And the same start time with another program.
            await WriteProcessFileAsync(now with { StartTime = "1" + now.StartTime, Program = "/opt/da/dadrive-daemon" });
            await new ServiceConnection(SocketPath, daemon: null, onUiThread: Inline) { RetryAfter = null }.QuitServiceAsync();
            await WriteProcessFileAsync(now with { Program = "/opt/da/dadrive-daemon" });
            await new ServiceConnection(SocketPath, daemon: null, onUiThread: Inline) { RetryAfter = null }.QuitServiceAsync();

            Assert.False(other.HasExited);
        }
        finally
        {
            other.Kill();
        }
    }

    /// <summary>
    /// The file of builds before this one held the ID alone, and the process was taken for the service when "daemon"
    /// was anywhere in its command line, which other programs' are too. A stale file and an ID given to one of them:
    /// Quit while not connected sent it SIGTERM, then SIGKILL. Such a file is not trusted now.
    /// </summary>
    [Fact]
    public async Task Quit_does_not_end_a_process_named_by_a_file_of_the_old_form()
    {
        Directory.CreateDirectory(_folder);
        using var other = Process.Start(new ProcessStartInfo("bash", ["-c", "exec -a 'gnome-keyring-daemon --daemonize' sleep 30"]) { UseShellExecute = false })!;
        var became = Stopwatch.StartNew();
        while (!File.ReadAllText($"/proc/{other.Id}/cmdline").StartsWith("gnome-keyring-daemon", StringComparison.Ordinal))
        {
            Assert.True(became.Elapsed < TimeSpan.FromSeconds(20), "the stand-in did not start");
            await Task.Delay(20, Ct);
        }

        await File.WriteAllTextAsync(Path.Combine(_folder, "daemon.pid"), other.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), Ct);
        try
        {
            await new ServiceConnection(SocketPath, daemon: null, onUiThread: Inline) { RetryAfter = null, KillAfter = TimeSpan.FromMilliseconds(200) }.QuitServiceAsync();

            Assert.False(EndedInTheKernel(other.Id), "a process named by an old file was ended");
        }
        finally
        {
            other.Kill();
        }
    }

    /// <summary>
    /// Quit within a second or two of the app's start, while the service it started has not said where it is yet: the
    /// app went, and the service finished starting and synced, after a dialog that said syncing stops. The app now stops
    /// waiting for it at once and leaves it word to stop, which the service reads once its ID is written.
    /// </summary>
    [Fact]
    public async Task Quit_while_a_service_it_started_is_starting_leaves_it_word_to_stop_and_waits_no_longer()
    {
        Directory.CreateDirectory(_folder);
        var started = Path.Combine(_folder, "started");

        // An earlier quit's word: taken back before the service is started.
        var word = Path.Combine(_folder, ServiceProcessFile.QuitWhileStartingName);
        await File.WriteAllTextAsync(word, string.Empty, Ct);

        // The stand-in for the program notes that it was started (and whether the old word was still there), and never
        // opens the socket.
        var connection = new ServiceConnection(SocketPath, new DaemonCommand("bash", ["-c", $"[ -e '{word}' ] && echo stale >> '{started}'; echo started >> '{started}'"]), onUiThread: Inline) { RetryAfter = null };
        var connecting = connection.ConnectAsync();
        // Waited for until its line is there: the shell makes the file a moment before it writes the line, and the file
        // was read empty in between once (on the second Mint machine, 14 December 2026).
        var waited = Stopwatch.StartNew();
        while (!File.Exists(started) || (await File.ReadAllLinesAsync(started, Ct)).Length == 0)
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(15), "the service was not started");
            await Task.Delay(20, Ct);
        }

        Assert.Equal(["started"], await File.ReadAllLinesAsync(started, Ct));

        var quitting = Stopwatch.StartNew();
        await connection.QuitServiceAsync();
        await connecting.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(quitting.Elapsed < TimeSpan.FromSeconds(5), $"Quit and the start took {quitting.Elapsed}");

        // The word is there for the service, fresh: it reads it as it starts, and stops.
        Assert.True(ServiceProcessFile.QuitWhileStarting(_folder, DateTime.UtcNow));
        Assert.False(File.Exists(word));

        // Nothing more is started, or connected to, as the app goes.
        await connection.ConnectAsync();
        Assert.Equal(["started"], await File.ReadAllLinesAsync(started, Ct));
    }

    [Fact]
    public async Task The_service_heeds_a_word_to_stop_only_while_it_is_fresh_and_takes_it_as_it_reads_it()
    {
        Directory.CreateDirectory(_folder);
        var word = Path.Combine(_folder, ServiceProcessFile.QuitWhileStartingName);
        Assert.False(ServiceProcessFile.QuitWhileStarting(_folder, DateTime.UtcNow));

        ServiceProcessFile.AskStartingToQuit(_folder);
        Assert.True(ServiceProcessFile.QuitWhileStarting(_folder, DateTime.UtcNow));
        Assert.False(ServiceProcessFile.QuitWhileStarting(_folder, DateTime.UtcNow));

        // Left by a quit long ago, when no service came: a start now is not stopped by it.
        ServiceProcessFile.AskStartingToQuit(_folder);
        File.SetLastWriteTimeUtc(word, DateTime.UtcNow - ServiceProcessFile.QuitWhileStartingHolds - TimeSpan.FromSeconds(1));
        Assert.False(ServiceProcessFile.QuitWhileStarting(_folder, DateTime.UtcNow));
        Assert.False(File.Exists(word));

        // The service's own file: whole, and naming this process.
        var file = Path.Combine(_folder, ServiceProcessFile.Name);
        Assert.True(ServiceProcessFile.WriteOwn(file));
        Assert.Equal(Environment.ProcessId, ServiceProcessFile.Read(file)?.Pid);
        await Task.CompletedTask;
    }

    /// <summary>
    /// The process once it runs the program named (just started, it is a copy of this one for a moment): on a busy
    /// machine that takes longer than any fixed wait.
    /// </summary>
    private static async Task<ProcessIdentity> BecameAsync(Process process, string program)
    {
        var became = Stopwatch.StartNew();
        while (true)
        {
            if (ProcessIdentity.Of(process.Id) is { } now && now.Program == program)
            {
                return now;
            }

            Assert.True(became.Elapsed < TimeSpan.FromSeconds(20), $"{program} did not start");
            await Task.Delay(20, Ct);
        }
    }

    private Task WriteProcessFileAsync(ProcessIdentity process) =>
        File.WriteAllTextAsync(Path.Combine(_folder, ServiceProcessFile.Name), $"{process.Pid}\n{process.StartTime}\n{process.Program}\n", Ct);

    [Fact]
    public async Task A_service_of_another_build_is_asked_to_quit_and_one_of_the_apps_build_takes_its_place()
    {
        var quit = 0;
        Serve(async (method, _) =>
        {
            if (method == Methods.GetState)
                return Protocol.ToNode(FakeService.Busy() with { ServiceVersion = "0.0.1+an-older-build" });
            if (method == Methods.Quit)
            {
                Interlocked.Increment(ref quit);
                // Close the old listener on the actual quit request. Once the client can reconnect,
                // it either reaches the new listener or briefly finds no service and retries.
                await _server!.DisposeAsync();
                Serve((next, _) => Task.FromResult(next == Methods.GetState ? Protocol.ToNode(FakeService.Busy()) : null));
            }
            return null;
        });

        var connection = new ServiceConnection(SocketPath, daemon: new DaemonCommand("true", []), onUiThread: Inline)
        {
            RetryAfter = null,
            ReplaceWait = TimeSpan.Zero,
        };
        await connection.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(1, quit);
        Assert.Equal(ConnectionStatus.Connected, connection.Status);
        Assert.Equal(BuildInfo.Version, connection.State!.ServiceVersion);
        Assert.Null(connection.Problem);
    }

    [Fact]
    public async Task A_service_that_keeps_stopping_is_not_started_again_and_again_by_the_tries_that_go_on_by_themselves()
    {
        Directory.CreateDirectory(_folder);
        var started = Path.Combine(_folder, "started");
        int Starts() => File.Exists(started) ? File.ReadAllLines(started).Length : 0;
        var daemon = new DaemonCommand("bash", ["-c", $"echo started >> '{started}'"]);
        var connection = new ServiceConnection(SocketPath, daemon, onUiThread: Inline) { RetryAfter = [TimeSpan.FromMilliseconds(100)] };

        // A service that starts, answers, and stops a moment later: four times in a row.
        JsonNode? Answer(string method) => method == Methods.GetState ? Protocol.ToNode(FakeService.Busy()) : null;
        Serve((method, _) => Task.FromResult(Answer(method)));
        await connection.ConnectAsync();
        Assert.Equal(ConnectionStatus.Connected, connection.Status);
        for (var stop = 1; stop <= 4; stop++)
        {
            await _server!.DisposeAsync();
            if (stop < 4)
            {
                // Started again by itself (the stand-in for the program only notes that it was started), and answering.
                await Until(() => Starts() == stop, $"the service started again after stop {stop}");
                Serve((method, _) => Task.FromResult(Answer(method)));
                await Until(() => connection.Status == ConnectionStatus.Connected, $"connected again after stop {stop}");
            }
        }

        // The fourth time it is said, and it is not started again: not at once, and not by the tries that go on by
        // themselves every tenth of a second here (every ten seconds and more in use).
        await Until(() => connection.Status == ConnectionStatus.Unavailable && connection.Problem?.Contains("keeps stopping", StringComparison.Ordinal) == true, "said to keep stopping");
        Assert.Equal(3, Starts());

        // Those tries still find a service that is there (started by hand, or by another window of the app): found
        // within a few of them, and in all that time none was started from here.
        var tried = connection.Retries;
        await Until(() => connection.Retries >= tried + 3, "a few tries made with no service there");
        Serve((method, _) => Task.FromResult(Answer(method)));
        await Until(() => connection.Status == ConnectionStatus.Connected, "a service that is there found again");
        Assert.Equal(3, Starts());

        // "Try again" is the user's word: the service is started on it.
        await _server!.DisposeAsync();
        await Until(() => connection.Status == ConnectionStatus.Unavailable, "said again");
        Assert.Equal(3, Starts());
        var asked = connection.ConnectAsync();
        await Until(() => Starts() == 4, "started when asked for");
        Serve((method, _) => Task.FromResult(Answer(method)));
        await asked;
        Assert.Equal(ConnectionStatus.Connected, connection.Status);

        async Task Until(Func<bool> condition, string what)
        {
            var waited = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(waited.Elapsed < TimeSpan.FromSeconds(30), $"timed out waiting for: {what} (status {connection.Status}, {Starts()} starts)");
                await Task.Delay(20, Ct);
            }
        }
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
