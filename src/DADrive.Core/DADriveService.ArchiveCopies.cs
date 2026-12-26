// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Core.Configuration;
using DADrive.Ipc;
using Microsoft.Extensions.Logging;

namespace DADrive.Core;

/// <summary>
/// Whether the archives' copies are still on the Drive. Nothing runs for an archive between its updates, so nothing
/// noticed that its copy had been moved to the trash, or deleted for good, on the web or by another computer: its card
/// went on saying "Archived as of" a date, of a copy that was no more (found 26 December 2026). An archive may be the
/// only copy left, so the Drive is asked, and what is found is said.
/// </summary>
public sealed partial class DADriveService
{
    internal const string ArchiveInTrashText = "This archive's copy is in your Drive's trash, by itself or in a folder above it. Restore it from there to keep it (Drive page, Trash): once it is deleted from the trash, it is gone.";

    internal const string ArchiveDeletedText = "This archive's copy is no longer on your Drive: it was deleted there for good. If you still have the folder on this computer, take the archive off the list and archive the folder again.";

    /// <summary>The archives whose copy the Drive, as last asked, does not have where it was.</summary>
    private readonly Dictionary<int, ArchiveCopy> _archiveCopiesGone = [];

    private static string? ArchiveCopyText(ArchiveCopy copy) => copy switch
    {
        ArchiveCopy.InTrash => ArchiveInTrashText,
        ArchiveCopy.Deleted => ArchiveDeletedText,
        _ => null,
    };

    /// <summary>
    /// Asks about each archive that is not being updated: soon after the start, then every hour; about one found gone every
    /// couple of minutes, as it may be restored. (One being updated finds out for itself, as a sync folder does.)
    /// </summary>
    private async Task LookAtArchiveCopiesRegularlyAsync()
    {
        var every = _folderOptions.ArchiveCopyLookEvery ?? TimeSpan.FromHours(1);
        var again = _folderOptions.DriveFolderLookEvery ?? TimeSpan.FromMinutes(2);
        var tick = again < every ? again : every;
        try
        {
            long? asked = null;
            while (true)
            {
                await Task.Delay(tick, _stopping.Token).ConfigureAwait(false);

                // Signed in to another account than the one the archives are of: its Drive has none of them, and says so.
                if (_backend is not { } backend || !_backendReady || _otherAccount is not null)
                {
                    continue;
                }

                var all = asked is not { } last || Environment.TickCount64 - last >= every.TotalMilliseconds;
                if (all)
                {
                    asked = Environment.TickCount64;
                }

                List<SyncFolder> archives;
                lock (_lock)
                {
                    archives = [.. _folders.Folders.Where(f => f is { Archive: not null, Paused: true } && (all || _archiveCopiesGone.ContainsKey(f.Id)))];
                }

                foreach (var archive in archives)
                {
                    await LookAtArchiveCopyAsync(archive, backend, _stopping.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    /// <summary>Asks the Drive whether it still has an archive's copy, and has the app told where that is news. Without an answer nothing changes.</summary>
    private async Task<ArchiveCopy> LookAtArchiveCopyAsync(SyncFolder archive, IDriveBackend backend, CancellationToken cancellationToken)
    {
        ArchiveCopy copy;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(DriveFolderAskLimit);
            var wait = DriveFolderAskLimit + TimeSpan.FromSeconds(2);
            copy = !await backend.Browser.InTrashOrBelowAsync(archive.RemoteFolderId, limit.Token).WaitAsync(wait, cancellationToken).ConfigureAwait(false) ? ArchiveCopy.There
                : (await backend.Browser.AncestryThroughTrashAsync(archive.RemoteFolderId, limit.Token).WaitAsync(wait, cancellationToken).ConfigureAwait(false)).Count == 0 ? ArchiveCopy.Deleted
                : ArchiveCopy.InTrash;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Whether archive {FolderId} is still on the Drive could not be asked: {ExceptionType}", archive.Id, ex.GetType().Name);
            lock (_lock)
            {
                return _archiveCopiesGone.GetValueOrDefault(archive.Id);
            }
        }

        lock (_lock)
        {
            if (_otherAccount is not null)
            {
                return _archiveCopiesGone.GetValueOrDefault(archive.Id);
            }

            if (!ReferenceEquals(_backend, backend) || !_folders.Folders.Any(f => f.Id == archive.Id && f.RemoteFolderId == archive.RemoteFolderId)
                || _archiveCopiesGone.GetValueOrDefault(archive.Id) == copy)
            {
                return copy;
            }

            if (copy == ArchiveCopy.There)
            {
                _archiveCopiesGone.Remove(archive.Id);
            }
            else
            {
                _archiveCopiesGone[archive.Id] = copy;
            }
        }

        _logger.LogInformation("The copy of archive {FolderId} on the Drive: {Copy}", archive.Id, copy);
        OnChanged();

        return copy;
    }
}
