// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.CompilerServices;
using DADrive.App.ViewModels;

namespace DADrive.App.Tests;

/// <summary>Set before any test runs: nothing the app writes for the user's desktop lands in the real one.</summary>
internal static class TestSetup
{
    public static string Folder { get; } = Path.Combine(Path.GetTempPath(), "dadrive-app-tests-" + Guid.NewGuid().ToString("N")[..10]);

    [ModuleInitializer]
    internal static void Initialize()
    {
        SettingsViewModel.AutostartEntry = Path.Combine(Folder, "autostart", "dadrive.desktop");
        SettingsViewModel.DesktopDataHome = Path.Combine(Folder, "data");
    }
}
