// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Ipc;

namespace DADrive.Core;

/// <summary>
/// The Drive's trash on the Drive page: what is in it (read like a folder, see <see cref="StartTrashListing"/>), putting
/// an item back, and deleting items for good. Deleting for good is the one thing DA Drive does that cannot be undone:
/// it is never done by sync, only ever on the user's word, and only to items a look at the trash has shown.
/// </summary>
public sealed partial class DADriveService
{
    /// <summary>The most items put back or deleted in one request: each request answers within its time whatever the trash holds.</summary>
    internal const int TrashActionMost = 100;

    /// <summary>The items the newest look at the trash showed. Guarded by <see cref="_lock"/>.</summary>
    private readonly HashSet<string> _listedInTrash = new(StringComparer.Ordinal);

    /// <summary>Of those, the items that have the header's name, each with the folder it was in and goes back to.</summary>
    private readonly Dictionary<string, string> _headerNamedInTrash = new(StringComparer.Ordinal);

    /// <summary>
    /// The trash's items with the names of those from an encrypted folder in plain, where this computer has the folder's
    /// key at hand: the folders it syncs, and those the Drive page has opened since DA Drive started. A name is taken
    /// for one of a folder's only if that folder's key opens it, which no other name does; nothing is asked of the
    /// Drive for it. On a computer without the key such an item shows as Proton has it: a name that says nothing.
    /// </summary>
    private async IAsyncEnumerable<DriveItem> TrashInPlainAsync(IAsyncEnumerable<DriveItem> trash, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        List<Encrypted.EncryptedFolder> open;
        lock (_lock)
        {
            open = [.. _encrypted.Values.Select(kept => kept.Folder).Concat(_browsing?.Opened ?? []).Where(folder => !folder.Locked).DistinctBy(folder => folder.RootId)];
        }

        await foreach (var item in trash.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return item.Held ? item : InPlain(item);
        }

        DriveItem InPlain(DriveItem item)
        {
            foreach (var folder in open)
            {
                try
                {
                    if (folder.Names.TryDecrypt(item.Name, out var plain))
                    {
                        return item with { Name = plain, Size = item.Size is { } stored && DADrive.Encryption.ContentFormat.TryPlainSize(stored, out var size) ? size : item.Size, NameInPlain = true };
                    }
                }
                catch (ObjectDisposedException)
                {
                    // The folder was taken off this computer meanwhile: its key is gone with it.
                }
            }

            return item;
        }
    }

    /// <summary>Puts items in the Drive's trash back where they were. In a synced folder they then come back to this computer too.</summary>
    public async Task<TrashActionResult> RestoreFromTrashAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        var asked = ListedInTrash(ids, out var headerNamed);

        // A file with the header's name goes back only to the top of an encrypted folder that is set up on this
        // computer, where it is that folder's header. Put back anywhere else, it would mark a plain folder as an
        // encrypted one for every computer. (A folder merely taken for encrypted because such a file lay in it does
        // not count: that is the state this is to keep from coming back.)
        var kept = new List<TrashFailureInfo>();
        lock (_lock)
        {
            foreach (var (id, parent) in headerNamed)
            {
                if (!_encrypted.ContainsKey(parent))
                {
                    asked.Remove(id);
                    kept.Add(new TrashFailureInfo(id, $"\"{DADrive.Encryption.FolderHeader.FileName}\" is the name of the file that marks an encrypted folder, and the folder this one was in is not an encrypted folder set up on this computer: put back there, it could make a plain folder look like an encrypted one. It stays in the trash. (If it is the header of an encrypted folder of yours, put it back on a computer where that folder is synced.)"));
                }
            }
        }

        IReadOnlyList<TrashFailure> failed = [];
        if (asked.Count > 0)
        {
            failed = await Changing(browser => browser.RestoreFromTrashAsync(asked, cancellationToken), cancellationToken).ConfigureAwait(false);
            NoLongerInTrash(asked, failed);
        }

        return new TrashActionResult(asked.Count - failed.Count, [.. kept, .. failed.Select(f => new TrashFailureInfo(f.Id, f.Problem))]);
    }

    /// <summary>Deletes items in the Drive's trash for good.</summary>
    public async Task<TrashActionResult> DeleteFromTrashAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        var asked = ListedInTrash(ids);

        // What a sync folder here is synced with is not deleted for good while the folder is on the list: restored, it
        // syncs again; deleted, it never can.
        var kept = new List<TrashFailureInfo>();
        var toDelete = new List<string>(asked.Count);
        foreach (var id in asked)
        {
            if (_folders.Folders.FirstOrDefault(f => f.RemoteFolderId == id) is { } synced)
            {
                kept.Add(new TrashFailureInfo(id, $"That Drive folder is synced with {synced.LocalPath} on this computer. Restore it to sync again, or take the folder off the list of sync folders first (Folders page)."));
            }
            else
            {
                toDelete.Add(id);
            }
        }

        IReadOnlyList<TrashFailure> failed = [];
        if (toDelete.Count > 0)
        {
            failed = await Browse(browser => browser.DeleteFromTrashAsync(toDelete, cancellationToken), cancellationToken).ConfigureAwait(false);
            NoLongerInTrash(toDelete, failed);
            if (_backend is { } backend)
            {
                // What was deleted no longer counts against the Drive's space.
                _ = RefreshStorageAfterDeletingAsync(backend);
            }
        }

        return new TrashActionResult(toDelete.Count - failed.Count, [.. kept, .. failed.Select(f => new TrashFailureInfo(f.Id, f.Problem))]);
    }

    /// <summary>
    /// The items asked for, if each is one the newest look at the trash showed: nothing else is put back, and above all
    /// nothing else is deleted, whatever the request names.
    /// </summary>
    private List<string> ListedInTrash(IReadOnlyList<string>? ids) => ListedInTrash(ids, out _);

    /// <param name="headerNamed">
    /// Of those, the files with the header's name, and the folder each was in: taken under the same lock as the check
    /// that they are listed, so that a listing begun in between (which forgets both) cannot let one through unseen.
    /// </param>
    private List<string> ListedInTrash(IReadOnlyList<string>? ids, out Dictionary<string, string> headerNamed)
    {
        if (ids is not { Count: > 0 })
        {
            throw new ServiceException("Nothing was chosen.");
        }

        if (ids.Count > TrashActionMost)
        {
            throw new ServiceException($"At most {TrashActionMost} items are taken from the trash in one request.");
        }

        var asked = ids.Distinct(StringComparer.Ordinal).ToList();
        lock (_lock)
        {
            if (asked.Any(id => id is not { Length: > 0 and <= LongestId } || !_listedInTrash.Contains(id)))
            {
                throw new ServiceException("The trash has changed since it was shown. Open it again.");
            }

            headerNamed = asked.Where(_headerNamedInTrash.ContainsKey).ToDictionary(id => id, id => _headerNamedInTrash[id], StringComparer.Ordinal);
        }

        return asked;
    }

    private void NoLongerInTrash(IReadOnlyList<string> asked, IReadOnlyList<TrashFailure> failed)
    {
        var still = failed.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        lock (_lock)
        {
            _listedInTrash.ExceptWith(asked.Where(id => !still.Contains(id)));
        }
    }
}
