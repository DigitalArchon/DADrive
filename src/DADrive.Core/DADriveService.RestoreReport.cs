// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Core.Configuration;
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

    /// <summary>
    /// Saves the full list of the last restore or copy that has ended, as CSV, at <paramref name="path"/>: a file that is
    /// not there yet. Written off the caller's thread and within <see cref="ReportWriteLimit"/>, under a name of its own
    /// until whole; nothing that is there is written over.
    /// </summary>
    public async Task SaveRestoreReportAsync(string path, CancellationToken cancellationToken)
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

            (text, report) = (job.Text, kept);
            encrypted = _folders.Folders.FirstOrDefault(f => f.Id == job.FolderId)?.Encrypted == true;
        }

        if (path.Length == 0 || !Path.IsPathFullyQualified(path))
        {
            throw new ServiceException("Choose where to save the list.");
        }

        var folders = _folders.Folders;
        var writing = Task.Run(() => WriteReport(Path.GetFullPath(path), RestoreReport.Csv(text, report), encrypted, folders), CancellationToken.None);
        _ = writing.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        try
        {
            await writing.WaitAsync(ReportWriteLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Let go of: a write to a share that has gone never returns. What it leaves is its hidden temporary file.
            _logger.LogWarning("Saving the list of a restore did not end in time and was let go of");
            throw new ServiceException("The folder you chose did not take the list in time (a share that has gone, or a disk that is not there). Choose another place.");
        }
    }

    private static void WriteReport(string path, byte[] content, bool encrypted, IReadOnlyList<SyncFolder> folders)
    {
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            throw new ServiceException("The folder to save the list in is not there.");
        }

        // The list of an encrypted folder names its files in plain: into a sync folder that is not encrypted it would go
        // up to the Drive as it is, as a copy of the folder would (see CheckCopyPlace).
        if (encrypted && folders.FirstOrDefault(f => !f.Encrypted && IsWithin(directory, f.LocalPath)) is { } plain)
        {
            throw new ServiceException($"The list names the files of an encrypted folder in plain, and the place you chose is in a sync folder that is not encrypted ({plain.LocalPath}): it would be synced to the Drive as it is. Choose a place outside it.");
        }

        if (File.Exists(path) || Directory.Exists(path))
        {
            throw new ServiceException("There is already something of that name there, and DA Drive does not write over it. Choose another name.");
        }

        var temporary = DownloadTemporary.For(path);
        var named = false;
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(content);
                file.Flush(flushToDisk: true);
            }

            // Never over something that came there meanwhile.
            DownloadTemporary.GiveName(temporary, path);
            named = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ServiceException(File.Exists(path) || Directory.Exists(path)
                ? "There is already something of that name there, and DA Drive does not write over it. Choose another name."
                : $"The list could not be saved there: {Failures.Describe(ex, toDrive: false)}");
        }
        finally
        {
            if (!named)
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
