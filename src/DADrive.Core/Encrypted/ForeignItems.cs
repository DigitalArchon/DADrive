// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core.Encrypted;

/// <summary>An item in an encrypted folder that DA Drive did not make for it, as the Drive has it.</summary>
/// <param name="OnDrive">Its details as Proton's client gives them, below the encryption.</param>
/// <param name="Folder">The encrypted folder it is in.</param>
/// <param name="Name">Its name: in plain if it is one DA Drive encrypted (its size is then what is not ours), else as on the Drive.</param>
internal sealed record ForeignItem(NodeInfo<string> OnDrive, EncryptedFolder Folder, string Name, ForeignReason Reason)
{
    public string Id => OnDrive.Id!;

    public bool IsFolder => OnDrive.Attributes.HasFlag(FileAttributes.Directory);
}

/// <summary>What taking a folder into its encrypted folder would take, counted on the Drive before the user is asked.</summary>
/// <param name="TooMany">It holds more than is taken in one go: it is not taken in at all.</param>
internal sealed record ForeignSurvey(int Files, int Folders, long Bytes, bool TooMany);

/// <summary>How taking an item into its encrypted folder went.</summary>
/// <param name="Taken">The items now in the folder, encrypted, with the ones that were not in the Drive's trash.</param>
/// <param name="Left">The items left where and as they were.</param>
internal sealed record TakenIn(int Taken, int Left);

/// <summary>
/// What can be done about an item that is in an encrypted folder but was not made by DA Drive for it: uploaded or
/// renamed in Proton's web app, most often. Such an item is never synced, and everything else DA Drive does refuses it
/// (the layer shows it held). Here it is handled as what it is, an item of Proton's own kind, through Proton's client
/// below the encryption: read as it is, moved out, trashed, or taken into the folder properly.
/// </summary>
/// <remarks>
/// <para>Every request first makes sure of what the item is, from the Drive, at that moment: in an encrypted folder
/// this computer can open, and not an item that folder's key made. Anything else is refused, so nothing of DA Drive's
/// own is ever read or moved around the encryption this way.</para>
/// <para>Proton's own checks (decryption, signatures) hold as for any item: one that fails them has no name here
/// either, and is not handled at all.</para>
/// <para>Taking an item in is the user's own decision to let it into the folder, and so on to every computer that
/// syncs it. It is asked for with the item's name shown, never done unasked.</para>
/// </remarks>
/// <param name="drive">Proton's client as it is, below the encryption.</param>
/// <param name="folders">Which encrypted folder an item is in.</param>
internal sealed class ForeignItems(IFileSystemClient<string> drive, IEncryptedFolders folders, string driveRootId)
{
    /// <summary>
    /// The deepest tree taken in, and the most items of one: a folder beyond either is not taken in at all. Every item
    /// taken in is one the server chose, and every name taken in is one the server learns the encrypted form of: the
    /// user's one yes is not to cover more than they can be shown the size of.
    /// </summary>
    private const int DeepestTaken = 32;
    internal const int MostTaken = 2000;

    /// <summary>Marks, for the Drive page's listing, an item whose name is DA Drive's and whose content is not.</summary>
    internal const string ContentNotOursMark = "\0content-not-ours";

    private const string OwnNameText = "By its name this is one of DA Drive's own files, but what is on the Drive under it is not what DA Drive put there. It is not taken into the folder or moved: download it as it is, or move it to the trash.";

    /// <summary>The name to show for an item not made by DA Drive.</summary>
    internal static string NameOf(NodeInfo<string> onDrive, EncryptedFolder folder) =>
        !folder.Locked && folder.Names.TryDecrypt(onDrive.Name, out var plain) ? plain : onDrive.Name;

    /// <summary>The item, if it is what this is for.</summary>
    /// <exception cref="ServiceException">It is not: said in words.</exception>
    public async Task<ForeignItem> FindAsync(string id, CancellationToken cancellationToken)
    {
        var onDrive = await ProtonDriveBrowser.CurrentAsync(drive, id, cancellationToken).ConfigureAwait(false);
        if (onDrive.IsHeld || onDrive.Id is not { Length: > 0 })
        {
            throw new HeldItemException();
        }

        var folder = id == driveRootId || folders.IsRoot(id) ? null : await folders.OfItemAsync(id, onDrive.ParentId, toChange: true, cancellationToken).ConfigureAwait(false);
        if (folder is null)
        {
            throw new ServiceException("This item is not in an encrypted folder: it is handled like any other.");
        }

        if (folder.Locked)
        {
            throw EncryptedFileSystemClient.LockedHere(id);
        }

        if (EncryptedFileSystemClient.ToPlain(onDrive, folder, out var reason) is not null)
        {
            throw new ServiceException("This item was made by DA Drive for its encrypted folder: it is handled like any other.");
        }

        // The folder's own header file: its name does not decrypt (it is plain on purpose), which makes it look like an
        // item DA Drive did not make. It is DA Drive's own, and is not trashed, moved out or taken in as one.
        if (onDrive.ParentId == folder.RootId && string.Equals(onDrive.Name, DADrive.Encryption.FolderHeader.FileName, StringComparison.Ordinal) && !onDrive.Attributes.HasFlag(FileAttributes.Directory))
        {
            throw new ServiceException("That is the encrypted folder's own header file: it stays where it is.");
        }

        return new ForeignItem(onDrive, folder, NameOf(onDrive, folder), reason);
    }

    /// <summary>
    /// What to show of an item that was counted as not DA Drive's: where it is, and its name. Also for one whose name
    /// is DA Drive's and whose content is not (which <see cref="FindAsync"/> takes for DA Drive's own). Null if it is
    /// in no encrypted folder this computer can open.
    /// </summary>
    public async Task<(string ParentId, string Name, bool IsFolder, bool OwnName)?> ShownAsync(string id, CancellationToken cancellationToken)
    {
        var onDrive = await ProtonDriveBrowser.CurrentAsync(drive, id, cancellationToken).ConfigureAwait(false);
        if (onDrive.IsHeld || onDrive.ParentId is not { Length: > 0 } parentId || id == driveRootId || folders.IsRoot(id))
        {
            return null;
        }

        return await folders.OfItemAsync(id, parentId, toChange: false, cancellationToken).ConfigureAwait(false) is { Locked: false } folder
            ? (parentId, NameOf(onDrive, folder), onDrive.Attributes.HasFlag(FileAttributes.Directory), folder.Names.TryDecrypt(onDrive.Name, out _))
            : null;
    }

    /// <summary>Downloads the file as Proton has it, to a local path that does not exist yet.</summary>
    public async Task<string> DownloadAsync(string id, string localFilePath, IProgress<double>? progress, CancellationToken cancellationToken, Action<string>? named = null)
    {
        var item = await FindAsync(id, cancellationToken).ConfigureAwait(false);
        if (item.IsFolder)
        {
            throw new ServiceException("A folder cannot be downloaded here.");
        }

        return await ProtonDriveBrowser.DownloadToAsync(drive, item.OnDrive, localFilePath, progress, cancellationToken, named).ConfigureAwait(false);
    }

    /// <summary>Moves the item to the Drive's trash, from where it can be restored.</summary>
    public async Task<ForeignItem> TrashAsync(string id, CancellationToken cancellationToken)
    {
        var item = await FindAsync(id, cancellationToken).ConfigureAwait(false);
        await drive.DeleteAsync(item.OnDrive, cancellationToken).ConfigureAwait(false);

        return item;
    }

    /// <summary>The most items a folder to be moved out is looked through for the header's name.</summary>
    private const int MostChildrenLookedAt = 10_000;

    /// <summary>The deepest a folder is looked through before it is moved out: far deeper than a real one goes.</summary>
    private const int MostDepthLookedAt = 100;

    /// <summary>Moves the item, as it is, to a folder that is not encrypted.</summary>
    public async Task<ForeignItem> MoveOutAsync(string id, string newParentId, CancellationToken cancellationToken)
    {
        var item = await FindAsync(id, cancellationToken).ConfigureAwait(false);
        if (item.Reason != ForeignReason.Name)
        {
            throw new ServiceException(OwnNameText);
        }

        // A file with the header's name, put into a folder below the top of an encrypted folder in the web app, is an
        // item DA Drive did not make like any other. Moved out as it is, it would mark the plain folder it lands in as
        // an encrypted one for every computer.
        if (string.Equals(item.OnDrive.Name, DADrive.Encryption.FolderHeader.FileName, StringComparison.Ordinal))
        {
            throw new ServiceException($"\"{DADrive.Encryption.FolderHeader.FileName}\" is the name of the file that marks an encrypted folder: moved out under it, this file would make the folder it lands in look like one. Download it if you want what is in it, or move it to the trash.");
        }

        // The same for a folder with such a file anywhere in it: moved out, the folder it is in would be an encrypted
        // folder inside a plain one, for every computer. Looked for at every depth (only its top was: one in a folder
        // below went through).
        if (item.IsFolder)
        {
            var looked = 0;
            var folders = new Queue<(NodeInfo<string> Folder, int Depth)>([(item.OnDrive, 0)]);
            while (folders.TryDequeue(out var next))
            {
                await foreach (var child in drive.EnumerateAsync(next.Folder, cancellationToken).ConfigureAwait(false))
                {
                    if (string.Equals(child.Name, DADrive.Encryption.FolderHeader.FileName, StringComparison.Ordinal))
                    {
                        throw new ServiceException($"This folder, or a folder in it, holds a file called \"{DADrive.Encryption.FolderHeader.FileName}\", the name of the file that marks an encrypted folder: moved out, the folder it is in would look like one. Move that file to the trash first, or download what you want of the folder.");
                    }

                    if (++looked > MostChildrenLookedAt)
                    {
                        throw new ServiceException("This folder holds too many items to be looked through before it is moved out. Move what is in it out in parts.");
                    }

                    if (child.Attributes.HasFlag(FileAttributes.Directory))
                    {
                        if (next.Depth + 1 > MostDepthLookedAt)
                        {
                            throw new ServiceException("This folder holds folders too deep to be looked through before it is moved out. Move what is in it out in parts.");
                        }

                        folders.Enqueue((child, next.Depth + 1));
                    }
                }
            }
        }

        if (newParentId != driveRootId && await folders.OfChildrenAsync(newParentId, toChange: true, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw new ServiceException("Choose a folder that is not encrypted. Inside an encrypted folder this item would still be one DA Drive did not make; to have it encrypted there, choose Encrypt into this folder.");
        }

        await drive.MoveAsync(item.OnDrive, NodeInfo<string>.Empty().WithParentId(newParentId).WithName(item.OnDrive.Name), cancellationToken).ConfigureAwait(false);

        return item;
    }

    /// <summary>
    /// The folders from the top of the Drive down to a folder, each with the name to show for it: in plain where it
    /// is one an encrypted folder's key made, else as it is on the Drive.
    /// </summary>
    public async Task<IReadOnlyList<(string Id, string Name)>> PathToAsync(string folderId, CancellationToken cancellationToken, string? computerRoot = null)
    {
        var up = new List<(string Id, string Name)>();
        for (var current = folderId; current != (computerRoot ?? driveRootId);)
        {
            if (up.Count >= 256)
            {
                throw new ServiceException("Where this folder is on the Drive could not be made out.");
            }

            var info = await ProtonDriveBrowser.CurrentAsync(drive, current, cancellationToken).ConfigureAwait(false);
            if (info.ParentId is not { Length: > 0 } parent || !info.Attributes.HasFlag(FileAttributes.Directory))
            {
                throw new ServiceException("Where this folder is on the Drive could not be made out.");
            }

            up.Add((current, info.Name));
            current = parent;
        }

        up.Reverse();
        var folder = folderId == (computerRoot ?? driveRootId) ? null : await folders.OfChildrenAsync(folderId, toChange: false, cancellationToken).ConfigureAwait(false);
        if (folder is null || folder.Locked)
        {
            return up;
        }

        // Below the encrypted folder itself (whose own name is plain) the names are the folder's to read.
        var below = false;
        for (var i = 0; i < up.Count; i++)
        {
            if (below && folder.Names.TryDecrypt(up[i].Name, out var plain))
            {
                up[i] = (up[i].Id, plain);
            }

            below |= up[i].Id == folder.RootId;
        }

        return up;
    }

    /// <summary>
    /// What taking the item in would take: itself if it is a file, everything in it if it is a folder, counted on the
    /// Drive now. The user is shown this before being asked, and what is taken in is held to it.
    /// </summary>
    public async Task<ForeignSurvey> SurveyAsync(string id, CancellationToken cancellationToken)
    {
        var item = await FindAsync(id, cancellationToken).ConfigureAwait(false);

        return Count(await SurveyedAsync(item, cancellationToken).ConfigureAwait(false));
    }

    private sealed record Surveyed(NodeInfo<string> OnDrive, List<Surveyed> Children, bool TooMany);

    private static ForeignSurvey Count(Surveyed top)
    {
        var (files, folders, bytes, tooMany) = (0, 0, 0L, top.TooMany);
        var pending = new Stack<Surveyed>([top]);
        while (pending.TryPop(out var node))
        {
            tooMany |= node.TooMany;
            if (node.OnDrive.Attributes.HasFlag(FileAttributes.Directory))
            {
                folders++;
                node.Children.ForEach(pending.Push);
            }
            else
            {
                files++;
                bytes += Math.Max(0, node.OnDrive.Size);
            }
        }

        return new ForeignSurvey(files, folders, bytes, tooMany);
    }

    private async Task<Surveyed> SurveyedAsync(ForeignItem item, CancellationToken cancellationToken)
    {
        var budget = new Budget();
        budget.Take();

        return await SurveyedAsync(item.OnDrive, budget, depth: 0, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Surveyed> SurveyedAsync(NodeInfo<string> onDrive, Budget budget, int depth, CancellationToken cancellationToken)
    {
        var children = new List<Surveyed>();
        if (!onDrive.Attributes.HasFlag(FileAttributes.Directory))
        {
            return new Surveyed(onDrive, children, TooMany: false);
        }

        if (depth >= DeepestTaken)
        {
            return new Surveyed(onDrive, children, TooMany: true);
        }

        var tooMany = false;
        await foreach (var child in drive.EnumerateAsync(onDrive, cancellationToken).ConfigureAwait(false))
        {
            if (!budget.Take())
            {
                tooMany = true;
                break;
            }

            children.Add(await SurveyedAsync(child, budget, depth + 1, cancellationToken).ConfigureAwait(false));
        }

        return new Surveyed(onDrive, children, tooMany || children.Any(c => c.TooMany));
    }

    /// <summary>
    /// Takes the item into its encrypted folder: what it holds is read as Proton has it, put where it is under its
    /// name, encrypted (through <paramref name="browser"/>, as anything put there from the Drive page is), and only
    /// then is the one that was not encrypted moved to the Drive's trash.
    /// </summary>
    /// <remarks>
    /// <para>Only an item whose name is not DA Drive's is taken in. One that has the name of one of the user's own
    /// files with something else under it (a size no encrypted file has) is not: against a Drive that tells the truth
    /// there is no such item to take in, and against one that does not it is how the server's content would come to
    /// stand under the user's own file name on every computer.</para>
    /// <para>What is taken in is what the user was asked about: the name they were shown, and for a folder the files
    /// and folders counted for the question. If the Drive has something else for it by now, nothing is taken in.</para>
    /// <para>A folder is taken in with all that is in it, into a folder of its name: a new one, or DA Drive's own of
    /// that name if there is one (then the two are put together, and nothing in it is written over: an item whose
    /// name is taken there is left where it is). Whatever cannot be taken is left as it was, and counted.</para>
    /// </remarks>
    /// <param name="shownName">The name the user was shown when asked.</param>
    /// <param name="shown">What the user was shown it holds; null for a file.</param>
    /// <param name="workDirectory">A folder of DA Drive's own for the content on its way; each file is removed from it as soon as it has gone up.</param>
    public async Task<TakenIn> TakeInAsync(IDriveBrowser browser, string id, string shownName, ForeignSurvey? shown, string workDirectory, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        const string Changed = "This item is not what you were shown any more: the Drive now has something else for it. Nothing was taken in. Look at it again on the Drive page.";
        var item = await FindAsync(id, cancellationToken).ConfigureAwait(false);
        if (item.Reason != ForeignReason.Name)
        {
            throw new ServiceException(OwnNameText);
        }

        if (item.Name != shownName)
        {
            throw new ServiceException(Changed);
        }

        if (item.OnDrive.ParentId is not { Length: > 0 } parentId)
        {
            throw new ServiceException("Where this item is on the Drive could not be made out.");
        }

        // Put where it is: that place must itself be DA Drive's, or the item would be as lost to syncing as before.
        if (parentId != item.Folder.RootId)
        {
            var parent = await ProtonDriveBrowser.CurrentAsync(drive, parentId, cancellationToken).ConfigureAwait(false);
            if (EncryptedFileSystemClient.ToPlain(parent, item.Folder, out _) is null)
            {
                throw new ServiceException("This item is inside a folder that DA Drive did not make either. Encrypt that folder into the encrypted folder: what is in it goes with it.");
            }
        }

        if (!DADrive.Encryption.NameCipher.CanEncrypt(item.Name))
        {
            throw new ServiceException("Its name is longer than an encrypted folder can hold. Rename it in Proton's web app first, or move it out.");
        }

        var ours = await OursInAsync(browser, parentId, cancellationToken).ConfigureAwait(false);
        if (!item.IsFolder)
        {
            if (ours.ContainsKey(item.Name))
            {
                throw new ServiceException($"There is already something called \"{item.Name}\" in that folder, encrypted. Rename or remove one of the two first.");
            }

            await TakeFileAsync(browser, item.OnDrive, item.Name, parentId, workDirectory, progress, cancellationToken).ConfigureAwait(false);

            return new TakenIn(1, 0);
        }

        if (ours.TryGetValue(item.Name, out var existing) && !existing.IsFolder)
        {
            throw new ServiceException($"There is already a file called \"{item.Name}\" in that folder, encrypted. Rename or remove one of the two first.");
        }

        // Counted again, now: what is taken in is this, item for item, and it must be what the user was asked about.
        var surveyed = await SurveyedAsync(item, cancellationToken).ConfigureAwait(false);
        var now = Count(surveyed);
        if (now.TooMany)
        {
            throw new ServiceException($"This folder holds more than {MostTaken} items, or folders more than {DeepestTaken} deep: too much to take in on one yes. Move it out of the encrypted folder instead.");
        }

        if (shown is null || now != shown)
        {
            throw new ServiceException(Changed);
        }

        var (taken, left) = await TakeFolderAsync(browser, surveyed, item.Name, parentId, existing?.Id, item.Folder, workDirectory, progress, cancellationToken).ConfigureAwait(false);

        return new TakenIn(taken, left);
    }

    /// <summary>DA Drive's own items in a folder, by their plain names: what a name taken in must not be the same as.</summary>
    private static async Task<Dictionary<string, DriveItem>> OursInAsync(IDriveBrowser browser, string folderId, CancellationToken cancellationToken)
    {
        var ours = new Dictionary<string, DriveItem>(StringComparer.Ordinal);
        foreach (var listed in await browser.ListAsync(folderId, cancellationToken).ConfigureAwait(false))
        {
            if (!listed.Held && !listed.NotEncrypted && !listed.ContentNotOurs)
            {
                ours.TryAdd(listed.Name, listed);
            }
        }

        return ours;
    }

    /// <summary>How long a file being taken in may bring nothing before it is given up, as for a download from the Drive page.</summary>
    private static readonly TimeSpan TakeStallLimit = TimeSpan.FromMinutes(5);

    /// <summary>How long its content, all come, is given to reach the disk (as for a download from the Drive page).</summary>
    private static readonly TimeSpan TakeFinishLimit = TimeSpan.FromHours(1);

    /// <summary>Puts off the limit each time some of the content comes; once all of it has, the disk's longer limit.</summary>
    private sealed class StallRearm(CancellationTokenSource limit) : IProgress<double>
    {
        public void Report(double value)
        {
            try
            {
                limit.CancelAfter(value >= 1 ? TakeFinishLimit : TakeStallLimit);
            }
            catch (ObjectDisposedException)
            {
                // Over already.
            }
        }
    }

    private async Task TakeFileAsync(IDriveBrowser browser, NodeInfo<string> onDrive, string name, string intoId, string workDirectory, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(workDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var plain = Path.Combine(workDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            // Read whole and checked (as any download is) before anything of it goes up. Given up when nothing comes
            // for a while, as the Drive page's downloads are: it had no limit, and a block that stalled held the row
            // until Stop. Not waited for past that: whatever it does later comes to nothing (it checks the token
            // before the file gets its name).
            using (var stalled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                stalled.CancelAfter(TakeStallLimit);
                var running = ProtonDriveBrowser.DownloadToAsync(drive, onDrive, plain, new StallRearm(stalled), stalled.Token);
                _ = running.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                try
                {
                    await running.WaitAsync(stalled.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new ServiceException($"\"{name}\" made no progress for some minutes (nothing came from the Drive, or this computer's disk did not take it), so taking it in was given up. Nothing was changed: try again.");
                }
            }

            await browser.UploadAsAsync(plain, name, intoId, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(plain);
        }

        try
        {
            await drive.DeleteAsync(onDrive, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ServiceException($"\"{name}\" is in the folder now, encrypted. The one that is not could not be moved to the Drive's trash: remove it on the Drive page.");
        }
    }

    /// <summary>Takes in a folder as it was surveyed: those items, and no others the Drive may list for it by now.</summary>
    private async Task<(int Taken, int Left)> TakeFolderAsync(
        IDriveBrowser browser,
        Surveyed surveyed,
        string name,
        string intoId,
        string? existingId,
        EncryptedFolder folder,
        string workDirectory,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        // The folder it goes into: DA Drive's own of that name, or a new one.
        var targetId = existingId ?? await browser.CreateFolderAsync(intoId, name, cancellationToken).ConfigureAwait(false);
        var ours = existingId is null ? [] : await OursInAsync(browser, targetId, cancellationToken).ConfigureAwait(false);
        var (taken, left) = (0, 0);
        for (var i = 0; i < surveyed.Children.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var child = surveyed.Children[i].OnDrive;
            var isFolder = child.Attributes.HasFlag(FileAttributes.Directory);
            if (child.IsHeld || child.Id is not { Length: > 0 } childId)
            {
                left++;
                continue;
            }

            try
            {
                var made = EncryptedFileSystemClient.ToPlain(child, folder, out var reason);
                if (made is not null)
                {
                    // One of DA Drive's own, moved into this folder on the web: it is moved back among its own, as it is.
                    if (ours.ContainsKey(made.Name))
                    {
                        left++;
                        continue;
                    }

                    await browser.MoveAsync(childId, targetId, cancellationToken).ConfigureAwait(false);
                    taken++;
                    continue;
                }

                // A name of DA Drive's with something else under it is no more taken in here than at the top.
                var childName = child.Name;
                if (reason != ForeignReason.Name || !DADrive.Encryption.NameCipher.CanEncrypt(childName))
                {
                    left++;
                }
                else if (isFolder)
                {
                    if (ours.TryGetValue(childName, out var same) && !same.IsFolder)
                    {
                        left++;
                        continue;
                    }

                    var (below, leftBelow) = await TakeFolderAsync(browser, surveyed.Children[i], childName, targetId, same?.Id, folder, workDirectory, progress: null, cancellationToken).ConfigureAwait(false);
                    taken += below;
                    left += leftBelow;
                }
                else if (ours.ContainsKey(childName))
                {
                    left++;
                }
                else
                {
                    await TakeFileAsync(browser, child, childName, targetId, workDirectory, progress: null, cancellationToken).ConfigureAwait(false);
                    taken++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // This one stays as it was; the others are still taken.
                left++;
            }

            progress?.Report((i + 1) / (double)surveyed.Children.Count);
        }

        if (left == 0)
        {
            // Everything surveyed in it is in the folder now: the one that is not encrypted, empty, goes to the Drive's
            // trash. Only if it is empty still: what was put into it since the survey went to the trash with it, unsaid
            // (third review, E7). Then it stays, and is said to be left.
            try
            {
                if (surveyed.OnDrive.Id is not { Length: > 0 } emptiedId || (await browser.ListAsync(emptiedId, cancellationToken).ConfigureAwait(false)).Count > 0)
                {
                    left++;
                }
                else
                {
                    await drive.DeleteAsync(surveyed.OnDrive, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                left++;
            }
        }

        return (taken, left);
    }

    /// <summary>How many more items one request takes in.</summary>
    private sealed class Budget
    {
        private int _left = MostTaken;

        public bool Take() => _left-- > 0;
    }
}
