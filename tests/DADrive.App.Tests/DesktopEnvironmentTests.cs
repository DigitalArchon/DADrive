// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.App.Services;

namespace DADrive.App.Tests;

/// <summary>
/// What DA Drive's AppImage sets for DA Drive's own processes stays with them: a program it opens a file or page with
/// gets the user's own environment back (16 December 2026). What could load code into it, trace it or turn on a report
/// of what it does is not passed on (21 December 2026).
/// </summary>
public sealed class DesktopEnvironmentTests
{
    /// <summary>One of each kind of setting AppRun takes out of DA Drive's environment, and the app out of what it opens.</summary>
    internal static readonly string[] OutsideSwitches =
    [
        "DOTNET_STARTUP_HOOKS",
        "CORECLR_ENABLE_PROFILING",
        "CORECLR_PROFILER",
        "CORECLR_PROFILER_PATH",
        "CORECLR_PROFILER_PATH_64",
        "CORECLR_ENABLE_NOTIFICATION_PROFILERS",
        "CORECLR_NOTIFICATION_PROFILERS",
        "DOTNET_DiagnosticPorts",
        "COMPlus_DiagnosticPorts",
        "DOTNET_EnableEventPipe",
        "DOTNET_EventPipeOutputPath",
        "COMPlus_EventPipeConfig",
        "DOTNET_ADDITIONAL_DEPS",
        "DOTNET_SHARED_STORE",
        "OTEL_EXPORTER_OTLP_ENDPOINT",
        "OTEL_TRACES_EXPORTER",
        "SENTRY_DSN",
    ];

    [Fact]
    public void The_runtime_setting_the_AppImage_made_is_taken_out_and_one_the_user_made_is_kept()
    {
        var set = new ProcessStartInfo("xdg-open");
        set.Environment["DOTNET_EnableDiagnostics"] = "0";
        set.Environment["DOTNET_EnableDiagnostics_Profiler"] = "0";
        set.Environment["DADRIVE_DIAGNOSTICS_OFF"] = "1";
        set.Environment["MALLOC_ARENA_MAX"] = "2";
        Desktop.ForOthers(set);
        Assert.False(set.Environment.ContainsKey("DOTNET_EnableDiagnostics"));
        Assert.False(set.Environment.ContainsKey("DOTNET_EnableDiagnostics_Profiler"));
        Assert.False(set.Environment.ContainsKey("DADRIVE_DIAGNOSTICS_OFF"));
        Assert.Equal("2", set.Environment["MALLOC_ARENA_MAX"]);

        var own = new ProcessStartInfo("xdg-open");
        own.Environment["DOTNET_EnableDiagnostics"] = "0";
        own.Environment.Remove("DADRIVE_DIAGNOSTICS_OFF");
        Desktop.ForOthers(own);
        Assert.Equal("0", own.Environment["DOTNET_EnableDiagnostics"]);
    }

    /// <summary>For an app started some other way than through its AppImage, which takes them out first.</summary>
    [Fact]
    public void A_program_the_app_opens_is_given_nothing_that_loads_code_traces_or_reports()
    {
        var start = new ProcessStartInfo("xdg-open");
        foreach (var name in OutsideSwitches)
        {
            start.Environment[name] = "/somewhere/" + name;
        }

        start.Environment["DOTNET_gcServer"] = "1";
        start.Environment["OTELLO"] = "an opera";
        start.Environment["MY_SENTRY_DSN"] = "a name of the user's own";

        Desktop.ForOthers(start);
        Assert.Empty(start.Environment.Keys.Intersect(OutsideSwitches));
        Assert.Equal(("1", "an opera", "a name of the user's own"), (start.Environment["DOTNET_gcServer"], start.Environment["OTELLO"], start.Environment["MY_SENTRY_DSN"]));
    }
}
