// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.App;

/// <summary>
/// <c>dadrive show &lt;path&gt;</c>: opens DA Drive's window on the Drive page, at an item of a sync folder. It is what a
/// file manager's "Show in DA Drive" runs. Started while DA Drive runs, it asks that one to show it, as starting it
/// again always does; otherwise it starts DA Drive with its window open there.
/// </summary>
internal static class ShowCommand
{
    public const string Name = "show";

    /// <summary>What the window is started with, followed by the path.</summary>
    public const string Option = "--show";

    public const string Usage = "Usage: dadrive show <path>   (a file or folder in one of your sync folders)";

    /// <summary>The window's arguments for <c>dadrive show &lt;path&gt;</c>; null if it was not given one path.</summary>
    public static string[]? WindowArguments(string[] arguments)
    {
        if (arguments is not [Name, { Length: > 0 } given])
        {
            return null;
        }

        try
        {
            // A file manager may hand over a file:// address in place of a path. Anything else is a path as it is: a
            // name with a percent sign in it is not an address to be decoded.
            var path = given.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(given, UriKind.Absolute, out var uri) && uri.IsFile
                ? uri.LocalPath
                : Path.GetFullPath(given);

            return [Option, path];
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
