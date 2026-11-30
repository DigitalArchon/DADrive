// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using Stowage.Ipc;
using Stowage.Sync.Linux.Tests;

namespace Stowage.Core.Tests;

/// <summary>The sync service program itself: started, reached, asked to quit, as the app will.</summary>
public sealed class DaemonProcessTests : IDisposable
{
    private readonly TestFolder _folder = new();
    private readonly string _runtime = Path.Combine(Path.GetTempPath(), "stw-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly List<Process> _started = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string SocketPath => Path.Combine(_runtime, "stowage", "daemon.sock");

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

        // A second one sees the first and leaves at once.
        var second = Start();
        Assert.True(second.WaitForExit(10_000));
        Assert.Equal(0, second.ExitCode);
        Assert.False(daemon.HasExited);

        await client.CallAsync(Methods.Quit, cancellationToken: Ct);
        Assert.True(daemon.WaitForExit(20_000), "the service did not quit within 20 seconds");
        Assert.False(File.Exists(SocketPath));
    }

    [Fact]
    public async Task The_service_quits_on_a_terminate_signal_even_while_syncing()
    {
        var daemon = Start();
        await using var client = await ConnectAsync();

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
    public async Task With_Proton_and_no_keyring_it_starts_signed_out_and_says_the_sign_in_cannot_be_kept()
    {
        // Nothing here asks Proton for anything: signing in is not started.
        Start(backend: "proton");
        await using var client = await ConnectAsync();

        var state = await client.CallAsync<ServiceState>(Methods.GetState, cancellationToken: Ct);
        Assert.Equal("proton", state!.Account.BackendKind);
        Assert.False(state.Account.SignedIn);
        Assert.False(state.Account.SignInInProgress);
        Assert.Contains("keyring", state.Problem, StringComparison.Ordinal);

        await client.CallAsync(Methods.Quit, cancellationToken: Ct);
    }

    /// <summary>
    /// The service program: where STOWAGE_DAEMON says (the remote test script puts it there), or in its own build
    /// folder in this checkout.
    /// </summary>
    private static string DaemonPath()
    {
        if (Environment.GetEnvironmentVariable("STOWAGE_DAEMON") is { Length: > 0 } given)
        {
            return given;
        }

        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "src", "Stowage.Daemon", "bin", "Debug", "net10.0", "linux-x64", "stowage-daemon");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException("The sync service program was not found; build src/Stowage.Daemon or set STOWAGE_DAEMON");
    }

    private Process Start(string backend = "test")
    {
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
        info.Environment["STOWAGE_BACKEND"] = backend;

        // Never the desktop's own session bus, so never the user's keyring: a bus that is not there.
        info.Environment["DBUS_SESSION_BUS_ADDRESS"] = "unix:path=" + _folder.Combine("no-session-bus");
        info.Environment.Remove("DISPLAY");
        info.Environment.Remove("WAYLAND_DISPLAY");

        // The same .NET runtime as the tests, wherever it is installed.
        info.Environment["DOTNET_ROOT"] = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", ".."));
        Directory.CreateDirectory(_runtime);

        var process = Process.Start(info)!;
        _started.Add(process);

        return process;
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
