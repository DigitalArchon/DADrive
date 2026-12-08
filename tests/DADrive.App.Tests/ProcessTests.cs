// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;

namespace DADrive.App.Tests;

public sealed class ProcessTests
{
    [Fact]
    public async Task Crash_protection_is_applied_before_a_reader_gets_its_input()
    {
        var app = Environment.GetEnvironmentVariable("DADRIVE_APP") ?? Path.Combine(AppContext.BaseDirectory, "dadrive");
        Assert.SkipUnless(File.Exists(app), "Needs the built application");
        using var child = Process.Start(new ProcessStartInfo("python3",
            [Path.Combine(AppContext.BaseDirectory, "Desktop", "crash_protection.py"), app])
        {
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var errors = child.StandardError.ReadToEndAsync(deadline.Token);
            await child.WaitForExitAsync(deadline.Token);
            Assert.True(child.ExitCode == 0, await errors);
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
        }
    }
}
