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
    /// <summary>The deepest tree taken in, and the most items of one: what is beyond is left where it is.</summary>
    private const int DeepestTaken = 64;
    private const int MostTaken = 50_000;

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

        return new ForeignItem(onDrive, folder, NameOf(onDrive, folder), reason);
    }

    /// <summary>
    /// What to show of an item that was counted as not DA Drive's: where it is, and its name. Also for one whose name
    /// is DA Drive's and whose content is not (which <see cref="FindAsync"/> takes for DA Drive's own). Null if it is
    /// in no encrypted folder this computer can open.
    /// </summary>
    public async Task<(string ParentId, string Name, bool IsFolder)?> ShownAsync(string id, CancellationToken cancellationToken)
    {
        var onDrive = await ProtonDriveBrowser.CurrentAsync(drive, id, cancellationToken).ConfigureAwait(false);
        if (onDrive.IsHeld || onDrive.ParentId is not { Length: > 0 } parentId || id == driveRootId || folders.IsRoot(id))
        {
            return null;
        }

        return await folders.OfItemAsync(id, parentId, toChange: false, cancellationToken).ConfigureAwait(false) is { Locked: false } folder
            ? (parentId, NameOf(onDrive, folder), onDrive.Attributes.HasFlag(FileAttributes.Directory))
            : null;
    }

    /// <summary>Downloads the file as Proton has it, to a local path that does not exist yet.</summary>
    public async Task DownloadAsync(string id, string localFilePath, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var item = await FindAsync(id, cancellationToken).ConfigureAwait(false);
        if (item.IsFolder)
        {
            throw new ServiceException("A folder cannot be downloaded here.");
        }

        await ProtonDriveBrowser.DownloadToAsync(drive, item.OnDrive, localFilePath, progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Moves the item to the Drive's trash, from where it can be restored.</summary>
    public async Task<ForeignItem> TrashAsync(string id, CancellationToken cancellationToken)
    {
        var item = await FindAsync(id, cancellationToken).ConfigureAwait(false);
        await drive.DeleteAsync(item.OnDrive, cancellationToken).ConfigureAwait(false);

        return item;
    }

    /// <summary>Moves the item, as it is, to a folder that is not encrypted.</summary>
    public async Task<ForeignItem> MoveOutAsync(string id, string newParentId, CancellationToken cancellationToken)
    {
        var item = await FindAsync(id, cancellationToken).ConfigureAwait(false);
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
    public async Task<IReadOnlyList<(string Id, string Name)>> PathToAsync(string folderId, CancellationToken cancellationToken)
    {
        var up = new List<(string Id, string Name)>();
        for (var current = folderId; current != driveRootId;)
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
        var folder = folderId == driveRootId ? null : await folders.OfChildrenAsync(folderId, toChange: false, cancellationToken).ConfigureAwait(false);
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
    /// Takes the item into its encrypted folder: what it holds is read as Proton has it, put where it is under its
    /// name, encrypted (through <paramref name="browser"/>, as anything put there from the Drive page is), and only
    /// then is the one that was not encrypted moved to the Drive's trash.
    /// </summary>
    /// <remarks>
    /// A folder is taken in with all that is in it, into a folder of its name: a new one, or DA Drive's own of that
    /// name if there is one (then the two are put together, and nothing in it is written over: an item whose name is
    /// taken there is left where it is). Whatever cannot be taken is left as it was, and counted.
    /// </remarks>
    /// <param name="workDirectory">A folder of DA Drive's own for the content on its way; each file is removed from it as soon as it has gone up.</param>
    public async Task<TakenIn> TakeInAsync(IDriveBrowser browser, string id, string workDirectory, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var item = await FindAsync(id, cancellationToken).ConfigureAwait(false);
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
        var budget = new Budget();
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

        var (taken, left) = await TakeFolderAsync(browser, item.OnDrive, item.Name, parentId, existing?.Id, item.Folder, workDirectory, progress, budget, depth: 0, cancellationToken).ConfigureAwait(false);

        return new TakenIn(taken, left);
    }

    /// <summary>DA Drive's own items in a folder, by their plain names: what a name taken in must not be the same as.</summary>
    private static async Task<Dictionary<string, DriveItem>> OursInAsync(IDriveBrowser browser, string folderId, CancellationToken cancellationToken)
    {
        var ours = new Dictionary<string, DriveItem>(StringComparer.Ordinal);
        foreach (var listed in await browser.ListAsync(folderId, cancellationToken).ConfigureAwait(false))
        {
            if (!listed.Held && !listed.NotEncrypted)
            {
                ours.TryAdd(listed.Name, listed);
            }
        }

        return ours;
    }

    private async Task TakeFileAsync(IDriveBrowser browser, NodeInfo<string> onDrive, string name, string intoId, string workDirectory, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(workDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var plain = Path.Combine(workDirectory, Guid.NewGuid().ToString("N"));
        try
        {
            // Read whole and checked (as any download is) before anything of it goes up.
            await ProtonDriveBrowser.DownloadToAsync(drive, onDrive, plain, progress: null, cancellationToken).ConfigureAwait(false);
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

    private async Task<(int Taken, int Left)> TakeFolderAsync(
        IDriveBrowser browser,
        NodeInfo<string> onDrive,
        string name,
        string intoId,
        string? existingId,
        EncryptedFolder folder,
        string workDirectory,
        IProgress<double>? progress,
        Budget budget,
        int depth,
        CancellationToken cancellationToken)
    {
        var children = new List<NodeInfo<string>>();
        await foreach (var child in drive.EnumerateAsync(onDrive, cancellationToken).ConfigureAwait(false))
        {
            children.Add(child);
        }

        if (depth >= DeepestTaken)
        {
            return (0, Math.Max(1, children.Count));
        }

        // The folder it goes into: DA Drive's own of that name, or a new one.
        var targetId = existingId ?? await browser.CreateFolderAsync(intoId, name, cancellationToken).ConfigureAwait(false);
        var ours = existingId is null ? [] : await OursInAsync(browser, targetId, cancellationToken).ConfigureAwait(false);
        var (taken, left) = (0, 0);
        for (var i = 0; i < children.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var child = children[i];
            var isFolder = child.Attributes.HasFlag(FileAttributes.Directory);
            if (child.IsHeld || child.Id is not { Length: > 0 } childId || !budget.Take())
            {
                left++;
                continue;
            }

            try
            {
                if (EncryptedFileSystemClient.ToPlain(child, folder, out _) is { } made)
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

                var childName = NameOf(child, folder);
                if (!DADrive.Encryption.NameCipher.CanEncrypt(childName))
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

                    var (below, leftBelow) = await TakeFolderAsync(browser, child, childName, targetId, same?.Id, folder, workDirectory, progress: null, budget, depth + 1, cancellationToken).ConfigureAwait(false);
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

            progress?.Report((i + 1) / (double)children.Count);
        }

        if (left == 0)
        {
            // Everything in it is in the folder now: the one that is not encrypted, empty, goes to the Drive's trash.
            try
            {
                await drive.DeleteAsync(onDrive, cancellationToken).ConfigureAwait(false);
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
