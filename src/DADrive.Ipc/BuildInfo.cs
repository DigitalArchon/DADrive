// SPDX-License-Identifier: GPL-3.0-or-later

using System.Reflection;

namespace DADrive.Ipc;

/// <summary>Which build this is: the app and the service are built together, and must be of the same build.</summary>
public static class BuildInfo
{
    /// <summary>The version and the commit it was built from ("0.1.0+abc123..."): the same in both halves of one build.</summary>
    public static string Version { get; } =
        typeof(BuildInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
}
