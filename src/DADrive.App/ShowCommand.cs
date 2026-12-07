// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.App;

/// <summary>
/// <c>dadrive show &lt;path&gt;</c>: opens DA Drive's window on the Drive page, at an item of a sync folder. It is what a
/// file manager's "Show in DA Drive" runs. Started while DA Drive runs, it asks that one to show it, as starting it
/// again always does; otherwise it starts DA Drive with its window open there. <c>dadrive share &lt;path&gt;</c> (a file
/// manager's "Share…") does the same, and opens the item's share box; <c>dadrive copy-link &lt;path&gt;</c> (its "Copy
/// link") opens the share box too, makes a link if the item has none, and copies it.
/// </summary>
internal static class ShowCommand
{
    public const string Name = "show";

    public const string ShareName = "share";

    public const string CopyLinkName = "copy-link";

    /// <summary>What the window is started with, followed by the path.</summary>
    public const string Option = "--show";

    /// <summary>What the window is started with for <c>dadrive share</c>, followed by the path.</summary>
    public const string ShareOption = "--share";

    /// <summary>What the window is started with for <c>dadrive copy-link</c>, followed by the path.</summary>
    public const string CopyLinkOption = "--copy-link";

    public const string Usage = "Usage: dadrive show <path>, dadrive share <path> or dadrive copy-link <path>   (a file or folder in one of your sync folders)";

    /// <summary>The window's arguments for <c>dadrive show|share|copy-link &lt;path&gt;</c>; null if it was not given one path.</summary>
    public static string[]? WindowArguments(string[] arguments)
    {
        if (arguments is not [Name or ShareName or CopyLinkName, { Length: > 0 } given])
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

            return [arguments[0] switch { ShareName => ShareOption, CopyLinkName => CopyLinkOption, _ => Option }, path];
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}

/// <summary>
/// What a second start of DA Drive asks the one running to show: an item by its path (or just the window), and whether to
/// open its share box. <paramref name="Version"/> is the build of the one starting: a running one of another build makes
/// way for it instead (see <see cref="DADrive.App.Services.DesktopInstance"/>).
/// </summary>
internal sealed record ShowRequest(string? Path, bool Share, bool CopyLink = false, string? Version = null);
