// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using DADrive.Core.Backend;
using DADrive.Core.Configuration;
using DADrive.Core.Encrypted;
using DADrive.Encryption;
using DADrive.Ipc;
using DADrive.Sync.Safety;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core;

/// <summary>
/// Encrypted folders: sync folders whose Drive folder, at the top of the Drive, holds only names and content encrypted
/// with a key of the folder's own, which Proton never has. The key is locked under the user's DA Drive code in the
/// folder's header file; this computer keeps the header and the key in the vault. See docs/encrypted-folders-plan.md.
/// </summary>
public sealed partial class DADriveService
{
    private const string EncryptedItemPrefix = "encrypted-";

    private const string EncryptedNeedsCode = "An encrypted folder needs your DA Drive code on this computer first: create it, or paste the one your other computers use (Account, DA Drive code).";
    private const string MovedAwayPrefix = "This encrypted folder was moved away from the top of your Drive";
    private const string EncryptedAtTopOnly = "An encrypted folder is a folder at the top of your Drive, and a sync folder of its own.";

    /// <summary>How long setting an encrypted folder up may take on the Drive: a folder and a small file made and read back.</summary>
    private static readonly TimeSpan EncryptedSetUpLimit = TimeSpan.FromSeconds(60);

    /// <summary>The encrypted folders set up on this computer, by the ID of their Drive folder, with their keys.</summary>
    private readonly Dictionary<string, KeptEncryptedFolder> _encrypted = new(StringComparer.Ordinal);

    /// <summary>What each encrypted sync folder's engine found on the Drive that DA Drive did not make there, by sync folder.</summary>
    private readonly Dictionary<int, Dictionary<string, ForeignReason>> _notOurs = [];

    /// <summary>What is said on an encrypted folder's card of its header, when something had to be done about it.</summary>
    private readonly Dictionary<int, string> _headerNotices = [];

    /// <summary>The encrypted sync folders whose header on the Drive is about to be looked at.</summary>
    private readonly HashSet<int> _headerChecks = [];

    /// <summary>How long after a reason to look at a header the look is taken: several reasons in a row make one look.</summary>
    private static readonly TimeSpan HeaderCheckDelay = TimeSpan.FromSeconds(2);

    /// <summary>A folder's key as kept here, with the header it came in (which is put back on the Drive if it goes missing there).</summary>
    private sealed record KeptEncryptedFolder(EncryptedFolder Folder, byte[] Header);

    /// <summary>
    /// Makes a new encrypted folder at the top of the Drive and syncs it with a local folder (which may already hold
    /// files: they go up encrypted). Nothing is uploaded under the folder's key before its header is known to be on the
    /// Drive: without the header, the key could not be had again from the code.
    /// </summary>
    public async Task<FolderInfo> AddNewEncryptedFolderAsync(string localPath, string name, CancellationToken cancellationToken)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (backend, code) = ReadyForEncryptedFolder();
            ThrowIfBadName(name);
            var (localProblem, root) = await CheckNewFolderWithinAsync(localPath, remoteFolderId: string.Empty, cancellationToken).ConfigureAwait(false);
            if (localProblem is not null)
            {
                throw new ServiceException(localProblem);
            }

            ThrowIfWholeDriveSynced(backend);

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(EncryptedSetUpLimit);
            var key = FolderKey.New();
            var header = FolderHeader.Seal(code, key);
            string remoteId;
            try
            {
                var drive = RawClient(backend);
                await foreach (var child in drive.EnumerateAsync(NodeInfo<string>.Directory().WithId(backend.RootFolderId), budget.Token).ConfigureAwait(false))
                {
                    if (!child.IsHeld && string.Equals(child.Name, name, StringComparison.Ordinal))
                    {
                        throw new ServiceException($"There is already an item called {name} at the top of your Drive. Choose another name.");
                    }
                }

                var made = await drive.CreateDirectoryAsync(NodeInfo<string>.Directory().WithParentId(backend.RootFolderId).WithName(name), budget.Token).ConfigureAwait(false);
                remoteId = made.Id ?? throw new ServiceException("The Drive did not say which folder it made. Try again.");

                // The key is kept before anything can be encrypted with it, and the header is on the Drive, read back
                // and found to be the one written, before anything is.
                Keep(remoteId, key, header);
                await UploadAsync(drive, remoteId, existing: null, FolderHeader.FileName, header, budget.Token).ConfigureAwait(false);
                if (await ReadHeaderAsync(drive, remoteId, budget.Token).ConfigureAwait(false) is not { } onDrive || !onDrive.Content.AsSpan().SequenceEqual(header))
                {
                    throw new ServiceException("The new folder's header did not read back from the Drive as it was written, so nothing was put in the folder. Remove the folder on the Drive page and try again.");
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ServiceException("The Drive did not answer in time. Look on the Drive page whether the folder was made, remove it there if so, and try again.");
            }
            catch (Exception ex) when (ex is not (ServiceException or OperationCanceledException))
            {
                _logger.LogWarning("An encrypted folder could not be set up: {ExceptionType}", ex.GetType().Name);
                throw new ServiceException("The encrypted folder could not be set up on the Drive. Look on the Drive page whether it was made, remove it there if so, and try again.");
            }

            return await RegisterEncryptedAsync(localPath, root, remoteId, name).ConfigureAwait(false);
        }
        finally
        {
            _changes.Release();
        }
    }

    /// <summary>
    /// Syncs an encrypted folder that another of the user's computers made. The user says it is encrypted; DA Drive
    /// does not work that out from what the Drive shows. Without a header that this computer's code opens, the folder is
    /// not added at all: never as a plain folder instead, into which every new file would go unencrypted.
    /// </summary>
    public async Task<FolderInfo> AddExistingEncryptedFolderAsync(string localPath, string remoteFolderId, string remoteFolderName, CancellationToken cancellationToken)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (backend, code) = ReadyForEncryptedFolder();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(EncryptedSetUpLimit);
            var (localProblem, root) = await CheckNewFolderWithinAsync(localPath, remoteFolderId, cancellationToken).ConfigureAwait(false);
            var problem = localProblem ?? await CheckDriveFolderOverlapAsync(remoteFolderId, budget.Token).ConfigureAwait(false);
            if (problem is not null)
            {
                throw new ServiceException(problem);
            }

            FolderKey key;
            byte[] header;
            try
            {
                var drive = RawClient(backend);
                var folder = await drive.GetInfoAsync(NodeInfo<string>.Directory().WithId(remoteFolderId), budget.Token).ConfigureAwait(false);
                if (folder.ParentId != backend.RootFolderId || !folder.Attributes.HasFlag(FileAttributes.Directory))
                {
                    throw new ServiceException(EncryptedAtTopOnly + " This one is not at the top.");
                }

                if (await ReadHeaderAsync(drive, remoteFolderId, budget.Token).ConfigureAwait(false) is not { } found)
                {
                    throw new ServiceException("That folder has no header file, so it cannot be opened as an encrypted folder: it is not one, or its header was removed. It is not added as a plain folder instead. If it is one of yours, put its header back from another computer that syncs it.");
                }

                header = found.Content;
                key = FolderHeader.Open(code, header);
            }
            catch (FolderHeaderException ex)
            {
                throw new ServiceException(ex.Problem == FolderHeaderProblem.NotOpened
                    ? "This computer's DA Drive code does not open that folder. Check the code against the one on the computer that made the folder (Account, DA Drive code): the four letters shown there are the same for the same code."
                    : ex.Message);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ServiceException("The Drive did not answer in time. Try again.");
            }
            catch (Exception ex) when (ex is not (ServiceException or OperationCanceledException))
            {
                _logger.LogWarning("An encrypted folder could not be read: {ExceptionType}", ex.GetType().Name);
                throw new ServiceException("That folder could not be read on the Drive. Try again.");
            }

            Keep(remoteFolderId, key, header);

            return await RegisterEncryptedAsync(localPath, root, remoteFolderId, remoteFolderName).ConfigureAwait(false);
        }
        finally
        {
            _changes.Release();
        }
    }

    /// <summary>
    /// The code and, for each encrypted folder set up here, its name and its header as text: to keep together somewhere
    /// safe. With them, <c>dadrive decrypt</c> opens a download of the folder even when the Drive has lost its header.
    /// </summary>
    public RecoverySheet ShowRecoverySheet()
    {
        var code = _code ?? throw new ServiceException("This computer has no DA Drive code yet");
        lock (_lock)
        {
            return new RecoverySheet(
                code.ToString(),
                [.. _folders.Folders.Where(f => f.Encrypted && _encrypted.ContainsKey(f.RemoteFolderId))
                    .Select(f => new RecoverySheetFolder(f.RemoteFolderName, FolderHeader.ToText(_encrypted[f.RemoteFolderId].Header)))]);
        }
    }

    /// <summary>Whether any sync folder here is an encrypted one: the code they are locked with is then not forgotten.</summary>
    private bool HasEncryptedFolders => _folders.Folders.Any(f => f.Encrypted);

    /// <summary>At start, with an account signed in: the keys of the encrypted folders set up here are read from the vault.</summary>
    private void TakeUpEncryptedFolders(IDriveBackend backend)
    {
        // Dropped, not disposed of: an engine that was let go of (stuck on a disk) may still be holding one.
        lock (_lock)
        {
            _encrypted.Clear();
        }

        if (_vault is null || backend.Kind != "proton")
        {
            return;
        }

        foreach (var folder in _folders.Folders.Where(f => f.Encrypted))
        {
            try
            {
                if (_vault.Read(EncryptedItemName(folder.RemoteFolderId)) is { Length: FolderHeader.Size + FolderKey.SecretSize } kept)
                {
                    var header = kept[..FolderHeader.Size];
                    var key = FolderKey.From(kept.AsSpan(FolderHeader.Size), header.AsSpan(6, FolderKey.IdSize));
                    lock (_lock)
                    {
                        _encrypted[folder.RemoteFolderId] = new KeptEncryptedFolder(new EncryptedFolder(folder.RemoteFolderId, key), header);
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or Secrets.VaultItemUnreadableException or IOException or UnauthorizedAccessException)
            {
                // Said on the folder's card when its engine is not started for want of the key.
                _logger.LogWarning("The key of an encrypted folder kept here could not be read: {ExceptionType}", ex.GetType().Name);
            }
        }
    }

    /// <summary>The session ended, or the user signed out: no key stays in use. (Signing out also clears them from the vault.)</summary>
    private void LetGoOfEncryptedFolders(bool forget)
    {
        lock (_lock)
        {
            _encrypted.Clear();
            _notOurs.Clear();
            _headerNotices.Clear();
            _browsing?.Forget();
            _browsing = null;
        }

        if (forget)
        {
            try
            {
                _vault?.DeleteAll(EncryptedItemPrefix);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("The keys of the encrypted folders kept here could not be deleted ({ExceptionType})", ex.GetType().Name);
            }
        }
    }

    /// <summary>The key of an encrypted sync folder, for its engine; null (with the reason for its card) when it cannot be had.</summary>
    private EncryptedFolder? KeyFor(SyncFolder folder, out string? problem)
    {
        problem = null;
        lock (_lock)
        {
            if (_encrypted.TryGetValue(folder.RemoteFolderId, out var kept))
            {
                return kept.Folder;
            }
        }

        problem = "This computer no longer has this encrypted folder's key, so it is not synced. Remove it from the list and add it again as an encrypted folder from another computer (your DA Drive code opens it).";

        return null;
    }

    /// <summary>The removed sync folder was an encrypted one: its key is not kept here any longer.</summary>
    private void ForgetEncryptedFolder(SyncFolder removed)
    {
        if (!removed.Encrypted)
        {
            return;
        }

        lock (_lock)
        {
            _encrypted.Remove(removed.RemoteFolderId);
            _notOurs.Remove(removed.Id);
            _headerNotices.Remove(removed.Id);
        }

        try
        {
            _vault?.Delete(EncryptedItemName(removed.RemoteFolderId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The key of a removed encrypted folder could not be deleted ({ExceptionType})", ex.GetType().Name);
        }
    }

    private (IDriveBackend Backend, DADriveCode Code) ReadyForEncryptedFolder()
    {
        if (_foldersUnreadable)
        {
            throw new ServiceException("The list of sync folders could not be read, and adding one would write over it. Restart DA Drive to try reading it again.");
        }

        var backend = _backend;
        if (backend is null || !_backendReady)
        {
            throw new ServiceException("Sign in first");
        }

        if (backend.Kind != "proton" || _vault is null)
        {
            throw new ServiceException(_vault is null
                ? "Encrypted folders need the desktop keyring, which DA Drive could not use."
                : "Encrypted folders are for a Proton Drive only.");
        }

        return (backend, _code ?? throw new ServiceException(EncryptedNeedsCode));
    }

    /// <summary>
    /// An encrypted folder is at the top of the Drive, so a sync folder of the whole Drive holds every one: the two
    /// would sync the same items, which DA Drive never does.
    /// </summary>
    private void ThrowIfWholeDriveSynced(IDriveBackend backend)
    {
        if (_folders.Folders.FirstOrDefault(f => f.RemoteFolderId == backend.RootFolderId) is { } whole)
        {
            throw new ServiceException($"Your whole Drive is synced as one folder ({whole.LocalPath}), and an encrypted folder is a sync folder of its own at the top of the Drive. Sync the folders of your Drive one by one instead, then add the encrypted folder.");
        }
    }

    private void Keep(string remoteFolderId, FolderKey key, byte[] header)
    {
        try
        {
            _vault!.Write(EncryptedItemName(remoteFolderId), [.. header, .. key.Secret]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("An encrypted folder's key could not be kept ({ExceptionType})", ex.GetType().Name);
            throw new ServiceException("The folder's key could not be saved on this computer, so the folder was not set up. Try again.");
        }

        lock (_lock)
        {
            _encrypted[remoteFolderId] = new KeptEncryptedFolder(new EncryptedFolder(remoteFolderId, key), header);
        }
    }

    private async Task<FolderInfo> RegisterEncryptedAsync(string localPath, SyncRootIdentity root, string remoteFolderId, string remoteFolderName)
    {
        var id = FirstUnusedFolderId(_folders.NextId);
        var folder = new SyncFolder(id, Path.TrimEndingDirectorySeparator(Path.GetFullPath(localPath)), root.FolderId, remoteFolderId, remoteFolderName, LocalFileSystemId: root.FileSystemId, Encrypted: true);
        SaveFolders(_folders with { NextId = id + 1, Folders = [.. _folders.Folders, folder], AccountId = _backend!.AccountId });
        _foldersNotice = null;
        StartRecordsForNewFolder(folder);

        // Saved: it starts, whether the app that asked is still waiting or not.
        await StartEngineAsync(folder, _stopping.Token).ConfigureAwait(false);
        OnChanged();

        return GetState().Folders.Single(f => f.Id == folder.Id);
    }

    /// <summary>
    /// Why an encrypted sync folder cannot be synced where its Drive folder now is, or null if it can: an encrypted
    /// folder is a folder at the top of the Drive. One that was moved away is not synced until it is moved back; nothing
    /// on the computer is removed. If the Drive does not answer in a few seconds, syncing starts: the folder is encrypted
    /// either way, and the question is asked again at the next start.
    /// </summary>
    private async Task<string?> EncryptedPlaceProblemAsync(SyncFolder folder, IDriveBackend backend, CancellationToken cancellationToken)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            var onDrive = await RawClient(backend).GetInfoAsync(NodeInfo<string>.Directory().WithId(folder.RemoteFolderId), limit.Token).ConfigureAwait(false);

            return onDrive.ParentId == backend.RootFolderId
                ? null
                : MovedAwayPrefix + ", so it is not synced. Move it back there (on the Drive page or on the web); nothing here was removed.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Where an encrypted folder is on the Drive could not be asked: {ExceptionType}", ex.GetType().Name);

            return null;
        }
    }

    /// <summary>What the folder's card says of its encryption beside its status; null if nothing. Called under the lock.</summary>
    private string? EncryptionNoteOf(SyncFolder folder)
    {
        if (!folder.Encrypted)
        {
            return _engines.TryGetValue(folder.Id, out var engine) && engine.EncryptedInside.Count is > 0 and var inside
                ? inside == 1
                    ? "An encrypted folder is inside this folder on the Drive. It is not synced through here: an encrypted folder is synced only as a sync folder of its own."
                    : $"{inside} encrypted folders are inside this folder on the Drive. They are not synced through here: an encrypted folder is synced only as a sync folder of its own."
                : null;
        }

        var notes = new List<string>(2);
        if (_headerNotices.TryGetValue(folder.Id, out var header))
        {
            notes.Add(header);
        }

        if (_notOurs.TryGetValue(folder.Id, out var notOurs) && notOurs.Count > 0)
        {
            notes.Add(notOurs.Count == 1
                ? "One item in this folder on the Drive was not made by DA Drive (added or renamed on the web, or by the server), so it is not synced. Look at it on the Drive page."
                : $"{notOurs.Count} items in this folder on the Drive were not made by DA Drive (added or renamed on the web, or by the server), so they are not synced. Look at them on the Drive page.");
        }

        return notes.Count == 0 ? null : string.Join(" ", notes);
    }

    /// <summary>
    /// An item an engine's feed said was not ours, when only its parent was known: looked up on the Drive, and counted
    /// only if it is in the encrypted folder (the feed is the whole Drive's).
    /// </summary>
    private async Task CountIfInFolderAsync(int folderId, string rootId, string id, ForeignReason reason)
    {
        try
        {
            if (_backend is not { } backend)
            {
                return;
            }

            // Asked of the Drive as it is: through the Drive page's view an item that is not ours cannot be asked about.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            limit.CancelAfter(BrowserCallLimit);
            var drive = RawClient(backend);
            var current = id;
            var inFolder = false;
            for (var depth = 0; depth < 512 && !inFolder; depth++)
            {
                var info = await drive.GetInfoAsync(NodeInfo<string>.Empty().WithId(current), limit.Token).ConfigureAwait(false);
                if (info.ParentId is not { Length: > 0 } parent || parent == current)
                {
                    break;
                }

                inFolder = parent == rootId;
                current = parent;
            }

            if (!inFolder)
            {
                return;
            }

            lock (_lock)
            {
                if (_folders.Folders.Any(f => f.Id == folderId))
                {
                    NotOursOf(folderId)[id] = reason;
                }
            }

            OnChanged();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_stopping.IsCancellationRequested)
        {
            // Not found, or the Drive did not answer: it is met again when its folder is next listed.
            _logger.LogDebug("Whether an item not made by DA Drive is in an encrypted folder could not be asked: {ExceptionType}", ex.GetType().Name);
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    /// <summary>Called under the lock.</summary>
    private Dictionary<string, ForeignReason> NotOursOf(int folderId)
    {
        if (!_notOurs.TryGetValue(folderId, out var found))
        {
            _notOurs[folderId] = found = new Dictionary<string, ForeignReason>(StringComparer.Ordinal);
        }

        return found;
    }

    /// <summary>
    /// What an encrypted sync folder's engine tells of what it finds on the Drive. Called on the engine's threads:
    /// everything here answers at once, and anything that asks the Drive is started and not waited for.
    /// </summary>
    private sealed class FolderWitness(DADriveService service, int folderId) : IEncryptionWitness
    {
        /// <summary>The most items counted for a folder: a server able to make thousands must not be able to fill memory with them.</summary>
        private const int CountedAtMost = 10_000;

        public void Foreign(string rootId, string id, string? parentId, ForeignReason reason, bool inFolderForSure)
        {
            if (!inFolderForSure)
            {
                _ = service.CountIfInFolderAsync(folderId, rootId, id, reason);

                return;
            }

            bool added;
            lock (service._lock)
            {
                var notOurs = service.NotOursOf(folderId);
                added = notOurs.Count < CountedAtMost && notOurs.TryAdd(id, reason);
            }

            if (added)
            {
                service.OnChanged();
            }
        }

        public void Passed(string rootId, string id, bool content)
        {
            // A name that reads right says nothing of content that did not open: only content that opened takes that back.
            bool removed;
            lock (service._lock)
            {
                removed = service._notOurs.TryGetValue(folderId, out var notOurs)
                    && notOurs.TryGetValue(id, out var reason)
                    && (content || reason != ForeignReason.Content)
                    && notOurs.Remove(id);
            }

            if (removed)
            {
                service.OnChanged();
            }
        }

        public void Header(string rootId, string headerId, bool listed)
        {
            // What the feed says of the header (changed, renamed, removed) is looked into: see CheckHeaderAsync.
            if (!listed)
            {
                service.ScheduleHeaderCheck(folderId);
            }
        }

        public void Root(string rootId, string? parentId)
        {
            // Moved, perhaps: away from the top of the Drive (it is then not synced), or back to it.
            _ = service.RecheckEncryptedPlaceAsync(folderId);
        }
    }

    /// <summary>
    /// The Drive said something of an encrypted sync folder's own Drive folder: if it has been moved away from the top
    /// of the Drive, syncing it stops (nothing on the computer is removed); if it is back, syncing starts again.
    /// </summary>
    private async Task RecheckEncryptedPlaceAsync(int folderId)
    {
        try
        {
            await _changes.WaitAsync(_stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (_backend is not { } backend || _folders.Folders.FirstOrDefault(f => f.Id == folderId && f.Encrypted) is not { } folder)
            {
                return;
            }

            bool running;
            string? shown;
            lock (_lock)
            {
                running = _engines.ContainsKey(folderId);
                shown = _folderProblems.TryGetValue(folderId, out var problem) ? problem.Message : null;
            }

            var away = await EncryptedPlaceProblemAsync(folder, backend, _stopping.Token).ConfigureAwait(false);
            if (away is not null && running)
            {
                await StopEngineAsync(folderId).ConfigureAwait(false);
                lock (_lock)
                {
                    _folderProblems[folderId] = (away, Missing: false);
                }

                _logger.LogWarning("Encrypted sync folder {FolderId} was moved away from the top of the Drive; it is not synced until it is back", folderId);
            }

            if (away is not null)
            {
                // Its engine is stopped, so nothing will say when it is back: looked at again after a while.
                var again = _folderOptions.EncryptedPlaceRecheck ?? TimeSpan.FromMinutes(2);
                _ = Task.Delay(again, _stopping.Token).ContinueWith(
                    _ => RecheckEncryptedPlaceAsync(folderId),
                    _stopping.Token,
                    TaskContinuationOptions.OnlyOnRanToCompletion,
                    TaskScheduler.Default);
            }
            else if (away is null && !running && shown is not null && shown.StartsWith(MovedAwayPrefix, StringComparison.Ordinal) && !folder.Paused)
            {
                await StartEngineAsync(folder, _stopping.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Whether an encrypted folder is still at the top of the Drive could not be acted on: {ExceptionType}", ex.GetType().Name);
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>
    /// Has an encrypted folder's header on the Drive looked at, shortly: when the folder's sync starts, and whenever
    /// the Drive's feed says something of the header file.
    /// </summary>
    private void ScheduleHeaderCheck(int folderId)
    {
        lock (_lock)
        {
            if (!_headerChecks.Add(folderId))
            {
                return;
            }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(HeaderCheckDelay, _stopping.Token).ConfigureAwait(false);
                lock (_lock)
                {
                    _headerChecks.Remove(folderId);
                }

                await CheckHeaderAsync(folderId).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Stopping.
            }
        });
    }

    /// <summary>
    /// The header must never be on this computer only: the folder's key is random, so the code alone opens nothing
    /// without it. If the header is gone from the Drive, or is not one that gives the folder's key, this computer's copy
    /// is put back, and the folder's card says so. Its removal is never taken as a change to sync.
    /// </summary>
    private async Task CheckHeaderAsync(int folderId)
    {
        SyncFolder? folder;
        KeptEncryptedFolder? kept;
        IDriveBackend? backend;
        DADriveCode? code;
        lock (_lock)
        {
            folder = _folders.Folders.FirstOrDefault(f => f.Id == folderId && f.Encrypted);
            kept = folder is null ? null : _encrypted.GetValueOrDefault(folder.RemoteFolderId);
            backend = _backendReady ? _backend : null;
            code = _code;
        }

        if (folder is null || kept is null || backend is null)
        {
            return;
        }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            limit.CancelAfter(EncryptedSetUpLimit);
            var drive = RawClient(backend);
            var found = await ReadHeaderAsync(drive, folder.RemoteFolderId, limit.Token).ConfigureAwait(false);
            if (found is { } onDrive)
            {
                if (onDrive.Content.AsSpan().SequenceEqual(kept.Header))
                {
                    return;
                }

                // Another of the user's computers may have put its copy back first: other bytes, the same key.
                try
                {
                    if (code is not null && FolderHeader.Open(code, onDrive.Content).Matches(kept.Folder.Key))
                    {
                        return;
                    }
                }
                catch (FolderHeaderException)
                {
                    // Not a header that gives this folder's key: replaced below.
                }
            }

            await UploadAsync(drive, folder.RemoteFolderId, found?.File, FolderHeader.FileName, kept.Header, limit.Token).ConfigureAwait(false);
            var when = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            lock (_lock)
            {
                _headerNotices[folderId] = found is null
                    ? $"This folder's header file was gone from the Drive (removed on the web, or by the server). DA Drive put it back from this computer's copy on {when} UTC: without it your code alone could not open the folder."
                    : $"This folder's header file on the Drive had been changed, not by DA Drive. DA Drive put this computer's copy back on {when} UTC.";
            }

            _logger.LogWarning("The header of encrypted sync folder {FolderId} was {What} on the Drive; this computer's copy was put back", folderId, found is null ? "missing" : "changed");
            OnChanged();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_stopping.IsCancellationRequested)
        {
            // Asked again at the next start, or when the feed next says something of the header.
            _logger.LogInformation("The header of an encrypted folder could not be checked on the Drive: {ExceptionType}", ex.GetType().Name);
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    /// <summary>The Drive page's view of encrypted folders, for the session signed in.</summary>
    private BrowsingEncryptedFolders? _browsing;

    /// <summary>
    /// The layer the Drive page changes the Drive through, for encrypted folders: inside one it works as anywhere,
    /// with names and content encrypted on the way; without the folder's key, nothing in it can be changed from here.
    /// </summary>
    private IFileSystemClient<string> BrowsingLayer(IDriveBackend backend, IFileSystemClient<string> client)
    {
        if (backend.Kind != "proton")
        {
            return client;
        }

        var browsing = new BrowsingEncryptedFolders(
            client,
            backend.RootFolderId,
            id =>
            {
                lock (_lock)
                {
                    return _encrypted.GetValueOrDefault(id)?.Folder;
                }
            },
            () => _code);
        lock (_lock)
        {
            _browsing = browsing;
        }

        return new EncryptedFileSystemClient(client, browsing, null);
    }

    /// <summary>Whether the Drive folder is known to be an encrypted folder: one set up here, or one the Drive page has found to be.</summary>
    private bool IsEncryptedFolderOnDrive(string id)
    {
        lock (_lock)
        {
            return _encrypted.ContainsKey(id) || _browsing?.IsRoot(id) == true;
        }
    }

    /// <summary>
    /// Why the Drive folder cannot be added as a plain sync folder, if it is an encrypted one: everything put into it
    /// from here would go up unencrypted. Looked at within a few seconds; what is not found then is caught when the
    /// folder is listed for syncing (<see cref="EncryptedFolderGuard"/>), before anything is synced.
    /// </summary>
    private async Task<string?> EncryptedProblemOfPlainAddAsync(string remoteFolderId, CancellationToken cancellationToken)
    {
        const string refusal = "That Drive folder is an encrypted folder. Add it as \"an encrypted Drive folder from another computer\" instead: as a plain folder, everything put into it here would go up unencrypted.";
        if (IsEncryptedFolderOnDrive(remoteFolderId))
        {
            return refusal;
        }

        if (_backend is not { Kind: "proton" } backend)
        {
            return null;
        }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            var drive = RawClient(backend);
            var folder = await drive.GetInfoAsync(NodeInfo<string>.Directory().WithId(remoteFolderId), limit.Token).ConfigureAwait(false);
            if (folder.ParentId == backend.RootFolderId)
            {
                return await ReadHeaderAsync(drive, remoteFolderId, limit.Token).ConfigureAwait(false) is not null ? refusal : null;
            }

            // Below the top: a folder somewhere inside an encrypted folder is as much a part of it as the folder itself.
            BrowsingEncryptedFolders? browsing;
            lock (_lock)
            {
                browsing = _browsing;
            }

            return browsing is not null && await browsing.OfChildrenAsync(remoteFolderId, toChange: true, limit.Token).ConfigureAwait(false) is not null
                ? "That Drive folder is inside an encrypted folder. An encrypted folder is synced whole, as a sync folder of its own: add that one as \"an encrypted Drive folder from another computer\"."
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Whether a Drive folder is an encrypted one could not be asked before adding it: {ExceptionType}", ex.GetType().Name);

            return null;
        }
    }

    /// <summary>The header file at the top of a Drive folder, as the Drive has it; null if there is none.</summary>
    private static async Task<(NodeInfo<string> File, byte[] Content)?> ReadHeaderAsync(IFileSystemClient<string> drive, string folderId, CancellationToken cancellationToken)
    {
        await foreach (var child in drive.EnumerateAsync(NodeInfo<string>.Directory().WithId(folderId), cancellationToken).ConfigureAwait(false))
        {
            if (!child.IsHeld && !child.Attributes.HasFlag(FileAttributes.Directory) && child.Name == FolderHeader.FileName)
            {
                // A header is 82 bytes: anything much larger is not read at all.
                return child.Size is >= 0 and <= 4096 ? (child, await DownloadAsync(drive, child, cancellationToken).ConfigureAwait(false)) : (child, []);
            }
        }

        return null;
    }

    /// <summary>The vault's name for a folder's key: the Drive's ID for the folder, as a name a file can have.</summary>
    private static string EncryptedItemName(string remoteFolderId) =>
        EncryptedItemPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(remoteFolderId)))[..32];
}
