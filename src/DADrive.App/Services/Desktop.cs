// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Globalization;

namespace DADrive.App.Services;

/// <summary>Small things the app asks of the desktop, and how numbers are shown.</summary>
public static class Desktop
{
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
