// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Text.Json.Nodes;

namespace DADrive.App.Tests;

/// <summary>
/// The .NET runtime loads an assembly named in DOTNET_STARTUP_HOOKS into a program before the program's own code runs,
/// from whatever set the variable; the app is built to pass it over (21 December 2026).
/// </summary>
public sealed class StartupHookTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "dad-hooks-" + Guid.NewGuid().ToString("N")[..10]);

    public StartupHookTests() => Directory.CreateDirectory(_folder);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The app's own program: the one tests/run-all.sh built (DADRIVE_APP), or the one built beside the tests.</summary>
    private static string App => Environment.GetEnvironmentVariable("DADRIVE_APP") ?? Path.Combine(AppContext.BaseDirectory, "dadrive");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task The_app_says_it_takes_no_startup_hooks_and_passes_over_one_it_is_given()
    {
        Assert.SkipUnless(File.Exists(App), "Needs the built application");
        var settings = JsonNode.Parse(await File.ReadAllTextAsync(App + ".runtimeconfig.json", Ct))!;
        Assert.False(settings["runtimeOptions"]!["configProperties"]!["System.StartupHookProvider.IsSupported"]!.GetValue<bool>());

        // A hook that is not there stops a program that takes hooks before it starts (with SIGABRT); this one runs, and
        // says what it says with no service to ask.
        var start = new ProcessStartInfo(App, ["status"])
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["DOTNET_STARTUP_HOOKS"] = Path.Combine(_folder, "no-such-hook.dll");
        start.Environment["XDG_RUNTIME_DIR"] = _folder;
        start.Environment["DADRIVE_BACKEND"] = "test";
        start.Environment["DBUS_SESSION_BUS_ADDRESS"] = "unix:path=" + Path.Combine(_folder, "no-session-bus");
        start.Environment.Remove("DISPLAY");
        start.Environment.Remove("WAYLAND_DISPLAY");

        using var app = Process.Start(start)!;
        var errors = app.StandardError.ReadToEndAsync(Ct);
        await app.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);
        Assert.Contains("DA Drive is not running", await errors, StringComparison.Ordinal);
        Assert.Equal(1, app.ExitCode);
    }
}
