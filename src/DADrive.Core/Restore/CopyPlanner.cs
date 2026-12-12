// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Journal;
using DADrive.Sync.Linux.FileSystem.Client;

namespace DADrive.Core.Restore;

/// <summary>A file of a sync folder as it was at a moment, to be brought into a copy of the folder.</summary>
/// <param name="Relative">Where it was in the sync folder then, and so where it goes in the copy.</param>
/// <param name="RevisionId">The version it had then.</param>
/// <param name="Size">Its size then, as the history saw it; null if not known.</param>
/// <param name="LastWriteTimeUtc">When it was last changed then, as the history saw it; null if not known.</param>
internal sealed record CopyFile(string Id, string Relative, string RevisionId, long? Size, DateTime? LastWriteTimeUtc);

/// <summary>What a copy of a sync folder as it was at a moment holds, from the Drive history.</summary>
/// <param name="Folders">The folders in it, by their paths in it, each after the one it is in.</param>
/// <param name="Files">The files in it.</param>
/// <param name="LeftOut">
/// What the history knew was there, and the copy leaves out, by path with the reason: names this computer cannot hold,
/// two items of one name in a folder, a folder too deep, a file whose version then the history did not see.
/// </param>
/// <param name="Complete">The history knew everything in the folder at that moment.</param>
/// <param name="NotWhole">
/// The folders (by their paths in the copy; "" for its own) of which the history does not know everything at that
/// moment, or of which something is left out: what the plan does not have in them is not known to have been absent.
/// A copy taken up again leaves what an earlier run brought into such a folder where it is; elsewhere, what the plan
/// no longer has was not there then, and goes to the Trash (see <see cref="Backend.FolderDownload.Plan.IsGone"/>).
/// </param>
internal sealed record CopyPlan(IReadOnlyList<string> Folders, IReadOnlyList<CopyFile> Files, IReadOnlyList<(string Path, string Why)> LeftOut, bool Complete, IReadOnlySet<string> NotWhole)
{
    /// <summary>How much the files were then, as far as the history knows their sizes.</summary>
    public long Bytes => Files.Aggregate(0L, (sum, f) => f.Size is > 0 and var size ? (sum > long.MaxValue - size ? long.MaxValue : sum + size) : sum);
}

/// <summary>
/// Works out what a copy of a sync folder as it was at a moment holds: what the Drive history knew was in it then,
/// every folder and every file at the version it had. Unlike putting the folder back (<see cref="RestorePlanner"/>),
/// nothing on the Drive is looked at or changed for it: what is there now does not matter.
/// </summary>
internal static class CopyPlanner
{
    /// <summary>The deepest a folder in the copy may be, as for a folder downloaded from the Drive page.</summary>
    public const int Deepest = 100;

    /// <summary>The name of the file that marks an encrypted folder: it holds nothing of the user's, and is not copied.</summary>
    private static readonly string HeaderName = DADrive.Encryption.FolderHeader.FileName;

    /// <param name="leaveAlone">Items never copied, with what is below them (DA Drive's own, such as the folder of change records).</param>
    /// <param name="cancellationToken">Looked at as the folder is gone through: a look that was stopped ends there.</param>
    /// <exception cref="DADrive.Ipc.ServiceException">The folder held more items then than one copy takes (<see cref="Backend.FolderDownload.MostItems"/>).</exception>
    public static CopyPlan Plan(JournalView view, string rootId, Func<string, string?, string, bool>? leaveAlone = null, CancellationToken cancellationToken = default)
    {
        var doubtful = new List<(string Path, JournalNode Node)>();
        var tree = view.TreeOf(rootId, doubtful, cancellationToken);

        // As for a folder downloaded from the Drive page, whose own listing stops there: a plan handed to the
        // download whole was never counted (review of the changes since 1.0.0-beta.3, performance finding 3).
        if (tree.Count > Backend.FolderDownload.MostItems)
        {
            throw new DADrive.Ipc.ServiceException($"This folder held more than {Backend.FolderDownload.MostItems:N0} items at that moment: too many to copy in one go.");
        }

        var gone = 0;
        var folders = new List<string>();
        var files = new List<CopyFile>();
        var leftOut = new List<(string Path, string Why)>();
        var dropped = new HashSet<string>(StringComparer.Ordinal);
        var depth = new Dictionary<string, int>(StringComparer.Ordinal) { [rootId] = 0 };

        foreach (var (path, _) in doubtful)
        {
            leftOut.Add((path, "two items had this name in one folder, or a name that is not one: it cannot be told which was where"));
        }

        // From the top down: each folder comes after the one it is in.
        foreach (var (path, node) in tree.OrderBy(p => p.Key.Count(c => c == '/')).ThenBy(p => p.Key, StringComparer.Ordinal))
        {
            if ((++gone & 0x3FF) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (node.ParentId is not { } parent || dropped.Contains(parent))
            {
                dropped.Add(node.Id);
                continue;
            }

            if (leaveAlone?.Invoke(node.Id, parent, node.Name) == true || (!node.IsFolder && node.Name == HeaderName))
            {
                dropped.Add(node.Id);
                continue;
            }

            if (!NameValidator.IsValid(node.Name))
            {
                leftOut.Add((path, "its name cannot be used on this computer"));
                dropped.Add(node.Id);
                continue;
            }

            var level = depth.GetValueOrDefault(parent) + 1;
            if (node.IsFolder)
            {
                if (level > Deepest)
                {
                    leftOut.Add((path, $"it lies more than {Deepest} folders deep"));
                    dropped.Add(node.Id);
                    continue;
                }

                depth[node.Id] = level;
                folders.Add(path);
                continue;
            }

            if (node.RevisionId is not { Length: > 0 } revision)
            {
                leftOut.Add((path, "the Drive history did not see which version it had then"));
                continue;
            }

            files.Add(new CopyFile(node.Id, path, revision, node.Size, node.LastWriteTimeUtc));
        }

        // As for putting back: every folder in it listed, with nothing missed since.
        var complete = doubtful.Count == 0 && view.KnownFolders.Contains(rootId) && tree.Values.Where(n => n.IsFolder).All(n => view.KnownFolders.Contains(n.Id));

        // Where the plan is not all there was: the folder of each item left out (its place is not known, or it could
        // not be taken), and each folder the history had not seen whole.
        var notWhole = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, _) in leftOut)
        {
            notWhole.Add(FolderOf(path));
        }

        if (!view.KnownFolders.Contains(rootId))
        {
            notWhole.Add(string.Empty);
        }

        foreach (var (path, node) in tree)
        {
            if (node.IsFolder && !view.KnownFolders.Contains(node.Id))
            {
                notWhole.Add(path);
            }
        }

        return new CopyPlan(folders, files, leftOut, complete, notWhole);
    }

    private static string FolderOf(string path) => path.LastIndexOf('/') is >= 0 and var at ? path[..at] : string.Empty;
}
