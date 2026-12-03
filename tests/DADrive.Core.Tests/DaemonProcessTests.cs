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
        if (Directory.Exists(_runtime))
        {
            Directory.Delete(_runtime, recursive: true);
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

        // It says which process it is, so that the app can end it even before it answers.
        var idFile = Path.Combine(Path.GetDirectoryName(SocketPath)!, "daemon.pid");
        Assert.Equal(daemon.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), File.ReadAllText(idFile));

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
        await client.CallAsync(Methods.AddFolder, new FolderRequest(local, documents.Id, "Documents"), cancellationToken: Ct);

        using var kill = Process.Start("kill", ["-TERM", daemon.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        Assert.True(daemon.WaitForExit(20_000), "the service did not quit within 20 seconds of SIGTERM");
    }

    [Fact]
    public async Task With_Proton_and_no_keyring_it_starts_signed_out_and_refuses_to_sign_in()
    {
        // Nothing here asks Proton for anything: signing in is refused before it starts.
        Start(backend: "proton");
        await using var client = await ConnectAsync();

        var state = await StartedAsync(client);
        Assert.Equal("proton", state.Account.BackendKind);
        Assert.False(state.Account.SignedIn);
        Assert.False(state.Account.SignInInProgress);
        Assert.Contains("keyring", state.Problem, StringComparison.Ordinal);
        Assert.True(state.Account.KeyringUnavailable);

        // Asked over its socket, as the app would: refused with the reason, and no sign-in is under way after it.
        var refused = await Assert.ThrowsAsync<ServiceException>(() => client.CallAsync(Methods.SignIn, cancellationToken: Ct));
        Assert.Contains("DA Drive does not sign in without it", refused.Message, StringComparison.Ordinal);
        var after = (await client.CallAsync<ServiceState>(Methods.GetState, cancellationToken: Ct))!;
        Assert.False(after.Account.SignInInProgress);
        Assert.Null(after.Account.SignInUrl);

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
    private Process Start(string backend = "test", string? sessionBus = null)
    {
        _backend = backend;
        var info = new ProcessStartInfo(DaemonPath())
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        info.Environment["XDG_RUNTIME_DIR"] = _runtime;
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
        Directory.CreateDirectory(_runtime);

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
