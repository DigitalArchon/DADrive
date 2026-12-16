// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.App.Services;

namespace DADrive.App.Tests;

/// <summary>
/// What DA Drive's AppImage sets for DA Drive's own processes stays with them: a program it opens a file or page with
/// gets the user's own environment back (16 December 2026).
/// </summary>
public sealed class DesktopEnvironmentTests
{
    [Fact]
    public void The_runtime_setting_the_AppImage_made_is_taken_out_and_one_the_user_made_is_kept()
    {
        var set = new ProcessStartInfo("xdg-open");
        set.Environment["DOTNET_EnableDiagnostics"] = "0";
        set.Environment["DADRIVE_DIAGNOSTICS_OFF"] = "1";
        set.Environment["MALLOC_ARENA_MAX"] = "2";
        Desktop.ForOthers(set);
        Assert.False(set.Environment.ContainsKey("DOTNET_EnableDiagnostics"));
        Assert.False(set.Environment.ContainsKey("DADRIVE_DIAGNOSTICS_OFF"));
        Assert.Equal("2", set.Environment["MALLOC_ARENA_MAX"]);

        var own = new ProcessStartInfo("xdg-open");
        own.Environment["DOTNET_EnableDiagnostics"] = "0";
        own.Environment.Remove("DADRIVE_DIAGNOSTICS_OFF");
        Desktop.ForOthers(own);
        Assert.Equal("0", own.Environment["DOTNET_EnableDiagnostics"]);
    }
}
