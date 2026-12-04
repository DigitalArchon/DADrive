// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.App.Services;

namespace DADrive.App.Tests;

/// <summary>DA Drive's menu in Dolphin: a service-menu file written into the user's data folder from Settings.</summary>
public sealed class DolphinMenuTests : IDisposable
{
    private readonly string _dataHome = Path.Combine(Path.GetTempPath(), "dad-dolphin-" + Guid.NewGuid().ToString("N")[..10]);

    public void Dispose()
    {
        if (Directory.Exists(_dataHome))
        {
            Directory.Delete(_dataHome, recursive: true);
        }
    }

    [Fact]
    public void Turned_on_it_writes_a_menu_that_Plasma_runs_for_this_program_and_off_removes_it()
    {
        var menu = new DolphinMenu(_dataHome);
        Assert.False(menu.IsOn);

        // A path that a desktop entry must read back as it is.
        const string program = "/home/jamie/Apps/DA \"Drive\" $1 50%.AppImage";
        menu.Set(program, on: true);
        Assert.True(menu.IsOn);
        Assert.Equal(Path.Combine(_dataHome, "kio", "servicemenus", "dadrive.desktop"), menu.MenuFile);

        // Plasma 6 leaves out a user's service menu that may not be run.
        Assert.True(File.GetUnixFileMode(menu.MenuFile).HasFlag(UnixFileMode.UserExecute));

        var lines = File.ReadAllLines(menu.MenuFile);
        Assert.Contains("Type=Service", lines);
        Assert.Contains("MimeType=all/all;", lines);
        Assert.Contains("X-KDE-Protocols=file", lines);
        Assert.Contains("X-KDE-Submenu=DA Drive", lines);
        Assert.Contains("Actions=show;state;", lines);
        Assert.Contains("Exec=\"/home/jamie/Apps/DA \\\\\"Drive\\\\\" \\\\$1 50%%.AppImage\" show %f", lines);
        Assert.Contains("Exec=\"/home/jamie/Apps/DA \\\\\"Drive\\\\\" \\\\$1 50%%.AppImage\" state --notify %f", lines);

        // With the app's icon, as a file in DA Drive's data folder.
        Assert.Contains("Icon=" + AppIcon.File(_dataHome), lines);
        Assert.True(AppIcon.IsThere(_dataHome));

        // Moved, or its icon gone: written again at the next start.
        Assert.True(menu.PointsAt(program));
        Assert.False(menu.PointsAt("/home/jamie/Downloads/DADrive.AppImage"));
        File.Delete(AppIcon.File(_dataHome));
        Assert.False(menu.PointsAt(program));
        menu.Set(program, on: true);
        Assert.True(menu.PointsAt(program));

        menu.Set(program, on: false);
        Assert.False(menu.IsOn);
        menu.Set(program, on: false);
    }

    [Fact]
    public void It_is_offered_only_where_Dolphin_is()
    {
        Assert.True(DolphinMenu.IsAvailable(path => path.EndsWith("/dolphin", StringComparison.Ordinal)));
        Assert.False(DolphinMenu.IsAvailable(_ => false));
    }

    [Fact]
    public void Turning_it_off_where_it_never_was_is_nothing()
    {
        new DolphinMenu(_dataHome).Set(null, on: false);
        Assert.False(Directory.Exists(_dataHome));
    }
}
