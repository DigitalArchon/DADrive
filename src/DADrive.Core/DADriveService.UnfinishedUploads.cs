// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.Core.Backend;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;
using Microsoft.Extensions.Logging;

namespace DADrive.Core;

/// <summary>
/// Folder uploads that are not done when DA Drive ends: written down as they go (<see cref="UnfinishedUploads"/>), and on
/// the list again after it. Nothing goes on by itself: the user presses Resume, as after Stop.
/// </summary>
public sealed partial class DADriveService
{
    /// <summary>How often an upload's record is written, at most, while it goes on; a large one less often (<see cref="KeepAgainAfter"/>).</summary>
    internal TimeSpan KeepUploadsEvery { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long ending DA Drive waits for the records to be written.</summary>
    private static readonly TimeSpan KeepUploadsLimit = TimeSpan.FromSeconds(3);

    private UnfinishedUploads? Unfinished => _vault is { } vault ? new UnfinishedUploads(vault, _logger) : null;

    /// <summary>The record is written whole each time: with 100,000 entries in it, every few minutes.</summary>
    private TimeSpan KeepAgainAfter(int entries) => KeepUploadsEvery + (TimeSpan.FromSeconds(2) * (entries / 1000));

    /// <summary>Writes an upload down, and again as it gets further, until <paramref name="over"/>.</summary>
    /// <param name="opened">Its folder is open: before that nothing says which folder it is of.</param>
    private async Task KeepUploadAsync(FolderUpload.Asked asked, Task opened, CancellationToken over)
    {
        try
        {
            await opened.WaitAsync(over).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Not to be opened, which the upload's line says, or over: that is written where it ends.
            return;
        }

        await Task.Yield();

        // How far it is, read before it is written: what is known meanwhile is written next.
        var kept = asked.HowFar;
        KeepUpload(asked);
        var since = Stopwatch.GetTimestamp();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1) < KeepUploadsEvery ? TimeSpan.FromSeconds(1) : KeepUploadsEvery);
        try
        {
            while (await timer.WaitForNextTickAsync(over).ConfigureAwait(false))
            {
                // At once where the folder on the Drive is known: one resumed without that has to be told of it again.
                var now = asked.HowFar;
                if (now != kept && (now.Destination != kept.Destination || Stopwatch.GetElapsedTime(since) >= KeepAgainAfter(now.Folders + now.Sent)))
                {
                    KeepUpload(asked);
                    kept = now;
                    since = Stopwatch.GetTimestamp();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Over.
        }
    }

    /// <summary>Writes an upload down as it is now. Waits for the disk.</summary>
    /// <param name="last">DA Drive ends: nothing is written of it after this.</param>
    private void KeepUpload(FolderUpload.Asked asked, bool last = false)
    {
        if (Unfinished is not { } unfinished)
        {
            return;
        }

        unfinished.Save(
            asked,
            () =>
            {
                lock (_lock)
                {
                    NoteWhereItGoes(asked);
                    var line = _transfers.GetValueOrDefault(asked.Line);

                    return _transfersOf is not { } account || line is null or { Status: ActivityStatus.Done } || _folderUploads.GetValueOrDefault(asked.Line) != asked ? null
                        : UnfinishedUploads.Of(asked, account, IsGoingOn(line) || WasCutOff(asked, line) ? null : line.Status, line.Error);
                }
            },
            last);
    }

    /// <summary>
    /// What its record has to say of where an upload goes, the folder of its name that was there included: that may be an
    /// archive, or encrypted. What is known of it already stays, as neither can be told once the archive is closed or
    /// the session over. Called under <see cref="_lock"/>.
    /// </summary>
    private void NoteWhereItGoes(FolderUpload.Asked asked)
    {
        var place = UploadActivity(asked).Place;
        asked.Archives = [.. asked.Archives.Union(OwnCodeArchivesIn(place), StringComparer.Ordinal)];

        // What was sent is known again by the checksum on the Drive, but for what is encrypted here (or may be).
        asked.KeepsSent |= place is null || ProtonDriveBrowser.IsSharedWithMe(asked.ParentId) || place.Folders.OfType<string>().Any(IsEncryptedFolderOnDrive);
    }

    private static bool IsGoingOn(TransferInfo line) => line.Status is ActivityStatus.InProgress or ActivityStatus.Waiting;

    /// <summary>Whether a run ended because DA Drive does: the user did not stop it, and it did not fail. Called under <see cref="_lock"/>.</summary>
    private bool WasCutOff(FolderUpload.Asked asked, TransferInfo line) => line.Status == ActivityStatus.Cancelled && _stopping.IsCancellationRequested && !asked.StoppedHere;

    /// <summary>A run is over, and its line says how. Resumed already, it is the next run's to say.</summary>
    private void UploadOver(FolderUpload.Asked asked, int line)
    {
        lock (_lock)
        {
            if (asked.Line != line)
            {
                return;
            }

            asked.Over = true;
        }

        SettleUpload(asked);
        lock (_lock)
        {
            asked.Settled = asked.Line == line;
        }
    }

    /// <summary>
    /// Writes an upload down as its line says it stands, if there is something to resume, and deletes its record if not.
    /// One stopped by the user of which the run is still ending does not say yet whether it can be resumed: it is kept,
    /// as is one being resumed, whose line no longer says so.
    /// </summary>
    private void SettleUpload(FolderUpload.Asked asked, bool last = false)
    {
        bool keep;
        lock (_lock)
        {
            keep = _folderUploads.GetValueOrDefault(asked.Line) == asked && _transfers.TryGetValue(asked.Line, out var line)
                && (line.CanResume || asked.Resuming || IsGoingOn(line) || (line.Status == ActivityStatus.Cancelled && (!asked.Over || WasCutOff(asked, line))));
        }

        if (keep)
        {
            KeepUpload(asked, last);
        }
        else
        {
            Unfinished?.Forget(asked, last);
        }
    }

    /// <summary>The records being deleted of uploads taken off the list. Under <see cref="_lock"/>.</summary>
    private Task _forgettingUploads = Task.CompletedTask;

    /// <summary>Takes uploads that are off the list out of what is kept: not waited for here, under <see cref="_lock"/>.</summary>
    private void ForgetUploads(IReadOnlyCollection<FolderUpload.Asked> gone)
    {
        foreach (var asked in gone)
        {
            asked.Forgotten = true;
        }

        if (gone.Count > 0 && Unfinished is { } unfinished)
        {
            _forgettingUploads = Task.WhenAll(_forgettingUploads, Task.Run(() =>
            {
                foreach (var asked in gone)
                {
                    unfinished.Forget(asked);
                }
            }));
        }
    }

    /// <summary>
    /// DA Drive ends: the uploads that are not done, or ended just now, are written down as they stand, within a limit.
    /// Nothing is written of them after that: the next DA Drive may be reading it.
    /// </summary>
    private async Task KeepUploadsAtTheEndAsync()
    {
        List<Task> writing;
        lock (_lock)
        {
            writing = [.. _folderUploads.Values.Where(asked => !asked.Settled).Select(asked => Task.Run(() => SettleUpload(asked, last: true))), _forgettingUploads];
        }

        var written = Task.WhenAll(writing);
        await Task.WhenAny(written, Task.Delay(KeepUploadsLimit)).ConfigureAwait(false);
        if (!written.IsCompletedSuccessfully)
        {
            _logger.LogWarning("The uploads that are not done were not all written down: their records are as they were");
        }
    }

    /// <summary>
    /// The uploads of the account signed in that an earlier run of DA Drive did not finish, on the list again as stopped.
    /// Those still on it are left as they are (the session had ended by itself, and the same account signed in again).
    /// </summary>
    private void TakeUpUnfinishedUploads(string account)
    {
        if (Unfinished is not { } unfinished)
        {
            return;
        }

        var found = unfinished.TakeUp(account);
        lock (_lock)
        {
            var listed = _folderUploads.Values.Select(asked => asked.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var (asked, record) in found.Where(f => !listed.Contains(f.Asked.Key)))
            {
                var status = record.Ended is ActivityStatus.Failed ? ActivityStatus.Failed : ActivityStatus.Cancelled;
                var line = new TransferInfo(_nextTransferId++, asked.Name, TransferDirection.Upload, status, 0, record.Ended is null ? CutOffText(asked) : record.Said, CanResume: true);
                asked.Line = line.Id;
                _transfers[line.Id] = line;
                _folderUploads[line.Id] = asked;
                _transferLines[line.Id] = new TransferLine(UploadActivity(asked), line, asked.Archives, record.SavedUtc);
            }
        }
    }

    private static string CutOffText(FolderUpload.Asked asked) => asked.Begun
        ? $"DA Drive ended before this was done. What went up is on your Drive, in \"{asked.Name}\". Resume goes on from there."
        : "DA Drive ended before this was done. Resume starts it again.";

    /// <summary>
    /// Whether a transfer is on the Drive page's list: one an earlier run of DA Drive left there is, but for one into an
    /// archive whose own code is not here now, which nothing is said of. Called under <see cref="_lock"/>.
    /// </summary>
    private bool IsListed(TransferInfo transfer) =>
        !_folderUploads.TryGetValue(transfer.Id, out var upload) || !upload.FromBefore || upload.Archives.All(IsArchiveOpenHere);

    /// <summary>Whether an upload that is over, or ending, may still be resumed: its line is not taken off the list by those after it. Called under <see cref="_lock"/>.</summary>
    private bool MayBeResumed(TransferInfo transfer) =>
        _folderUploads.TryGetValue(transfer.Id, out var upload) && (transfer.CanResume || upload.Resuming || !upload.Over);
}
