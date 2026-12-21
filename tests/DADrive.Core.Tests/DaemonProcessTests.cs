// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.Ipc;
using DADrive.Sync.Linux.Tests;

namespace DADrive.Core.Tests;

/// <summary>The sync service program itself: started, reached, asked to quit, as the app will.</summary>
public sealed class DaemonProcessTests : IDisposable
{
    private readonly TestFolder _folder = new();
    private readonly string _runtime = Path.Combine(Path.GetTempPath(), "stw-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly List<Process> _started = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The stand-in Drive's service keeps to folders of its own; the real one's are "dadrive".</summary>
    private string SocketPath => Path.Combine(_runtime, _backend == "test" ? "dadrive-test" : "dadrive", "daemon.sock");

    private string _backend = "test";

    public void Dispose()
    {
        foreach (var process in _started.Where(p => !p.HasExited))
        {
            process.Kill();
        }

        _folder.Dispose();
        foreach (var runtime in (string[])[_runtime, _runtime + "-other"])
        {
            if (Directory.Exists(runtime))
            {
                Directory.Delete(runtime, recursive: true);
            }
        }
    }

    [Fact]
    public async Task The_service_starts_answers_runs_once_and_quits_promptly()
    {
        var daemon = Start();
        await using var client = await ConnectAsync();

        var state = await client.CallAsync<ServiceState>(Methods.GetState, cancellationToken: Ct);
        Assert.Equal("test", state!.Account.BackendKind);

        // The stand-in Drive keeps to folders of its own: a real setup's are never touched.
        Assert.True(Directory.Exists(_folder.Combine("config", "dadrive-test")));
        Assert.True(Directory.Exists(_folder.Combine("data", "dadrive-test")));
        Assert.All((string[])["config", "data", "state"], root => Assert.False(Directory.Exists(_folder.Combine(root, "dadrive"))));

        // Its memory is its own: not dumped on a crash, and closed to other processes of the user's, so this one cannot
        // read even its environment.
        if (Environment.UserName != "root")
        {
            Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllBytes($"/proc/{daemon.Id}/environ"));
        }

        // A second one sees the first and leaves at once.
        var second = Start();
        Assert.True(second.WaitForExit(10_000));
        Assert.Equal(0, second.ExitCode);
        Assert.False(daemon.HasExited);

        // So does one given another runtime folder (another XDG_RUNTIME_DIR, as under su): it would act on the same
        // sync folders (sync-failure review of 6 December, item 120).
        var elsewhere = Start(runtime: _runtime + "-other");
        Assert.True(elsewhere.WaitForExit(10_000));
        Assert.Equal(0, elsewhere.ExitCode);
        Assert.Contains("already running", await elsewhere.StandardError.ReadToEndAsync(Ct), StringComparison.Ordinal);
        Assert.False(daemon.HasExited);

        // It says which process it is, with its start time and program, so that the app can end it even before it
        // answers, and never a process given its ID later.
        var idFile = Path.Combine(Path.GetDirectoryName(SocketPath)!, ServiceProcessFile.Name);
        var written = ServiceProcessFile.Read(idFile);
        Assert.Equal(daemon.Id, written?.Pid);
        Assert.Equal("dadrive-daemon", Path.GetFileName(written!.Program));

        try
        {
            await client.CallAsync(Methods.Quit, cancellationToken: Ct);
        }
        catch (ServiceUnavailableException)
        {
            // Gone before its answer got out: it quit, which is what was asked.
        }

        Assert.True(daemon.WaitForExit(20_000), "the service did not quit within 20 seconds");
        Assert.False(File.Exists(SocketPath));
        Assert.False(File.Exists(idFile));
    }

    [Fact]
    public async Task The_service_quits_on_a_terminate_signal_even_while_syncing()
    {
        var daemon = Start();
        await using var client = await ConnectAsync();
        await StartedAsync(client);

        await client.CallAsync(Methods.SignIn, cancellationToken: Ct);
        var start = Stopwatch.GetTimestamp();
        while (!(await client.CallAsync<ServiceState>(Methods.GetState, cancellationToken: Ct))!.Account.SignedIn)
        {
            Assert.True(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(30));
            await Task.Delay(200, Ct);
        }

        var documents = (await client.CallAsync<List<DriveItemInfo>>(Methods.ListDrive, new RemoteIdRequest((await client.CallAsync<string>(Methods.DriveRoot, cancellationToken: Ct))!), cancellationToken: Ct))!
            .Single(i => i.Name == "Documents");
        var local = _folder.Combine("docs");
        Directory.CreateDirectory(local);
        await client.CallAsync(Methods.AddFolder, new FolderRequest(local, documents.Id, "Documents"), Methods.AddFolderLimit, Ct);

        using var kill = Process.Start("kill", ["-TERM", daemon.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        Assert.True(daemon.WaitForExit(20_000), "the service did not quit within 20 seconds of SIGTERM");
    }

    /// <summary>
    /// Run by hand in a terminal, the service is sent SIGHUP when the terminal closes: it ended on the spot, with
    /// nothing saved and its ID file left behind. It stops cleanly now, as for SIGTERM.
    /// </summary>
    [Fact]
    public async Task The_service_stops_cleanly_when_its_terminal_hangs_up()
    {
        var daemon = Start();
        await using var client = await ConnectAsync();
        await StartedAsync(client);
        var idFile = Path.Combine(Path.GetDirectoryName(SocketPath)!, ServiceProcessFile.Name);
        Assert.True(File.Exists(idFile));

        using var hangUp = Process.Start("kill", ["-HUP", daemon.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        Assert.True(daemon.WaitForExit(20_000), "the service did not stop within 20 seconds of SIGHUP");
        Assert.Equal(0, daemon.ExitCode);
        Assert.False(File.Exists(idFile));
    }

    /// <summary>
    /// The app quit while the service it had started had not said where it is yet, and left it word to stop: the service
    /// reads it right after it has written its ID, and stops before it does anything else.
    /// </summary>
    [Fact]
    public async Task A_service_left_word_to_stop_as_it_starts_stops_at_once()
    {
        var run = Path.GetDirectoryName(SocketPath)!;
        Directory.CreateDirectory(run);
        ServiceProcessFile.AskStartingToQuit(run);

        var daemon = Start();
        Assert.True(daemon.WaitForExit(20_000), "the service did not stop");
        Assert.Equal(0, daemon.ExitCode);
        Assert.False(File.Exists(SocketPath));
        Assert.False(File.Exists(Path.Combine(run, ServiceProcessFile.Name)));
        Assert.False(File.Exists(Path.Combine(run, ServiceProcessFile.QuitWhileStartingName)));

        // The word was taken as it was read: the next start goes ahead, and answers.
        var next = Start();
        await using var client = await ConnectAsync();
        Assert.False(next.HasExited);
    }

    [Fact]
    public async Task With_Proton_and_no_keyring_it_starts_signed_out_and_says_there_is_no_signing_in_without_one()
    {
        // Nothing here asks Proton for anything: signing in is not asked for. (That it is refused is shown against
        // the stand-in server, in ProtonDriveTests: were the refusal ever lost, asking here would reach Proton.)
        Start(backend: "proton");
        await using var client = await ConnectAsync();

        var state = await StartedAsync(client);
        Assert.Equal("proton", state.Account.BackendKind);
        Assert.False(state.Account.SignedIn);
        Assert.False(state.Account.SignInInProgress);
        Assert.Contains("keyring", state.Problem, StringComparison.Ordinal);
        Assert.True(state.Account.KeyringUnavailable);
        Assert.Contains("DA Drive does not sign in without it", state.Problem, StringComparison.Ordinal);

        try
        {
            await client.CallAsync(Methods.Quit, cancellationToken: Ct);
        }
        catch (ServiceUnavailableException)
        {
            // Gone before its answer got out: it quit, which is what was asked.
        }
    }

    [Fact]
    public async Task The_service_quits_at_once_even_while_it_is_still_starting()
    {
        // A session bus that takes the connection and never answers: opening the keyring waits, for minutes.
        Directory.CreateDirectory(_runtime);
        var busPath = Path.Combine(_runtime, "silent-bus");
        using var bus = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        bus.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(busPath));
        bus.Listen();
        var held = new List<System.Net.Sockets.Socket>();
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    held.Add(await bus.AcceptAsync(Ct));
                }
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ObjectDisposedException or OperationCanceledException)
            {
                // The test is over.
            }
        }, Ct);

        var daemon = Start(backend: "proton", sessionBus: busPath);
        await using var client = await ConnectAsync();
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        Assert.False(daemon.HasExited);

        // Still waiting for the keyring: with none at all, it would already say so.
        var state = await client.CallAsync<ServiceState>(Methods.GetState, cancellationToken: Ct);
        Assert.DoesNotContain("keyring", state!.Problem ?? string.Empty, StringComparison.Ordinal);

        var asked = Stopwatch.GetTimestamp();
        try
        {
            await client.CallAsync(Methods.Quit, cancellationToken: Ct);
        }
        catch (ServiceUnavailableException)
        {
            // Gone before it could answer.
        }

        Assert.True(daemon.WaitForExit(15_000), "the service did not quit within 15 seconds while starting");
        Assert.True(Stopwatch.GetElapsedTime(asked) < TimeSpan.FromSeconds(10), $"quitting took {Stopwatch.GetElapsedTime(asked)}");
        held.ForEach(s => s.Dispose());
    }

    /// <summary>
    /// The .NET runtime loads an assembly named in DOTNET_STARTUP_HOOKS into a program before the program's own code
    /// runs, from whatever set the variable; the service is built to pass it over (21 December 2026). A hook that is
    /// not there stops a program that takes hooks before it starts; this one starts and answers.
    /// </summary>
    [Fact]
    public async Task The_service_takes_no_startup_hook_from_its_environment()
    {
        var settings = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(DaemonPath() + ".runtimeconfig.json", Ct))!;
        Assert.False(settings["runtimeOptions"]!["configProperties"]!["System.StartupHookProvider.IsSupported"]!.GetValue<bool>());

        var daemon = Start(environment: new() { ["DOTNET_STARTUP_HOOKS"] = _folder.Combine("no-such-hook.dll") });
        await using var client = await ConnectAsync();
        Assert.Equal("test", (await client.CallAsync<ServiceState>(Methods.GetState, cancellationToken: Ct))!.Account.BackendKind);
        Assert.False(daemon.HasExited);
    }

    /// <summary>
    /// Sentry, the error reporting library Proton's engine is built with, is not beside the service, and nothing in its
    /// settings or its list of what it loads names it (21 December 2026).
    /// </summary>
    [Fact]
    public async Task The_service_is_built_without_Sentry()
    {
        var folder = Path.GetDirectoryName(DaemonPath())!;
        Assert.True(File.Exists(Path.Combine(folder, "Proton.Drive.Sdk.Sync.Agent.dll")), "not the service's folder: " + folder);
        Assert.DoesNotContain(Directory.EnumerateFileSystemEntries(folder), f => Path.GetFileName(f).Contains("sentry", StringComparison.OrdinalIgnoreCase));
        foreach (var list in (string[])[DaemonPath() + ".runtimeconfig.json", DaemonPath() + ".deps.json"])
        {
            Assert.DoesNotContain("sentry", await File.ReadAllTextAsync(list, Ct), StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// The service program: where DADRIVE_DAEMON says (the remote test script puts it there), or in its own build
    /// folder in this checkout.
    /// </summary>
    private static string DaemonPath()
    {
        if (Environment.GetEnvironmentVariable("DADRIVE_DAEMON") is { Length: > 0 } given)
        {
            return given;
        }

        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "src", "DADrive.Daemon", "bin", "Debug", "net10.0", "linux-x64", "dadrive-daemon");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException("The sync service program was not found; build src/DADrive.Daemon or set DADRIVE_DAEMON");
    }

    /// <param name="sessionBus">The session bus to give it; by default one that is not there.</param>
    /// <param name="runtime">Its runtime folder; the test's own by default.</param>
    /// <param name="environment">More of its environment, set last.</param>
    private Process Start(string backend = "test", string? sessionBus = null, string? runtime = null, Dictionary<string, string>? environment = null)
    {
        _backend = backend;
        var info = new ProcessStartInfo(DaemonPath())
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        info.Environment["XDG_RUNTIME_DIR"] = runtime ?? _runtime;
        info.Environment["XDG_CONFIG_HOME"] = _folder.Combine("config");
        info.Environment["XDG_DATA_HOME"] = _folder.Combine("data");
        info.Environment["XDG_STATE_HOME"] = _folder.Combine("state");
        info.Environment["DADRIVE_BACKEND"] = backend;

        // Never the desktop's own session bus, so never the user's keyring: a bus that is not there.
        info.Environment["DBUS_SESSION_BUS_ADDRESS"] = "unix:path=" + (sessionBus ?? _folder.Combine("no-session-bus"));
        info.Environment.Remove("DISPLAY");
        info.Environment.Remove("WAYLAND_DISPLAY");

        // The same .NET runtime as the tests, wherever it is installed.
        info.Environment["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", ".."));
        foreach (var (name, value) in environment ?? [])
        {
            info.Environment[name] = value;
        }

        Directory.CreateDirectory(runtime ?? _runtime);

        var process = Process.Start(info)!;
        _started.Add(process);

        return process;
    }

    /// <summary>
    /// The state once the service has finished starting. It answers before that (the app must be able to show
    /// "Starting" and to quit it), so a test that needs it started waits for it to say so, however busy the machine.
    /// </summary>
    private static async Task<ServiceState> StartedAsync(IpcClient client)
    {
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            var state = (await client.CallAsync<ServiceState>(Methods.GetState, cancellationToken: Ct))!;
            if (!state.Account.Starting)
            {
                return state;
            }

            Assert.True(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(60), "the service was still starting after a minute");
            await Task.Delay(100, Ct);
        }
    }

    private async Task<IpcClient> ConnectAsync()
    {
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                return await IpcClient.ConnectAsync(SocketPath, TimeSpan.FromSeconds(2), Ct);
            }
            catch (ServiceUnavailableException) when (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(20))
            {
                await Task.Delay(100, Ct);
            }
        }
    }
}
