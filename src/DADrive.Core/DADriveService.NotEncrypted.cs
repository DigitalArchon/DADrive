// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Encrypted;
using DADrive.Ipc;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core;

/// <summary>
/// Items in an encrypted folder that DA Drive did not make for it: what the folder's card says of them, and what the
/// Drive page can do about them (see <see cref="ForeignItems"/>).
/// </summary>
public sealed partial class DADriveService
{
    /// <summary>How many of a folder's such items the card can show; the count says how many there are.</summary>
    private const int NotOursShownAtMost = 5;

    /// <summary>How long one such item's details are waited for.</summary>
    private static readonly TimeSpan NotOursLookLimit = TimeSpan.FromSeconds(20);

    /// <summary>The longest name put into a card's sentence; the Drive page shows it whole.</summary>
    private const int LongestNameInNote = 60;

    /// <summary>What is shown of the items counted as not ours, by sync folder and item; null for one looked at and not to be shown. Under the lock.</summary>
    private readonly Dictionary<int, Dictionary<string, NotEncryptedItemInfo?>> _notOursShown = [];

    private FolderUpkeep? _notOursNaming;

    /// <summary>Handles such items on the Drive, below the encryption; made with the Drive page's view. Under the lock.</summary>
    private ForeignItems? _foreign;

    private async Task<ForeignItems> ForeignAsync(CancellationToken cancellationToken)
    {
        // The Drive page's client is made when first asked for, and this with it.
        await Browse(async b => { await b.ReadyAsync(cancellationToken).ConfigureAwait(false); return 0; }, cancellationToken).ConfigureAwait(false);
        lock (_lock)
        {
            return _foreign ?? throw new ServiceException("This Drive has no encrypted folders.");
        }
    }

    /// <summary>The folders from "My files" or "Computers" down to a folder, for opening the Drive page there.</summary>
    public async Task<DrivePathInfo> DrivePathAsync(string folderId, CancellationToken cancellationToken)
    {
        var root = DriveRoot();
        var foreign = await ForeignAsync(cancellationToken).ConfigureAwait(false);
        return await Browse(async browser =>
        {
            var device = (browser as Backend.ProtonAccount.ProtonDriveBrowser)?.ComputerRoot(folderId);
            var path = await foreign.PathToAsync(folderId, cancellationToken, device).ConfigureAwait(false);
            var places = path.Select(p => new DrivePlaceInfo(p.Id, p.Name));
            if (device is null) return new DrivePathInfo([new(root, "My files"), .. places]);

            await foreach (var item in browser.EnumerateAsync(Methods.Computers, cancellationToken).ConfigureAwait(false))
            {
                if (item.Id == device && !item.Held)
                    return new DrivePathInfo([new(Methods.Computers, "Computers"), new(device, item.Name), .. places]);
            }
            throw new ServiceException("This computer is no longer available on your Drive.");
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Moves an item DA Drive did not make, as it is, out of its encrypted folder to a folder that is not encrypted.</summary>
    public async Task MoveNotEncryptedOutAsync(string id, string newParentId, CancellationToken cancellationToken)
    {
        // A move signs the name anew, under the new folder.
        ThrowIfClockHeld();

        // Not into the Drive's trash, nor below a folder that is in it.
        await AboveOutOfTrashAsync(newParentId, cancellationToken).ConfigureAwait(false);

        var foreign = await ForeignAsync(cancellationToken).ConfigureAwait(false);
        NoLongerNotOurs(await Changing(_ => foreign.MoveOutAsync(id, newParentId, cancellationToken), cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Moves an item DA Drive did not make to the Drive's trash.</summary>
    public async Task TrashNotEncryptedAsync(string id, CancellationToken cancellationToken)
    {
        var foreign = await ForeignAsync(cancellationToken).ConfigureAwait(false);
        NoLongerNotOurs(await Changing(_ => foreign.TrashAsync(id, cancellationToken), cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Starts downloading a file DA Drive did not make, as Proton has it, under the name asked for.</summary>
    public int StartDownloadNotEncrypted(string id, string name, string localFolder, DrivePlace? place = null)
    {
        ThrowIfBadName(name);
        var target = Path.Combine(localFolder, name);
        Browser();

        return StartTransfer(name, TransferDirection.Download, async (progress, ct) =>
        {
            if (!Directory.Exists(localFolder))
            {
                throw new ServiceException("The folder to download into is not there");
            }

            if (File.Exists(target) || Directory.Exists(target))
            {
                throw new ServiceException($"There is already something called \"{name}\" in that folder, and DA Drive does not write over it. Download again under another name.");
            }

            var foreign = await ForeignAsync(ct).ConfigureAwait(false);
            await WatchedAsync(progress, ct, (watched, limited) => foreign.DownloadAsync(id, target, watched, limited)).ConfigureAwait(false);
        }, activity: new(localFolder, place));
    }

    /// <summary>Counts, on the Drive, what taking a folder DA Drive did not make into its encrypted folder would take.</summary>
    public async Task<NotEncryptedSurvey> SurveyNotEncryptedAsync(string id, CancellationToken cancellationToken)
    {
        var foreign = await ForeignAsync(cancellationToken).ConfigureAwait(false);
        var survey = await Browse(_ => foreign.SurveyAsync(id, cancellationToken), cancellationToken).ConfigureAwait(false);

        return new NotEncryptedSurvey(survey.Files, survey.Folders, survey.Bytes, survey.TooMany);
    }

    /// <summary>
    /// Starts taking an item DA Drive did not make into its encrypted folder: read as Proton has it, put there
    /// encrypted under its name, and the one that was not moved to the Drive's trash. It then syncs like anything else
    /// in the folder. Asked for by the user, for the item they were shown: its name and, for a folder, what it held.
    /// </summary>
    /// <param name="name">The item's name as the user was shown it.</param>
    /// <param name="shown">For a folder, what the user was shown it holds.</param>
    /// <param name="place">The folder of the Drive it is in, as the Drive page shows it, for the activity list.</param>
    public int StartEncryptIntoFolder(string id, string name, NotEncryptedSurvey? shown = null, DrivePlace? place = null)
    {
        ThrowIfClockHeld();
        var browser = Browser();
        var label = name.Length > 0 && name.Length <= 255 && !name.Any(char.IsControl) ? name : "An item";

        return StartTransfer(label, TransferDirection.Upload, async (progress, ct) =>
        {
            var foreign = await ForeignAsync(ct).ConfigureAwait(false);
            var item = await foreign.FindAsync(id, ct).ConfigureAwait(false);

            // Plain content on its way, in DA Drive's own folder (cleared at every start); each file goes as soon as it is up.
            var taken = await foreign.TakeInAsync(
                browser,
                id,
                name,
                shown is null ? null : new ForeignSurvey(shown.Files, shown.Folders, shown.Bytes, shown.TooMany),
                Path.Combine(_paths.RestoreDirectory, "taken-in"),
                progress,
                ct).ConfigureAwait(false);
            if (taken.Left > 0)
            {
                throw new ServiceException(taken.Taken == 0
                    ? "Nothing in it could be taken into the encrypted folder: something of the same name is already there, or it could not be read. It is left as it was."
                    : $"{taken.Taken} of its items are in the encrypted folder now. {taken.Left} are left where they were: something of the same name is already there, or they could not be read.");
            }

            NoLongerNotOurs(item);
        }, activity: new(null, place, Done: "Encrypted into its folder"));
    }

    /// <summary>An item was dealt with from here: it is off its folder's count at once, not when the Drive's change feed says so.</summary>
    private void NoLongerNotOurs(ForeignItem item)
    {
        int? folderId;
        lock (_lock)
        {
            folderId = _folders.Folders.FirstOrDefault(f => f.Encrypted && f.RemoteFolderId == item.Folder.RootId)?.Id;
        }

        if (folderId is { } known)
        {
            CountNotOurs(known, item.Id, null);
        }
    }

    /// <summary>What is counted as not ours has changed for a folder (or its sync has started): what the card shows of it is looked up.</summary>
    private void NameNotOursSoon(int folderId) =>
        LazyInitializer.EnsureInitialized(ref _notOursNaming, () => new FolderUpkeep(NameNotOursAsync, _stopping.Token)).Ask(folderId, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Looks up, on the Drive, the first few of a folder's items that are counted as not ours, so that the card can
    /// say what they are. An item is asked about once; what the Drive says of it then is what is shown.
    /// </summary>
    private async Task<TimeSpan?> NameNotOursAsync(int folderId)
    {
        List<string> wanted;
        lock (_lock)
        {
            if (!_notOurs.TryGetValue(folderId, out var counted))
            {
                _notOursShown.Remove(folderId);

                return null;
            }

            if (!_notOursShown.TryGetValue(folderId, out var shown))
            {
                _notOursShown[folderId] = shown = new Dictionary<string, NotEncryptedItemInfo?>(StringComparer.Ordinal);
            }

            // No longer counted: no longer shown.
            var dropped = false;
            foreach (var gone in shown.Keys.Where(id => !counted.ContainsKey(id)).ToList())
            {
                dropped |= shown.Remove(gone);
            }

            wanted = [.. counted.Keys.Order(StringComparer.Ordinal).Take(NotOursShownAtMost).Where(id => !shown.ContainsKey(id))];
            if (wanted.Count == 0)
            {
                return null;
            }
        }

        ForeignItems foreign;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            limit.CancelAfter(NotOursLookLimit);
            foreign = await ForeignAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ServiceException or OperationCanceledException)
        {
            // Not connected (yet): looked at again in a while, for as long as the folder is synced.
            return _stopping.IsCancellationRequested ? null : TimeSpan.FromSeconds(30);
        }

        var again = false;
        foreach (var id in wanted)
        {
            NotEncryptedItemInfo? found = null;
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
                limit.CancelAfter(NotOursLookLimit);
                if (await foreign.ShownAsync(id, limit.Token).WaitAsync(NotOursLookLimit, limit.Token).ConfigureAwait(false) is { } seen)
                {
                    found = new NotEncryptedItemInfo(id, seen.ParentId, seen.Name, seen.IsFolder, seen.OwnName);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or HttpRequestException)
            {
                // The Drive did not answer: asked again later.
                again = true;

                continue;
            }
            catch (FileSystemClientException ex) when (ex.ErrorCode is FileSystemErrorCode.ObjectNotFound or FileSystemErrorCode.PathNotFound or FileSystemErrorCode.DirectoryNotFound)
            {
                // No longer on the Drive (removed while this computer was not looking): nothing to count.
                CountNotOurs(folderId, id, null);

                continue;
            }
            catch (Exception ex) when (ex is ServiceException or FileSystemClientException or Backend.ProtonAccount.HeldItemException or System.Security.Cryptography.CryptographicException)
            {
                // Not to be read: counted still, and shown without a name.
            }

            lock (_lock)
            {
                if (_notOursShown.TryGetValue(folderId, out var shown) && _notOurs.TryGetValue(folderId, out var counted) && counted.ContainsKey(id))
                {
                    shown[id] = found;
                }
            }
        }

        OnChanged();

        return again ? TimeSpan.FromMinutes(2) : null;
    }

    /// <summary>The first few of a folder's items that DA Drive did not make, as the card shows them. Called under the lock.</summary>
    private IReadOnlyList<NotEncryptedItemInfo>? NotEncryptedShownIn(int folderId) =>
        _notOurs.TryGetValue(folderId, out var counted) && _notOursShown.TryGetValue(folderId, out var shown)
            && shown.Where(s => s.Value is not null && counted.ContainsKey(s.Key)).OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => s.Value!).ToList() is { Count: > 0 } items
                ? items
                : null;

    /// <summary>What the card says of the items DA Drive did not make; null if there are none. Called under the lock.</summary>
    private string? NotOursNoteOf(int folderId)
    {
        if (!_notOurs.TryGetValue(folderId, out var counted) || counted.Count == 0)
        {
            return null;
        }

        // The name is the Drive's (Proton's own checks passed for it, as for any name shown): it stands at the very end,
        // after everything DA Drive itself says, and is shortened in the middle, so that both its ends are seen.
        const string Why = "(added or renamed in Proton's web app, most likely)";
        var first = NotEncryptedShownIn(folderId)?[0];
        var name = first is null ? null : first.Name.Length <= LongestNameInNote ? first.Name : first.Name[..(LongestNameInNote - 20)] + "…" + first.Name[^19..];
        if (first is { ContentNotOurs: true })
        {
            return (counted.Count == 1
                    ? "One of your files in this folder was changed on the Drive, and not by DA Drive: what is there under its name does not open with the folder's key, so it is not synced, and your copies stay as they are. Show it to download what is there, or to remove it."
                    : $"{counted.Count} items in this folder on the Drive are not as DA Drive made them, so they are not synced. One has the name of one of your files, with something else under it than DA Drive put there. Show them to see what can be done with each.")
                + $" Its name: {name}";
        }

        var kind = first is { IsFolder: true } ? "A folder" : "A file";

        return (counted.Count, name) switch
        {
            (1, null) => $"One item in this folder on the Drive was not made by DA Drive {Why}, so it is not synced.",
            (1, _) => $"{kind} in this folder on the Drive was not made by DA Drive {Why}: it is not encrypted like the rest, so it is not synced. Show it to encrypt it into the folder, move it out or remove it. Its name there: {name}",
            (_, null) => $"{counted.Count} items in this folder on the Drive were not made by DA Drive {Why}, so they are not synced.",
            _ => $"{counted.Count} items in this folder on the Drive were not made by DA Drive {Why}: they are not encrypted like the rest, so they are not synced. Show them to encrypt them into the folder, move them out or remove them. One of them is called: {name}",
        };
    }
}
