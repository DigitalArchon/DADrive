// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Globalization;
using Tmds.DBus.Protocol;

namespace DADrive.App.Services;

/// <summary>Small things the app asks of the desktop, and how numbers are shown.</summary>
public static class Desktop
{
    /// <summary>How long the desktop portal is given to open a page before xdg-open is used instead.</summary>
    private static readonly TimeSpan PortalLimit = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Opens a page whose address must stay private (the sign-in page, which carries a key) in the browser. It goes to
    /// the desktop portal over the session bus: given to xdg-open, it would be on a command line that every local user
    /// can read while the browser starts. Without a portal, xdg-open is used all the same. Never waits: the portal is
    /// asked off the window's thread, and given a few seconds.
    /// </summary>
    public static void OpenPrivately(string url) => _ = OpenPrivatelyAsync(url);

    /// <summary>The same, for a caller that ends once the page is on its way (a command, which has nothing to stay for).</summary>
    public static Task OpenPrivatelyAsync(string url) => Task.Run(async () =>
    {
        try
        {
            await OpenThroughPortalAsync(url).WaitAsync(PortalLimit).ConfigureAwait(false);
        }
        catch (Exception)
        {
            Open(url);
        }
    });

    private static async Task OpenThroughPortalAsync(string url)
    {
        var address = Address.Session ?? throw new InvalidOperationException("No session bus");
        using var connection = new Connection(address);
        await connection.ConnectAsync().ConfigureAwait(false);

        await connection.CallMethodAsync(OpenUriMessage(connection, url)).ConfigureAwait(false);
    }

    /// <summary><c>org.freedesktop.portal.OpenURI.OpenURI("", url, {})</c>: no parent window, no options.</summary>
    private static MessageBuffer OpenUriMessage(Connection connection, string url)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader("org.freedesktop.portal.Desktop", "/org/freedesktop/portal/desktop", "org.freedesktop.portal.OpenURI", "OpenURI", "ssa{sv}");
        writer.WriteString(string.Empty);
        writer.WriteString(url);
        writer.WriteDictionaryEnd(writer.WriteDictionaryStart());

        return writer.CreateMessage();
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
