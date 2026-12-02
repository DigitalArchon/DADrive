// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.App.Tests;

/// <summary>What the app does to its own process at start.</summary>
public sealed class ProcessTests
{
    [Fact]
    public void The_app_takes_itself_out_of_core_dumps_for_good()
    {
        // The window holds the DA Drive code when it is shown or pasted: a crash must not write it to a core file. Done
        // here to the test process, which is as good a process as any (and wants no core file either).
        Assert.True(Program.KeepOutOfCoreDumps());

        // Soft and hard limit both nothing: the hard one cannot be raised again by the process itself.
        var limit = File.ReadLines("/proc/self/limits").Single(line => line.StartsWith("Max core file size", StringComparison.Ordinal));
        Assert.Equal(["0", "0"], limit["Max core file size".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2));
    }
}
