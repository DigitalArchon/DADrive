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
                        return item with { Name = plain, Size = item.Size is { } stored && DADrive.Encryption.ContentFormat.TryPlainSize(stored, out var size) ? size : item.Size };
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
        var asked = ListedInTrash(ids);
        var failed = await Changing(browser => browser.RestoreFromTrashAsync(asked, cancellationToken), cancellationToken).ConfigureAwait(false);
        NoLongerInTrash(asked, failed);

        return new TrashActionResult(asked.Count - failed.Count, [.. failed.Select(f => new TrashFailureInfo(f.Id, f.Problem))]);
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
    private List<string> ListedInTrash(IReadOnlyList<string>? ids)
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
