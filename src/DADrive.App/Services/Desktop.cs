// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Globalization;

namespace DADrive.App.Services;

/// <summary>Small things the app asks of the desktop, and how numbers are shown.</summary>
public static class Desktop
{
    /// <summary>Opens a Proton Doc or Sheet. Its address requires the signed-in user's access.</summary>
    public static void OpenDocument(string url) => _ = OpenDocumentAsync(url);

    public static async Task OpenDocumentAsync(string url)
    {
        if (!await BrowserPortal.TryOpenAsync(url).ConfigureAwait(false))
        {
            Open(url);
        }
    }

    /// <summary>Opens a folder in the file manager, or a page in the browser. Does not wait for it.</summary>
    public static void Open(string target)
    {
        try
        {
            var start = new ProcessStartInfo("xdg-open", [target]) { UseShellExecute = false };
            ForOthers(start);
            using var process = Process.Start(start);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // No xdg-open: the user can still copy the address.
        }
    }

    /// <summary>
    /// Takes out of a program's environment what DA Drive's AppImage set for DA Drive's own processes only: the .NET
    /// runtime without its diagnostics (AppRun says when it set that). A program DA Drive opens a file or page with, a
    /// .NET one included, runs as it would anywhere else. Nor is it given what could load code into it, trace it or
    /// turn on a report of what it does (<see cref="IsOutsideSwitch"/>): AppRun takes those out of DA Drive's own
    /// environment, and this does too, for an app started some other way.
    /// </summary>
    internal static void ForOthers(ProcessStartInfo start)
    {
        if (start.Environment.TryGetValue("DADRIVE_DIAGNOSTICS_OFF", out var set) && set == "1")
        {
            start.Environment.Remove("DOTNET_EnableDiagnostics");
            start.Environment.Remove("DOTNET_EnableDiagnostics_Profiler");
            start.Environment.Remove("DADRIVE_DIAGNOSTICS_OFF");
        }

        foreach (var name in start.Environment.Keys.Where(IsOutsideSwitch).ToList())
        {
            start.Environment.Remove(name);
        }
    }

    /// <summary>
    /// The settings AppRun takes out of DA Drive's environment (build/appimage/AppRun says why each): assemblies for
    /// the .NET runtime to load first or from elsewhere, a profiler, a diagnostics port, a trace of the runtime's events
    /// to write, and OpenTelemetry's and Sentry's settings.
    /// </summary>
    internal static bool IsOutsideSwitch(string name) =>
        name is "DOTNET_STARTUP_HOOKS" or "DOTNET_DiagnosticPorts" or "COMPlus_DiagnosticPorts" or "DOTNET_EnableEventPipe"
            or "COMPlus_EnableEventPipe" or "DOTNET_ADDITIONAL_DEPS" or "DOTNET_SHARED_STORE"
        || name.StartsWith("CORECLR_", StringComparison.Ordinal)
        || name.StartsWith("DOTNET_EventPipe", StringComparison.Ordinal)
        || name.StartsWith("COMPlus_EventPipe", StringComparison.Ordinal)
        || name.StartsWith("OTEL_", StringComparison.Ordinal)
        || name.StartsWith("SENTRY_", StringComparison.Ordinal);

    /// <summary>A path with the user's home folder at its start written as "~", as a terminal shows it.</summary>
    public static string Home(string path, string? home = null)
    {
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home) || home == "/")
        {
            return path;
        }

        home = home.TrimEnd('/');

        return path == home ? "~" : path.StartsWith(home + "/", StringComparison.Ordinal) ? "~" + path[home.Length..] : path;
    }

    public static string Bytes(long? bytes)
    {
        if (bytes is not { } value)
        {
            return string.Empty;
        }

        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        double size = value;
        var unit = 0;
        while (size >= 1000 && unit < units.Length - 1)
        {
            size /= 1000;
            unit++;
        }

        return unit == 0 ? $"{value} bytes" : string.Create(CultureInfo.CurrentCulture, $"{size:0.#} {units[unit]}");
    }

    public static string Ago(DateTime utc, DateTime? now = null)
    {
        var elapsed = (now ?? DateTime.UtcNow) - utc;

        return elapsed.TotalSeconds < 60 ? "just now"
            : elapsed.TotalMinutes < 60 ? $"{(int)elapsed.TotalMinutes} min ago"
            : elapsed.TotalHours < 24 ? $"{(int)elapsed.TotalHours} h ago"
            : utc.ToLocalTime().ToString("d MMM", CultureInfo.CurrentCulture);
    }
}
