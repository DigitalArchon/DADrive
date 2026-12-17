// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>
/// Finds what, inside a local folder, sync never carried to the Drive: a folder removed from the Drive goes to the
/// desktop Trash whole, and what is not on the Drive must not go along unseen, to be destroyed when the Trash is
/// emptied.
/// </summary>
internal static class NeverSynced
{
    public const string Excluded = "This item stays on this computer because your rules exclude it from sync.";
    public const string FileRefusal = "DA Drive cannot confirm that this local file is safe to remove or replace. It stays here until its contents are checked.";
    public const string MoveNeedsDownload = "The folder moved on Drive. Before it can move here, DA Drive needs to check that everything your rules would exclude is downloaded. Choose Keep on this computer for the folder.";

    /// <summary>The words for the refusal; DA Drive shows them as they are.</summary>
    public const string Refusal =
        "This folder holds things that were never on the Drive (another disk, a link, a special file, a name that is not valid text, an excluded item, or a temporary file); it stays here until they are moved out";

    /// <summary>What is found of a file changed (or made) here since it was last synced.</summary>
    public const string Changed = "a file changed here since it was last synced";

    /// <summary>The words for the refusal when what was found is <see cref="Changed"/>.</summary>
    public const string ChangedRefusal =
        "This folder was removed on the Drive while a file in it was being changed here; it stays here, and the change goes up as its own";

    /// <summary>
    /// Walks the folder (never following a link, never into another file system or btrfs subvolume) and returns what
    /// the first thing found that sync leaves out is, or null if everything in it is synced.
    /// </summary>
    /// <param name="folder">The folder, open for listing.</param>
    /// <param name="device">The device of the folder it is in: anything on another is not synced.</param>
    /// <param name="asSynced">
    /// Whether a file is as it was last synced, given the folder it is in, its name and what it is; null where that cannot
    /// be said. One that is not was saved here since (sync-failure review of 6 December, items 58 and 46): <see cref="Changed"/>.
    /// </param>
    /// <param name="exclude">The folder's own rules (<see cref="WatchingState.Exclude"/>).</param>
    /// <param name="relative">Where <paramref name="folder"/> is, from the sync folder's top: what the rules go by.</param>
    /// <param name="onDemand">
    /// Whether the folder is in the store of a folder with files on demand: a file whose content is not here is then
    /// synced by what it is (it holds nothing of its own).
    /// </param>
    /// <param name="writing">Told the ID of a file found open for writing (<see cref="Writers.Found"/>).</param>
    public static string? FindIn(SafeFd folder, ulong device, CancellationToken cancellationToken, Func<SafeFd, string, NodeStat, bool?>? asSynced = null, bool onDemand = false, Func<string, bool, bool>? exclude = null, string relative = "", Action<long>? writing = null)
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

            var path = relative.Length == 0 ? name : relative + "/" + name;
            if (exclude?.Invoke(path, entry.Kind == NodeKind.Directory) == true)
            {
                return "an item this folder's rules leave out";
            }

            if (IsLeftOutByTheEngine(name, entry.Kind == NodeKind.Directory))
            {
                return "a temporary file";
            }

            if (onDemand && entry.Kind == NodeKind.File)
            {
                entry = OnDemand.OnDemandView.Of(folder.Value, name, entry);
                if (entry.Placeholder.HasFlag(Proton.Drive.Shared.IO.PlaceholderState.Partial) && entry.Placeholder != Proton.Drive.Shared.IO.PlaceholderState.Invalid)
                {
                    continue;
                }

                if (entry.Placeholder == Proton.Drive.Shared.IO.PlaceholderState.Invalid)
                {
                    return "a file DA Drive cannot read the state of";
                }
            }

            if (entry.Kind == NodeKind.File && asSynced?.Invoke(folder, name, entry) == false)
            {
                return Changed;
            }

            // Taken to the Trash with the folder, the program would go on writing into it there, unseen (see Writers).
            if (entry.Kind == NodeKind.File && Writers.At(folder, name) == true)
            {
                writing?.Invoke(entry.Id);

                return Writers.Found;
            }

            if (entry.Kind == NodeKind.Directory)
            {
                if (!LinuxFs.CanList(folder.Value, name))
                {
                    return "a folder that cannot be read";
                }

                using var inner = LinuxFs.OpenDirectory(folder.Value, name);
                if (FindIn(inner, device, cancellationToken, asSynced, onDemand, exclude, path, writing) is { } below)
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
    /// <summary>
    /// Whether Proton's engine leaves an item out by a name on its path, from the sync folder's top: its own name
    /// (<see cref="IsLeftOutByTheEngine"/>), or that of a folder it is in. A rename to such a name takes the item out of
    /// sync as a rule of the user's would (live-readiness review of 16 December, finding 2).
    /// </summary>
    public static bool IsLeftOutByTheEngineAt(string path, bool isFolder)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            if (IsLeftOutByTheEngine(parts[i], isFolder || i < parts.Length - 1))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// As <see cref="IsLeftOutByTheEngineAt"/>, but not for the engine's own temporary files (a download under way,
    /// <see cref="StaleTemporaries"/>): what a user, or a program of theirs, left out by its name.
    /// </summary>
    public static bool IsUsersLeftOutAt(string path, bool isFolder) =>
        IsLeftOutByTheEngineAt(path, isFolder) && !StaleTemporaries.IsNamedAsOne(Path.GetFileName(path));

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
