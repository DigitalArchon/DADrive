// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.RegularExpressions;
using DADrive.Ipc;

namespace DADrive.App.Services;

/// <summary>
/// DA Drive in Dolphin, KDE's file manager: a mark on each item of a sync folder, as in Nemo, and a "DA Drive" part in
/// its right-click menu. An AppImage installs nothing by itself, so these are written into the user's own folders when
/// they turn it on in Settings, and taken out again when they turn it off:
/// <list type="bullet">
/// <item>the menu: a "service menu" file that runs DA Drive. Dolphin offers no way to show it only in sync folders, so it
/// is on every local file and folder, in one submenu, and says so when asked about something outside;</item>
/// <item>the marks: a compiled plugin (src/DADrive.Dolphin) in the user's Qt plugin folder, and a script that Plasma
/// runs at login to tell Qt to look there (<c>QT_PLUGIN_PATH</c>): the marks show in Dolphin from the next login on. The
/// emblems they show are written beside DA Drive's own data, where the plugin looks for them.</item>
/// </list>
/// The marks are offered only where Plasma 6's KIO is installed with a Qt at least as new as the one the plugin was
/// built against; elsewhere, and in a build without the plugin, the switch writes the menu only (and takes out a plugin
/// an earlier build wrote). Turned off, all of it is taken out.
/// </summary>
/// <param name="home">The user's home folder: the plugin goes in <c>~/.local/lib/qt6/plugins</c>.</param>
/// <param name="dataHome"><c>$XDG_DATA_HOME</c>, by default <c>~/.local/share</c>.</param>
/// <param name="configHome"><c>$XDG_CONFIG_HOME</c>, by default <c>~/.config</c>.</param>
/// <param name="pluginSource">The plugin as the AppImage carries it; null where there is none (a development build).</param>
/// <param name="systemLibraries">The folders where the system's Qt and KDE libraries are looked for; a test gives its own.</param>
/// <param name="environment">The session's environment; a test gives its own.</param>
public sealed partial class DolphinExtension(string home, string dataHome, string configHome, string? pluginSource, IReadOnlyList<string>? systemLibraries = null, Func<string, string?>? environment = null)
{
    private readonly Func<string, string?> _environment = environment ?? Environment.GetEnvironmentVariable;

    /// <summary>The Qt the plugin is built against (build/toolchain.lock): Qt loads it only into that one or a newer.</summary>
    public static readonly Version PluginQt = new(6, 8);

    private static readonly string[] LibraryFolders = ["/usr/lib/x86_64-linux-gnu", "/usr/lib64", "/usr/lib"];

    private readonly IReadOnlyList<string> _libraries = systemLibraries ?? LibraryFolders;

    /// <summary>The folders of the running user, by the desktop's rules, with the plugin the app was published with.</summary>
    public static DolphinExtension ForThisUser(Func<string, string?> environment)
    {
        var home = environment("HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var configHome = environment("XDG_CONFIG_HOME") is { Length: > 0 } config && Path.IsPathRooted(config) ? config : Path.Combine(home, ".config");
        var plugin = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "dolphin", PluginName));

        return new DolphinExtension(home, DocumentFileTypes.DataHome(environment), configHome, File.Exists(plugin) ? plugin : null, environment: environment);
    }

    public const string PluginName = "dadrive_overlay.so";

    /// <summary>Where KDE Frameworks 6 (Plasma 6) looks for a user's service menus.</summary>
    public string MenuFile => Path.Combine(dataHome, "kio", "servicemenus", "dadrive.desktop");

    /// <summary>The user's own Qt plugin folder, which Plasma is told of at login.</summary>
    public string PluginFolder => Path.Combine(home, ".local", "lib", "qt6", "plugins");

    /// <summary>Where Dolphin looks for overlay-icon plugins, under a Qt plugin folder.</summary>
    public string PluginFile => Path.Combine(PluginFolder, "kf6", "overlayicon", PluginName);

    /// <summary>The script Plasma runs at login, before the desktop starts.</summary>
    public string LoginScript => Path.Combine(configHome, "plasma-workspace", "env", "dadrive-qt-plugins.sh");

    /// <summary>The emblems the plugin shows, beside DA Drive's own data (see the plugin's emblemOf).</summary>
    public string EmblemFolder => Path.Combine(dataHome, AppFolders.Name, "emblems");

    /// <summary>Whether Dolphin is here to use it.</summary>
    public static bool IsAvailable(Func<string, bool>? exists = null) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin").Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Any(folder => (exists ?? File.Exists)(Path.Combine(folder, "dolphin")));

    /// <summary>The system's Qt 6, by the version in its library's file name; null if there is none.</summary>
    public Version? SystemQt()
    {
        Version? newest = null;
        foreach (var folder in _libraries)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder, "libQt6Core.so.6.*"))
                {
                    if (QtLibrary().Match(Path.GetFileName(file)) is { Success: true } match && Version.TryParse(match.Groups[1].Value, out var version)
                        && (newest is null || version > newest))
                    {
                        newest = version;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return newest;
    }

    /// <summary>Whether marks can be shown here: the plugin is in this build, Plasma 6's KIO is installed, and its Qt is new enough.</summary>
    public bool MarksAvailable =>
        pluginSource is not null
        && _libraries.Any(folder => File.Exists(Path.Combine(folder, "libKF6KIOCore.so.6")))
        && SystemQt() is { } qt && qt >= PluginQt;

    public bool IsOn => File.Exists(MenuFile);

    internal void KeepCurrent(string? program)
    {
        try
        {
            if (program is not null && IsOn && !PointsAt(program))
            {
                Set(program, on: true);
            }
        }
        catch (IOException)
        {
        }
    }

    /// <summary>
    /// Whether Plasma has told this session of the plugin folder already (it was on at login): new Dolphin windows then
    /// have the marks at once; otherwise from the next login.
    /// </summary>
    public bool SessionHasPlugins() =>
        (_environment("QT_PLUGIN_PATH") ?? string.Empty).Split(':').Contains(PluginFolder, StringComparer.Ordinal);

    /// <summary>
    /// Whether this is a Plasma session: only Plasma runs the login script that tells Qt of the plugin folder. Dolphin
    /// on another desktop shows the menu, not the marks.
    /// </summary>
    public bool IsPlasmaSession =>
        (_environment("XDG_CURRENT_DESKTOP") ?? string.Empty).Split(':').Contains("KDE", StringComparer.OrdinalIgnoreCase);

    /// <summary>The service menu: the program its entries run, and the app's icon file (<see cref="AppIcon"/>).</summary>
    public static string MenuText(string program, string icon) =>
        $"""
        [Desktop Entry]
        Type=Service
        MimeType=all/all;
        X-KDE-Protocols=file
        X-KDE-RequiredNumberOfUrls=1
        X-KDE-Submenu=DA Drive
        Icon={Autostart.Value(icon)}
        Actions=show;share;copylink;state;keep;free;

        [Desktop Action show]
        Name=Show in DA Drive
        Icon={Autostart.Value(icon)}
        Exec={Autostart.Quote(program)} {ShowCommand.Name} %f

        [Desktop Action share]
        Name=Share…
        Icon=emblem-shared
        Exec={Autostart.Quote(program)} {ShowCommand.ShareName} %f

        [Desktop Action copylink]
        Name=Copy link
        Icon=edit-copy
        Exec={Autostart.Quote(program)} {ShowCommand.CopyLinkName} %f

        [Desktop Action state]
        Name=Is it synced?
        Icon=dialog-information
        Exec={Autostart.Quote(program)} {StateCommand.Name} {StateCommand.Notify} %f

        [Desktop Action keep]
        Name=Keep on this computer
        Icon=document-save
        Exec={Autostart.Quote(program)} {AvailabilityCommand.Keep} {AvailabilityCommand.Notify} %f

        [Desktop Action free]
        Name=Free up space
        Icon=edit-clear
        Exec={Autostart.Quote(program)} {AvailabilityCommand.Free} {AvailabilityCommand.Notify} %f

        """;

    /// <summary>
    /// The login script: the plugin folder put at the end of Qt's plugin path, once, whatever else is there. Plasma
    /// runs it with <c>sh</c> at login, and keeps what it exports for the whole session. At the end: Dolphin finds the
    /// plugin there as well, and nothing in the user's folder is put before a plugin of the system's, for any Qt program.
    /// </summary>
    public static string LoginScriptText(string pluginFolder)
    {
        var quoted = "'" + pluginFolder.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

        return $$"""
            # Written by DA Drive (Settings, Dolphin), and removed when that is turned off: Qt is told of the user's own
            # plugin folder, where DA Drive's plugin for the marks in Dolphin is.
            dadrive_plugins={{quoted}}
            case ":$QT_PLUGIN_PATH:" in
                *":$dadrive_plugins:"*) ;;
                *) QT_PLUGIN_PATH="${QT_PLUGIN_PATH:+$QT_PLUGIN_PATH:}$dadrive_plugins"; export QT_PLUGIN_PATH ;;
            esac
            unset dadrive_plugins

            """;
    }

    /// <summary>
    /// Whether what is written runs this program and is this build's: after the AppImage was moved or replaced, or a
    /// file was lost, it is written again.
    /// </summary>
    public bool PointsAt(string program)
    {
        try
        {
            if (!File.Exists(MenuFile) || File.ReadAllText(MenuFile) != MenuText(program, AppIcon.File(dataHome)) || !AppIcon.IsThere(dataHome)
                || !File.GetUnixFileMode(MenuFile).HasFlag(UnixFileMode.UserExecute))
            {
                return false;
            }

            if (!MarksAvailable)
            {
                // The menu only: a plugin or script an earlier build wrote is out of date here, and is to be taken out.
                return !File.Exists(PluginFile) && !File.Exists(LoginScript);
            }

            return File.Exists(PluginFile) && File.ReadAllBytes(PluginFile).AsSpan().SequenceEqual(File.ReadAllBytes(pluginSource!))
                && File.Exists(LoginScript) && File.ReadAllText(LoginScript) == LoginScriptText(PluginFolder)
                && NemoExtension.Emblems.All(emblem => File.Exists(Path.Combine(EmblemFolder, emblem + ".svg")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Writes the menu, and where it can the marks (plugin, login script, emblems), or removes them.</summary>
    /// <exception cref="IOException">They could not be written or removed.</exception>
    public void Set(string? program, bool on)
    {
        try
        {
            if (!on)
            {
                Remove(MenuFile);
                Remove(PluginFile);
                Remove(LoginScript);
                foreach (var emblem in NemoExtension.Emblems)
                {
                    Remove(Path.Combine(EmblemFolder, emblem + ".svg"));
                }

                return;
            }

            if (program is null)
            {
                throw new IOException("The app's own program could not be found");
            }

            AppIcon.Write(dataHome);
            if (MarksAvailable)
            {
                // The emblems and the plugin before the script that makes Qt look for it.
                foreach (var emblem in NemoExtension.Emblems)
                {
                    Write(Path.Combine(EmblemFolder, emblem + ".svg"), NemoExtension.Resource(emblem + ".svg"), runnable: false);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(PluginFile)!);
                var staged = PluginFile + ".new";
                File.Copy(pluginSource!, staged, overwrite: true);
                File.SetUnixFileMode(staged, Runnable);
                File.Move(staged, PluginFile, overwrite: true);
                Write(LoginScript, LoginScriptText(PluginFolder), runnable: false);
            }
            else
            {
                Remove(PluginFile);
                Remove(LoginScript);
            }

            // Plasma 6 runs a user's service menu only if the file may be run: it is a program, of a kind.
            Write(MenuFile, MenuText(program, AppIcon.File(dataHome)), runnable: true);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException(ex.Message, ex);
        }
    }

    private const UnixFileMode Runnable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private static void Write(string path, string content, bool runnable)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var staged = path + ".new";
        File.WriteAllText(staged, content);
        if (runnable)
        {
            File.SetUnixFileMode(staged, Runnable);
        }

        File.Move(staged, path, overwrite: true);
    }

    private static void Remove(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    [GeneratedRegex(@"\AlibQt6Core\.so\.(6\.\d+(?:\.\d+)?)\z", RegexOptions.CultureInvariant)]
    private static partial Regex QtLibrary();
}
