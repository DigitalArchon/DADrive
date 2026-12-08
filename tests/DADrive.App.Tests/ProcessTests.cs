// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;

namespace DADrive.App.Tests;

public sealed class ProcessTests
{
    [Fact]
    public Task Crash_protection_is_applied_before_a_reader_gets_its_input() =>
        RunAsync("python3", [], "crash_protection.py");

    [Fact]
    public Task The_portal_can_identify_its_caller_and_only_receives_the_link_after_protection() =>
        RunAsync("dbus-run-session", ["--", "python3"], "browser_portal.py");

    private static async Task RunAsync(string command, string[] arguments, string fixture)
    {
        var app = Environment.GetEnvironmentVariable("DADRIVE_APP") ?? Path.Combine(AppContext.BaseDirectory, "dadrive");
        Assert.SkipUnless(File.Exists(app), "Needs the built application");
        using var child = Process.Start(new ProcessStartInfo(command,
            [.. arguments, Path.Combine(AppContext.BaseDirectory, "Desktop", fixture), app])
        {
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var errors = child.StandardError.ReadToEndAsync(deadline.Token);
            await child.WaitForExitAsync(deadline.Token);
            Assert.SkipWhen(child.ExitCode == 77, "Needs the Python D-Bus and GLib bindings for the private test portal");
            Assert.True(child.ExitCode == 0, await errors);
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
        }
    }
}
