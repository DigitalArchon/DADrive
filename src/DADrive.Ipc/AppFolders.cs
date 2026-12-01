// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Ipc;

/// <summary>The name of DA Drive's own folders (settings, data, socket, logs), the same for the app and the service.</summary>
public static class AppFolders
{
    /// <summary>
    /// "dadrive"; for the stand-in Drive (<c>DADRIVE_BACKEND=test</c>), "dadrive-test", so that trying it never
    /// touches a real setup: its sign-in, sync folders and records stay apart, and the app finds the stand-in's service.
    /// </summary>
    public static string Name => Environment.GetEnvironmentVariable("DADRIVE_BACKEND") == "test" ? "dadrive-test" : "dadrive";
}
