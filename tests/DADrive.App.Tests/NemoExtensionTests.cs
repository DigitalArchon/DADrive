// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Text.Json.Nodes;
using DADrive.App.Services;
using DADrive.Ipc;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.App.Tests;

/// <summary>
/// DA Drive's extension for Nemo: written into the user's data folder from Settings with its emblems, and its core (the
/// link to the service, what it remembers) against stand-ins of the service. Nemo itself is looked at on a lab
/// machine; here, the extension runs without it.
/// </summary>
public sealed class NemoExtensionTests : IDisposable
{
    private readonly string _dataHome = Path.Combine(Path.GetTempPath(), "dad-nemo-" + Guid.NewGuid().ToString("N")[..10]);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(_dataHome))
        {
            Directory.Delete(_dataHome, recursive: true);
        }
    }

    /// <summary>
    /// Each value is read back by Python as it was: a character beyond the Basic Multilingual Plane was written as JSON
    /// writes it, two halves that Python takes for two characters, and the menu's program was a path that is not there.
    /// </summary>
    [Theory]
    [InlineData("/home/jamie/Apps \U0001F600/DADrive.AppImage")]
    [InlineData("/home/jamie/a\"b\\c $1 Ünïcode/dadrive")]
    [InlineData("/home/jamie/two\nlines\u2028and a tab\t/dadrive")]
    public async Task A_value_written_into_the_extension_reads_back_in_Python_as_it_was(string value)
    {
        Directory.CreateDirectory(_dataHome);
        var script = Path.Combine(_dataHome, "literal.py");
        await File.WriteAllTextAsync(script, "import sys\nvalue = " + NemoExtension.PythonString(value) + "\nsys.stdout.buffer.write(value.encode('utf-8'))\n", Ct);
        var start = new ProcessStartInfo("python3", ["-I", script]) { RedirectStandardOutput = true, RedirectStandardError = true };
        using var python = Process.Start(start)!;
        using var read = new MemoryStream();
        await python.StandardOutput.BaseStream.CopyToAsync(read, Ct);
        await python.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(0, python.ExitCode);
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes(value), read.ToArray());
    }

    [Fact]
    public async Task Turned_on_it_writes_the_extension_for_this_program_with_its_emblems_and_off_removes_them()
    {
        var nemo = new NemoExtension(_dataHome);
        Assert.False(nemo.IsOn);

        // A path that Python must read back as it is: a quote, a backslash, a dollar and letters outside ASCII.
        const string program = "/home/jamie/Apps/DA \"Drive\" \\ $1 Ünïcode.AppImage";
        nemo.Set(program, on: true);
        Assert.True(nemo.IsOn);
        Assert.Equal(Path.Combine(_dataHome, "nemo-python", "extensions", "dadrive-nemo.py"), nemo.ExtensionFile);
        Assert.Equal(
            NemoExtension.Emblems.Select(e => e + ".svg").Order(StringComparer.Ordinal),
            Directory.EnumerateFiles(nemo.EmblemFolder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.True(nemo.PointsAt(program));
        Assert.False(nemo.PointsAt(program + " moved"));

        // Its menu shows the app's icon, a file in DA Drive's data folder; an extension whose icon has gone is written again.
        Assert.True(AppIcon.IsThere(_dataHome));
        File.Delete(AppIcon.File(_dataHome));
        Assert.False(nemo.PointsAt(program));
        nemo.Set(program, on: true);
        Assert.True(nemo.PointsAt(program));

        if (Python() is { } python)
        {
            var (code, output) = await RunAsync(python, ["-I", "-c", "import importlib.util,sys,json; s=importlib.util.spec_from_file_location('x', sys.argv[1]); m=importlib.util.module_from_spec(s); s.loader.exec_module(m); print(json.dumps([m.APP, m.FOLDER_NAME, m.ICON]))", nemo.ExtensionFile]);
            Assert.True(code == 0, output);
            // The printed line only: loading GTK may warn of a desktop service it cannot reach (the accessibility bus, on
            // a machine where it has gone away), and that warning is in the output too.
            var read = JsonNode.Parse(output.Split('\n', StringSplitOptions.TrimEntries).Single(l => l.StartsWith('[')))!.AsArray();
            Assert.Equal((program, AppFolders.Name, AppIcon.File(_dataHome)), (read[0]!.GetValue<string>(), read[1]!.GetValue<string>(), read[2]!.GetValue<string>()));
        }

        nemo.Set(program, on: false);
        Assert.False(nemo.IsOn);
        Assert.Empty(Directory.EnumerateFiles(nemo.EmblemFolder));
        nemo.Set(program, on: false);
    }

    [Fact]
    public async Task For_Files_it_is_written_where_Files_looks_and_for_Files_and_the_emblems_stay_while_Nemo_s_is_on()
    {
        var files = new NemoExtension(_dataHome, files: true);
        var nemo = new NemoExtension(_dataHome);
        const string program = "/home/jamie/Apps/DADrive.AppImage";
        files.Set(program, on: true);
        nemo.Set(program, on: true);
        Assert.Equal(Path.Combine(_dataHome, "nautilus-python", "extensions", "dadrive-files.py"), files.ExtensionFile);
        Assert.True(files.PointsAt(program));
        Assert.False(nemo.PointsAt(program) && files.ExtensionFile == nemo.ExtensionFile);

        if (Python() is { } python)
        {
            var (code, output) = await RunAsync(python, ["-I", "-c", "import importlib.util,sys; s=importlib.util.spec_from_file_location('x', sys.argv[1]); m=importlib.util.module_from_spec(s); s.loader.exec_module(m); print(m.HOST)", files.ExtensionFile]);
            Assert.True(code == 0, output);
            Assert.Equal("nautilus", output.Trim());
        }

        // Off for Files: the emblems stay for Nemo, and go with Nemo's.
        files.Set(program, on: false);
        Assert.False(files.IsOn);
        Assert.Equal(NemoExtension.Emblems.Count, Directory.EnumerateFiles(nemo.EmblemFolder).Count());
        nemo.Set(program, on: false);
        Assert.Empty(Directory.EnumerateFiles(nemo.EmblemFolder));
    }

    [Fact]
    public void Files_is_offered_where_it_is_installed_and_runs_the_extension_where_its_Python_support_is()
    {
        Assert.True(NemoExtension.FilesIsThere(path => path == "/usr/bin/nautilus"));
        Assert.True(NemoExtension.FilesCanRun(path => path == "/usr/lib64/nautilus/extensions-4/libnautilus-python.so"));
        Assert.True(NemoExtension.FilesCanRun(path => path == "/usr/lib/x86_64-linux-gnu/nautilus/extensions-4/libnautilus-python.so"));
        Assert.False(NemoExtension.FilesCanRun(_ => false));
    }

    [Fact]
    public void It_is_offered_only_where_Nemo_can_run_it()
    {
        Assert.True(NemoExtension.IsAvailable(path => path == "/usr/lib/x86_64-linux-gnu/nemo/extensions-3.0/libnemo-python.so"));
        Assert.True(NemoExtension.IsAvailable(path => path == "/usr/lib64/nemo/extensions-3.0/libnemo-python.so"));
        Assert.False(NemoExtension.IsAvailable(_ => false));
    }

    [Fact]
    public async Task Its_core_passes_its_own_tests_against_a_stand_in_service()
    {
        var python = Python();
        Assert.SkipWhen(python is null, "python3 is not here");
        var extension = Path.Combine(_dataHome, "dadrive-nemo.py");
        Directory.CreateDirectory(_dataHome);
        await File.WriteAllTextAsync(extension, NemoExtension.Text("/opt/dadrive", "dadrive", "/opt/dadrive.png"), Ct);

        var (code, output) = await RunAsync(python!, ["-I", Path.Combine(AppContext.BaseDirectory, "Desktop", "nemo_core_test.py"), extension]);
        Assert.True(code == 0, output);
        Assert.Contains("OK", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task It_speaks_the_service_s_own_socket_as_the_service_answers()
    {
        var python = Python();
        Assert.SkipWhen(python is null, "python3 is not here");
        var run = Path.Combine(Path.GetTempPath(), "dad-nr-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(run, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var socket = Path.Combine(run, "daemon.sock");
            var states = new ItemStatesInfo("/home/u/Sync", new Dictionary<string, ItemStateInfo> { ["tax.txt"] = new(ItemState.Problem, "Not synced: why") });
            await using var server = new IpcServer(socket, (method, _, _) => Task.FromResult(method switch
            {
                Methods.SyncRoots => Protocol.ToNode(new[] { new SyncRootInfo(1, "/home/u/Sync", "Sync", false, ItemState.Synced) }),
                Methods.ItemStates => Protocol.ToNode(states),
                _ => (JsonNode?)null,
            }), NullLogger.Instance);
            server.Start();

            var extension = Path.Combine(run, "dadrive-nemo.py");
            await File.WriteAllTextAsync(extension, NemoExtension.Text("/opt/dadrive", "dadrive", "/opt/dadrive.png"), Ct);
            const string Script = """
                import importlib.util, sys, json
                s = importlib.util.spec_from_file_location("x", sys.argv[1]); m = importlib.util.module_from_spec(s); s.loader.exec_module(m)
                loop = m.SelectLoop()
                events = []
                answers = {}
                link = m.Link(loop, path_of=lambda: sys.argv[2], on_items=events.append)
                assert link.request("syncRoots", None, lambda result: answers.__setitem__("roots", result))
                assert link.request("itemStates", {"path": "/home/u/Sync"}, lambda result: answers.__setitem__("states", result))
                loop.run_until(lambda: len(answers) == 2, 10)
                print(json.dumps([answers.get("roots"), answers.get("states")]), flush=True)
                sys.stdin.readline()
                loop.run_until(lambda: events, 5)
                print(json.dumps(events), flush=True)
                """;
            using var process = Process.Start(new ProcessStartInfo(python!, ["-I", "-c", Script, extension, socket]) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
            var first = JsonNode.Parse(await process.StandardOutput.ReadLineAsync(Ct) ?? "null")!.AsArray();
            Assert.Equal("/home/u/Sync", first[0]![0]!["localPath"]!.GetValue<string>());
            Assert.Equal("Synced", first[0]![0]!["state"]!.GetValue<string>());
            Assert.Equal("Problem", first[1]!["items"]!["tax.txt"]!["state"]!.GetValue<string>());
            Assert.Equal("Not synced: why", first[1]!["items"]!["tax.txt"]!["why"]!.GetValue<string>());

            // Only the items event reaches it: the connection asked for it, and so is sent no app state.
            server.Broadcast(Protocol.StateEvent, new JsonObject { ["status"] = "UpToDate" });
            server.Broadcast(Protocol.ItemsEvent, Protocol.ToNode(new ItemsChangedInfo(["/home/u/Sync"], [])));
            await process.StandardInput.WriteLineAsync("go");
            await process.StandardInput.FlushAsync(Ct);
            var events = JsonNode.Parse(await process.StandardOutput.ReadLineAsync(Ct) ?? "null")!.AsArray();
            Assert.Equal("""[{"folders":["/home/u/Sync"],"below":[]}]""", events.ToJsonString());
            await process.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }
        finally
        {
            Directory.Delete(run, recursive: true);
        }
    }

    private static string? Python() =>
        Environment.GetEnvironmentVariable("PATH")?.Split(':').Select(dir => Path.Combine(dir, "python3")).FirstOrDefault(File.Exists);

    private static async Task<(int Code, string Output)> RunAsync(string program, string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var output = process.StandardOutput.ReadToEndAsync(Ct);
        var error = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(120), Ct);

        return (process.ExitCode, await output + await error);
    }
}
