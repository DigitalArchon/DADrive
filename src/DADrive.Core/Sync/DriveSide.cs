// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Extensions;

namespace DADrive.Core.Sync;

/// <summary>
/// What of a sync folder here is to go to the Trash for it to be brought up to date from the Drive, as the folder is
/// before its engine's first start: every item here that the Drive does not have at that place, and every file whose
/// content was not found to be the Drive's (by the comparison a folder added again gets). Folders on both sides are
/// looked into. What the sync leaves out here is not looked at, and stays: by the user's rules, and by a name the sync
/// engine leaves out by itself (a temporary file's, as "draft.tmp" or "~$report.docx"), which went to the Trash though it
/// never was synced (showstopper review of 17 December).
/// </summary>
internal static class DriveSide
{
    /// <param name="ToTrash">
    /// The items to go to the Trash (a folder with all that is in it), as the sync client found them: by path, file ID,
    /// the folder they are in, and size and time, so that each is moved through the sync client only if it is still
    /// that item, in the sync folder that was set up (its file ID and file system), when its turn comes.
    /// </param>
    /// <param name="Files">How many files that is, those in the folders included: what the user is asked about.</param>
    public sealed record Plan(IReadOnlyList<NodeInfo<long>> ToTrash, int Files);

    /// <param name="onDrive">The Drive's side; none for an encrypted folder, whose content cannot be compared: everything here goes.</param>
    /// <param name="adoption">What the comparison found to be the same on both sides; none, nothing was.</param>
    public static async Task<Plan> PlanAsync(
        IFileSystemClient<long> here,
        string localRoot,
        long localRootId,
        IFileSystemClient<string>? onDrive,
        string remoteRootId,
        Adoption? adoption,
        CancellationToken cancellationToken,
        Func<string, bool, bool>? exclude = null)
    {
        var toTrash = new List<NodeInfo<long>>();
        var files = 0;
        var pending = new Stack<(string Path, long Id, string RemoteId)>();
        pending.Push((localRoot, localRootId, remoteRootId));
        while (pending.TryPop(out var folder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remote = new Dictionary<string, NodeInfo<string>>(StringComparer.Ordinal);
            var held = new HashSet<string>(StringComparer.Ordinal);
            if (onDrive is not null)
            {
                await foreach (var item in onDrive.EnumerateAsync(NodeInfo<string>.Directory().WithId(folder.RemoteId), cancellationToken).ConfigureAwait(false))
                {
                    if (item.IsHeld || item.Id is not { Length: > 0 })
                    {
                        // Not to be read on the Drive: what is here under its name stays, as it is not known to differ.
                        held.Add(item.Name);
                    }
                    else
                    {
                        remote[item.Name] = item;
                    }
                }
            }

            await foreach (var mine in here.EnumerateAsync(NodeInfo<long>.Directory().WithId(folder.Id).WithPath(folder.Path), cancellationToken).ConfigureAwait(false))
            {
                var path = Path.Combine(folder.Path, mine.Name);
                if (held.Contains(mine.Name) || LeftOut(localRoot, path, mine.IsDirectory(), exclude))
                {
                    continue;
                }

                if (remote.TryGetValue(mine.Name, out var theirs) && theirs.IsDirectory() == mine.IsDirectory())
                {
                    if (mine.IsDirectory())
                    {
                        pending.Push((path, mine.Id, theirs.Id!));

                        continue;
                    }

                    if (adoption?.HintFor(mine) is { } version && version != 0)
                    {
                        continue;
                    }
                }

                toTrash.Add(mine.Copy().WithPath(path).WithParentId(folder.Id));
                files += mine.IsDirectory() ? await FilesInAsync(here, localRoot, path, mine.Id, exclude, cancellationToken).ConfigureAwait(false) : 1;
            }
        }

        return new Plan(toTrash, files);
    }

    /// <summary>Whether the sync leaves an item here out: by its name, as the engine does by itself, or by the user's rules.</summary>
    private static bool LeftOut(string localRoot, string path, bool isFolder, Func<string, bool, bool>? exclude) =>
        DADrive.Sync.Linux.FileSystem.NeverSynced.IsLeftOutByTheEngine(Path.GetFileName(path), isFolder)
        || exclude?.Invoke(Path.GetRelativePath(localRoot, path), isFolder) == true;

    /// <summary>How many files a folder here holds, as the sync sees them, all the way down.</summary>
    private static async Task<int> FilesInAsync(IFileSystemClient<long> here, string localRoot, string path, long id, Func<string, bool, bool>? exclude, CancellationToken cancellationToken)
    {
        var files = 0;
        var pending = new Stack<(string Path, long Id)>();
        pending.Push((path, id));
        while (pending.TryPop(out var folder))
        {
            await foreach (var entry in here.EnumerateAsync(NodeInfo<long>.Directory().WithId(folder.Id).WithPath(folder.Path), cancellationToken).ConfigureAwait(false))
            {
                var child = Path.Combine(folder.Path, entry.Name);
                if (LeftOut(localRoot, child, entry.IsDirectory(), exclude)) continue;
                if (entry.IsDirectory())
                {
                    pending.Push((child, entry.Id));
                }
                else
                {
                    files++;
                }
            }
        }

        return files;
    }
}
