// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Security.Cryptography;

namespace DADrive.App.Tests;

/// <summary>
/// The AppImage's entry point (build/appimage/AppRun), run as the AppImage runtime runs it, on a stand-in of the image:
/// a folder with the same layout, stand-in programs that write down how they were started, and the list of files and
/// the copy's name the build makes. It copies the programs out once and runs them from there, and falls back to the
/// image when it cannot.
/// </summary>
public sealed class AppRunTests : IDisposable
{
    private const string Id = "1.0.0-0123456789abcdef";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "dad-apprun-" + Guid.NewGuid().ToString("N")[..10]);

    public AppRunTests()
    {
        Directory.CreateDirectory(Home);
        Directory.CreateDirectory(Out);
        MakeImage(Mount, Id);
        File.WriteAllText(AppImage, "stand-in");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Mount => Path.Combine(_root, "mount");

    private string Home => Path.Combine(_root, "home");

    private string Out => Path.Combine(_root, "out");

    private string AppImage => Path.Combine(_root, "DA Drive.AppImage");

    private string Installs => Path.Combine(Home, ".local", "share", "dadrive", "install");

    private string Copy => Path.Combine(Installs, Id);

    public void Dispose()
    {
        // Folders made read-only by a test are made writable again first, or they could not be removed.
        foreach (var directory in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories).Prepend(_root))
        {
            try
            {
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (IOException)
            {
            }
        }

        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task The_window_is_copied_out_once_and_run_from_the_copy_with_the_AppImage_named_and_the_mount_not()
    {
        Assert.Equal(0, await RunAsync([]));

        var started = await StartedAsync("dadrive");
        Assert.Equal(Path.Combine(Copy, "app", "dadrive"), started["path"]);
        Assert.Equal(AppImage, started["dadrive_appimage"]);
        Assert.Equal(Copy, started["unpacked"]);
        Assert.Equal(string.Empty, started["appimage"]);
        Assert.Equal(string.Empty, started["appdir"]);

        // Nothing that holds the mount reaches the window: the runtime's pipe and the mount's folder stay with the entry point.
        Assert.DoesNotContain(Path.Combine(_root, "runtime-pipe"), started["fds"], StringComparison.Ordinal);
        Assert.DoesNotContain(Mount, started["fds"], StringComparison.Ordinal);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Installs));

        // Started again: the copy is the one made before, not made anew (a copy made anew has new times).
        var data = Path.Combine(Copy, "app", "data.bin");
        File.SetLastWriteTimeUtc(data, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(0, await RunAsync(["--tray"]));
        Assert.Equal("--tray", (await StartedAsync("dadrive", 2))["args"]);
        Assert.Equal(new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc), File.GetLastWriteTimeUtc(data));
    }

    [Fact]
    public async Task The_service_is_started_from_the_copy_with_its_arguments()
    {
        Assert.Equal(0, await RunAsync(["--daemon", "--some", "thing"]));

        var started = await StartedAsync("dadrive-daemon");
        Assert.Equal(Path.Combine(Copy, "daemon", "dadrive-daemon"), started["path"]);
        Assert.Equal("--some thing", started["args"]);
    }

    /// <summary>
    /// The programs run with two memory arenas in the C library, not eight per core: what a busy hour freed stayed with
    /// the service for good (2026-12-07). A number the user set is kept.
    /// </summary>
    [Fact]
    public async Task The_programs_run_with_two_memory_arenas_unless_the_user_set_a_number()
    {
        Assert.Equal(0, await RunAsync(["--daemon"], new() { ["MALLOC_ARENA_MAX"] = string.Empty }));
        Assert.Equal("2", (await StartedAsync("dadrive-daemon"))["arenas"]);

        Assert.Equal(0, await RunAsync([], new() { ["MALLOC_ARENA_MAX"] = "4" }));
        Assert.Equal("4", (await StartedAsync("dadrive"))["arenas"]);
    }

    /// <summary>
    /// The programs run without the .NET runtime's diagnostics (16 December 2026): three threads in each that nothing
    /// uses, a socket through which any program of the user's could start a trace of the service's runtime events, and
    /// a profiler loaded into the process. Said, for the app to take it back out of what it opens. Since 21 December
    /// 2026 a value set before is not kept: whatever set it, the programs run without them.
    /// </summary>
    [Fact]
    public async Task The_programs_run_without_the_runtimes_diagnostics_whatever_was_set_before()
    {
        Assert.Equal(0, await RunAsync(["--daemon"], new() { ["DOTNET_EnableDiagnostics"] = string.Empty, ["DADRIVE_DIAGNOSTICS_OFF"] = string.Empty }));
        var daemon = await StartedAsync("dadrive-daemon");
        Assert.Equal(("0", "0", "1"), (daemon["diagnostics"], daemon["profiler"], daemon["diagnostics_off"]));

        Assert.Equal(0, await RunAsync([], new() { ["DOTNET_EnableDiagnostics"] = "1", ["DOTNET_EnableDiagnostics_Profiler"] = "1", ["DADRIVE_DIAGNOSTICS_OFF"] = string.Empty }));
        var window = await StartedAsync("dadrive");
        Assert.Equal(("0", "0", "1"), (window["diagnostics"], window["profiler"], window["diagnostics_off"]));
    }

    /// <summary>
    /// What could load code into the programs, trace them or turn on a report of what they do is taken out of their
    /// environment before they start, so that neither they nor what they start get it (21 December 2026): run from the
    /// copy, from the mount, and as a command. Others of the user's settings are kept.
    /// </summary>
    [Fact]
    public async Task Settings_that_load_code_trace_or_report_never_reach_the_programs()
    {
        var given = DesktopEnvironmentTests.OutsideSwitches.ToDictionary(name => name, name => "/somewhere/" + name);
        given["DOTNET_gcServer"] = "1";
        given["OTELLO"] = "an opera";
        given["MY_SENTRY_DSN"] = "a name of the user's own";

        Assert.Equal(0, await RunAsync(["--daemon"], given));
        Assert.Equal(0, await RunAsync([], new(given) { ["DADRIVE_NO_UNPACK"] = "1" }));
        Assert.Equal(0, await RunAsync(["status"], given));
        foreach (var started in (Dictionary<string, string>[])[await StartedAsync("dadrive-daemon"), await StartedAsync("dadrive"), await StartedAsync("dadrive", 2)])
        {
            var names = started["names"].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            Assert.Empty(names.Intersect(DesktopEnvironmentTests.OutsideSwitches));
            Assert.Contains("DOTNET_gcServer", names);
            Assert.Contains("OTELLO", names);
            Assert.Contains("MY_SENTRY_DSN", names);
        }

        Assert.Equal(Path.Combine(Mount, "usr", "lib", "dadrive", "app", "dadrive"), (await StartedAsync("dadrive"))["path"]);
    }

    /// <summary>
    /// The window is started on its own and the entry point ends at once, which ends the AppImage's mount: the window
    /// keeps running.
    /// </summary>
    [Fact]
    public async Task The_entry_point_ends_while_the_window_it_started_runs_on()
    {
        var release = Path.Combine(_root, "release");
        Assert.Equal(0, await RunAsync([], new() { ["FAKE_HOLD"] = release }));

        await StartedAsync("dadrive");
        Assert.Single(Running(Copy));
        await File.WriteAllTextAsync(release, string.Empty, Ct);
    }

    [Fact]
    public async Task A_command_runs_in_place_of_the_entry_point_and_its_exit_status_is_kept()
    {
        // Before there is a copy, a command does not make one: it runs from the mount.
        Assert.Equal(3, await RunAsync(["status"], new() { ["FAKE_EXIT"] = "3" }));
        Assert.Equal(Path.Combine(Mount, "usr", "lib", "dadrive", "app", "dadrive"), (await StartedAsync("dadrive"))["path"]);
        Assert.False(Directory.Exists(Copy));

        Assert.Equal(0, await RunAsync([]));
        await StartedAsync("dadrive", 2);

        Assert.Equal(4, await RunAsync(["state", "/some/file"], new() { ["FAKE_EXIT"] = "4" }));
        var started = await StartedAsync("dadrive", 3);
        Assert.Equal(Path.Combine(Copy, "app", "dadrive"), started["path"]);
        Assert.Equal("state /some/file", started["args"]);
    }

    /// <summary>A copy whose files do not match the image's list is never run: the programs run from the mount.</summary>
    [Fact]
    public async Task A_copy_that_does_not_check_out_is_not_used_and_not_left()
    {
        await File.AppendAllTextAsync(Path.Combine(Mount, "usr", "lib", "dadrive", "app", "data.bin"), "changed after the list was made", Ct);

        Assert.Equal(0, await RunAsync([]));

        Assert.Equal(Path.Combine(Mount, "usr", "lib", "dadrive", "app", "dadrive"), (await StartedAsync("dadrive"))["path"]);
        Assert.False(Directory.Exists(Copy));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Installs, ".part-*"));
        Assert.Contains("could not be copied", await File.ReadAllTextAsync(Path.Combine(Home, ".local", "state", "dadrive", "appimage.log"), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_copy_left_half_made_is_removed_and_made_again()
    {
        var half = Path.Combine(Installs, ".part-12345");
        Directory.CreateDirectory(Path.Combine(half, "app"));

        Assert.Equal(0, await RunAsync([]));

        Assert.Equal(Path.Combine(Copy, "app", "dadrive"), (await StartedAsync("dadrive"))["path"]);
        Assert.False(Directory.Exists(half));
    }

    [Fact]
    public async Task Where_the_copy_cannot_be_made_the_programs_run_from_the_mount()
    {
        if (Environment.UserName == "root")
        {
            Assert.Skip("root writes into a read-only folder");
        }

        var share = Path.Combine(Home, ".local", "share");
        Directory.CreateDirectory(share);
        File.SetUnixFileMode(share, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        Assert.Equal(0, await RunAsync([]));

        var started = await StartedAsync("dadrive");
        Assert.Equal(Path.Combine(Mount, "usr", "lib", "dadrive", "app", "dadrive"), started["path"]);
        Assert.Equal(AppImage, started["appimage"]);
    }

    [Fact]
    public async Task Asked_not_to_the_programs_run_from_the_mount()
    {
        Assert.Equal(0, await RunAsync([], new() { ["DADRIVE_NO_UNPACK"] = "1" }));

        Assert.Equal(Path.Combine(Mount, "usr", "lib", "dadrive", "app", "dadrive"), (await StartedAsync("dadrive"))["path"]);
        Assert.False(Directory.Exists(Copy));
    }

    /// <summary>
    /// Another version's copy stays while anything runs from it (a sync service started before the update), and goes at
    /// the first start after nothing does.
    /// </summary>
    [Fact]
    public async Task Another_version_s_copy_is_removed_only_once_nothing_runs_from_it()
    {
        var older = Path.Combine(Installs, "0.9.0-fedcba9876543210");
        MakeImage(Path.Combine(_root, "older"), "0.9.0-fedcba9876543210");
        Directory.CreateDirectory(Installs);
        Directory.Move(Path.Combine(_root, "older", "usr", "lib", "dadrive"), older);

        // A service of the older version, running from its copy.
        var release = Path.Combine(_root, "release");
        using var service = Process.Start(new ProcessStartInfo(Path.Combine(older, "daemon", "dadrive-daemon"))
        {
            Environment = { ["FAKE_OUT"] = Out, ["FAKE_HOLD"] = release },
        })!;
        await StartedAsync("dadrive-daemon");

        Assert.Equal(0, await RunAsync([]));
        await StartedAsync("dadrive");
        Assert.True(Directory.Exists(older));

        await File.WriteAllTextAsync(release, string.Empty, Ct);
        await service.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.Equal(0, await RunAsync(["status"]));
        await StartedAsync("dadrive", 2);
        Assert.False(Directory.Exists(older));
        Assert.True(Directory.Exists(Copy));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_copy_changed_since_it_was_made_is_made_again_from_the_AppImage(bool added)
    {
        // Found by the review of rc.12: the copy was checked against the AppImage's list of files only when it was made,
        // and run as it was from then on, whatever happened to it.
        Assert.Equal(0, await RunAsync([]));
        await StartedAsync("dadrive");
        if (added)
        {
            await File.WriteAllTextAsync(Path.Combine(Copy, "app", "libextra.so"), "not the AppImage's", Ct);
        }
        else
        {
            await File.AppendAllTextAsync(Path.Combine(Copy, "app", "data.bin"), "changed", Ct);
        }

        Assert.Equal(0, await RunAsync([]));
        Assert.Equal(Path.Combine(Copy, "app", "dadrive"), (await StartedAsync("dadrive", 2))["path"]);
        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(Mount, "usr", "lib", "dadrive", "app", "data.bin"), Ct), await File.ReadAllBytesAsync(Path.Combine(Copy, "app", "data.bin"), Ct));
        Assert.False(File.Exists(Path.Combine(Copy, "app", "libextra.so")));
        Assert.Contains("did not match the AppImage", await File.ReadAllTextAsync(Path.Combine(Home, ".local", "state", "dadrive", "appimage.log"), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_DA_Drives_own_copies_are_ever_removed_from_beside_it()
    {
        // Found by the review of rc.12: every folder beside the copy that nothing ran from was removed.
        Directory.CreateDirectory(Installs);
        var unrelated = Directory.CreateDirectory(Path.Combine(Installs, "photos")).FullName;
        await File.WriteAllTextAsync(Path.Combine(unrelated, "keep.jpg"), "someone's", Ct);
        var lookalike = Directory.CreateDirectory(Path.Combine(Installs, "0.9.0-0000000000000000")).FullName;
        await File.WriteAllTextAsync(Path.Combine(lookalike, "keep.txt"), "no id, no list: not a copy of DA Drive's", Ct);

        Assert.Equal(0, await RunAsync([]));
        await StartedAsync("dadrive");

        Assert.True(File.Exists(Path.Combine(unrelated, "keep.jpg")));
        Assert.True(File.Exists(Path.Combine(lookalike, "keep.txt")));
    }

    /// <summary>The image as the build makes it: the programs, and the list of their files and the copy's name.</summary>
    private static void MakeImage(string mount, string id)
    {
        var lib = Path.Combine(mount, "usr", "lib", "dadrive");
        Directory.CreateDirectory(Path.Combine(lib, "app"));
        Directory.CreateDirectory(Path.Combine(lib, "daemon"));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "AppRun"), Path.Combine(mount, "AppRun"), overwrite: true);
        File.SetUnixFileMode(Path.Combine(mount, "AppRun"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        WriteProgram(Path.Combine(lib, "app", "dadrive"));
        WriteProgram(Path.Combine(lib, "daemon", "dadrive-daemon"));
        File.WriteAllBytes(Path.Combine(lib, "app", "data.bin"), RandomNumberGenerator.GetBytes(64 * 1024));

        var files = Directory.EnumerateFiles(lib, "*", SearchOption.AllDirectories)
            .Select(file => "./" + Path.GetRelativePath(lib, file))
            .Order(StringComparer.Ordinal)
            .Select(name => $"{Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(lib, name))))}  {name}\n");
        File.WriteAllText(Path.Combine(lib, ".files.sha256"), string.Concat(files));
        File.WriteAllText(Path.Combine(lib, ".install-id"), id + "\n");
    }

    /// <summary>A stand-in program: writes down how it was started, waits for FAKE_HOLD if named, and exits with FAKE_EXIT.</summary>
    private static void WriteProgram(string path)
    {
        File.WriteAllText(path, """
            #!/bin/sh
            out="$FAKE_OUT/$(basename "$0").$(date +%s%N).$$"
            {
                echo "path=$0"
                echo "args=$*"
                echo "appimage=${APPIMAGE:-}"
                echo "appdir=${APPDIR:-}"
                echo "dadrive_appimage=${DADRIVE_APPIMAGE:-}"
                echo "unpacked=${DADRIVE_UNPACKED:-}"
                echo "arenas=${MALLOC_ARENA_MAX:-}"
                echo "diagnostics=${DOTNET_EnableDiagnostics:-}"
                echo "profiler=${DOTNET_EnableDiagnostics_Profiler:-}"
                echo "diagnostics_off=${DADRIVE_DIAGNOSTICS_OFF:-}"
                echo "names=$(env | sed -n 's/^\([A-Za-z_][A-Za-z0-9_]*\)=.*/\1/p' | sort | tr '\n' ' ')"
                echo "fds=$(for f in /proc/$$/fd/*; do readlink "$f"; done | tr '\n' ' ')"
            } >"$out.tmp" && mv "$out.tmp" "$out"
            if [ -n "${FAKE_HOLD:-}" ]; then
                i=0
                while [ ! -e "$FAKE_HOLD" ] && [ $i -lt 1200 ]; do sleep 0.05; i=$((i + 1)); done
            fi
            exit "${FAKE_EXIT:-0}"

            """);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>
    /// Runs the entry point as the AppImage runtime does: with APPIMAGE and APPDIR, and two descriptors open that hold
    /// the mount (a pipe the runtime's helper waits on, here a file, and the mount's folder, as descriptor 1023); in a
    /// home of the test's own.
    /// </summary>
    private async Task<int> RunAsync(string[] arguments, Dictionary<string, string>? more = null)
    {
        var pipe = Path.Combine(_root, "runtime-pipe");
        File.WriteAllText(pipe, string.Empty);
        var start = new ProcessStartInfo("/bin/bash", ["-c", "exec 3<\"$1\" 1023<\"$2\"; shift 2; exec \"$@\"", "runtime", pipe, Mount, Path.Combine(Mount, "AppRun"), .. arguments]);
        start.Environment["HOME"] = Home;
        start.Environment["APPIMAGE"] = AppImage;
        start.Environment["APPDIR"] = Mount;
        start.Environment["FAKE_OUT"] = Out;
        start.Environment.Remove("XDG_DATA_HOME");
        start.Environment.Remove("XDG_STATE_HOME");
        start.Environment.Remove("DADRIVE_NO_UNPACK");
        foreach (var (name, value) in more ?? [])
        {
            start.Environment[name] = value;
        }

        using var process = Process.Start(start)!;
        await process.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);

        return process.ExitCode;
    }

    /// <summary>The <paramref name="count"/>th start of the program, once it has written it down (30 seconds at most).</summary>
    private async Task<Dictionary<string, string>> StartedAsync(string program, int count = 1)
    {
        var limit = Stopwatch.StartNew();
        while (true)
        {
            var written = Directory.EnumerateFiles(Out, program + ".*").Where(f => !f.EndsWith(".tmp", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
            if (written.Count >= count)
            {
                return (await File.ReadAllLinesAsync(written[count - 1], Ct))
                    .Select(line => line.Split('=', 2))
                    .ToDictionary(pair => pair[0], pair => pair[1]);
            }

            Assert.True(limit.Elapsed < TimeSpan.FromSeconds(30), $"{program} was not started {count} time(s)");
            await Task.Delay(20, Ct);
        }
    }

    /// <summary>The processes running a program in the folder.</summary>
    private static List<int> Running(string folder) =>
        [.. Directory.EnumerateDirectories("/proc")
            .Select(path => Path.GetFileName(path))
            .Where(name => int.TryParse(name, out _))
            .Where(pid =>
            {
                try
                {
                    return File.ReadAllText($"/proc/{pid}/cmdline").Contains(folder + "/", StringComparison.Ordinal);
                }
                catch (IOException)
                {
                    return false;
                }
                catch (UnauthorizedAccessException)
                {
                    return false;
                }
            })
            .Select(int.Parse)];
}
