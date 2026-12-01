// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.App.Services;

namespace DADrive.App.Tests;

/// <summary>Starting at login: the entry in the desktop's autostart folder, as desktops read it back.</summary>
public sealed class DesktopSessionTests
{
    [Fact]
    public void The_entry_starts_the_app_in_the_tray_from_the_AppImage_file_not_its_mount()
    {
        var environment = new Dictionary<string, string>
        {
            ["APPIMAGE"] = "/home/someone/Applications/DADrive.AppImage",
            ["APPDIR"] = "/tmp/.mount_DADrivXYZ",
        };

        var program = Autostart.Program(environment.GetValueOrDefault, "/tmp/.mount_DADrivXYZ/usr/lib/dadrive/app/", "/tmp/.mount_DADrivXYZ/usr/lib/dadrive/app/dadrive");

        Assert.Equal("/home/someone/Applications/DADrive.AppImage", program);
        Assert.Contains("Exec=\"/home/someone/Applications/DADrive.AppImage\" --tray\n", Autostart.Entry(program!), StringComparison.Ordinal);
    }

    [Fact]
    public void Outside_an_AppImage_the_entry_starts_the_apps_own_program()
    {
        var program = Autostart.Program(_ => null, "/opt/dadrive/app/", "/opt/dadrive/app/dadrive");

        Assert.Equal("/opt/dadrive/app/dadrive", program);
    }

    /// <summary>A path is read back from an Exec line twice (as a string, then as an argument): each of these survives both.</summary>
    [Theory]
    [InlineData("/home/me/My Apps/DADrive.AppImage", "\"/home/me/My Apps/DADrive.AppImage\"")]
    [InlineData("/home/me/R&D/dadrive", "\"/home/me/R&D/dadrive\"")]
    [InlineData("/home/me/100%/dadrive", "\"/home/me/100%%/dadrive\"")]
    [InlineData("/home/me/a\"b/dadrive", "\"/home/me/a\\\\\"b/dadrive\"")]
    [InlineData("/home/me/$HOME/dadrive", "\"/home/me/\\\\$HOME/dadrive\"")]
    [InlineData("/home/me/back\\slash/dadrive", "\"/home/me/back\\\\\\\\slash/dadrive\"")]
    public void A_path_with_spaces_or_special_characters_is_quoted_as_a_desktop_entry_wants(string path, string quoted)
    {
        Assert.Equal(quoted, Autostart.Quote(path));
    }

    [Fact]
    public void Turning_it_on_writes_the_entry_and_off_removes_it()
    {
        var entry = Path.Combine(TestSetup.Folder, "own", "autostart", "dadrive.desktop");

        Autostart.Set(entry, "/opt/dadrive/app/dadrive", on: true);
        Assert.True(Autostart.IsOn(entry));
        Assert.StartsWith("[Desktop Entry]\n", File.ReadAllText(entry), StringComparison.Ordinal);

        Autostart.Set(entry, "/opt/dadrive/app/dadrive", on: false);
        Assert.False(Autostart.IsOn(entry));
    }
}
