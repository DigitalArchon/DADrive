// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using DADrive.Core.Backend;
using DADrive.Core.Configuration;
using DADrive.Core.Encrypted;
using DADrive.Encryption;
using DADrive.Ipc;
using DADrive.Sync.Linux.FileSystem;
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
    private const string ArchiveKeyPrefix = "archive-key-";

    private const string EncryptedNeedsCode = "An encrypted folder needs your DA Drive code on this computer first: create it, or paste the one your other computers use (Account, DA Drive code).";
    private const string MovedAwayPrefix = "This encrypted folder was moved away from the top of your Drive";
    private const string MovedAwayText = MovedAwayPrefix + ", so it is not synced. Move it back there (on the Drive page or on the web); nothing here was removed.";
    private const string EncryptedAtTopOnly = "An encrypted folder is a folder at the top of your Drive, and a sync folder of its own.";

    /// <summary>How long setting an encrypted folder up may take on the Drive: a folder and a small file made and read back.</summary>
    private static readonly TimeSpan EncryptedSetUpLimit = TimeSpan.FromSeconds(60);

    /// <summary>How long one question about an encrypted folder is given on the Drive.</summary>
    private static readonly TimeSpan EncryptedAskLimit = TimeSpan.FromSeconds(10);

    /// <summary>The encrypted folders set up on this computer, by the ID of their Drive folder, with their keys.</summary>
    private readonly Dictionary<string, KeptEncryptedFolder> _encrypted = new(StringComparer.Ordinal);

    /// <summary>What each encrypted sync folder's engine found on the Drive that DA Drive did not make there, by sync folder.</summary>
    private readonly Dictionary<int, Dictionary<string, ForeignReason>> _notOurs = [];

    /// <summary>One at a time writes down what was found not to be ours (<see cref="SaveNotOurs"/>).</summary>
    private readonly object _notOursSaving = new();

    /// <summary>
    /// Which encrypted folder set up here a Drive folder is in (the folder's ID; empty for none): learned from what the
    /// engines list and hear, and, for a folder met in no other way, by asking the Drive once.
    /// </summary>
    private readonly ConcurrentDictionary<string, string> _insideOf = new(StringComparer.Ordinal);

    /// <summary>The most Drive folders remembered in <see cref="_insideOf"/>; beyond it, it is learned anew.</summary>
    private const int InsideKnownAtMost = 200_000;

    /// <summary>Items the feed said were not ours, whose folder is not known yet: by that folder, waiting to be placed.</summary>
    private readonly Dictionary<string, List<(int FolderId, string RootId, string Id, ForeignReason Reason)>> _toPlace = new(StringComparer.Ordinal);

    /// <summary>The most folders waiting to be placed, and items per folder: what is beyond is met when its folder is next listed.</summary>
    private const int PlacedAtMost = 500;

    /// <summary>How long is left between two questions to the Drive about where a folder is: never a burst of them.</summary>
    private static readonly TimeSpan PlacingPause = TimeSpan.FromMilliseconds(250);

    private bool _placing;

    /// <summary>What is said on an encrypted folder's card of its header, when something had to be done about it; and whether that is still to be done.</summary>
    private readonly Dictionary<int, (string Text, bool Unsettled)> _headerNotices = [];

    /// <summary>How many times each folder's header was put back over another on the Drive since the service started.</summary>
    private readonly Dictionary<int, int> _headerPutBack = [];

    /// <summary>
    /// How many times a header is put back over one that does not give the folder's key before DA Drive stops: something
    /// else keeps changing it, and two computers do not write over each other's header for ever.
    /// </summary>
    private const int HeaderPutBackAtMost = 3;

    /// <summary>
    /// How many times each folder's header was found gone from the Drive and put back since the service started, and
    /// when it last was (a tick count). A header that is gone is always put back: no computer of the user's removes one,
    /// so there is nobody to give way to, and without it the code alone opens nothing. Only the time left between two
    /// tries grows (<see cref="HeaderPauseAfter"/>).
    /// </summary>
    private readonly Dictionary<int, (int Times, long At)> _headerGonePutBack = [];

    /// <summary>How long after a reason to look at a header the look is taken: several reasons in a row make one look.</summary>
    private static readonly TimeSpan HeaderCheckDelay = TimeSpan.FromSeconds(2);

    /// <summary>How often a header is looked at with no reason to: a server that takes it away need not say so.</summary>
    private static readonly TimeSpan HeaderCheckEvery = TimeSpan.FromHours(6);

    /// <summary>How long after a header could not be looked at, or put back, it is tried again.</summary>
    private static readonly TimeSpan HeaderRetryAfter = TimeSpan.FromMinutes(5);

    private FolderUpkeep? _headerUpkeep;
    private FolderUpkeep? _placeUpkeep;

    /// <summary>The looks taken at encrypted folders' headers: one per folder at a time, however often asked for.</summary>
    private FolderUpkeep HeaderUpkeep => LazyInitializer.EnsureInitialized(ref _headerUpkeep, () => new FolderUpkeep(CheckHeaderAsync, _stopping.Token));

    /// <summary>The looks taken at where encrypted folders are on the Drive.</summary>
    private FolderUpkeep PlaceUpkeep => LazyInitializer.EnsureInitialized(ref _placeUpkeep, () => new FolderUpkeep(RecheckEncryptedPlaceAsync, _stopping.Token));

    /// <summary>A folder's key as kept here, with the header it came in (which is put back on the Drive if it goes missing there).</summary>
    private sealed record KeptEncryptedFolder(EncryptedFolder Folder, byte[] Header);

    /// <summary>
    /// Makes a new encrypted folder at the top of the Drive and syncs it with a local folder (which may already hold
    /// files: they go up encrypted). Nothing is uploaded under the folder's key before its header is known to be on the
    /// Drive: without the header, the key could not be had again from the code.
    /// </summary>
    /// <param name="ownCode">For an archive with a code of its own: the code its header is locked with, instead of the DA Drive code (which it then does not need).</param>
    /// <param name="archive">For an archive: what is kept of it beside the folder.</param>
    public async Task<FolderInfo> AddNewEncryptedFolderAsync(string localPath, string name, CancellationToken cancellationToken, DADriveCode? ownCode = null, SyncArchive? archive = null)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var (backend, accountCode) = ReadyForEncryption(needsCode: ownCode is null);
            var code = ownCode ?? accountCode!;
            ThrowIfTooWeakForNewData(code);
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
            var drive = RawClient(backend);
            string? remoteId = null;
            try
            {
                var there = new HashSet<string>(StringComparer.Ordinal);
                await foreach (var child in drive.EnumerateAsync(NodeInfo<string>.Directory().WithId(backend.RootFolderId), budget.Token).ConfigureAwait(false))
                {
                    if (!child.IsHeld && string.Equals(child.Name, name, StringComparison.Ordinal))
                    {
                        throw new ServiceException($"There is already an item called {name} at the top of your Drive. Choose another name.");
                    }

                    if (child.Id is { Length: > 0 } id)
                    {
                        there.Add(id);
                    }
                }

                var made = await drive.CreateDirectoryAsync(NodeInfo<string>.Directory().WithParentId(backend.RootFolderId).WithName(name), budget.Token).ConfigureAwait(false);
                if (made.Id is not { Length: > 0 } madeId || there.Contains(madeId) || madeId == backend.RootFolderId)
                {
                    // Not a folder made just now: nothing is done with it, and nothing of it is removed.
                    throw new ServiceException("The Drive did not answer with a new folder, so the encrypted folder was not set up. Try again.");
                }

                // An encrypted folder is at the top of the Drive, and this one was asked for there. The ID the Drive
                // answered with is looked at before anything is done with it: it must be a folder at the top, of the
                // name asked for, with nothing in it, and none that is synced already. A folder elsewhere on the Drive
                // (an ID is the server's to choose) is not made an encrypted folder, and nothing of it is removed.
                var back = await drive.GetInfoAsync(NodeInfo<string>.Directory().WithId(madeId), budget.Token).ConfigureAwait(false);
                var holdsSomething = false;
                await foreach (var _ in drive.EnumerateAsync(NodeInfo<string>.Directory().WithId(madeId), budget.Token).ConfigureAwait(false))
                {
                    holdsSomething = true;
                    break;
                }

                bool synced;
                lock (_lock)
                {
                    synced = _folders.Folders.Any(f => f.RemoteFolderId == madeId) || _insideOf.ContainsKey(madeId);
                }

                if (back.IsHeld || !back.Attributes.HasFlag(FileAttributes.Directory) || back.ParentId != backend.RootFolderId || !string.Equals(back.Name, name, StringComparison.Ordinal) || holdsSomething || synced)
                {
                    throw new ServiceException("The Drive did not answer with a new, empty folder at the top of your Drive, so the encrypted folder was not set up. Try again.");
                }

                remoteId = madeId;

                // The key is kept before anything can be encrypted with it, and the header is on the Drive, read back
                // and found to be the one written, before anything is.
                Keep(remoteId, key, header, archive is not null, archive?.OwnCode == true);
                await UploadAsync(drive, remoteId, existing: null, FolderHeader.FileName, header, budget.Token).ConfigureAwait(false);
                if (await ReadHeaderAsync(drive, remoteId, budget.Token).ConfigureAwait(false) is not { } onDrive || !onDrive.Content.AsSpan().SequenceEqual(header))
                {
                    throw new ServiceException("The new folder's header did not read back from the Drive as it was written, so nothing was put in the folder.");
                }
            }
            catch (Exception ex) when (remoteId is not null)
            {
                // The folder was made and is not an encrypted folder yet: its key is not kept (nothing may be encrypted
                // with a key whose header is not known to be on the Drive), and the folder is taken away again if it can be.
                Unkeep(remoteId);
                var undoing = Task.Run(() => RemoveUnfinishedFolderAsync(drive, backend.RootFolderId, remoteId), CancellationToken.None);
                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                {
                    // Stopped by the user: not kept waiting for the Drive.
                    throw;
                }

                // Not waited for past its limit, whatever the request does with its cancellation.
                var removed = false;
                try
                {
                    removed = await undoing.WaitAsync(EncryptedAskLimit + TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Left: said below.
                }

                var what = ex switch
                {
                    ServiceException => ex.Message,
                    OperationCanceledException => "The Drive did not answer in time, so the encrypted folder was not set up.",
                    _ => "The encrypted folder could not be set up on the Drive.",
                };
                if (ex is not (ServiceException or OperationCanceledException))
                {
                    _logger.LogWarning("An encrypted folder could not be set up: {ExceptionType}", ex.GetType().Name);
                }

                throw new ServiceException(what + (removed
                    ? " The folder made for it on the Drive was removed again. Try again."
                    : $" A folder called {name} may be left at the top of your Drive: remove it on the Drive page, then try again."));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ServiceException($"The Drive did not answer in time, so the encrypted folder was not set up. Look on the Drive page whether a folder called {name} was made all the same, remove it there if so, and try again.");
            }
            catch (Exception ex) when (ex is not (ServiceException or OperationCanceledException))
            {
                _logger.LogWarning("An encrypted folder could not be set up: {ExceptionType}", ex.GetType().Name);
                throw new ServiceException($"The encrypted folder could not be set up on the Drive. Look on the Drive page whether a folder called {name} was made all the same, remove it there if so, and try again.");
            }

            try
            {
                // Keep the wrapped header with the archive. Its code can recover the key after sign-out
                // even if the Drive's copy of the header is gone.
                var kept = archive is null ? null : archive with { Header = FolderHeader.ToText(header) };

                return await RegisterEncryptedAsync(localPath, root, remoteId, name, key, cancellationToken, kept).ConfigureAwait(false);
            }
            catch (Exception) when (!_folders.Folders.Any(f => f.RemoteFolderId == remoteId))
            {
                // Not on the list after all: its key is not kept either. (The folder is whole on the Drive, with its
                // header: it can be added as an encrypted folder from there.)
                Unkeep(remoteId);
                throw;
            }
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
    public async Task<FolderInfo> AddExistingEncryptedFolderAsync(string localPath, string remoteFolderId, string remoteFolderName, CancellationToken cancellationToken, string? recoveryHeader = null)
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
                if (await NotTheEncryptedFolderItselfAsync(drive, backend, remoteFolderId, budget.Token).ConfigureAwait(false) is { } notIt)
                {
                    throw new ServiceException(notIt + " Nothing was added.");
                }

                var found = await ReadHeaderAsync(drive, remoteFolderId, budget.Token).ConfigureAwait(false);
                header = ChooseHeader(found?.Content, recoveryHeader);
                key = FolderHeader.Open(code, header, budget.Token);
                if (OtherFolderWithThisHeader(key, remoteFolderId) is { } other)
                {
                    throw new ServiceException(HeaderOfAnother(other) + " It was not added.");
                }

                using var names = new NameCipher(key);
                var (opened, items) = await NamesOpenedAsync(drive, remoteFolderId, names, budget.Token).ConfigureAwait(false);
                if (items > 0 && opened == 0)
                {
                    throw new ServiceException(NotThisFoldersHeader + " It was not added. If it is one of yours, sync something into it from the computer that made it, or take out what was put into it on the web, and try again.");
                }

                if (await BothSidesHoldFilesAsync(drive, remoteFolderId, localPath, budget.Token).ConfigureAwait(false) is { } both)
                {
                    throw new ServiceException(both + " Nothing was added.");
                }

                if (found is null)
                {
                    // Create only. A header created concurrently belongs to the folder and must survive.
                    await UploadAsync(drive, remoteFolderId, null, FolderHeader.FileName, header, budget.Token).ConfigureAwait(false);
                    var uploaded = await ReadHeaderAsync(drive, remoteFolderId, budget.Token).ConfigureAwait(false);
                    if (uploaded is null || !uploaded.Value.Content.AsSpan().SequenceEqual(header))
                    {
                        throw new ServiceException("The restored header could not be verified. The folder was not added.");
                    }
                }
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
            try
            {
                return await RegisterEncryptedAsync(localPath, root, remoteFolderId, remoteFolderName, key, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (!_folders.Folders.Any(f => f.RemoteFolderId == remoteFolderId))
            {
                // Not on the list after all: its key is not kept either.
                Unkeep(remoteFolderId);
                throw;
            }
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
                [.. _folders.Folders.Where(f => f.Encrypted && f.Archive is not { OwnCode: true } && _encrypted.ContainsKey(f.RemoteFolderId))
                    .Select(f => new RecoverySheetFolder(f.RemoteFolderName, FolderHeader.ToText(_encrypted[f.RemoteFolderId].Header), _encrypted[f.RemoteFolderId].Folder.Key.Check))], code.IsPassphrase);
        }
    }

    /// <summary>A code pasted on a computer that has encrypted folders set up must be the one their headers open with.</summary>
    private void ThrowIfNotTheCodeOfFoldersHere(DADriveCode code)
    {
        List<KeptEncryptedFolder> kept;
        lock (_lock)
        {
            // Not an archive with a code of its own: the DA Drive code does not open it, by design.
            var ownCode = _folders.Folders.Where(f => f.Archive is { OwnCode: true }).Select(f => f.RemoteFolderId).ToHashSet(StringComparer.Ordinal);
            kept = [.. _encrypted.Where(e => !ownCode.Contains(e.Key)).Select(e => e.Value)];
        }

        foreach (var folder in kept)
        {
            try
            {
                if (FolderHeader.Open(code, folder.Header).Matches(folder.Folder.Key))
                {
                    continue;
                }
            }
            catch (FolderHeaderException)
            {
                // Not the code it was locked with.
            }

            throw new ServiceException("That code does not open the encrypted folders set up on this computer, so it is not the code they were made with. Paste the code your other computers show (Account, DA Drive code): the four letters shown there are the same for the same code.");
        }
    }

    /// <summary>Whether any sync folder here is an encrypted one locked with the DA Drive code: the code is then not forgotten.</summary>
    private bool HasEncryptedFolders => _folders.Folders.Any(f => f.Encrypted && f.Archive is not { OwnCode: true });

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

        // What is kept of an encrypted folder that is not on the list any more (another account's, or one whose setting
        // up did not finish) is of no use here, and a key is not left lying about. Never when the list itself could
        // not be read this time: then nothing says which folders there are, and every key would go.
        try
        {
            var leftOver = !_foldersReadWhole ? 0 : _vault.DeleteAllBut(EncryptedItemPrefix, [TopAnswersItemName, .. _folders.Folders.Where(f => f.Encrypted).Select(f => EncryptedItemName(f.RemoteFolderId))]);
            if (_foldersReadWhole)
            {
                leftOver += _vault.DeleteAllBut(ArchiveKeyPrefix, [.. _folders.Folders.Where(f => f.Encrypted && f.Archive is not null).Select(f => EncryptedItemName(f.RemoteFolderId, true))]);
            }

            if (leftOver > 0)
            {
                _logger.LogInformation("{Count} keys of encrypted folders that are no longer on the list were deleted", leftOver);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Keys of encrypted folders no longer on the list could not be deleted ({ExceptionType})", ex.GetType().Name);
        }

        foreach (var folder in _folders.Folders.Where(f => f.Encrypted))
        {
            if (folder.Archive is { OwnCode: true, ForgetKey: true } && folder.Paused)
            {
                // An archive whose key is forgotten when a run ends, stopped: a key left from a run that was cut off
                // (DA Drive ended before it could forget it) goes now.
                Unkeep(folder.RemoteFolderId);
                continue;
            }

            try
            {
                var item = EncryptedItemName(folder.RemoteFolderId, folder.Archive is not null);
                var kept = _vault.Read(item);
                if (folder.Archive is not null && kept is null && _vault.Read(EncryptedItemName(folder.RemoteFolderId)) is { } legacy)
                {
                    _vault.Write(item, legacy);
                    _vault.Delete(EncryptedItemName(folder.RemoteFolderId));
                    kept = legacy;
                }

                if (kept is not null &&
                    (kept.Length == FolderHeader.Size + FolderKey.SecretSize || kept.Length == FolderHeader.MaxSize + FolderKey.SecretSize))
                {
                    var header = kept[..^FolderKey.SecretSize];
                    var key = FolderKey.From(kept.AsSpan(header.Length), header.AsSpan(6, FolderKey.IdSize));
                    lock (_lock)
                    {
                        _encrypted[folder.RemoteFolderId] = new KeptEncryptedFolder(new EncryptedFolder(folder.RemoteFolderId, key) { PrivateRecords = folder.Archive?.OwnCode == true }, header);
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
        if (!forget)
        {
            // What the cards said is kept for when the same account signs in again.
            SaveNotOursNow();
        }

        lock (_lock)
        {
            // First: a transfer still queued under this session finds the view closed, not a folder without its key.
            _browsing?.Close();
            _browsing = null;
            _foreign = null;
            _encrypted.Clear();
            _unlocked.Clear();
            _notOurs.Clear();
            _notOursShown.Clear();
            _headerNotices.Clear();
            _toPlace.Clear();
            if (forget)
            {
                _headerPutBack.Clear();
                _headerGonePutBack.Clear();
            }
        }

        _insideOf.Clear();
        _topWithoutHeader.Clear();
        _topAnswers?.Forget();

        if (forget)
        {
            try
            {
                _vault?.DeleteAll(EncryptedItemPrefix);
                _vault?.DeleteAll(ArchiveKeyPrefix);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("The keys of the encrypted folders kept here could not be deleted ({ExceptionType})", ex.GetType().Name);
            }
        }
    }

    /// <summary>The key of an encrypted sync folder as this computer has it; null if it does not.</summary>
    private EncryptedFolder? KeptKeyOf(SyncFolder folder)
    {
        lock (_lock)
        {
            return _encrypted.GetValueOrDefault(folder.RemoteFolderId)?.Folder;
        }
    }

    /// <summary>
    /// The key of an encrypted sync folder, for its engine; null (with the reason for its card) when it cannot be had.
    /// A key that is not here any more is had again as it was the first time: from the folder's header on the Drive,
    /// with the code.
    /// </summary>
    private async Task<(EncryptedFolder? Folder, string? Problem)> KeyForAsync(SyncFolder folder, IDriveBackend backend, CancellationToken cancellationToken)
    {
        if (KeptKeyOf(folder) is { } kept)
        {
            if (folder.EncryptedFolderId is null)
            {
                // Set up before a folder's own ID was written down beside it: written down now, from the key kept here.
                RememberEncryptedFolderId(folder, kept.Key);
            }

            return (kept, null);
        }

        if (folder.Archive is { OwnCode: false })
        {
            lock (_lock)
            {
                if (_unlocked.TryGetValue(folder.RemoteFolderId, out var temporary))
                {
                    return (temporary.Folder, null);
                }
            }
        }

        if (_vault is null)
        {
            return (null, "DA Drive could not use the desktop keyring this time, where this encrypted folder's key is kept, so the folder is not synced. Nothing is wrong with the folder: it syncs again once the keyring can be used (restart DA Drive).");
        }

        if (folder.Archive is { OwnCode: true })
        {
            return (null, ArchiveNeedsCodeText);
        }

        if (_code is not { } code)
        {
            return (null, "This computer has neither this encrypted folder's key nor your DA Drive code, so the folder is not synced. Paste your code (Account, DA Drive code): it opens the folder again.");
        }

        const string notHere = "This computer no longer has this encrypted folder's key, so the folder is not synced. ";
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(EncryptedAskLimit + EncryptedAskLimit);
            var drive = RawClient(backend);
            if (await ReadHeaderAsync(drive, folder.RemoteFolderId, limit.Token).ConfigureAwait(false) is not { } found)
            {
                return (null, notHere + "Its header file is not on the Drive either, so the key cannot be had again from your code. If another of your computers syncs this folder, it puts the header back; restart DA Drive here after that.");
            }

            var key = FolderHeader.Open(code, found.Content, limit.Token);

            // A header says nothing of which Drive folder it belongs in, and the Drive could serve another of the
            // user's folders' headers here (the code opens them all). This computer wrote down which folder this one
            // is when it was set up: a key is taken only from that folder's header.
            if (folder.EncryptedFolderId is { } own && !string.Equals(own, key.IdText, StringComparison.Ordinal))
            {
                return (null, notHere + "The header file in the folder on the Drive opens with your DA Drive code, but it is not this folder's own: it is another encrypted folder's, or one made anew. The key is not taken from it. Another of your computers that syncs this folder puts the right header back; or it can be put back from your recovery sheet.");
            }

            if (OtherFolderWithThisHeader(key, folder.RemoteFolderId) is { } other)
            {
                return (null, notHere + HeaderOfAnother(other));
            }

            using (var names = new NameCipher(key))
            {
                var (opened, items) = await NamesOpenedAsync(drive, folder.RemoteFolderId, names, limit.Token).ConfigureAwait(false);
                if (items > 0 && opened == 0)
                {
                    return (null, notHere + NotThisFoldersHeader);
                }
            }

            if (folder.EncryptedFolderId is null)
            {
                RememberEncryptedFolderId(folder, key);
            }

            Keep(folder.RemoteFolderId, key, found.Content, folder.Archive is not null);
            _logger.LogWarning("The key of encrypted sync folder {FolderId} was not kept here any more; it was had again from the folder's header with the code", folder.Id);

            return (KeptKeyOf(folder), null);
        }
        catch (FolderHeaderException ex)
        {
            return (null, notHere + (ex.Problem == FolderHeaderProblem.NotOpened
                ? "The DA Drive code on this computer does not open the folder's header on the Drive: check the code against the one on the computer that made the folder."
                : ex.Message));
        }
        catch (ServiceException ex)
        {
            return (null, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("An encrypted folder's header could not be read to have its key again: {ExceptionType}", ex.GetType().Name);

            return (null, notHere + "The Drive could not be asked for the folder's header just now; it is tried again when DA Drive next starts, or when you pause and resume the folder.");
        }
    }

    public async Task ForgetEncryptedInsideAsync(int folderId, string remoteId, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(EncryptedSetUpLimit);
        await _changes.WaitAsync(limit.Token).ConfigureAwait(false);
        try
        {
            Sync.FolderSync engine;
            IDriveBackend? backend;
            DADriveCode? code;
            lock (_lock)
            {
                engine = _engines.GetValueOrDefault(folderId) ?? throw new ServiceException("Resume the sync folder first.");

                // One of the user's own encrypted folders, moved under a plain sync folder (by the server, or by
                // mistake), is moved back, never synced as plain: its content is other computers' too.
                if (_encrypted.ContainsKey(remoteId) || _folders.Folders.Any(f => f.RemoteFolderId == remoteId))
                {
                    throw new ServiceException(OwnEncryptedFolder);
                }

                backend = _backendReady ? _backend : null;
                code = _code;
            }

            if (backend is not null && code is not null && await ReadHeaderAsync(RawClient(backend), remoteId, limit.Token).ConfigureAwait(false) is { } found)
            {
                try
                {
                    _ = FolderHeader.Open(code, found.Content, limit.Token);
                    throw new ServiceException(OwnEncryptedFolder);
                }
                catch (FolderHeaderException problem) when (problem.Problem == FolderHeaderProblem.NewerVersion)
                {
                    throw new ServiceException("That folder was made by a newer DA Drive, so DA Drive cannot tell whose it is. Update DA Drive before you decide.");
                }
                catch (FolderHeaderException)
                {
                    // Not opened with this account's code: someone else's, as the user said.
                }
            }

            await engine.ForgetEncryptedInsideAsync(remoteId, limit.Token).ConfigureAwait(false);
            engine.SyncNow();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ServiceException("The Drive did not list that folder's subfolders in time, so nothing was changed. Try again.");
        }
        catch (Exception ex) when (ex is not (ServiceException or OperationCanceledException))
        {
            _logger.LogWarning(ex, "Forgetting an encrypted folder failed: {ExceptionType}", ex.GetType().Name);
            throw new ServiceException("That folder's subfolders could not be read from the Drive, so nothing was changed. Try again.");
        }
        finally { _changes.Release(); }
    }

    private const string OwnEncryptedFolder =
        "That is one of your own encrypted folders: it opens with your DA Drive code. It is not synced as a plain folder, because what is in it is encrypted and your other computers rely on it. Move it back to the top of your Drive instead.";

    private static byte[] ChooseHeader(byte[]? onDrive, string? recoveryText)
    {
        if (string.IsNullOrWhiteSpace(recoveryText))
        {
            return onDrive ?? throw new ServiceException("That folder has no header file. Paste its header from your recovery sheet to open it.");
        }

        var sheet = FolderHeader.FromText(recoveryText) ?? throw new ServiceException("The recovery sheet header could not be read. Copy the complete header for this folder.");
        if (onDrive is not null && !onDrive.AsSpan().SequenceEqual(sheet))
        {
            throw new ServiceException("The header on the Drive differs from the recovery sheet. Check which folder you chose.");
        }

        return sheet;
    }

    private static string HeaderOfAnother(string otherName) =>
        $"That folder's header file is the header of \"{otherName}\", another of your encrypted folders synced on this computer: each folder has a header of its own, so the Drive is not showing this folder as it was made.";

    /// <summary>The name of another encrypted folder set up on this computer whose key and ID this is; null if none.</summary>
    private string? OtherFolderWithThisHeader(FolderKey key, string remoteFolderId)
    {
        lock (_lock)
        {
            var other = _encrypted.FirstOrDefault(e => e.Key != remoteFolderId && e.Value.Folder.Key.Id.SequenceEqual(key.Id)).Key;

            return other is null ? null : _folders.Folders.FirstOrDefault(f => f.RemoteFolderId == other)?.RemoteFolderName ?? "another folder";
        }
    }

    /// <summary>Writes down, beside a sync folder set up before that was done, which encrypted folder it is. Called holding <see cref="_changes"/>.</summary>
    private void RememberEncryptedFolderId(SyncFolder folder, FolderKey key)
    {
        try
        {
            SaveFolders(_folders with { Folders = [.. _folders.Folders.Select(f => f.Id == folder.Id ? f with { EncryptedFolderId = key.IdText } : f)] });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ServiceException)
        {
            // Written down at the next start instead.
            _logger.LogInformation("Which encrypted folder a sync folder is could not be written down this time ({ExceptionType})", ex.GetType().Name);
        }
    }

    /// <summary>
    /// What is learned of an encrypted folder on the Drive before it is added here: its check letters (the same as on
    /// its card on every computer that syncs it), or why it cannot be opened on this computer.
    /// </summary>
    /// <param name="localPath">The local folder it is to be synced with; null if not chosen yet.</param>
    public async Task<EncryptedFolderPreview> PreviewEncryptedFolderAsync(string remoteFolderId, string? localPath, CancellationToken cancellationToken, string? recoveryHeader = null)
    {
        try
        {
            var (backend, code) = ReadyForEncryptedFolder();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(EncryptedAskLimit + EncryptedAskLimit);
            var drive = RawClient(backend);
            if (await NotTheEncryptedFolderItselfAsync(drive, backend, remoteFolderId, budget.Token).ConfigureAwait(false) is { } notIt)
            {
                return new EncryptedFolderPreview(null, notIt);
            }

            var found = await ReadHeaderAsync(drive, remoteFolderId, budget.Token).ConfigureAwait(false);
            var key = FolderHeader.Open(code, ChooseHeader(found?.Content, recoveryHeader), budget.Token);
            if (OtherFolderWithThisHeader(key, remoteFolderId) is { } other)
            {
                return new EncryptedFolderPreview(null, HeaderOfAnother(other));
            }

            return localPath is not null && await BothSidesHoldFilesAsync(drive, remoteFolderId, localPath, budget.Token).ConfigureAwait(false) is { } both
                ? new EncryptedFolderPreview(null, both)
                : new EncryptedFolderPreview(key.Check, null);
        }
        catch (FolderHeaderException ex)
        {
            return new EncryptedFolderPreview(null, ex.Problem == FolderHeaderProblem.NotOpened
                ? "This computer's DA Drive code does not open that folder. Check the code against the one on the computer that made the folder (Account, DA Drive code): the four letters shown there are the same for the same code."
                : ex.Message);
        }
        catch (ServiceException ex)
        {
            return new EncryptedFolderPreview(null, ex.Message);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new EncryptedFolderPreview(null, "The Drive did not answer in time. Try again.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogInformation("An encrypted folder could not be looked at before adding it: {ExceptionType}", ex.GetType().Name);

            return new EncryptedFolderPreview(null, "That folder could not be read on the Drive. Try again.");
        }
    }

    /// <summary>
    /// Why an encrypted folder on the Drive cannot be synced with this local folder, if it cannot: both already hold
    /// files. The two sides of an encrypted folder are never compared (the owner's decision of 2026-12-04: the Drive's
    /// SHA-1 of a file there is of content encrypted under that upload's own salt, which cannot be had without fetching
    /// part of every file), so every file on both sides would be taken for two and kept twice. One side is to be empty:
    /// an empty local folder, into which the folder comes down, or an encrypted folder with nothing in it yet, into
    /// which the local files go up.
    /// </summary>
    private async Task<string?> BothSidesHoldFilesAsync(IFileSystemClient<string> drive, string remoteFolderId, string localPath, CancellationToken cancellationToken)
    {
        int local;
        try
        {
            // Within a limit, and left to finish on its own past it: the folder may be on a share that has gone.
            local = await Task.Run(() => LocalTreeCounter.Count(localPath, 1, asSyncRoot: true, cancellationToken), CancellationToken.None)
                .WaitAsync(LocalCheckLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return "That folder did not answer in time (is it on a network share that is gone?).";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return "That folder could not be read.";
        }

        if (local == 0)
        {
            return null;
        }

        // Anything in the Drive folder but its header, held items too: the engine would see them.
        await foreach (var child in drive.EnumerateAsync(NodeInfo<string>.Directory().WithId(remoteFolderId), cancellationToken).ConfigureAwait(false))
        {
            if (child.Name == FolderHeader.FileName && !child.Attributes.HasFlag(FileAttributes.Directory))
            {
                continue;
            }

            return BothSidesHoldFiles;
        }

        return null;
    }

    /// <summary>What adding an encrypted folder with files over a local folder with files says.</summary>
    internal const string BothSidesHoldFiles = "The local folder already holds files, and so does this encrypted folder on your Drive. DA Drive does not compare the two sides of an encrypted folder, so one of them has to be empty: choose an empty local folder, and the folder's files are downloaded into it.";

    private const string NotThisFoldersHeader = "That folder's header opens with your DA Drive code, but the items in the folder do not open with the key it gives: it is another folder's header, or nothing in the folder was made by DA Drive.";

    /// <summary>
    /// How the names at the top of a Drive folder fare with a key: of the first few hundred items there (the header
    /// left out), how many have a name that key encrypted. A header says nothing of which folder it belongs in; the
    /// items do.
    /// </summary>
    private static async Task<(int Opened, int Items)> NamesOpenedAsync(IFileSystemClient<string> drive, string folderId, NameCipher names, CancellationToken cancellationToken)
    {
        var opened = 0;
        var items = 0;
        await foreach (var child in drive.EnumerateAsync(NodeInfo<string>.Directory().WithId(folderId), cancellationToken).ConfigureAwait(false))
        {
            if (child.IsHeld || (child.Name == FolderHeader.FileName && !child.Attributes.HasFlag(FileAttributes.Directory)))
            {
                continue;
            }

            items++;
            if (names.TryDecrypt(child.Name, out _))
            {
                opened++;
            }

            if (items >= 300)
            {
                break;
            }
        }

        return (opened, items);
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
            _notOursShown.Remove(removed.Id);
            _headerNotices.Remove(removed.Id);
            _headerPutBack.Remove(removed.Id);
            _headerGonePutBack.Remove(removed.Id);
        }

        _insideOf.Clear();

        try
        {
            _vault?.Delete(EncryptedItemName(removed.RemoteFolderId, removed.Archive is not null));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The key of a removed encrypted folder could not be deleted ({ExceptionType})", ex.GetType().Name);
        }
    }

    private (IDriveBackend Backend, DADriveCode Code) ReadyForEncryptedFolder()
    {
        var (backend, code) = ReadyForEncryption(needsCode: true);

        return (backend, code!);
    }

    /// <param name="needsCode">Whether the DA Drive code is needed (not for an archive with a code of its own).</param>
    private (IDriveBackend Backend, DADriveCode? Code) ReadyForEncryption(bool needsCode)
    {
        ThrowIfOtherAccount();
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

        return (backend, _code ?? (needsCode ? throw new ServiceException(EncryptedNeedsCode) : null));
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

    private void Keep(string remoteFolderId, FolderKey key, byte[] header, bool archive = false, bool privateRecords = false)
    {
        try
        {
            _vault!.Write(EncryptedItemName(remoteFolderId, archive), [.. header, .. key.Secret]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("An encrypted folder's key could not be kept ({ExceptionType})", ex.GetType().Name);
            throw new ServiceException("The folder's key could not be saved on this computer, so the folder was not set up.");
        }

        lock (_lock)
        {
            _encrypted[remoteFolderId] = new KeptEncryptedFolder(new EncryptedFolder(remoteFolderId, key) { PrivateRecords = privateRecords }, header);
        }
    }

    /// <summary>A folder whose setting up did not finish: its key is not kept, here or in the vault.</summary>
    private void Unkeep(string remoteFolderId)
    {
        lock (_lock)
        {
            _encrypted.Remove(remoteFolderId);
        }

        try
        {
            _vault?.Delete(EncryptedItemName(remoteFolderId));
            _vault?.Delete(EncryptedItemName(remoteFolderId, archive: true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Deleted at the next start, with whatever else is left over.
            _logger.LogWarning("The key of a folder that was not set up could not be deleted ({ExceptionType})", ex.GetType().Name);
        }
    }

    /// <summary>
    /// Takes away the Drive folder made a moment ago for an encrypted folder whose setting up did not finish: to the
    /// trash, and only if it holds nothing but (perhaps) its header. Says whether it is gone.
    /// </summary>
    private async Task<bool> RemoveUnfinishedFolderAsync(IFileSystemClient<string> drive, string driveRootId, string remoteFolderId)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            limit.CancelAfter(EncryptedAskLimit);
            var folder = await drive.GetInfoAsync(NodeInfo<string>.Directory().WithId(remoteFolderId), limit.Token).ConfigureAwait(false);
            if (folder.ParentId != driveRootId || !folder.Attributes.HasFlag(FileAttributes.Directory))
            {
                return false;
            }

            await foreach (var child in drive.EnumerateAsync(NodeInfo<string>.Directory().WithId(remoteFolderId), limit.Token).ConfigureAwait(false))
            {
                if (child.Name != FolderHeader.FileName || child.Attributes.HasFlag(FileAttributes.Directory))
                {
                    return false;
                }
            }

            await drive.DeleteAsync(folder, limit.Token).ConfigureAwait(false);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogInformation("The Drive folder of an encrypted folder that was not set up could not be removed again: {ExceptionType}", ex.GetType().Name);

            return false;
        }
    }

    /// <param name="cancellationToken">The request's: given up before the folder is saved, nothing is saved; given up while it starts, it is taken off the list again.</param>
    private async Task<FolderInfo> RegisterEncryptedAsync(string localPath, SyncRootIdentity root, string remoteFolderId, string remoteFolderName, FolderKey key, CancellationToken cancellationToken, SyncArchive? archive = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = FirstUnusedFolderId(_folders.NextId);
        var folder = new SyncFolder(id, Path.TrimEndingDirectorySeparator(Path.GetFullPath(localPath)), root.FolderId, remoteFolderId, remoteFolderName, LocalFileSystemId: root.FileSystemId, Encrypted: true, EncryptedFolderId: key.IdText, Archive: archive);
        SaveFolders(_folders with { NextId = id + 1, Folders = [.. _folders.Folders, folder], AccountId = _backend!.AccountId, AccountName = _backend.AccountName });
        _foldersNotice = null;
        StartRecordsForNewFolder(folder);

        return await StartNewFolderAsync(folder, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Where an encrypted sync folder's Drive folder is: an encrypted folder is a folder at the top of the Drive.</summary>
    private enum EncryptedPlace
    {
        AtTop,

        /// <summary>Moved under another folder: not synced until it is moved back. Nothing on the computer is removed.</summary>
        Away,

        /// <summary>The Drive did not say. Never taken for either of the others.</summary>
        Unknown,
    }

    private async Task<EncryptedPlace> EncryptedPlaceAsync(SyncFolder folder, IDriveBackend backend, CancellationToken cancellationToken)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(EncryptedAskLimit);

            // Not waited for past the limit, whatever the request does with its cancellation.
            var onDrive = await RawClient(backend).GetInfoAsync(NodeInfo<string>.Directory().WithId(folder.RemoteFolderId), limit.Token)
                .WaitAsync(EncryptedAskLimit + TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);

            return onDrive.ParentId == backend.RootFolderId ? EncryptedPlace.AtTop : EncryptedPlace.Away;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Where an encrypted folder is on the Drive could not be asked: {ExceptionType}", ex.GetType().Name);

            return EncryptedPlace.Unknown;
        }
    }

    /// <summary>
    /// Why an encrypted sync folder is not synced where its Drive folder now is, or null if it is: called as its engine
    /// is about to start. If the Drive does not say where the folder is, a folder that was not known to be away is
    /// synced (it is encrypted wherever it is) and one that was stays as it was; either way it is asked again shortly.
    /// </summary>
    private async Task<string?> EncryptedPlaceProblemAsync(SyncFolder folder, IDriveBackend backend, CancellationToken cancellationToken)
    {
        var place = await EncryptedPlaceAsync(folder, backend, cancellationToken).ConfigureAwait(false);
        if (place == EncryptedPlace.AtTop)
        {
            return null;
        }

        PlaceUpkeep.Ask(folder.Id, PlaceRecheckAfter);
        if (place == EncryptedPlace.Away)
        {
            return MovedAwayText;
        }

        lock (_lock)
        {
            return _folderProblems.TryGetValue(folder.Id, out var shown) && shown.Message.StartsWith(MovedAwayPrefix, StringComparison.Ordinal) ? shown.Message : null;
        }
    }

    private TimeSpan PlaceRecheckAfter => _folderOptions.EncryptedPlaceRecheck ?? TimeSpan.FromMinutes(2);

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
            notes.Add(header.Text);
        }

        if (NotOursNoteOf(folder.Id) is { } notOurs)
        {
            notes.Add(notOurs);
        }

        return notes.Count == 0 ? null : string.Join(" ", notes);
    }

    private string NotOursFile(int folderId) =>
        Path.Combine(EngineStateOf(folderId), "not-ours.json");

    /// <summary>
    /// What was found not to be ours in an encrypted sync folder is kept with its engine's own records: an engine that
    /// has synced the folder before does not list it again, so after a restart the card would say nothing of items that
    /// are still there. Called as the folder's engine is about to start.
    /// </summary>
    private void TakeUpNotOurs(SyncFolder folder, bool syncedBefore)
    {
        lock (_lock)
        {
            if (_notOurs.ContainsKey(folder.Id))
            {
                return;
            }
        }

        var file = NotOursFile(folder.Id);
        Dictionary<string, ForeignReason>? kept = null;
        try
        {
            if (syncedBefore)
            {
                kept = JsonFile.Read<Dictionary<string, ForeignReason>>(file);
            }
            else if (File.Exists(file))
            {
                // Listed anew from the top: what is found is found again.
                File.Delete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _logger.LogWarning("What was found not to be DA Drive's in an encrypted folder could not be read back ({ExceptionType})", ex.GetType().Name);
        }

        lock (_lock)
        {
            // There from now on, for this session: only then is anything counted for the folder.
            _notOurs.TryAdd(folder.Id, new Dictionary<string, ForeignReason>((kept ?? []).Take(FolderWitness.CountedAtMost), StringComparer.Ordinal));
        }

        NameNotOursSoon(folder.Id);
    }

    private FolderUpkeep? _notOursUpkeep;

    /// <summary>What is counted as not ours has changed for a folder: the app is told, and it is written down shortly, once for many changes.</summary>
    private void NotOursChanged(int folderId)
    {
        OnChanged();
        LazyInitializer.EnsureInitialized(ref _notOursUpkeep, () => new FolderUpkeep(SaveNotOursAsync, _stopping.Token)).Ask(folderId, TimeSpan.FromSeconds(1));
        NameNotOursSoon(folderId);
    }

    private Task<TimeSpan?> SaveNotOursAsync(int folderId)
    {
        // One writer at a time, each writing what there is when its turn comes.
        lock (_notOursSaving)
        {
            Dictionary<string, ForeignReason>? now;
            lock (_lock)
            {
                // A folder not taken up in this session (signed out of, or removed) is left as it was written.
                now = _folders.Folders.Any(f => f.Id == folderId) && _notOurs.TryGetValue(folderId, out var found) ? new Dictionary<string, ForeignReason>(found) : null;
            }

            try
            {
                var file = NotOursFile(folderId);
                if (now is { Count: > 0 } && Directory.Exists(Path.GetDirectoryName(file)))
                {
                    JsonFile.Write(file, now);
                }
                else if (now is { Count: 0 } && File.Exists(file))
                {
                    File.Delete(file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("What was found not to be DA Drive's in an encrypted folder could not be written down ({ExceptionType})", ex.GetType().Name);
            }
        }

        return Task.FromResult<TimeSpan?>(null);
    }

    /// <summary>
    /// At the end: what is counted is written down as it stands (changes are otherwise written a moment after they
    /// come, once for many). Small files in DA Drive's own data folder.
    /// </summary>
    private void SaveNotOursNow()
    {
        List<int> folders;
        lock (_lock)
        {
            folders = [.. _notOurs.Keys];
        }

        foreach (var folderId in folders)
        {
            _ = SaveNotOursAsync(folderId);
        }
    }

    /// <summary>Counts an item as not ours for a folder, or takes it off the count.</summary>
    private void CountNotOurs(int folderId, string id, ForeignReason? reason)
    {
        bool changed;
        lock (_lock)
        {
            // Only for a folder whose sync was started in this session: what comes in late from one that was let go of
            // is not counted, and does not write over what was kept.
            changed = _notOurs.TryGetValue(folderId, out var notOurs)
                && (reason is { } why
                    ? notOurs.Count < FolderWitness.CountedAtMost && notOurs.TryAdd(id, why)
                    : notOurs.Remove(id));
        }

        if (changed)
        {
            NotOursChanged(folderId);
        }
    }

    /// <summary>A Drive folder is known to be in an encrypted folder set up here (or, with an empty root, in none).</summary>
    private void LearnInside(string folderId, string rootId)
    {
        if (_insideOf.Count >= InsideKnownAtMost)
        {
            _insideOf.Clear();
        }

        _insideOf[folderId] = rootId;
    }

    /// <summary>
    /// The feed said an item is not ours, and gave its folder: the feed is the whole Drive's, so the item counts only
    /// if that folder is in the encrypted folder. A folder not met before is asked about on the Drive, one at a time
    /// and never in a burst: the feed names every item changed anywhere on the Drive, the plain sync folders' own included.
    /// </summary>
    private void PlaceNotOurs(int folderId, string rootId, string id, string? parentId, ForeignReason reason)
    {
        if (parentId is not { Length: > 0 } parent)
        {
            return;
        }

        var known = parent == rootId ? rootId : _insideOf.GetValueOrDefault(parent);
        if (known is not null)
        {
            // In this folder: counted. Known to be elsewhere: not counted, and no longer if it was (moved out).
            CountNotOurs(folderId, id, known == rootId ? reason : null);

            return;
        }

        lock (_lock)
        {
            if (!_toPlace.TryGetValue(parent, out var waiting))
            {
                if (_toPlace.Count >= PlacedAtMost)
                {
                    return;
                }

                _toPlace[parent] = waiting = [];
            }

            if (waiting.Count < PlacedAtMost)
            {
                waiting.Add((folderId, rootId, id, reason));
            }

            if (_placing)
            {
                return;
            }

            _placing = true;
        }

        _ = Task.Run(PlaceWaitingAsync);
    }

    private async Task PlaceWaitingAsync()
    {
        try
        {
            while (true)
            {
                string parent;
                lock (_lock)
                {
                    if (_toPlace.Count == 0 || _backend is null || !_backendReady)
                    {
                        _toPlace.Clear();
                        _placing = false;

                        return;
                    }

                    parent = _toPlace.Keys.First();
                }

                var root = await EncryptedRootOfAsync(parent).ConfigureAwait(false);
                List<(int FolderId, string RootId, string Id, ForeignReason Reason)>? waiting;
                lock (_lock)
                {
                    _toPlace.Remove(parent, out waiting);
                }

                // Not said by the Drive: the items are met again when their folder is next listed.
                foreach (var (folderId, rootId, id, reason) in root is null ? [] : waiting ?? [])
                {
                    CountNotOurs(folderId, id, root == rootId ? reason : null);
                }
            }
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Placing items not made by DA Drive stopped: {ExceptionType}", ex.GetType().Name);
            }

            lock (_lock)
            {
                _toPlace.Clear();
                _placing = false;
            }
        }
    }

    /// <summary>
    /// The encrypted folder set up here that a Drive folder is in (its ID; empty for none), asked of the Drive folder
    /// by folder upwards and remembered for each folder passed. Null if the Drive did not say.
    /// </summary>
    private async Task<string?> EncryptedRootOfAsync(string folderId)
    {
        IDriveBackend? backend;
        lock (_lock)
        {
            backend = _backendReady ? _backend : null;
        }

        if (backend is null)
        {
            return null;
        }

        var drive = RawClient(backend);
        var passed = new List<string>();
        var current = folderId;
        var root = string.Empty;
        var placed = false;
        try
        {
            for (var depth = 0; depth < 64; depth++)
            {
                if (_insideOf.TryGetValue(current, out var known))
                {
                    root = known;
                    placed = true;
                    break;
                }

                bool isOne;
                lock (_lock)
                {
                    isOne = _encrypted.ContainsKey(current);
                }

                if (isOne)
                {
                    root = current;
                    placed = true;
                    break;
                }

                if (current == backend.RootFolderId)
                {
                    placed = true;
                    break;
                }

                passed.Add(current);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
                limit.CancelAfter(EncryptedAskLimit);
                var info = await drive.GetInfoAsync(NodeInfo<string>.Directory().WithId(current), limit.Token)
                    .WaitAsync(EncryptedAskLimit + TimeSpan.FromSeconds(2), _stopping.Token).ConfigureAwait(false);
                await Task.Delay(PlacingPause, _stopping.Token).ConfigureAwait(false);
                if (info.ParentId is not { Length: > 0 } parent || passed.Contains(parent))
                {
                    break;
                }

                current = parent;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_stopping.IsCancellationRequested)
        {
            _logger.LogDebug("Where a Drive folder is could not be asked: {ExceptionType}", ex.GetType().Name);

            return null;
        }

        if (!placed)
        {
            // No parent, a circle, or deeper than is followed: nothing is learned from it.
            return null;
        }

        foreach (var folder in passed)
        {
            LearnInside(folder, root);
        }

        return root;
    }

    /// <summary>
    /// What an encrypted sync folder's engine tells of what it finds on the Drive. Called on the engine's threads:
    /// everything here answers at once, and anything that asks the Drive is started and not waited for.
    /// </summary>
    private sealed class FolderWitness(DADriveService service, int folderId) : IEncryptionWitness
    {
        /// <summary>The most items counted for a folder: a server able to make thousands must not be able to fill memory with them.</summary>
        internal const int CountedAtMost = 10_000;

        public void Foreign(string rootId, string id, string? parentId, ForeignReason reason, bool inFolderForSure)
        {
            if (inFolderForSure)
            {
                service.CountNotOurs(folderId, id, reason);
            }
            else
            {
                service.PlaceNotOurs(folderId, rootId, id, parentId, reason);
            }
        }

        public void Passed(string rootId, string id, bool content)
        {
            // A name that reads right says nothing of content that did not open: only content that opened takes that back.
            bool counted;
            lock (service._lock)
            {
                counted = service._notOurs.TryGetValue(folderId, out var notOurs)
                    && notOurs.TryGetValue(id, out var reason)
                    && (content || reason != ForeignReason.Content);
            }

            if (counted)
            {
                service.CountNotOurs(folderId, id, null);
            }
        }

        public void Gone(string rootId, string id)
        {
            // Removed on the Drive: no longer there to be counted, whatever it was.
            service.CountNotOurs(folderId, id, null);
            service._insideOf.TryRemove(id, out _);
        }

        public void Inside(string rootId, string folderId) => service.LearnInside(folderId, rootId);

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
            service.PlaceUpkeep.Ask(folderId, TimeSpan.FromMilliseconds(500));
        }
    }

    /// <summary>
    /// Looks at where an encrypted sync folder's Drive folder is: if it has been moved away from the top of the Drive,
    /// syncing it stops (nothing on the computer is removed); if it is back, syncing starts again. Says when to look
    /// again by itself: while the folder is away (its engine is stopped then, so nothing would say when it is back),
    /// and while the Drive does not say where it is.
    /// </summary>
    private async Task<TimeSpan?> RecheckEncryptedPlaceAsync(int folderId)
    {
        IDriveBackend? backend;
        lock (_lock)
        {
            backend = _backendReady ? _backend : null;
        }

        if (backend is null || _folders.Folders.FirstOrDefault(f => f.Id == folderId && f.Encrypted) is not { Paused: false } folder)
        {
            // Asked again when the folder's engine is next started.
            return null;
        }

        // Asked before anything is held that other work waits for: the Drive answers when it will.
        EncryptedPlace place;
        try
        {
            place = await EncryptedPlaceAsync(folder, backend, _stopping.Token).ConfigureAwait(false);
            if (place == EncryptedPlace.Unknown)
            {
                return PlaceRecheckAfter;
            }

            await _changes.WaitAsync(_stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        try
        {
            if (_backend != backend || _folders.Folders.FirstOrDefault(f => f.Id == folderId && f.Encrypted) is not { Paused: false } listed)
            {
                return null;
            }

            bool running;
            bool shownAway;
            lock (_lock)
            {
                running = _engines.ContainsKey(folderId);
                shownAway = _folderProblems.TryGetValue(folderId, out var problem) && problem.Message.StartsWith(MovedAwayPrefix, StringComparison.Ordinal);
            }

            if (place == EncryptedPlace.Away)
            {
                if (running)
                {
                    await StopEngineAsync(folderId).ConfigureAwait(false);
                    lock (_lock)
                    {
                        _folderProblems[folderId] = (MovedAwayText, Missing: false);
                    }

                    _logger.LogWarning("Encrypted sync folder {FolderId} was moved away from the top of the Drive; it is not synced until it is back", folderId);
                }

                return PlaceRecheckAfter;
            }

            if (!running && shownAway)
            {
                _logger.LogInformation("Encrypted sync folder {FolderId} is back at the top of the Drive", folderId);
                await StartEngineAsync(listed, _stopping.Token).ConfigureAwait(false);
            }

            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Whether an encrypted folder is still at the top of the Drive could not be acted on: {ExceptionType}", ex.GetType().Name);

            return PlaceRecheckAfter;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        finally
        {
            _changes.Release();
            OnChanged();
        }
    }

    /// <summary>
    /// Has an encrypted folder's header on the Drive looked at, shortly: when the folder's sync starts, and whenever
    /// the Drive's feed says something of the header file. After that it is looked at every few hours by itself.
    /// </summary>
    private void ScheduleHeaderCheck(int folderId) => HeaderUpkeep.Ask(folderId, HeaderCheckDelay);

    /// <summary>
    /// The header must never be on this computer only: the folder's key is random, so the code alone opens nothing
    /// without it. If the header is gone from the Drive, or is not one that gives the folder's key, this computer's copy
    /// is put back, and the folder's card says so. Its removal is never taken as a change to sync. Says when to look again.
    /// </summary>
    private async Task<TimeSpan?> CheckHeaderAsync(int folderId)
    {
        // Not waited for past its limit, whatever a request does with its cancellation: one that never comes back
        // would otherwise be this folder's last look.
        var look = LookAtHeaderAsync(folderId);
        try
        {
            return await look.WaitAsync(EncryptedSetUpLimit + TimeSpan.FromSeconds(10), _stopping.Token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _ = look.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            _logger.LogWarning("A look at an encrypted folder's header did not come back in time and was let go of");

            return HeaderRetry;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<TimeSpan?> LookAtHeaderAsync(int folderId)
    {
        SyncFolder? folder;
        KeptEncryptedFolder? kept;
        IDriveBackend? backend;
        DADriveCode? code;
        int putBack;
        (int Times, long At) gone;
        lock (_lock)
        {
            folder = _folders.Folders.FirstOrDefault(f => f.Id == folderId && f.Encrypted);
            kept = folder is null ? null : _encrypted.GetValueOrDefault(folder.RemoteFolderId);
            backend = _backendReady ? _backend : null;
            code = _code;
            putBack = _headerPutBack.GetValueOrDefault(folderId);
            gone = _headerGonePutBack.GetValueOrDefault(folderId);
        }

        if (folder is null || kept is null || backend is null)
        {
            // Looked at again when the folder's sync next starts.
            return null;
        }

        var every = _folderOptions.EncryptedHeaderRecheck ?? HeaderCheckEvery;
        (NodeInfo<string> File, byte[] Content)? found = null;
        var read = false;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            limit.CancelAfter(EncryptedSetUpLimit);
            var drive = RawClient(backend);
            found = await ReadHeaderAsync(drive, folder.RemoteFolderId, limit.Token).ConfigureAwait(false);
            read = true;
            if (found is { } onDrive)
            {
                if (onDrive.Content.AsSpan().SequenceEqual(kept.Header))
                {
                    return Settled();
                }

                try
                {
                    // Another of the user's computers may have put its copy back first: other bytes, the same key.
                    if (code is not null && FolderHeader.Open(code, onDrive.Content, limit.Token).Matches(kept.Folder.Key))
                    {
                        return Settled();
                    }
                }
                catch (FolderHeaderException ex) when (ex.Problem == FolderHeaderProblem.NewerVersion)
                {
                    // Not written over with an older one: a newer DA Drive of the user's may have put it there.
                    // It cannot be checked, and may as well be something put there to stop this: said as both.
                    Say("This folder's header file on the Drive is one this DA Drive cannot read: it says it was written by a newer DA Drive, so it is left as it is. If one of your computers runs a newer DA Drive, update this one. If none does, the header is not genuine: this computer still has the folder's key and goes on syncing, and your recovery sheet holds the real header.", unsettled: true);

                    return every;
                }
                catch (FolderHeaderException)
                {
                    // Not a header that gives this folder's key: replaced below.
                }
            }

            if (found is not null && putBack >= HeaderPutBackAtMost)
            {
                // Something keeps undoing it: another computer that holds another key for this folder, or the server.
                Say($"This folder's header file on the Drive keeps being changed after DA Drive puts this computer's copy back ({putBack} times since DA Drive started), so it is no longer put back over the one that is there. Keep the recovery sheet (Account, DA Drive code) somewhere safe: it holds this header. If another of your computers syncs this folder, check that it shows the same four letters for the code.", unsettled: true);

                return every;
            }

            var left = found is null && gone.Times > 0 ? HeaderPauseAfter(gone.Times, every) - System.Diagnostics.Stopwatch.GetElapsedTime(gone.At) : TimeSpan.Zero;
            if (left > TimeSpan.Zero)
            {
                // Gone again soon after it was put back: something is taking it away. It is put back every time, with
                // longer left between two tries each time, so that whatever removes it cannot have DA Drive upload
                // without end.
                Say($"This folder's header file is gone from the Drive again, after DA Drive put it back {Times(gone.Times)} since it started: something keeps removing it (in Proton's web app, another program with your Proton account, or the server). DA Drive puts this computer's copy back again in about {Roughly(left)}, and goes on doing so. Without the header your code alone cannot open the folder: keep the recovery sheet (Account, DA Drive code) somewhere safe.", unsettled: true);

                return left;
            }

            await UploadAsync(drive, folder.RemoteFolderId, found?.File, FolderHeader.FileName, kept.Header, limit.Token).ConfigureAwait(false);
            var when = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            lock (_lock)
            {
                if (found is null)
                {
                    _headerGonePutBack[folderId] = (gone.Times + 1, System.Diagnostics.Stopwatch.GetTimestamp());
                }
                else
                {
                    _headerPutBack[folderId] = putBack + 1;
                }
            }

            Say(
                found is null
                    ? gone.Times == 0
                        ? $"This folder's header file was gone from the Drive (removed on the web, or by the server). DA Drive put it back from this computer's copy on {when} UTC: without it your code alone could not open the folder."
                        : $"This folder's header file was gone from the Drive again: DA Drive put it back from this computer's copy on {when} UTC, {Times(gone.Times + 1)} now since it started. Something keeps removing it (in Proton's web app, another program with your Proton account, or the server). Keep the recovery sheet (Account, DA Drive code) somewhere safe: without the header your code alone cannot open the folder."
                    : $"This folder's header file on the Drive had been changed, not by DA Drive. DA Drive put this computer's copy back on {when} UTC.",
                unsettled: false);
            _logger.LogWarning("The header of encrypted sync folder {FolderId} was {What} on the Drive; this computer's copy was put back", folderId, found is null ? "missing" : "changed");

            // Soon again: that it is there now is to be seen, not taken for granted.
            return HeaderRetry;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_stopping.IsCancellationRequested)
        {
            _logger.LogInformation("The header of an encrypted folder could not be {What} on the Drive: {ExceptionType}", read ? "put back" : "looked at", ex.GetType().Name);
            if (read)
            {
                // Known to be missing or changed, and not put back: said, not only tried again.
                Say(
                    (found is null
                        ? "This folder's header file is missing from the Drive"
                        : "This folder's header file on the Drive has been changed, not by DA Drive")
                    + ", and DA Drive could not put this computer's copy back yet (it keeps trying). Without the header your code alone cannot open the folder: keep the recovery sheet (Account, DA Drive code) somewhere safe, and look at the folder in Proton's web app, where something else may be using the header's name (" + FolderHeader.FileName + ").",
                    unsettled: true);
            }

            return HeaderRetry;
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        TimeSpan? Settled()
        {
            // What had to be done is done (the card goes on saying a header was put back); what was still to do is not any more.
            bool cleared;
            lock (_lock)
            {
                cleared = _headerNotices.TryGetValue(folderId, out var said) && said.Unsettled && _headerNotices.Remove(folderId);
            }

            if (cleared)
            {
                OnChanged();
            }

            return every;
        }

        void Say(string text, bool unsettled)
        {
            bool changed;
            lock (_lock)
            {
                changed = !_headerNotices.TryGetValue(folderId, out var said) || said != (text, unsettled);
                _headerNotices[folderId] = (text, unsettled);
            }

            if (changed)
            {
                OnChanged();
            }
        }
    }

    private TimeSpan HeaderRetry => _folderOptions.EncryptedHeaderRetry ?? HeaderRetryAfter;

    /// <summary>How long deleting for good waits for a look at whether an encrypted folder has its header in place.</summary>
    private static readonly TimeSpan HeaderInPlaceLimit = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Of the files in the Drive's trash that have the header's name, those that are not to be deleted for good, each
    /// with why: the folder it was in is an encrypted folder whose key is on this computer, and that folder has no
    /// header in place on the Drive that gives its key (or whether it has could not be read). Such a file may be the
    /// folder's only header: without it, and with this computer's keys gone, only a recovery sheet opens the folder.
    /// Restore puts it back; once the folder has its header again (restored, or put back by
    /// <see cref="LookAtHeaderAsync"/>), a copy left in the trash is deleted like anything else.
    /// </summary>
    /// <param name="headerNamed">The files with the header's name, each with the folder it was in.</param>
    /// <summary>
    /// An encrypted folder's key as this computer has it at hand, by the folder's ID on the Drive: one it syncs, one
    /// opened with a code given for it for this session, or one the Drive page opened with the DA Drive code since DA
    /// Drive started (its key is there, though not its header as it was: only a header that opens with the code and
    /// gives that key then counts as in place). Null for any other folder. Called holding <see cref="_lock"/>.
    /// </summary>
    private KeptEncryptedFolder? KeyAtHandOf(string remoteId) =>
        _encrypted.GetValueOrDefault(remoteId) ?? _unlocked.GetValueOrDefault(remoteId)
        ?? ((_browsing?.Opened ?? []).FirstOrDefault(folder => !folder.Locked && folder.RootId == remoteId) is { } atHand ? new KeptEncryptedFolder(atHand, []) : null);

    /// <param name="unread">
    /// Of those, the items that cannot be read on this computer: not known to have the header's name, but not known not
    /// to, and kept as a header is where the folder they were in is such a folder. One whose folder Proton did not give
    /// (empty) is kept wherever this computer has the key of any encrypted folder: it cannot be told that it is not that
    /// folder's header.
    /// </param>
    private async Task<Dictionary<string, (string Problem, bool Read)>> OnlyHeadersAsync(IReadOnlyDictionary<string, string> headerNamed, IReadOnlySet<string> unread, CancellationToken cancellationToken)
    {
        var keep = new Dictionary<string, (string Problem, bool Read)>(StringComparer.Ordinal);
        foreach (var inFolder in headerNamed.GroupBy(named => named.Value, named => named.Key, StringComparer.Ordinal))
        {
            KeptEncryptedFolder? kept;
            IDriveBackend? backend;
            DADriveCode? code;
            bool any;
            lock (_lock)
            {
                // Also a folder opened with a code of its own for this session (an archive): its key is here too, and
                // its header was not looked for (review of 15 December).
                kept = KeyAtHandOf(inFolder.Key);
                backend = _backendReady ? _backend : null;
                code = _code;
                any = _encrypted.Count > 0 || _unlocked.Count > 0 || _browsing?.Opened.Count > 0;
            }

            if (inFolder.Key.Length == 0)
            {
                if (any)
                {
                    foreach (var id in inFolder)
                    {
                        keep[id] = ("It cannot be read on this computer, and Proton did not say what folder it was in, so it cannot be told whether it is the header file of one of your encrypted folders. It was not deleted: without a header your code alone cannot open the folder. Proton's web app can delete it.", false);
                    }
                }

                continue;
            }

            if (kept is null)
            {
                // Not an encrypted folder this computer has the key of: nothing is known of the file here.
                continue;
            }

            bool? inPlace = null;
            if (backend is not null)
            {
                try
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    limit.CancelAfter(HeaderInPlaceLimit);
                    var look = InPlaceAsync(RawClient(backend), kept, code, inFolder.Key, limit.Token);

                    // Not waited for past its limit, whatever the request does with its cancellation.
                    inPlace = await look.WaitAsync(HeaderInPlaceLimit + TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    _logger.LogInformation("Whether an encrypted folder has its header in place could not be read before deleting for good: {ExceptionType}", ex.GetType().Name);
                }
            }

            if (inPlace == true)
            {
                continue;
            }

            foreach (var id in inFolder)
            {
                keep[id] = unread.Contains(id)
                    ? (inPlace is null
                        ? "It cannot be read on this computer, it was in one of your encrypted folders, and whether that folder has its header in place on the Drive could not be read just now: it may be the folder's header file. It was not deleted: without a header your code alone cannot open the folder. Try again in a moment."
                        : "It cannot be read on this computer, it was in one of your encrypted folders, and that folder has no header in place on the Drive now: it may be the folder's header file. It was not deleted: without a header your code alone cannot open the folder. Once the folder has its header in place again (DA Drive puts it back for a folder it syncs), this can be deleted.", inPlace is not null)
                    : (inPlace is null
                    ? "This is the header file of one of your encrypted folders, and whether that folder has its header in place on the Drive could not be read just now. It was not deleted: without a header your code alone cannot open the folder. Try again in a moment."
                    : "This is the header file of one of your encrypted folders, and that folder has no header in place on the Drive now. It was not deleted: without it your code alone cannot open the folder. Restore it instead. (To remove the whole encrypted folder, take it off the list on the Folders page and move the folder itself to the trash.)", inPlace is not null);
            }
        }

        return keep;

        static async Task<bool> InPlaceAsync(IFileSystemClient<string> drive, KeptEncryptedFolder kept, DADriveCode? code, string folderId, CancellationToken cancellationToken)
        {
            if (await ReadHeaderAsync(drive, folderId, cancellationToken).ConfigureAwait(false) is not { } onDrive)
            {
                return false;
            }

            if (onDrive.Content.AsSpan().SequenceEqual(kept.Header))
            {
                return true;
            }

            try
            {
                // Another of the user's computers may have put its copy there: other bytes, the same key.
                return code is not null && FolderHeader.Open(code, onDrive.Content, cancellationToken).Matches(kept.Folder.Key);
            }
            catch (FolderHeaderException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// How long after a header was put back in place of one that was gone it is put back again, if it is gone again:
    /// as long as a failed try waits the first time, twice that the next, and so on up to the time between two looks
    /// with no reason to. A header gone once in a while is back at once; one taken away over and over costs a few
    /// uploads a day.
    /// </summary>
    /// <param name="times">How many times it was put back so far.</param>
    private TimeSpan HeaderPauseAfter(int times, TimeSpan every) => HeaderPause(times, HeaderRetry, every);

    /// <param name="times">How many times it was put back so far.</param>
    /// <param name="retry">The pause after the first time.</param>
    /// <param name="every">The longest pause.</param>
    internal static TimeSpan HeaderPause(int times, TimeSpan retry, TimeSpan every)
    {
        if (times <= 0)
        {
            return TimeSpan.Zero;
        }

        var pause = retry * Math.Pow(2, Math.Min(times - 1, 16));

        return pause < every ? pause : every;
    }

    private static string Times(int times) => times == 1 ? "once" : times == 2 ? "twice" : $"{times} times";

    /// <summary>A wait in words: to the minute, or the hour.</summary>
    private static string Roughly(TimeSpan wait) => wait switch
    {
        _ when wait < TimeSpan.FromSeconds(90) => "a minute",
        _ when wait < TimeSpan.FromMinutes(90) => $"{Math.Round(wait.TotalMinutes):0} minutes",
        _ => $"{Math.Round(wait.TotalHours):0} hours",
    };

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
            return new Records.RecordingFileSystemClient(client, () => _records, LateAnswers(client));
        }

        var browsing = new BrowsingEncryptedFolders(
            client,
            backend.RootFolderId,
            id =>
            {
                lock (_lock)
                {
                    return (_encrypted.GetValueOrDefault(id) ?? _unlocked.GetValueOrDefault(id))?.Folder;
                }
            },
            () => _code,
            id => _insideOf.TryGetValue(id, out var root) && root.Length > 0 ? root : null,
            topKnown: TopFolderKnown,
            headerAtTop: id => TopAnswers.Set(id, encrypted: true, "header"))
        {
            ComputerRoot = id => backend.Browser is Backend.ProtonAccount.ProtonDriveBrowser browser && browser.ComputerRoot(id) == id,
        };
        lock (_lock)
        {
            _browsing = browsing;
            _foreign = new ForeignItems(client, browsing, backend.RootFolderId);
        }

        // The view is told what its own listings find inside an encrypted folder, and holds to it. An item there that
        // DA Drive did not make is shown as the Drive has it: the user is to see what it is.
        // The Drive page spans both kinds of folder. For a separate code, record below encryption just as
        // the archive engine does. Both paths go through the same checks for encrypted and foreign items.
        var late = LateAnswers(client);
        var normal = new EncryptedFileSystemClient(client, browsing, browsing, showsForeign: true);
        var ciphertext = new EncryptedFileSystemClient(new Records.RecordingFileSystemClient(client, () => _records, late), browsing, browsing, showsForeign: true);
        return new Records.RecordingFileSystemClient(normal, () => _records, late, ciphertext);
    }

    /// <summary>What this computer knows for good of the folders at the top of the Drive it cannot place by itself (see <see cref="TopFolderAnswers"/>).</summary>
    /// <remarks>
    /// One for the service, whoever asks first. Folders made at the same moment each got one of their own, and all but
    /// one were forgotten again: a folder just made here was then asked about, and nothing went into it (second review of
    /// 26 December).
    /// </remarks>
    private TopFolderAnswers TopAnswers
    {
        get
        {
            if (Volatile.Read(ref _topAnswers) is { } known)
            {
                return known;
            }

            // Reads nothing before it is asked something: one made for nothing is just dropped.
            var made = new TopFolderAnswers(_vault, TopAnswersItemName, _loggerFactory.CreateLogger<TopFolderAnswers>());

            return Interlocked.CompareExchange(ref _topAnswers, made, null) ?? made;
        }
    }

    /// <summary>Kept with the encrypted folders' keys, and deleted with them at sign-out (not with a removed folder's key).</summary>
    private const string TopAnswersItemName = EncryptedItemPrefix + "top-folders";

    private TopFolderAnswers? _topAnswers;

    /// <summary>
    /// Whether a folder at the top of the Drive is known here to be encrypted (true) or plain (false), for good: by what
    /// was kept (the user's word, made plain here, a header seen), or by being the Drive folder of a plain sync folder of
    /// this computer's. Null if nothing is known.
    /// </summary>
    private bool? TopFolderKnown(string folderId)
    {
        if (TopAnswers.Of(folderId) is { } known)
        {
            return known;
        }

        lock (_lock)
        {
            return _folders.Folders.Any(f => f.RemoteFolderId == folderId && !f.Encrypted) ? false : null;
        }
    }

    /// <summary>
    /// The question for the Drive page about a folder at the top of the Drive, before anything is put into it or changed
    /// there: whether it is plain or one of the user's encrypted folders. Null where none is needed (it is known here,
    /// or holds a header, which makes it known as encrypted). Asked once per folder on each computer.
    /// </summary>
    public async Task<TopFolderQuestionInfo?> TopFolderQuestionAsync(string folderId, CancellationToken cancellationToken)
    {
        if (_backend is not { Kind: "proton" } backend || folderId == backend.RootFolderId || IsEncryptedFolderOnDrive(folderId) || TopFolderKnown(folderId) is not null)
        {
            return null;
        }

        var browser = backend.Browser;
        bool? named;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(EncryptedAskLimit);
            named = await browser.HasNameAsync(folderId, FolderHeader.FileName, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not ServiceException)
        {
            named = null;
        }

        if (named == true)
        {
            // A header: an encrypted folder, known as such from now on (and opened, where the code here opens it).
            TopAnswers.Set(folderId, encrypted: true, "header");
            BrowsingEncryptedFolders? browsing;
            lock (_lock)
            {
                browsing = _browsing;
            }

            if (browsing is not null)
            {
                try
                {
                    await browsing.OfChildrenAsync(folderId, toChange: false, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // Known encrypted all the same: nothing is put into it as plain.
                }
            }

            return null;
        }

        var name = await Browse(b => b.NameOfAsync(folderId, cancellationToken), cancellationToken).ConfigureAwait(false);

        return new TopFolderQuestionInfo(folderId, name ?? "this folder");
    }

    /// <summary>The user's word on a folder at the top of the Drive: plain, or one of their encrypted folders. Kept on this computer.</summary>
    public Task AnswerTopFolderAsync(string folderId, bool encrypted, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (folderId is not { Length: > 0 and <= 256 } || folderId.Any(c => char.IsControl(c) || c is '/' or '~'))
        {
            throw new ServiceException("That is not a folder of your Drive.");
        }

        TopAnswers.Set(folderId, encrypted, "user");
        _logger.LogInformation("A folder at the top of the Drive was said by the user to be {What}", encrypted ? "one of their encrypted folders" : "plain");

        return Task.CompletedTask;
    }

    /// <summary>How long a folder at the top of the Drive found without the header's name is taken to have none.</summary>
    private static readonly TimeSpan TopFolderKeptFor = TimeSpan.FromMinutes(5);

    /// <summary>How long a listing of the top of the Drive waits to learn which of its folders are encrypted ones.</summary>
    private static readonly TimeSpan TopFoldersLimit = TimeSpan.FromSeconds(8);

    /// <summary>How many of the top's folders are asked about for one listing: a Drive has few, a server could list any number.</summary>
    private const int TopFoldersAtMost = 200;

    private readonly ConcurrentDictionary<string, long> _topWithoutHeader = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _topAsking = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _topAtOnce = new(4, 4);

    /// <summary>
    /// For a listing of the top of the Drive: finds which of the folders there are encrypted folders, so that the
    /// Drive page marks them on a computer that has never opened them (one that another computer made, on a second
    /// computer). Before, such a folder showed as an ordinary one until it was opened.
    /// </summary>
    /// <remarks>
    /// Each folder is asked one small thing, whether it holds something of the header's name, which does not read the
    /// folder through. Only where it does is the folder looked at in full, as when it is opened: that look finds the
    /// header and says whether the code here opens it. A folder without the name is not asked about again for some
    /// minutes. What is not learnt within the limit is learnt for the next listing; a folder is then shown unmarked,
    /// as before. Nothing else rests on the mark: adding a folder and changing anything in it look for themselves.
    /// </remarks>
    private async Task MarkTopFoldersAsync(IDriveBrowser browser, IReadOnlyCollection<string> folderIds, CancellationToken cancellationToken)
    {
        if (_backend is not { Kind: "proton" })
        {
            return;
        }

        var toAsk = folderIds
            .Where(id => !IsEncryptedFolderOnDrive(id) && !(_topWithoutHeader.TryGetValue(id, out var at) && System.Diagnostics.Stopwatch.GetElapsedTime(at) < TopFolderKeptFor))
            .Take(TopFoldersAtMost)
            .Select(id => _topAsking.GetOrAdd(id, AskAsync))
            .ToList();
        if (toAsk.Count == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(toAsk).WaitAsync(TopFoldersLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The asking goes on: the next listing has what it finds.
            _logger.LogInformation("Not every folder at the top of the Drive could be asked about in time for the listing");
        }

        async Task AskAsync(string id)
        {
            await Task.Yield();
            try
            {
                await _topAtOnce.WaitAsync(_stopping.Token).ConfigureAwait(false);
                try
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
                    limit.CancelAfter(EncryptedAskLimit + EncryptedAskLimit);
                    if (await browser.HasNameAsync(id, FolderHeader.FileName, limit.Token).ConfigureAwait(false) is not { } named)
                    {
                        return;
                    }

                    if (!named)
                    {
                        _topWithoutHeader[id] = System.Diagnostics.Stopwatch.GetTimestamp();

                        return;
                    }

                    BrowsingEncryptedFolders? browsing;
                    lock (_lock)
                    {
                        browsing = _browsing;
                    }

                    if (browsing is not null)
                    {
                        await browsing.OfChildrenAsync(id, toChange: false, limit.Token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _topAtOnce.Release();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !_stopping.IsCancellationRequested)
            {
                // Not learnt: the folder shows unmarked, and is asked about again at the next listing.
                _logger.LogInformation("Whether a folder at the top of the Drive is an encrypted one could not be asked: {ExceptionType}", ex.GetType().Name);
            }
            finally
            {
                _topAsking.TryRemove(id, out _);
            }
        }
    }

    /// <summary>Whether the Drive folder is known to be an encrypted folder: one set up here, or one the Drive page has found to be.</summary>
    /// <summary>How many of a Drive folder's items are looked at for names of an encrypted folder before it is added as a plain one.</summary>
    private const int NamesLookedAtBeforeAPlainAdd = 300;

    /// <summary>
    /// Before a folder goes below another: whether it holds the header's name, asked of the Drive afresh (not from what
    /// was asked minutes ago). One that does is an encrypted folder, which this computer may never have opened, and stays
    /// at the top of the Drive. One the Drive does not answer for in time is not moved either: the move went ahead then,
    /// and the folder stopped syncing on every computer until it was moved back (third review, E5).
    /// </summary>
    private async Task ThrowIfMaybeEncryptedFolderAsync(IDriveBrowser browser, string id, CancellationToken cancellationToken)
    {
        bool? named;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(EncryptedAskLimit);
            named = await browser.HasNameAsync(id, FolderHeader.FileName, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && ex is not ServiceException)
        {
            named = null;
        }

        switch (named)
        {
            case null:
                throw new ServiceException("Whether this folder is an encrypted folder could not be asked of the Drive just now, so it was not moved. Try again in a moment.");
            case true:
                // Known from now on as what it is, as a listing of the Drive's top would have found it.
                BrowsingEncryptedFolders? browsing;
                lock (_lock)
                {
                    browsing = _browsing;
                }

                if (browsing is not null)
                {
                    try
                    {
                        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        limit.CancelAfter(EncryptedAskLimit);
                        await browsing.OfChildrenAsync(id, toChange: false, limit.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                    {
                        // Asked again at the next listing.
                    }
                }

                throw new ServiceException("An encrypted folder stays at the top of your Drive: below another folder it would not be synced by any of your computers.");
        }
    }

    /// <summary>An encrypted folder on the Drive whose key this computer does not have: what is in it shows held.</summary>
    private bool IsLockedOnDrive(string id)
    {
        lock (_lock)
        {
            return !_encrypted.ContainsKey(id) && !_unlocked.ContainsKey(id) && _browsing?.IsLocked(id) == true;
        }
    }

    private bool IsEncryptedFolderOnDrive(string id)
    {
        lock (_lock)
        {
            return _encrypted.ContainsKey(id) || _browsing?.IsRoot(id) == true;
        }
    }

    /// <summary>
    /// Why the Drive folder cannot be added as a plain sync folder, if it is an encrypted one or inside one: everything
    /// put into it from here would go up unencrypted. If the Drive does not say, the folder is not added: below the
    /// top of the Drive nothing else would catch it (a plain sync folder's guard knows only the headers inside it).
    /// </summary>
    private async Task<string?> EncryptedProblemOfPlainAddAsync(string remoteFolderId, CancellationToken cancellationToken)
    {
        const string isOne = "That Drive folder is an encrypted folder. Add it as \"an encrypted Drive folder from another computer\" instead: as a plain folder, everything put into it here would go up unencrypted.";
        const string insideOne = "That Drive folder is inside an encrypted folder. An encrypted folder is synced whole, as a sync folder of its own: add that one as \"an encrypted Drive folder from another computer\".";
        const string notAsked = "Whether that Drive folder is an encrypted folder, or inside one, could not be asked of the Drive just now, so it was not added. Try again.";
        const string saidEncrypted = "You said that this Drive folder, or the folder at the top of your Drive that it is in, is one of your encrypted folders, so it is not added as a plain folder: everything put into it here would go up unencrypted. Add it as \"an encrypted Drive folder from another computer\" once its header can be read.";
        const string namesOfOne = "That Drive folder holds items of an encrypted folder of yours (their names open with its key), though the Drive shows no header file in it. It is not added as a plain folder: everything put into it here would go up unencrypted. If its header was removed, put it back from a computer that syncs the folder.";
        if (IsEncryptedFolderOnDrive(remoteFolderId))
        {
            return isOne;
        }

        if (_backend is not { Kind: "proton" })
        {
            return null;
        }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(EncryptedAskLimit + EncryptedAskLimit);
            BrowsingEncryptedFolders? browsing;
            lock (_lock)
            {
                browsing = _browsing;
            }

            if (browsing is null)
            {
                // The Drive page's view is made when the page first asks the Drive something: asked here, if it has not.
                await Browser().AncestryAsync(remoteFolderId, limit.Token).WaitAsync(BrowserCallLimit, limit.Token).ConfigureAwait(false);
                lock (_lock)
                {
                    browsing = _browsing;
                }
            }

            if (browsing is null)
            {
                return notAsked;
            }

            // The folder itself and every folder above it are looked at for a header. A folder at the top that this
            // computer has no word on yet is not asked about here: adding it (or a folder in it) as a plain sync folder
            // is the user's word that it is plain. One they said is encrypted is not added as plain.
            EncryptedFolder? found;
            try
            {
                found = await browsing.OfChildrenAsync(remoteFolderId, toChange: true, limit.Token).ConfigureAwait(false);
            }
            catch (Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemClientException<string> ex) when (ex.Message == BrowsingEncryptedFolders.NotAnsweredText)
            {
                found = null;
            }
            catch (Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemClientException<string> ex) when (ex.Message == BrowsingEncryptedFolders.EncryptedButUnreadableText)
            {
                return saidEncrypted;
            }

            if (found is not null)
            {
                return found.RootId == remoteFolderId ? isOne : insideOne;
            }

            // No header shown. A server that hides it is not believed on that alone where this computer can tell
            // otherwise: names that open with the key of an encrypted folder it has are that folder's, header or none.
            var looked = 0;
            await foreach (var child in RawClient(_backend).EnumerateAsync(NodeInfo<string>.Directory().WithId(remoteFolderId), limit.Token).ConfigureAwait(false))
            {
                if (!child.IsHeld && OpensWithAKeyHere(child.Name))
                {
                    return namesOfOne;
                }

                if (++looked >= NamesLookedAtBeforeAPlainAdd)
                {
                    break;
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Whether a Drive folder is an encrypted one could not be asked before adding it: {ExceptionType}", ex.GetType().Name);

            return notAsked;
        }
    }

    /// <summary>
    /// Whether a name on the Drive is one that an encrypted folder whose key this computer has at hand encrypted: one
    /// it syncs, or one the Drive page has opened since DA Drive started. Only that folder's key opens such a name.
    /// </summary>
    private bool OpensWithAKeyHere(string name)
    {
        List<EncryptedFolder> open;
        lock (_lock)
        {
            open = [.. _encrypted.Values.Select(kept => kept.Folder).Concat(_browsing?.Opened ?? []).Where(folder => !folder.Locked)];
        }

        foreach (var folder in open)
        {
            try
            {
                if (folder.Names.TryDecrypt(name, out _))
                {
                    return true;
                }
            }
            catch (ObjectDisposedException)
            {
                // Taken off this computer meanwhile.
            }
        }

        return false;
    }

    /// <summary>
    /// What to say when what was chosen to be synced as an encrypted folder cannot be one: it is the top of the Drive
    /// itself (a folder picker left where it starts names that), or a folder inside an encrypted folder, or some other
    /// folder not at the top. Null for a folder at the top of the Drive. Seen on a real account: the folder was clicked
    /// in the list, not opened, so "My files" was what was asked about, and the answer was that "that folder has no
    /// header file".
    /// </summary>
    private static async Task<string?> NotTheEncryptedFolderItselfAsync(IFileSystemClient<string> drive, IDriveBackend backend, string remoteFolderId, CancellationToken cancellationToken)
    {
        // Deeper than any real Drive; the server could otherwise describe a loop.
        const int MaxDepth = 256;

        if (remoteFolderId == backend.RootFolderId)
        {
            return "That is \"My files\" itself, the top of your Drive, not the encrypted folder. Choose the encrypted folder in the list of folders there.";
        }

        var folder = await drive.GetInfoAsync(NodeInfo<string>.Directory().WithId(remoteFolderId), cancellationToken).ConfigureAwait(false);
        if (folder.ParentId == backend.RootFolderId && folder.Attributes.HasFlag(FileAttributes.Directory))
        {
            return null;
        }

        // Not at the top. Inside an encrypted folder (the user went into it and chose a folder there): say which.
        var above = folder;
        for (var depth = 0; depth < MaxDepth && above.ParentId is { Length: > 0 } parent && parent != backend.RootFolderId; depth++)
        {
            above = await drive.GetInfoAsync(NodeInfo<string>.Directory().WithId(parent), cancellationToken).ConfigureAwait(false);
        }

        return above.ParentId == backend.RootFolderId && above.Id is { Length: > 0 } topId && above.Name.Length > 0
            && await ReadHeaderAsync(drive, topId, cancellationToken).ConfigureAwait(false) is not null
            ? $"That folder is inside the encrypted folder \"{above.Name}\". An encrypted folder is synced as a whole: choose \"{above.Name}\" itself, at the top of your Drive."
            : EncryptedAtTopOnly + " This one is not at the top.";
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
    private static string EncryptedItemName(string remoteFolderId, bool archive = false) =>
        (archive ? ArchiveKeyPrefix : EncryptedItemPrefix) + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(remoteFolderId)))[..32];
}
