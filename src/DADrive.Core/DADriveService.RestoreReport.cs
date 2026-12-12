// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Core.Restore;
using DADrive.Ipc;
using Microsoft.Extensions.Logging;

namespace DADrive.Core;

/// <summary>
/// The full list of what the last put-back or copy did not do as it was asked, or did otherwise, saved on the user's
/// word (<see cref="RestoreReport"/>). The panel lists at most <see cref="ServiceState.ListedAtMost"/> lines of it: the
/// state goes to the app whole and often, and a server able to make thousands of items must not be able to make it too
/// large for the app to hear. The list is kept until the restore is taken away (<see cref="DismissRestore"/>).
/// </summary>
public sealed partial class DADriveService
{
    /// <summary>
    /// How long writing the list may take before the place it goes to is taken for gone: a share that is there takes a
    /// list of half a million items (some tens of megabytes) in a few seconds.
    /// </summary>
    internal TimeSpan ReportWriteLimit { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>For tests: a destination that stalls before the temporary file gets its name.</summary>
    internal Action? BeforeNamingReport { get; set; }

    /// <summary>For tests: a destination that stalls once the list has its name, as its folder is written through.</summary>
    internal Action? AfterNamingReport { get; set; }

    /// <summary>A save of the list that is being waited for: one at a time (a second one would write the same list beside it).</summary>
    private int _savingReport;

    /// <summary>What a save tells of itself from its own thread: read when it is let go of.</summary>
    private sealed class ReportSave
    {
        /// <summary>The list has its name: it is there, whole, whatever the disk says next.</summary>
        public volatile bool Named;
    }

    /// <summary>
    /// Saves the full list of the last restore or copy that has ended, as CSV, at <paramref name="path"/>: a file that is
    /// not there yet. Written off the caller's thread and within <see cref="ReportWriteLimit"/>, under a name of its own
    /// until whole; nothing that is there is written over.
    /// </summary>
    /// <param name="reportId">
    /// The list meant (<see cref="RestoreInfo.ReportId"/>): the one on show when the place and name were chosen. Another
    /// that has taken its place since (a second copy ended, this one was taken up again) is not saved under that name.
    /// </param>
    /// <returns>Where the list is, and whether the disk said it was written through.</returns>
    public async Task<ReportSavedInfo> SaveRestoreReportAsync(string path, string? reportId, CancellationToken cancellationToken)
    {
        string text;
        IReadOnlyList<ReportEntry> report;
        bool encrypted;
        lock (_lock)
        {
            if (_restore is not { Stage: "done" or "stopped" or "failed", Report: { } kept } job)
            {
                throw new ServiceException("There is no list to save: no folder was put back, and no copy made, since it was last taken away.");
            }

            if (reportId is null || !string.Equals(reportId, job.ReportId, StringComparison.Ordinal))
            {
                throw new ServiceException("The list that was on show has been replaced by another since: nothing was saved. Look at what is shown now, then save its list.");
            }

            (text, report) = (job.Text, kept);
            encrypted = job.Encrypted;
        }

        if (path.Length == 0 || !Path.IsPathFullyQualified(path))
        {
            throw new ServiceException("Choose where to save the list.");
        }

        if (Interlocked.CompareExchange(ref _savingReport, 1, 0) != 0)
        {
            throw new ServiceException("The list is being saved already: wait for that to end.");
        }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(ReportWriteLimit);
            var token = limit.Token;
            var full = Path.GetFullPath(path);
            var save = new ReportSave();
            var writing = Task.Run(() => WriteReport(full, text, report, encrypted, save, token), token);
            _ = writing.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            try
            {
                return new ReportSavedInfo(full, await writing.WaitAsync(token).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && token.IsCancellationRequested)
            {
                if (save.Named)
                {
                    // It has its name, whole: only the disk's word is missing (a share that stopped answering as the
                    // folder was written through). Said as it is; said to have failed, the user saved it again
                    // elsewhere and found two (review of the changes since 1.0.0-beta.3, finding 3).
                    _logger.LogWarning("The list of a restore was saved, and the disk did not say in time that it was written through");

                    return new ReportSavedInfo(full, WrittenThrough: false);
                }

                // Let go of: a write to a share that has gone never returns. What it leaves is its hidden temporary file.
                _logger.LogWarning("Saving the list of a restore did not end in time and was let go of");
                throw new ServiceException("The folder you chose did not take the list in time (a share that has gone, or a disk that is not there). Choose another place.");
            }
        }
        finally
        {
            Volatile.Write(ref _savingReport, 0);
        }
    }

    /// <returns>Whether the disk said the list, under its name, was written through.</returns>
    /// <remarks>
    /// The folder the list goes into is opened once and held: where it is, what is in it, the temporary file, its name
    /// and the write-through are all of the folder that is open. They were each asked for by the folder's path, at
    /// different moments: a folder put in its place meanwhile (a link into a sync folder that is not encrypted, say)
    /// got the list, with an encrypted folder's names in plain, though the place had been checked (review of
    /// 12 December, finding 5).
    /// </remarks>
    private bool WriteReport(string path, string summary, IReadOnlyList<ReportEntry> entries, bool encrypted, ReportSave save, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(path);
        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(directory) || name.Length == 0)
        {
            throw new ServiceException("The folder to save the list in is not there.");
        }

        DADrive.Sync.Linux.FileSystem.SafeFd held;
        try
        {
            held = DADrive.Sync.Linux.FileSystem.LinuxFs.Open(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, directory, DADrive.Sync.Linux.Interop.Libc.O_PATH | DADrive.Sync.Linux.Interop.Libc.O_DIRECTORY, "open");
        }
        catch (DADrive.Sync.Linux.FileSystem.LinuxIoException)
        {
            throw new ServiceException("The folder to save the list in is not there.");
        }

        using var folder = held;

        // The open folder, as a path: what is named through it is in that folder, wherever its own name leads by now.
        var through = $"/proc/self/fd/{folder.Value}";
        var named = Path.Combine(through, name);

        // Where the open folder is now (it may have been reached through a link, or moved since).
        string Place()
        {
            try
            {
                return File.ResolveLinkTarget(through, returnFinalTarget: false)?.FullName ?? directory;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return directory;
            }
        }

        // The list of an encrypted folder names its files in plain: into a sync folder that is not encrypted it would go
        // up to the Drive as it is, as a copy of the folder would (see CheckCopyPlace). So it would from where a folder
        // with files on demand is shown.
        void CheckDestination()
        {
            var place = Place();
            if (encrypted && _folders.Folders.FirstOrDefault(f => !f.Encrypted && PlacesOf(f).Any(its => IsWithin(place, its) || IsWithin(directory, its))) is { } plain)
            {
                throw new ServiceException($"The list names the files of an encrypted folder in plain, and the place you chose is in a sync folder that is not encrypted ({plain.ShownPath}): it would be synced to the Drive as it is. Choose a place outside it.");
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        CheckDestination();
        if (File.Exists(named) || Directory.Exists(named))
        {
            throw new ServiceException("There is already something of that name there, and DA Drive does not write over it. Choose another name.");
        }

        var temporary = Path.Combine(through, Path.GetFileName(DownloadTemporary.For(path)));
        var created = false;
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                cancellationToken.ThrowIfCancellationRequested();
                RestoreReport.WriteCsv(file, summary, entries, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                file.Flush(flushToDisk: true);
            }

            // A stalled write may return after its caller gave up, or after the destination started syncing.
            BeforeNamingReport?.Invoke();
            CheckDestination();
            DownloadTemporary.GiveName(temporary, named, () =>
            {
                save.Named = true;
                AfterNamingReport?.Invoke();
            });

            return true;
        }
        catch (NamedNotWrittenThroughException)
        {
            // There, whole and under its name: the folder could not be opened to be written through (one that may be
            // written to and not read), or the disk failed as it was. Not a save that failed: taken for one, it was
            // said that something of that name was there already, which was the list itself.
            _logger.LogWarning("The list of a restore was saved, and the disk did not say it was written through");

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ServiceException(File.Exists(named) || Directory.Exists(named)
                ? "There is already something of that name there, and DA Drive does not write over it. Choose another name."
                : $"The list could not be saved there: {Failures.Describe(ex, toDrive: false)}");
        }
        finally
        {
            if (created && !save.Named)
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Left, hidden, as a download stopped half way leaves its file.
                }
            }
        }
    }
}
