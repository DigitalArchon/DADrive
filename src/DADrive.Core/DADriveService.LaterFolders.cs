// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;
using DADrive.Core.Configuration;

namespace DADrive.Core;

/// <summary>
/// The sync folders no earlier version of DA Drive may see (<see cref="SyncFolder.HiddenFromEarlier"/>): a folder with
/// rules of what to leave out, or one of a Proton Computer. They were kept in the lists every version reads, and the
/// public beta, started again on the same profile (by its login entry, say), read them there, did not know the rules,
/// and uploaded what they left out (live-readiness review of 16 December, finding 3). They are kept in a list of their
/// own, and an ordinary one's engine records where no earlier version tidies.
/// </summary>
public sealed partial class DADriveService
{
    /// <summary>The list of later folders could not be read with the others: not written over, and none of it synced.</summary>
    private bool _laterListUnavailable;

    // Even a plain folder might overlap a missing pairing, or take its ID. Never start a new pairing
    // with rules we cannot save, or let adding it dismiss the warning about the missing list.
    private const string LaterFoldersUnavailable =
        "DA Drive could not read all the sync folders. Check later-folders.json in DA Drive’s settings folder and restart DA Drive before adding a folder.";

    /// <summary>
    /// Reads the list of folders no earlier version may see, after the others, and moves into it any such folder the
    /// others still hold (written by a build before the list), with its engine records: each by one rename, and the lists
    /// written after (this one first). Stopped at any point, the next start finds each folder in one list or the other,
    /// and its records in one place or the other (see EngineStateOf), and goes on from there.
    /// </summary>
    private async Task ReadLaterFoldersAsync(CancellationToken cancellationToken)
    {
        var legacy = _folders.Folders.Where(f => f.HiddenFromEarlier).ToList();
        var (saved, aside, unreadable) = await ReadOwnFileAsync<SyncFolderList>(_paths.LaterFoldersFile, list =>
            list.Folders is not null && list.Folders.All(f => f is { HiddenFromEarlier: true, Id: > 0 and < int.MaxValue })
            && list.Folders.DistinctBy(f => f.Id).Count() == list.Folders.Count, cancellationToken).ConfigureAwait(false);
        if (aside is not null)
        {
            _foldersReadWhole = false;
            _foldersNotice = $"The list of sync folders with rules of what to leave out (or of a Proton Computer) was damaged, so they are not synced. It is kept as {Path.GetFileName(aside)}.";
        }

        var incoming = saved?.Folders ?? [];
        var others = _folders.Folders.Where(f => !f.HiddenFromEarlier).ToList();
        if (unreadable || aside == _paths.LaterFoldersFile || (incoming.Count > 0 && (saved?.AccountId is null
            || (_folders.AccountId is { } owner && saved.AccountId != owner)
            || incoming.Any(f => others.Any(n => n.Id == f.Id || n.RemoteFolderId == f.RemoteFolderId)
                || legacy.Any(old => old.Id == f.Id && old.RemoteFolderId != f.RemoteFolderId)))))
        {
            Refuse();

            return;
        }

        var later = incoming.Concat(legacy).DistinctBy(f => f.Id).ToList();
        if (later.Count == 0)
        {
            return;
        }

        _folders = _folders with
        {
            AccountId = _folders.AccountId ?? saved?.AccountId,
            AccountName = _folders.AccountName ?? saved?.AccountName,
            NextId = Math.Max(_folders.NextId, later.Max(f => f.Id) + 1),
            Folders = [.. others, .. later],
        };

        if (legacy.Count == 0)
        {
            return;
        }

        try
        {
            foreach (var folder in legacy.Where(f => !f.OnDemand && f.Archive is null))
            {
                var before = Path.Combine(_paths.EngineStateDirectory, folder.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (Directory.Exists(before) && !Directory.Exists(_paths.LaterEngineOf(folder.Id)))
                {
                    Directory.Move(before, _paths.LaterEngineOf(folder.Id));
                }
            }

            SaveFolders(_folders);
            _logger.LogInformation("{Count} sync folders an earlier version may not see were moved to a list of their own", legacy.Count);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left where they were, and found there (records included) at the next start: they sync as before.
            _logger.LogWarning("Sync folders an earlier version may not see could not be moved to a list of their own ({ExceptionType})", ex.GetType().Name);
        }

        void Refuse()
        {
            // Not written over (SaveFolders) until a start reads it with the others; the others sync as usual.
            _laterListUnavailable = true;
            _foldersReadWhole = false;
            if (legacy.Count > 0)
            {
                // Some are still in the other lists themselves: saving those now would drop them, so nothing of any list
                // is written, and nothing runs.
                _foldersUnreadable = true;
                _folders = SyncFolderList.Empty;
                _foldersNotice = "The lists of sync folders could not be read together safely, so no folder is synced. Nothing in them was changed: check them and restart DA Drive.";

                return;
            }

            _folders = _folders with { Folders = others };
            _foldersNotice ??= $"The list of sync folders with rules of what to leave out (or of a Proton Computer) does not fit the list of sync folders (it may be another account's, or was cut off while it was written), so those folders are not synced here. Your other sync folders go on as usual. The list is kept as it is ({Path.GetFileName(_paths.LaterFoldersFile)} in DA Drive's settings folder): restart DA Drive to read it again.";
        }
    }
}
