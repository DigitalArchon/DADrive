// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.App.Services;

namespace DADrive.App.Tests;

/// <summary>
/// DA Drive in Dolphin, from Settings: a service menu, and where Plasma 6 can load it the marks' plugin, the login script
/// that has Qt look for it, and the emblems. All in a home folder of the test's own.
/// </summary>
public sealed class DolphinExtensionTests : IDisposable
{
    private const string Program = "/home/jamie/Apps/DA \"Drive\" $1 50%.AppImage";

    private readonly string _home = Path.Combine(Path.GetTempPath(), "dad-dolphin-" + Guid.NewGuid().ToString("N")[..10]);

    private string DataHome => Path.Combine(_home, ".local", "share");

    private string ConfigHome => Path.Combine(_home, ".config");

    private string SystemLibraries => Path.Combine(_home, "usr-lib");

    private string PluginSource => Path.Combine(_home, "appimage", "dadrive_overlay.so");

    public void Dispose()
    {
        if (Directory.Exists(_home))
        {
            Directory.Delete(_home, recursive: true);
        }
    }

    /// <summary>A system with Plasma 6's KIO and this Qt, and a build that carries the plugin.</summary>
    private DolphinExtension With(string? qt = "6.10.1", bool kio = true, bool plugin = true, Func<string, string?>? environment = null)
    {
        Directory.CreateDirectory(SystemLibraries);
        if (qt is not null)
        {
            File.WriteAllText(Path.Combine(SystemLibraries, "libQt6Core.so." + qt), string.Empty);
        }

        if (kio)
        {
            File.WriteAllText(Path.Combine(SystemLibraries, "libKF6KIOCore.so.6"), string.Empty);
        }

        if (plugin)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PluginSource)!);
            File.WriteAllText(PluginSource, "the plugin, as this build has it");
        }

        return new DolphinExtension(_home, DataHome, ConfigHome, plugin ? PluginSource : null, [SystemLibraries], environment ?? (_ => null));
    }

    [Fact]
    public void Turned_on_it_writes_the_menu_the_plugin_the_login_script_and_the_emblems_and_off_removes_them_all()
    {
        var dolphin = With();
        Assert.True(dolphin.MarksAvailable);
        Assert.False(dolphin.IsOn);

        dolphin.Set(Program, on: true);
        Assert.True(dolphin.IsOn);

        // The menu: Plasma 6 leaves out a user's service menu that may not be run.
        Assert.Equal(Path.Combine(DataHome, "kio", "servicemenus", "dadrive.desktop"), dolphin.MenuFile);
        Assert.True(File.GetUnixFileMode(dolphin.MenuFile).HasFlag(UnixFileMode.UserExecute));
        var lines = File.ReadAllLines(dolphin.MenuFile);
        Assert.Contains("Type=Service", lines);
        Assert.Contains("MimeType=all/all;", lines);
        Assert.Contains("X-KDE-Protocols=file", lines);
        Assert.Contains("X-KDE-Submenu=DA Drive", lines);
        Assert.Contains("Exec=\"/home/jamie/Apps/DA \\\\\"Drive\\\\\" \\\\$1 50%%.AppImage\" show %f", lines);
        Assert.Contains("Exec=\"/home/jamie/Apps/DA \\\\\"Drive\\\\\" \\\\$1 50%%.AppImage\" state --notify %f", lines);
        Assert.Contains("Icon=" + AppIcon.File(DataHome), lines);

        // The marks: the plugin where Dolphin looks under the user's Qt plugin folder, the script that has Qt look there,
        // and the emblems the plugin names.
        Assert.Equal(Path.Combine(_home, ".local", "lib", "qt6", "plugins", "kf6", "overlayicon", "dadrive_overlay.so"), dolphin.PluginFile);
        Assert.Equal("the plugin, as this build has it", File.ReadAllText(dolphin.PluginFile));
        Assert.Equal(Path.Combine(ConfigHome, "plasma-workspace", "env", "dadrive-qt-plugins.sh"), dolphin.LoginScript);
        Assert.Equal(DolphinExtension.LoginScriptText(dolphin.PluginFolder), File.ReadAllText(dolphin.LoginScript));
        Assert.All(NemoExtension.Emblems, emblem => Assert.True(File.Exists(Path.Combine(DataHome, "dadrive", "emblems", emblem + ".svg")), emblem));
        Assert.True(dolphin.PointsAt(Program));

        dolphin.Set(Program, on: false);
        Assert.False(dolphin.IsOn);
        Assert.False(File.Exists(dolphin.MenuFile) || File.Exists(dolphin.PluginFile) || File.Exists(dolphin.LoginScript));
        Assert.Empty(Directory.EnumerateFiles(dolphin.EmblemFolder));
        dolphin.Set(Program, on: false);
    }

    [Fact]
    public void A_newer_build_s_plugin_a_moved_AppImage_or_a_lost_file_is_written_again()
    {
        var dolphin = With();
        dolphin.Set(Program, on: true);
        Assert.True(dolphin.PointsAt(Program));

        Assert.False(dolphin.PointsAt("/home/jamie/Downloads/DADrive.AppImage"));

        File.WriteAllText(PluginSource, "the plugin of a newer build");
        Assert.False(dolphin.PointsAt(Program));
        dolphin.Set(Program, on: true);
        Assert.Equal("the plugin of a newer build", File.ReadAllText(dolphin.PluginFile));
        Assert.True(dolphin.PointsAt(Program));

        File.Delete(dolphin.LoginScript);
        Assert.False(dolphin.PointsAt(Program));
    }

    [Theory]
    [InlineData("6.7.3", true, true, "Qt older than the plugin's")]
    [InlineData(null, true, true, "no Qt 6")]
    [InlineData("6.10.1", false, true, "no Plasma 6 KIO")]
    [InlineData("6.10.1", true, false, "a build without the plugin")]
    public void Where_the_marks_cannot_load_only_the_menu_is_written_and_an_earlier_build_s_plugin_taken_out(string? qt, bool kio, bool plugin, string why)
    {
        var dolphin = With(qt, kio, plugin);
        Assert.False(dolphin.MarksAvailable, why);

        // What a build that could load the marks wrote here before: out of date, and taken out at the next start.
        Directory.CreateDirectory(Path.GetDirectoryName(dolphin.PluginFile)!);
        File.WriteAllText(dolphin.PluginFile, "an earlier build's plugin");
        Directory.CreateDirectory(Path.GetDirectoryName(dolphin.LoginScript)!);
        File.WriteAllText(dolphin.LoginScript, DolphinExtension.LoginScriptText(dolphin.PluginFolder));
        dolphin.Set(Program, on: true);
        File.WriteAllText(dolphin.PluginFile, "an earlier build's plugin");
        Assert.False(dolphin.PointsAt(Program), why);

        dolphin.Set(Program, on: true);
        Assert.True(dolphin.IsOn);
        Assert.False(File.Exists(dolphin.PluginFile), why);
        Assert.False(File.Exists(dolphin.LoginScript), why);
        Assert.True(dolphin.PointsAt(Program));
    }

    [Fact]
    public void The_newest_Qt_of_the_system_s_is_the_one_that_counts()
    {
        var dolphin = With("6.8.2");
        File.WriteAllText(Path.Combine(SystemLibraries, "libQt6Core.so.6.11.0"), string.Empty);
        File.WriteAllText(Path.Combine(SystemLibraries, "libQt6Core.so.6.bak"), string.Empty);

        Assert.Equal(new Version(6, 11, 0), dolphin.SystemQt());
        Assert.True(dolphin.MarksAvailable);
    }

    [Theory]
    [InlineData(null, "{plugins}")]
    [InlineData("", "{plugins}")]
    [InlineData("/usr/lib/qt6/plugins", "/usr/lib/qt6/plugins:{plugins}")]
    [InlineData("/opt/a:{plugins}:/opt/b", "/opt/a:{plugins}:/opt/b")]
    public void The_login_script_puts_the_plugin_folder_on_Qt_s_path_once_whatever_is_there(string? before, string after)
    {
        // A folder with a space and a quote in its name, as sh reads it back.
        var plugins = Path.Combine(_home, "it's here", "plugins");
        var script = Path.Combine(_home, "script.sh");
        Directory.CreateDirectory(_home);
        File.WriteAllText(script, DolphinExtension.LoginScriptText(plugins));

        var start = new ProcessStartInfo("/bin/sh", ["-c", ". \"$1\"; printf '%s|%s' \"$QT_PLUGIN_PATH\" \"${dadrive_plugins-unset}\"", "sh", script])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment.Remove("QT_PLUGIN_PATH");
        if (before is not null)
        {
            start.Environment["QT_PLUGIN_PATH"] = before.Replace("{plugins}", plugins, StringComparison.Ordinal);
        }

        using var sh = Process.Start(start)!;
        var output = sh.StandardOutput.ReadToEnd();
        Assert.True(sh.WaitForExit(10_000));
        Assert.Equal(0, sh.ExitCode);
        Assert.Equal(after.Replace("{plugins}", plugins, StringComparison.Ordinal) + "|unset", output);
    }

    [Fact]
    public void The_session_has_the_plugins_once_Plasma_has_run_the_script()
    {
        Assert.False(With().SessionHasPlugins());
        Assert.False(With(environment: _ => "/usr/lib/qt6/plugins").SessionHasPlugins());
        var told = With(environment: name => name == "QT_PLUGIN_PATH" ? Path.Combine(_home, ".local", "lib", "qt6", "plugins") + ":/usr/lib/qt6/plugins" : null);
        Assert.True(told.SessionHasPlugins());

        // Only Plasma runs the script: Dolphin on another desktop has the menu, not the marks.
        Assert.True(With(environment: name => name == "XDG_CURRENT_DESKTOP" ? "KDE" : null).IsPlasmaSession);
        Assert.False(With(environment: name => name == "XDG_CURRENT_DESKTOP" ? "X-Cinnamon" : null).IsPlasmaSession);
        Assert.False(With().IsPlasmaSession);
    }

    [Fact]
    public void It_is_offered_only_where_Dolphin_is()
    {
        Assert.True(DolphinExtension.IsAvailable(path => path.EndsWith("/dolphin", StringComparison.Ordinal)));
        Assert.False(DolphinExtension.IsAvailable(_ => false));
    }

    [Fact]
    public void Turning_it_off_where_it_never_was_is_nothing()
    {
        new DolphinExtension(_home, DataHome, ConfigHome, null, [SystemLibraries]).Set(null, on: false);
        Assert.False(Directory.Exists(_home));
    }
}
