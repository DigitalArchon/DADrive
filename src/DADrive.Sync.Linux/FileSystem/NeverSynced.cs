// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>
/// Finds what, inside a local folder, sync never carried to the Drive: a folder removed from the Drive goes to the
/// desktop Trash whole, and what is not on the Drive must not go along unseen, to be destroyed when the Trash is
/// emptied.
/// </summary>
internal static class NeverSynced
{
    /// <summary>The words for the refusal; DA Drive shows them as they are.</summary>
    public const string Refusal =
        "This folder holds things that were never on the Drive (another disk, a link, a special file, a name that is not valid text, or a temporary file); it stays here until they are moved out";

    /// <summary>
    /// Walks the folder (never following a link, never into another file system or btrfs subvolume) and returns what
    /// the first thing found that sync leaves out is, or null if everything in it is synced.
    /// </summary>
    /// <param name="folder">The folder, open for listing.</param>
    /// <param name="device">The device of the folder it is in: anything on another is not synced.</param>
    public static string? FindIn(SafeFd folder, ulong device, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        string? found = null;
        var names = LinuxFs.ReadNames(folder, () => found ??= "a name that is not valid text");
        if (found is not null)
        {
            return found;
        }

        foreach (var name in names)
        {
            if (!LinuxFs.TryDescribeAt(folder.Value, name, out var entry, idOnlyOnDevice: device))
            {
                // Gone since it was listed.
                continue;
            }

            if (entry.Device != device || entry.MountRoot)
            {
                // A mount at a folder inside, a bind mount of a folder of the same disk included: what is in it is not
                // this folder's, and goes nowhere with it.
                return "another disk or file system";
            }

            if (entry.Kind == NodeKind.Other)
            {
                return "a link or a special file";
            }

            if (IsLeftOutByTheEngine(name, entry.Kind == NodeKind.Directory))
            {
                return "a temporary file";
            }

            if (entry.Kind == NodeKind.Directory)
            {
                if (!LinuxFs.CanList(folder.Value, name))
                {
                    return "a folder that cannot be read";
                }

                using var inner = LinuxFs.OpenDirectory(folder.Value, name);
                if (FindIn(inner, device, cancellationToken) is { } below)
                {
                    return below;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The names Proton's engine leaves out on its own, as its <c>ItemExclusionFilter</c> does: temporary files of
    /// browsers, office programs and other sync apps. (A test checks the two agree.)
    /// </summary>
    public static bool IsLeftOutByTheEngine(string name, bool isFolder)
    {
        if (isFolder)
        {
            return name.Equals(".tmp.driveupload", StringComparison.OrdinalIgnoreCase) || name.Equals(".tmp.drivedownload", StringComparison.OrdinalIgnoreCase);
        }

        return (name.StartsWith('~') && name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            || name.StartsWith("~$", StringComparison.Ordinal)
            || name.StartsWith(".~", StringComparison.Ordinal)
            || Path.GetExtension(name).ToLowerInvariant() is ".crdownload" or ".download" or ".partial" or ".part" or ".temp" or ".tmp" or ".~tmp";
    }
}
