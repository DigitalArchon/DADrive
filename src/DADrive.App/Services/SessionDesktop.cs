// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using Tmds.DBus.Protocol;

namespace DADrive.App.Services;

/// <summary>
/// What the app asks of the desktop session over the session bus: whether something shows tray icons, and a passing
/// notification. Every call is given a few seconds and never waits on the window's thread: a desktop that does not
/// answer is taken as one that does not have it.
/// </summary>
public static class SessionDesktop
{
    internal static readonly TimeSpan CallLimit = TimeSpan.FromSeconds(3);

    /// <summary>The app's desktop entry (<c>dadrive.desktop</c>), as notifications name it: the desktop shows them as DA Drive's.</summary>
    internal const string DesktopEntry = "dadrive";

    /// <summary>
    /// Whether a tray host is running (StatusNotifierItem): KDE, Cinnamon, Xfce and others have one; stock GNOME has
    /// none without the AppIndicator extension, and a tray icon there would be shown nowhere.
    /// </summary>
    public static async Task<bool> HasTrayHostAsync()
    {
        try
        {
            return await Task.Run(IsHostRegisteredAsync).WaitAsync(CallLimit).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>How long the app started for the tray (at login) looks for a tray host before it decides there is none.</summary>
    public static readonly TimeSpan TrayHostLookFor = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Whether there is a tray host. At login the app is started with <c>--tray</c>, and the panel that shows tray icons
    /// can come up after it: asked once, the app said "There is no system tray here" and left. Started for the tray, it
    /// asks again every couple of seconds for up to <paramref name="lookFor"/>; started for its window, once.
    /// </summary>
    public static async Task<bool> WaitForTrayHostAsync(bool startedForTray, TimeSpan lookFor, TimeSpan lookEvery, Func<Task<bool>>? hasTrayHost = null, CancellationToken cancellationToken = default)
    {
        hasTrayHost ??= HasTrayHostAsync;
        var looking = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await hasTrayHost().ConfigureAwait(false))
            {
                return true;
            }

            if (!startedForTray || looking.Elapsed >= lookFor)
            {
                return false;
            }

            await Task.Delay(lookEvery, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Shows a passing notification; nothing happens if the desktop has no notifications. The body is shown as the text
    /// it is: where the desktop reads it as markup (most do), it is escaped, as it may hold what came from the Drive's
    /// server (a reason it gave), which must never become a link, or an image fetched from somewhere.
    /// </summary>
    /// <remarks>
    /// Sent on the connection kept for notifications (<see cref="ClickableNotices"/>), not on one closed as soon as it
    /// was sent: GNOME Shell takes a notification away when its sender leaves the bus, if it can tell which
    /// application it is of, and every notification names DA Drive's (<see cref="DesktopEntry"/>).
    /// </remarks>
    /// <returns>Whether the desktop took it: a notice it did not is offered again (<see cref="DesktopNotices"/>).</returns>
    public static Task<bool> NotifyAsync(string summary, string body) =>
        ClickableNotices.Session.NotifyAsync(summary, body);

    private static async Task<bool> IsHostRegisteredAsync()
    {
        using var connection = await ConnectAsync().ConfigureAwait(false);

        return await connection.CallMethodAsync(
            GetPropertyMessage(connection, "org.kde.StatusNotifierWatcher", "/StatusNotifierWatcher", "org.kde.StatusNotifierWatcher", "IsStatusNotifierHostRegistered"),
            static (message, _) =>
            {
                var reader = message.GetBodyReader();
                reader.ReadSignature("b"u8);

                return reader.ReadBool();
            }).ConfigureAwait(false);
    }

    private static async Task<Connection> ConnectAsync()
    {
        var connection = new Connection(Address.Session ?? throw new InvalidOperationException("No session bus"));
        try
        {
            await connection.ConnectAsync().ConfigureAwait(false);

            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static MessageBuffer GetPropertyMessage(Connection connection, string destination, string path, string @interface, string property)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(destination, path, "org.freedesktop.DBus.Properties", "Get", "ss");
        writer.WriteString(@interface);
        writer.WriteString(property);

        return writer.CreateMessage();
    }

    /// <summary>Text as a notification's body in markup shows it, and nothing else: no tag, link or entity of its own.</summary>
    internal static string EscapeMarkup(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);

    /// <summary><c>org.freedesktop.Notifications.GetCapabilities</c>: whether the desktop reads a body as markup, among others.</summary>
    internal static MessageBuffer CapabilitiesMessage(Connection connection)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader("org.freedesktop.Notifications", "/org/freedesktop/Notifications", "org.freedesktop.Notifications", "GetCapabilities");

        return writer.CreateMessage();
    }

    /// <summary>
    /// <c>org.freedesktop.Notifications.Notify</c>: the app's desktop entry as its only hint, the desktop's own time on
    /// screen, and an action only if <paramref name="opens"/> is given: what clicking it does (the "default" action).
    /// </summary>
    internal static MessageBuffer NotifyMessage(Connection connection, string summary, string body, string? opens = null)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader("org.freedesktop.Notifications", "/org/freedesktop/Notifications", "org.freedesktop.Notifications", "Notify", "susssasa{sv}i");
        writer.WriteString("DA Drive");
        writer.WriteUInt32(0);
        writer.WriteString("dadrive");
        writer.WriteString(summary);
        writer.WriteString(body);
        var actions = writer.WriteArrayStart(DBusType.String);
        if (opens is not null)
        {
            writer.WriteString("default");
            writer.WriteString(opens);
        }

        writer.WriteArrayEnd(actions);
        var hints = writer.WriteDictionaryStart();
        writer.WriteDictionaryEntryStart();
        writer.WriteString("desktop-entry");
        writer.WriteVariantString(DesktopEntry);
        writer.WriteDictionaryEnd(hints);
        writer.WriteInt32(-1);

        return writer.CreateMessage();
    }
}

/// <summary>Starting DA Drive when the user logs in: an entry in the desktop's autostart folder, as every desktop reads it.</summary>
public static class Autostart
{
    public const string FileName = "dadrive.desktop";

    /// <summary>Where the entry goes: <c>$XDG_CONFIG_HOME/autostart</c>, by default <c>~/.config/autostart</c>.</summary>
    public static string EntryPath(Func<string, string?> environment)
    {
        var configHome = environment("XDG_CONFIG_HOME");
        if (string.IsNullOrEmpty(configHome) || !Path.IsPathRooted(configHome))
        {
            configHome = Path.Combine(environment("HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        }

        return Path.Combine(configHome, "autostart", FileName);
    }

    /// <summary>
    /// The program to start: the AppImage where the app runs from one (the file itself, which stays where it is, not
    /// its mount, which is gone after the app quits, nor the copy of its programs the app runs from, which goes when
    /// another version replaces it); otherwise the app's own program.
    /// </summary>
    public static string? Program(Func<string, string?> environment, string appDirectory, string? processPath)
    {
        if (ServiceConnection.UnpackedFrom(environment, appDirectory) is { } unpackedFrom)
        {
            return unpackedFrom;
        }

        if (environment("APPIMAGE") is { Length: > 0 } appImage && environment("APPDIR") is { Length: > 0 } appDir
            && Path.GetFullPath(appDirectory).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDir)) + "/", StringComparison.Ordinal))
        {
            return appImage;
        }

        return processPath;
    }

    /// <summary>The entry: the app started in the tray (<c>--tray</c>), which starts the sync service.</summary>
    /// <param name="icon">The app's icon file (<see cref="AppIcon"/>).</param>
    public static string Entry(string program, string icon) =>
        $"""
        [Desktop Entry]
        Type=Application
        Name=DA Drive
        Comment=Keeps your sync folders in sync with Proton Drive
        Exec={Quote(program)} --tray
        Icon={Value(icon)}
        Terminal=false
        X-GNOME-Autostart-enabled=true

        """;

    /// <summary>
    /// A program path as an Exec line reads it back: in double quotes, with <c>"</c>, <c>`</c>, <c>$</c> and <c>\</c>
    /// escaped by a backslash, which a desktop entry's own escaping doubles; <c>%</c> written as <c>%%</c>, since a
    /// single one would be taken for a field code; and a line break, tab or carriage return by its escape.
    /// </summary>
    public static string Quote(string program)
    {
        var quoted = new StringBuilder("\"");
        foreach (var c in program)
        {
            quoted.Append(c switch
            {
                '"' or '`' or '$' => "\\\\" + c,
                '\\' => "\\\\\\\\",
                '%' => "%%",

                // As any value is: a line break would end the line, the rest of the path read as another key.
                '\n' => "\\n",
                '\t' => "\\t",
                '\r' => "\\r",
                _ => c.ToString(),
            });
        }

        return quoted.Append('"').ToString();
    }

    /// <summary>
    /// A text as a desktop entry's value reads it back: a backslash written as <c>\\</c>, and a line break, tab or
    /// carriage return by its escape, which would otherwise end or change the line.
    /// </summary>
    public static string Value(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal);

    public static bool IsOn(string entryPath) => File.Exists(entryPath);

    /// <summary>
    /// At start: if the entry is on and starts another program than this one (an AppImage of another version, or one
    /// moved), it is written again for this one. Left as it was, the next login started that program: an earlier version
    /// then ran on this profile, which knows nothing of what this one keeps (a folder's rules of what to leave out among
    /// it), and synced as it knew (live-readiness review of 16 December, finding 3). Nothing is said if it fails: the
    /// switch in Settings does the same on the user's word.
    /// </summary>
    public static void KeepCurrent(string entryPath, string? program, string dataHome)
    {
        try
        {
            if (program is not null && IsOn(entryPath) && !File.ReadAllText(entryPath).Contains($"Exec={Quote(program)} --tray", StringComparison.Ordinal))
            {
                Set(entryPath, program, on: true, dataHome);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Writes the entry, with the app's icon in <paramref name="dataHome"/> that it names, or removes the entry. Throws
    /// <see cref="IOException"/> if the folder cannot be written.
    /// </summary>
    public static void Set(string entryPath, string? program, bool on, string dataHome)
    {
        if (!on)
        {
            File.Delete(entryPath);

            return;
        }

        if (program is null)
        {
            throw new IOException("The app's own program could not be found");
        }

        AppIcon.Write(dataHome);
        Directory.CreateDirectory(Path.GetDirectoryName(entryPath)!);
        var temporary = entryPath + ".tmp";
        File.WriteAllText(temporary, Entry(program, AppIcon.File(dataHome)));
        File.Move(temporary, entryPath, overwrite: true);
    }
}
