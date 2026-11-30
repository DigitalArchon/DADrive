// SPDX-License-Identifier: GPL-3.0-or-later

using Avalonia;
using DADrive.App;

AppBuilder.Configure<App>()
    .UsePlatformDetect()
    .WithInterFont()
    .StartWithClassicDesktopLifetime(args);

internal static partial class Program;
