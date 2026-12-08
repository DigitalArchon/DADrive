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
            using var process = Process.Start(new ProcessStartInfo("xdg-open", [target]) { UseShellExecute = false });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // No xdg-open: the user can still copy the address.
        }
    }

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
