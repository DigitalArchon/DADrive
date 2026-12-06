// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using DADrive.Core.Configuration;
using DADrive.Core.Integrity;
using DADrive.Core.Sync;
using DADrive.Ipc;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.Client;

namespace DADrive.Core;

/// <summary>
/// An earlier copy of a sync folder at its path: a btrfs snapshot brought back over it (snapper or Timeshift rolling
/// back the subvolume it is in, or one swapped for a snapshot of itself). The folder has its file ID still, on another
/// file system (subvolume), so it was taken for a stranger and said "Missing" until the right one came back, which it
/// never does. Now it is told apart from a stranger by its files, and the user chooses: bring the folder up to date
/// from the Drive, put the Drive back as the folder is, or keep both (sync failure-modes review of 6 December).
/// </summary>
public sealed partial class DADriveService
{
    /// <summary>What a sync folder whose path holds an earlier copy of it says, until the user chooses.</summary>
    internal const string EarlierCopyText =
        "What is at this folder's path now is an earlier copy of it (a snapshot brought back, it looks like): its files are the ones that were synced, as they were then. Nothing is synced until you choose what is to be done with it.";

    private const string EarlierCopyWorkingText = "Bringing this folder up to date from the Drive: comparing it with the Drive first. Nothing is changed on the Drive.";

    private static string EarlierCopyHeldText(int files) =>
        $"{files:N0} files here are not as they are on the Drive, or are not on the Drive at all: bringing the folder up to date from the Drive puts them in the Trash. Go ahead, or choose another way.";

    private static string EarlierCopyFailedText(string why) =>
        $"Bringing this folder up to date from the Drive did not work: {why.TrimEnd('.')}. Nothing was changed on the Drive. {EarlierCopyText}";

    /// <summary>
    /// The sync folders whose path holds an earlier copy of the folder: the copy's file system, whether a choice is
    /// being carried out, and how many files here wait for "Go ahead" to go to the Trash. Under <see cref="_lock"/>.
    /// </summary>
    private readonly Dictionary<int, EarlierCopyState> _earlierCopies = [];

    private sealed record EarlierCopyState(ulong FileSystemId, bool Working = false, int? FilesToTrash = null);

    private EarlierCopyInfo? EarlierCopyOf(SyncFolder folder) =>
        _earlierCopies.TryGetValue(folder.Id, out var copy) ? new EarlierCopyInfo(!folder.Encrypted, copy.Working, copy.FilesToTrash) : null;

    /// <summary>How many files of the folder are looked at to tell an earlier copy from a stranger.</summary>
    private const int EarlierCopyFilesLookedAt = 2000;

    /// <summary>
    /// The file system of an earlier copy of the sync folder at its path, if that is what is there: the folder that was
    /// set up, by its file ID, on another file system (a btrfs subvolume keeps every file ID of what it was made from),
    /// holding files whose content was recorded as synced, by file ID, size and time to the tick. A stranger has none of
    /// them, and an empty folder says nothing either way: both stay "Missing". Touches the disk: not under the lock,
    /// and not without a limit.
    /// </summary>
    /// <param name="known">The file system it was found to be before: not looked through again while it is the same.</param>
    private ulong? EarlierCopyAt(SyncFolder folder, ulong? known = null)
    {
        if (folder.LocalFileSystemId == 0
            || !LinuxRootInspector.TryIdentify(folder.LocalPath, out var now)
            || now.FolderId != folder.LocalFolderId
            || now.FileSystemId == folder.LocalFileSystemId)
        {
            return null;
        }

        if (known == now.FileSystemId)
        {
            return known;
        }

        ContentRecords? records;
        lock (_lock)
        {
            records = _content.GetValueOrDefault(folder.Id);
        }

        var opened = records is null ? ContentRecords.Open(_vault, folder.Id, _loggerFactory.CreateLogger<ContentRecords>()) : null;
        try
        {
            var looked = 0;
            var same = 0;
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var path in Directory.EnumerateFiles(folder.LocalPath, "*", options))
            {
                if (++looked > EarlierCopyFilesLookedAt)
                {
                    break;
                }

                try
                {
                    using var fd = LinuxFs.OpenPath(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, path);
                    var stat = LinuxFs.Describe(fd);
                    if (stat.Kind == NodeKind.File && (records ?? opened)!.TryGet(stat.Id, out var record)
                        && record.Size == stat.Size && record.LastWriteTimeUtc == stat.LastWriteTimeUtc)
                    {
                        same++;
                    }
                }
                catch (LinuxIoException)
                {
                    // Gone, or not to be looked at: says nothing.
                }
            }

            // A few files as they were synced, or every one of a folder that holds fewer.
            return same >= Math.Min(3, Math.Max(1, (records ?? opened)!.Count)) ? now.FileSystemId : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            opened?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>
    /// What is done with an earlier copy of a sync folder found at its path. Bringing the folder up to date from the
    /// Drive compares it with the Drive first, in the background: the folder's card says how it goes, and asks once
    /// more when more files would go to the Trash than removals are let through without asking.
    /// </summary>
    public async Task AnswerEarlierCopyAsync(int folderId, EarlierCopyChoice choice, int? filesToTrash, CancellationToken cancellationToken)
    {
        ThrowIfOtherAccount();
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var folder = _folders.Folders.SingleOrDefault(f => f.Id == folderId) ?? throw new ServiceException("No such sync folder");
            EarlierCopyState? state;
            lock (_lock)
            {
                state = _earlierCopies.GetValueOrDefault(folderId);
            }

            if (state is null || _engines.ContainsKey(folderId))
            {
                throw new ServiceException("This folder is not waiting for that choice.");
            }

            if (state.Working)
            {
                throw new ServiceException("A choice for this folder is being carried out already.");
            }

            if (choice == EarlierCopyChoice.KeepBoth && folder.Encrypted)
            {
                throw new ServiceException("Keeping both cannot be chosen for an encrypted folder: its files cannot be compared with the Drive's without fetching every one of them.");
            }

            // Still the same earlier copy at the path: looked at again, within the limit (the disk may not answer).
            ulong? copy;
            try
            {
                copy = await Task.Run(() => EarlierCopyAt(folder, state.FileSystemId), CancellationToken.None).WaitAsync(LocalCheckLimit, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new ServiceException("The folder did not answer in time. Try again.");
            }

            if (copy != state.FileSystemId)
            {
                throw new ServiceException("What is at the folder's path has changed since. Look at it again, then choose.");
            }

            var taken = folder with { LocalFileSystemId = state.FileSystemId };
            switch (choice)
            {
                case EarlierCopyChoice.ToDrive:
                    // The engine's records are of the folder as it was last synced, and its files have the same IDs in
                    // the copy: what differs from them is taken for changes made here, and goes up (removals held over
                    // the limit, as any are).
                    _logger.LogInformation("Sync folder {FolderId} goes on from the earlier copy at its path: the Drive is put back as the folder is", folderId);
                    await TakeUpEarlierCopyAsync(taken).ConfigureAwait(false);
                    break;

                case EarlierCopyChoice.KeepBoth:
                    // As a folder added again over its own files: compared, and what differs kept twice.
                    _logger.LogInformation("Sync folder {FolderId} goes on from the earlier copy at its path as a folder added again: both sides kept", folderId);
                    await ForgetEngineRecordsAsync(folderId).ConfigureAwait(false);
                    await TakeUpEarlierCopyAsync(taken).ConfigureAwait(false);
                    break;

                case EarlierCopyChoice.FromDrive:
                    lock (_lock)
                    {
                        _earlierCopies[folderId] = state with { Working = true, FilesToTrash = null };
                        _folderProblems[folderId] = (EarlierCopyWorkingText, Missing: true);
                    }

                    _ = Task.Run(() => TakeDriveSideAsync(taken, filesToTrash), CancellationToken.None);
                    break;

                default:
                    throw new ServiceException("Not a choice");
            }
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>The folder at the path, as it is now, is the sync folder from here on: recorded, and started. Called holding <see cref="_changes"/>.</summary>
    private async Task TakeUpEarlierCopyAsync(SyncFolder taken)
    {
        SaveFolders(_folders with { Folders = [.. _folders.Folders.Select(f => f.Id == taken.Id ? taken : f)] });
        lock (_lock)
        {
            _earlierCopies.Remove(taken.Id);
            _folderProblems.Remove(taken.Id);
        }

        await StartEngineAsync(taken, _stopping.Token).ConfigureAwait(false);
    }

    /// <summary>A sync folder's engine records are let go of: its next start is as a folder's first. Called holding <see cref="_changes"/>, with no engine running.</summary>
    private async Task ForgetEngineRecordsAsync(int folderId)
    {
        await CloseContentRecordsAsync([folderId]).ConfigureAwait(false);
        DeleteEngineState(folderId);
    }

    /// <summary>The engine records' folder of a sync folder (see <see cref="DeleteEngineState"/>).</summary>
    private string EngineStateOf(int folderId) => Path.Combine(_paths.EngineStateDirectory, folderId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// Brings a sync folder that holds an earlier copy of itself up to date from the Drive: compared with the Drive (a
    /// plain folder as a folder added again is, by content; an encrypted one's files cannot be, and all of them are
    /// fetched again), what here is not the same goes to the Trash, and the folder starts as a folder's first time,
    /// with what is the same taken for synced. More files to the Trash than removals are let through without asking
    /// wait for "Go ahead" with that number. Nothing is removed from the Drive.
    /// </summary>
    private async Task TakeDriveSideAsync(SyncFolder taken, int? confirmed)
    {
        var folderId = taken.Id;
        var comparison = EngineStateOf(folderId) + ".earlier-copy";
        string? failed = null;
        int? held = null;
        try
        {
            var backend = _backend ?? throw new ServiceException("Not signed in");
            var trash = _folderOptions.Trash ?? new DesktopTrash();
            var nothing = new FolderSync.NoFileExtras();
            var here = new LinuxFileSystemClientFactory(nothing, nothing, nothing, trash, _loggerFactory, syncRootId: taken.LocalFolderId, syncRootPath: taken.LocalPath, syncRootFileSystemId: taken.LocalFileSystemId)
                .CreateClassicClient();

            // Compared as a folder added again is (a plain one; an encrypted one's files cannot be without fetching
            // them all, so none is taken for the same). What it finds is kept for the engine's first start.
            if (Directory.Exists(comparison))
            {
                Directory.Delete(comparison, recursive: true);
            }

            Directory.CreateDirectory(comparison, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            IFileSystemClient<string>? onDrive = taken.Encrypted ? null : backend.FileSystemClients.CreateClient(new FileSystemClientParameters(backend.VolumeId, backend.ShareId));
            var adoption = onDrive is null
                ? null
                : await Adoption.CompareAsync(here, taken.LocalPath, taken.LocalFolderId, onDrive, taken.RemoteFolderId, comparison, null, null, _stopping.Token).ConfigureAwait(false);
            var plan = await DriveSide.PlanAsync(here, taken.LocalPath, taken.LocalFolderId, onDrive, taken.RemoteFolderId, adoption, _stopping.Token).ConfigureAwait(false);
            _logger.LogInformation(
                "Sync folder {FolderId} compared with the Drive to bring it up to date from there: {Same} files the same, {Items} items here not ({Files} files)",
                folderId,
                adoption?.Count ?? 0,
                plan.ToTrash.Count,
                plan.Files);

            if (plan.Files > _settings.MassRemovalThreshold && confirmed != plan.Files)
            {
                held = plan.Files;
                _logger.LogInformation("Bringing sync folder {FolderId} up to date from the Drive waits for the user's word: {Files} files would go to the Trash", folderId, plan.Files);

                return;
            }

            foreach (var (path, id) in plan.ToTrash)
            {
                _stopping.Token.ThrowIfCancellationRequested();
                await Task.Run(() => trash.MoveToTrash(path, id), CancellationToken.None).WaitAsync(LocalCheckLimit, _stopping.Token).ConfigureAwait(false);
            }

            _logger.LogInformation("Sync folder {FolderId}: {Items} items here that were not as on the Drive went to the Trash; it starts as a folder's first time", folderId, plan.ToTrash.Count);

            await _changes.WaitAsync(_stopping.Token).ConfigureAwait(false);
            try
            {
                if (_folders.Folders.SingleOrDefault(f => f.Id == folderId) is not { Paused: false } still || still.LocalPath != taken.LocalPath)
                {
                    return;
                }

                await ForgetEngineRecordsAsync(folderId).ConfigureAwait(false);
                var state = EngineStateOf(folderId);
                Directory.CreateDirectory(state, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                foreach (var file in Directory.EnumerateFiles(comparison))
                {
                    File.Move(file, Path.Combine(state, Path.GetFileName(file)));
                }

                await TakeUpEarlierCopyAsync(taken with { Paused = still.Paused }).ConfigureAwait(false);
            }
            finally
            {
                _changes.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_stopping.IsCancellationRequested)
        {
            _logger.LogWarning("Bringing sync folder {FolderId} up to date from the Drive failed: {ExceptionType}", folderId, ex.GetType().Name);
            failed = ex is ServiceException said ? said.Message
                : ex is TimeoutException ? "the folder did not answer in time"
                : Failures.Describe(ex, toDrive: false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            try
            {
                if (Directory.Exists(comparison))
                {
                    Directory.Delete(comparison, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            lock (_lock)
            {
                // Waiting for the user's word, or failed: the folder says so and waits for a choice again.
                if (_earlierCopies.TryGetValue(folderId, out var state) && state.Working)
                {
                    _earlierCopies[folderId] = state with { Working = false, FilesToTrash = held };
                    SayMissing(folderId, held is { } files ? EarlierCopyHeldText(files) : failed is { } why ? EarlierCopyFailedText(why) : EarlierCopyText, earlierCopy: true);
                }
            }

            OnChanged();
        }
    }
}
