// SPDX-License-Identifier: GPL-3.0-or-later

using Stowage.App.Services;

namespace Stowage.App.Tests;

/// <summary>How the app starts the sync service, wherever it is installed.</summary>
public sealed class DaemonLaunchTests
{
    [Fact]
    public void Inside_an_AppImage_the_service_is_started_through_the_AppImage_so_it_outlives_the_window()
    {
        var environment = new Dictionary<string, string>
        {
            ["APPIMAGE"] = "/home/someone/Applications/Stowage-0.1.0-x86_64.AppImage",
            ["APPDIR"] = "/tmp/.mount_StowagXYZ",
        };

        var command = ServiceConnection.FindDaemon(environment.GetValueOrDefault, "/tmp/.mount_StowagXYZ/usr/lib/stowage/app/", _ => true);

        Assert.NotNull(command);
        Assert.Equal("/home/someone/Applications/Stowage-0.1.0-x86_64.AppImage", command.File);
        Assert.Equal(["--daemon"], command.Arguments);
    }

    [Fact]
    public void Outside_an_AppImage_the_service_program_beside_the_app_is_used()
    {
        var command = ServiceConnection.FindDaemon(_ => null, "/opt/stowage/app/", path => path == "/opt/stowage/daemon/stowage-daemon");

        Assert.NotNull(command);
        Assert.Equal("/opt/stowage/daemon/stowage-daemon", command.File);
        Assert.Empty(command.Arguments);
    }

    [Fact]
    public void An_AppImage_variable_left_over_from_elsewhere_is_not_followed()
    {
        // APPIMAGE without APPDIR: the app is not running from that AppImage.
        var environment = new Dictionary<string, string> { ["APPIMAGE"] = "/somewhere/Other.AppImage" };

        var command = ServiceConnection.FindDaemon(environment.GetValueOrDefault, "/opt/stowage/app/", path => path == "/opt/stowage/daemon/stowage-daemon");

        Assert.Equal("/opt/stowage/daemon/stowage-daemon", command?.File);
    }
}
