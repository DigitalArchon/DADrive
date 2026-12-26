// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Core.Configuration;
using DADrive.Core.Encrypted;
using DADrive.Encryption;
using DADrive.Ipc;
using DADrive.Sync.Linux.FileSystem;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core;

/// <summary>
/// Archives: a local folder copied to the Drive, by syncing it until it is up to date and then stopping. Inside the
/// service, between runs an archive is a paused sync folder whose engine's records are kept, so that updating it
/// (<see cref="UpdateArchiveAsync"/>) is a sync like any other: what changed here goes up, what was removed here goes to
/// the Drive's trash, and the listing checks for edits with unchanged size and write time. To the user it is never a sync folder: it is listed apart
/// (<see cref="ServiceState.Archives"/>), on the Archive page only, and is updated or taken off the list, never paused
/// or resumed. The engine never changes anything in the local folder
/// (<see cref="DADrive.Sync.Safety.GuardedLocalFileSystemClientFactory.ArchiveReadOnly"/>). A plain archive is a folder
/// in "Archives" at the top of the Drive; an encrypted one is an encrypted folder at the top, locked with the DA Drive
/// code or with a code of its own, whose key this computer keeps or forgets as the user chose, with a pointer in
/// "Archives" (<see cref="PointerSuffix"/>) by which every computer of the user's finds it.
/// </summary>
public sealed partial class DADriveService
{
    private bool _archiveListUnavailable;

    private async Task ReadArchivesAsync(CancellationToken cancellationToken)
    {
        // Pre-release profiles may still hold archives in the ordinary list. Each engine folder is moved by one rename,
        // and both lists are written after (the archive list first): stopped at any point, the next start finds each
        // archive in one of the two lists, and its engine folder in one of the two places, and goes on from there.
        var legacy = _folders.Folders.Where(f => f.Archive is not null)
            .Select(f => f with { Archive = f.Archive! with { LegacyRecords = true } }).ToList();
        var (saved, aside, unreadable) = await ReadOwnFileAsync<SyncFolderList>(_paths.ArchivesFile, list =>
            list.Folders is not null && list.Folders.All(f => f is { Archive: not null, OnDemand: false, Id: > 0 and < int.MaxValue })
            && list.Folders.DistinctBy(f => f.Id).Count() == list.Folders.Count, cancellationToken).ConfigureAwait(false);
        if (aside is not null)
        {
            _foldersReadWhole = false;
            _foldersNotice = $"The archive list was damaged. The original is kept as {Path.GetFileName(aside)}.";
        }

        var incoming = saved?.Folders ?? [];
        var normal = _folders.Folders.Where(f => f.Archive is null).ToList();
        if (unreadable || (incoming.Count > 0 && (saved?.AccountId is null
            || (_folders.AccountId is { } owner && saved.AccountId != owner)
            || incoming.Any(f => normal.Any(n => n.Id == f.Id || n.RemoteFolderId == f.RemoteFolderId)
                || legacy.Any(old => old.Id == f.Id && old.RemoteFolderId != f.RemoteFolderId)))))
        {
            RefuseArchiveList();
            return;
        }

        var archives = incoming.Concat(legacy).DistinctBy(f => f.Id).ToList();
        if (archives.Count == 0)
        {
            return;
        }

        _folders = _folders with
        {
            AccountId = _folders.AccountId ?? saved?.AccountId,
            AccountName = _folders.AccountName ?? saved?.AccountName,
            NextId = Math.Max(_folders.NextId, archives.Max(f => f.Id) + 1),
            Folders = [.. normal, .. archives],
        };

        if (legacy.Count > 0)
        {
            try
            {
                foreach (var folder in legacy)
                {
                    var before = Path.Combine(_paths.EngineStateDirectory, folder.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    if (Directory.Exists(before))
                    {
                        Directory.Move(before, _paths.ArchiveEngineOf(folder.Id));
                    }
                }

                SaveFolders(_folders);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RefuseArchiveList();
            }
        }

        void RefuseArchiveList()
        {
            // No archive's key is deleted meanwhile, and the archive list is not written over (SaveFolders) until a start
            // reads it with the sync list.
            _archiveListUnavailable = true;
            _foldersReadWhole = false;
            if (legacy.Count > 0)
            {
                // Archives of an early development build are still in the sync list itself: saving that list now would
                // drop them, so nothing of either is written and nothing runs.
                _foldersUnreadable = true;
                _folders = SyncFolderList.Empty;
                _foldersNotice = "The archive and sync folder lists could not be read together safely. No folders will run. Check the lists and restart DA Drive.";

                return;
            }

            // Only the archives are set aside: a doubtful archive list (another account's, or one cut off between the two
            // writes of SaveFolders) is no reason for the sync folders not to sync (check of the review fixes, point 3).
            _folders = _folders with { Folders = normal };
            _foldersNotice = $"The list of archives does not fit the list of sync folders (it may be another account's, or was cut off while it was written), so no archive is shown or updated here. Your sync folders go on as usual. The list is kept as it is ({Path.GetFileName(_paths.ArchivesFile)} in DA Drive's settings folder): restart DA Drive to read it again, or remove that file to start the list of archives afresh.";
        }
    }

    public const string ArchivesFolderName = "Archives";

    internal const string ArchiveNeedsCodeText =
        "This archive is locked with a code of its own, and its key is not kept on this computer. Type its code (Unlock) to update it or to open it on the Drive page.";

    private const string NotAnArchive = "That archive is not on the list any more.";

    /// <summary>
    /// Keys of encrypted folders opened with a code of their own for this session only (an archive whose key is not
    /// kept, or a folder opened on the Drive page), by the ID of their Drive folder. Never written anywhere; gone when
    /// the session ends. Under <see cref="_lock"/>.
    /// </summary>
    private readonly Dictionary<string, KeptEncryptedFolder> _unlocked = new(StringComparer.Ordinal);

    /// <summary>The archives whose run is being ended now, having been found up to date. Under <see cref="_lock"/>.</summary>
    private readonly HashSet<int> _archivesFinishing = [];

    /// <summary>
    /// What a pointer to an encrypted archive is called, after the archive's name: a small file in "Archives" naming the
    /// encrypted folder at the top of the Drive that is an archive. An encrypted folder shows nothing of that by itself
    /// (its name is the user's, its header the same as any), and encrypted folders are at the top only: this is how
    /// another computer tells an archive from an encrypted folder. Not secret: the archive's name is plain at the top too.
    /// </summary>
    internal const string PointerSuffix = ".dadrive-archive";

    /// <summary>The most pointers read in one listing: a server can put any number of files there.</summary>
    private const int PointersReadAtMost = 500;

    /// <summary>What archiving a folder so would do, or why it cannot be done. Changes nothing.</summary>
    public async Task<ArchivePreview> PreviewArchiveAsync(string localPath, string name, ArchiveEncryption encryption, CancellationToken cancellationToken)
    {
        var where = WhereArchiveGoes(encryption, name);
        if (NameProblemOf(name) is { } bad)
        {
            return new ArchivePreview(bad, 0, false, where);
        }

        var (localProblem, _) = await CheckNewFolderWithinAsync(localPath, remoteFolderId: string.Empty, cancellationToken).ConfigureAwait(false);
        if (localProblem is not null)
        {
            return new ArchivePreview(localProblem, 0, false, where);
        }

        IDriveBackend backend;
        try
        {
            backend = encryption == ArchiveEncryption.None ? _backend ?? throw new ServiceException("Sign in first") : ReadyForEncryption(needsCode: encryption == ArchiveEncryption.DriveCode).Backend;
            CheckArchiveDestination(backend);
        }
        catch (ServiceException ex)
        {
            return new ArchivePreview(ex.Message, 0, false, where);
        }

        int items;
        string? omitted;
        try
        {
            (items, omitted) = await Task.Run(() => LocalTreeCounter.PreviewArchive(localPath, PreviewCountLimit, cancellationToken), CancellationToken.None)
                .WaitAsync(LocalCheckLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return new ArchivePreview("That folder did not answer in time (is it on a network share that is gone?).", 0, false, where);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(PreviewReadLimit);
        try
        {
            // "Archives" holds a plain archive, and an encrypted one's pointer: either way it must be a plain folder.
            var archives = await FindArchivesFolderAsync(backend, limit.Token).ConfigureAwait(false);
            if (archives.Problem is { } problem)
            {
                return new ArchivePreview(problem, items, items >= PreviewCountLimit, where);
            }

            CheckArchiveDestination(backend, archives.Id);
            var ask = archives.Id is { } id && await TopFolderQuestionAsync(id, limit.Token).ConfigureAwait(false) is not null ? id : null;
            var taken = encryption != ArchiveEncryption.None
                ? await NameTakenProblemAsync(backend.RootFolderId, name, "at the top of your Drive", limit.Token).ConfigureAwait(false)
                : archives.Id is { } existing ? await NameTakenProblemAsync(existing, name, $"in \"{ArchivesFolderName}\"", limit.Token).ConfigureAwait(false) : null;

            return new ArchivePreview(taken, items, items >= PreviewCountLimit, where, ask, omitted);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ArchivePreview("The Drive did not answer in time. Try again.", items, items >= PreviewCountLimit, where);
        }
        catch (ServiceException ex)
        {
            return new ArchivePreview(ex.Message, items, items >= PreviewCountLimit, where);
        }
    }

    /// <summary>
    /// Archives a local folder: its Drive folder is made (in "Archives" at the top of the Drive, or an encrypted folder at
    /// the top), and it is synced until all of it is there, then stopped. Answers once it has started.
    /// </summary>
    public async Task<FolderInfo> ArchiveFolderAsync(ArchiveRequest request, CancellationToken cancellationToken)
    {
        ThrowIfOtherAccount();
        if (NameProblemOf(request.Name) is { } bad)
        {
            throw new ServiceException(bad);
        }

        if (_archiveListUnavailable)
        {
            throw new ServiceException("The list of archives could not be read this time, and making an archive would write over it. Restart DA Drive to read it again.");
        }

        var now = DateTime.UtcNow;
        if (request.Encryption == ArchiveEncryption.None)
        {
            return await ArchivePlainAsync(request.LocalPath, request.Name, now, cancellationToken).ConfigureAwait(false);
        }

        var backend = ReadyForEncryption(needsCode: request.Encryption == ArchiveEncryption.DriveCode).Backend;
        DADriveCode? ownCode = null;
        if (request.Encryption == ArchiveEncryption.OwnCode)
        {
            ownCode = await ReadCodeAsync(request.Code, request.Passphrase, choosing: true, backend, cancellationToken).ConfigureAwait(false);
            if (_code is { } driveCode && driveCode.SameAs(ownCode))
            {
                throw new ServiceException("That is your DA Drive code. Choose \"Encrypted with your DA Drive code\" instead, or give the archive a code of its own.");
            }
        }

        // "Archives" first, where its pointer goes: an archive is not made that other computers could not find.
        await ArchivesFolderAsync(backend, cancellationToken).ConfigureAwait(false);
        var made = await AddNewEncryptedFolderAsync(request.LocalPath, request.Name, cancellationToken, ownCode, new SyncArchive(now, OwnCode: ownCode is not null, ForgetKey: ownCode is not null && !request.KeepKey)).ConfigureAwait(false);
        await ListEncryptedArchiveAsync(made.Id, cancellationToken).ConfigureAwait(false);

        return made;
    }

    private void CheckArchiveDestination(IDriveBackend backend, string? parent = null)
    {
        if (_folders.Folders.Any(f => f.RemoteFolderId == backend.RootFolderId || f.RemoteFolderId == parent))
        {
            throw new ServiceException("The destination is already part of a sync folder. Choose a location outside that sync folder before archiving.");
        }
    }

    private async Task<FolderInfo> ArchivePlainAsync(string localPath, string name, DateTime now, CancellationToken cancellationToken)
    {
        var backend = _backend ?? throw new ServiceException("Sign in first");

        // The folder here first: nothing is made on the Drive for a folder that cannot be archived.
        var (localProblem, _) = await CheckNewFolderWithinAsync(localPath, remoteFolderId: string.Empty, cancellationToken).ConfigureAwait(false);
        if (localProblem is not null)
        {
            throw new ServiceException(localProblem);
        }

        var archivesId = await ArchivesFolderAsync(backend, cancellationToken).ConfigureAwait(false);
        using (var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            budget.CancelAfter(DriveChecksLimit);
            try
            {
                if (await NameTakenProblemAsync(archivesId, name, $"in \"{ArchivesFolderName}\"", budget.Token).ConfigureAwait(false) is { } taken)
                {
                    throw new ServiceException(taken);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ServiceException("The Drive did not answer in time, so nothing was archived. Try again.");
            }
        }

        var made = await CreateDriveFolderAsync(archivesId, name, cancellationToken).ConfigureAwait(false);
        try
        {
            return await AddFolderAsync(localPath, made, name, cancellationToken, new SyncArchive(now)).ConfigureAwait(false);
        }
        catch (Exception ex) when (!_folders.Folders.Any(f => f.RemoteFolderId == made))
        {
            // Not on the list after all: the empty folder made for it is taken away again, if it can be, and in the
            // background (the user is not kept waiting for the Drive).
            _ = Task.Run(() => TakeAwayEmptyArchiveFolderAsync(made), CancellationToken.None);
            if (ex is OperationCanceledException)
            {
                throw;
            }

            throw ex as ServiceException ?? new ServiceException("The archive could not be started. Try again.");
        }
    }

    /// <summary>
    /// "Archives" at the top of the Drive, made if it is not there. One made elsewhere is used only once this computer
    /// knows it is plain (the user said so on the Archive page): nothing goes into a folder that may be one of the
    /// user's encrypted folders.
    /// </summary>
    private async Task<string> ArchivesFolderAsync(IDriveBackend backend, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(DriveChecksLimit);
        try
        {
            CheckArchiveDestination(backend);
            var archives = await FindArchivesFolderAsync(backend, budget.Token).ConfigureAwait(false);
            CheckArchiveDestination(backend, archives.Id);
            if (archives.Problem is { } problem)
            {
                throw new ServiceException(problem);
            }

            if (archives.Id is { } existing)
            {
                if (await TopFolderQuestionAsync(existing, budget.Token).ConfigureAwait(false) is not null)
                {
                    throw new ServiceException($"There is a folder called \"{ArchivesFolderName}\" at the top of your Drive, and this computer does not know yet whether it is a plain folder or one of your encrypted folders. Say which on the Archive page first.");
                }

                return existing;
            }

            try
            {
                return await CreateDriveFolderAsync(backend.RootFolderId, ArchivesFolderName, budget.Token).ConfigureAwait(false);
            }
            catch (ServiceException)
            {
                // Made meanwhile (another archive started at the same moment, or another computer): that one is used.
                var meanwhile = (await FindArchivesFolderAsync(backend, budget.Token).ConfigureAwait(false)).Id;
                if (meanwhile is null || await TopFolderQuestionAsync(meanwhile, budget.Token).ConfigureAwait(false) is not null)
                {
                    throw;
                }

                CheckArchiveDestination(backend, meanwhile);
                return meanwhile;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ServiceException("The Drive did not answer in time, so nothing was archived. Try again.");
        }
    }

    /// <summary>
    /// Writes an encrypted archive's pointer into "Archives", if it is not there yet: what another computer finds it by.
    /// Not having one is no reason for the archive not to go up: it is written again when the archive's run ends.
    /// </summary>
    private async Task ListEncryptedArchiveAsync(int folderId, CancellationToken cancellationToken, bool verify = false)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(DriveChecksLimit);
        try
        {
            await _pointerWrites.WaitAsync(limit.Token).ConfigureAwait(false);
            try
            {
                await EnsurePointerAsync(folderId, verify, limit.Token).ConfigureAwait(false);
            }
            finally
            {
                _pointerWrites.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("The archive discovery file could not be verified ({ExceptionType})", ex.GetType().Name);
            await SetListedAsync(folderId, false, cancellationToken).ConfigureAwait(false);
        }
    }

    private readonly SemaphoreSlim _pointerWrites = new(1, 1);

    private async Task SetListedAsync(int folderId, bool listed, CancellationToken cancellationToken)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_folders.Folders.Any(f => f.Id == folderId && f.Archive is { } archive && archive.Listed != listed))
            {
                SaveFolders(_folders with { Folders = [.. _folders.Folders.Select(f => f.Id == folderId && f.Archive is { } a ? f with { Archive = a with { Listed = listed } } : f)] });
            }
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    private async Task EnsurePointerAsync(int folderId, bool verify, CancellationToken cancellationToken)
    {
        SyncFolder? folder;
        lock (_lock)
        {
            folder = _folders.Folders.FirstOrDefault(f => f.Id == folderId);
        }

        if (folder is not { Encrypted: true, Archive: not null } || (!verify && folder.Archive.Listed) || _backend is not { Kind: "proton" } backend)
        {
            return;
        }

        var archivesId = await ArchivesFolderAsync(backend, cancellationToken).ConfigureAwait(false);
        var drive = RawClient(backend);
        var expected = new ArchivePointer(1, folder.RemoteFolderId, folder.EncryptedFolderId, folder.Archive.OwnCode);
        var name = PointerName(folder.RemoteFolderName);
        var alternate = PointerName($"{folder.RemoteFolderName} {folder.EncryptedFolderId?[..8]}");
        var taken = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var child in drive.EnumerateAsync(NodeInfo<string>.Directory().WithId(archivesId), cancellationToken).ConfigureAwait(false))
        {
            if (child.Name != name && child.Name != alternate)
            {
                continue;
            }

            taken.Add(child.Name);
            if (!child.IsHeld && child.Id is { } id && !child.Attributes.HasFlag(FileAttributes.Directory)
                && await ReadPointerAsync(drive, id, cancellationToken).ConfigureAwait(false) == expected)
            {
                await SetListedAsync(folderId, true, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        if (taken.Contains(name))
        {
            name = alternate;
            if (taken.Contains(name))
            {
                throw new ServiceException("Both archive discovery filenames are already in use.");
            }
        }

        await UploadAsync(drive, archivesId, existing: null, name, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(expected), cancellationToken).ConfigureAwait(false);
        await SetListedAsync(folderId, true, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ArchivePointer?> ReadPointerAsync(IFileSystemClient<string> drive, string pointerId, CancellationToken cancellationToken)
    {
        var file = await drive.GetInfoAsync(NodeInfo<string>.File().WithId(pointerId), cancellationToken).ConfigureAwait(false);
        if (file.IsHeld || file.Size is not (>= 0 and <= 4096))
        {
            return null;
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<ArchivePointer>(await DownloadAsync(drive, file, cancellationToken).ConfigureAwait(false));
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>A pointer's name: the archive's, shortened if need be so that the whole is a name the Drive takes.</summary>
    private static string PointerName(string archiveName)
    {
        var stem = archiveName;
        while (System.Text.Encoding.UTF8.GetByteCount(stem + PointerSuffix) > 255 && stem.Length > 1)
        {
            stem = stem[..^1];
        }

        return stem.TrimEnd() + PointerSuffix;
    }

    /// <summary>What a pointer holds: the encrypted folder's ID on the Drive, and its own ID from its header (not secret).</summary>
    private sealed record ArchivePointer(int DADriveArchive, string Id, string? Folder, bool OwnCode);

    /// <summary>
    /// The archives on the Drive, made on any of the user's computers: each folder in "Archives" is a plain one, and each
    /// pointer there names an encrypted one at the top of the Drive. A pointer is taken only for a folder at the top that
    /// holds a header, of the folder ID the pointer gives: anything else it names is not listed.
    /// </summary>
    public async Task<IReadOnlyList<DriveArchiveInfo>> ListDriveArchivesAsync(CancellationToken cancellationToken)
    {
        ThrowIfOtherAccount();
        var backend = _backend ?? throw new ServiceException("Sign in first");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(DriveChecksLimit);
        try
        {
            var archives = await FindArchivesFolderAsync(backend, budget.Token).ConfigureAwait(false);
            if (archives.Id is not { } archivesId)
            {
                return [];
            }

            var found = new List<DriveArchiveInfo>();
            var pointers = new List<string>();
            await foreach (var item in Browser().EnumerateAsync(archivesId, budget.Token).ConfigureAwait(false))
            {
                if (item.Held)
                {
                    continue;
                }

                if (item.IsFolder)
                {
                    found.Add(new DriveArchiveInfo(item.Id, item.Name, ArchiveEncryption.None, FolderId: ListedHere(item.Id)));
                }
                else if (backend.Kind == "proton" && item.Name.EndsWith(PointerSuffix, StringComparison.Ordinal) && item.Size is >= 0 and <= 4096)
                {
                    if (pointers.Count == PointersReadAtMost)
                    {
                        throw new ServiceException($"There are more than {PointersReadAtMost} archive discovery files. The archive list could not be read in full.");
                    }

                    pointers.Add(item.Id);
                }
            }

            foreach (var pointer in pointers)
            {
                if (await EncryptedArchiveOfAsync(backend, pointer, budget.Token).ConfigureAwait(false) is { } archive && found.All(f => f.Id != archive.Id))
                {
                    found.Add(archive);
                }
            }

            return [.. found.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)];
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ServiceException("The Drive did not answer in time. Try again.");
        }
    }

    private int? ListedHere(string remoteId)
    {
        lock (_lock)
        {
            return _folders.Folders.FirstOrDefault(f => f.Archive is not null && f.RemoteFolderId == remoteId)?.Id;
        }
    }

    /// <summary>The encrypted archive a pointer names, if it is one: a folder at the top that holds a header of the folder ID the pointer gives.</summary>
    private async Task<DriveArchiveInfo?> EncryptedArchiveOfAsync(IDriveBackend backend, string pointerId, CancellationToken cancellationToken)
    {
        try
        {
            var drive = RawClient(backend);
            var said = await ReadPointerAsync(drive, pointerId, cancellationToken).ConfigureAwait(false);
            if (said is not { DADriveArchive: 1, Id.Length: > 0 and <= 256 })
            {
                return null;
            }

            var folder = await drive.GetInfoAsync(NodeInfo<string>.Directory().WithId(said.Id), cancellationToken).ConfigureAwait(false);
            if (folder.IsHeld || !folder.Attributes.HasFlag(FileAttributes.Directory) || folder.ParentId != backend.RootFolderId)
            {
                return null;
            }

            var header = (await ReadHeaderAsync(drive, said.Id, cancellationToken).ConfigureAwait(false))?.Content;
            if (header is null || !FolderHeader.IsHeader(header)
                || (said.Folder is { } own && !string.Equals(own, Convert.ToHexStringLower(header.AsSpan(6, FolderKey.IdSize)), StringComparison.Ordinal)))
            {
                return null;
            }

            return new DriveArchiveInfo(said.Id, folder.Name, said.OwnCode ? ArchiveEncryption.OwnCode : ArchiveEncryption.DriveCode, await LockedHereAsync(said.Id, cancellationToken).ConfigureAwait(false), ListedHere(said.Id));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Not one that can be shown (gone, in the trash, not a pointer DA Drive wrote): left out.
            _logger.LogInformation("A pointer in Archives was left out: {ExceptionType}", ex.GetType().Name);

            return null;
        }
    }

    /// <summary>Whether this computer cannot read an encrypted folder now: no key kept or unlocked, and the DA Drive code here does not open it.</summary>
    private async Task<bool> LockedHereAsync(string remoteId, CancellationToken cancellationToken)
    {
        if (IsEncryptedFolderKeptHere(remoteId))
        {
            return false;
        }

        BrowsingEncryptedFolders? browsing;
        lock (_lock)
        {
            browsing = _browsing;
        }

        if (browsing is null)
        {
            return true;
        }

        // As the Drive page looks at it: opened with the DA Drive code where that opens it, and kept for the session.
        return await browsing.OfChildrenAsync(remoteId, toChange: false, cancellationToken).ConfigureAwait(false) is not { Locked: false };
    }

    /// <summary>The Drive folder made for an archive that did not start: to the trash, if nothing is in it.</summary>
    private async Task TakeAwayEmptyArchiveFolderAsync(string remoteId)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            limit.CancelAfter(EncryptedAskLimit + EncryptedAskLimit);
            var browser = Browser();
            await foreach (var _ in browser.EnumerateAsync(remoteId, limit.Token).ConfigureAwait(false))
            {
                return;
            }

            await browser.TrashAsync(remoteId, limit.Token).WaitAsync(BrowserCallLimit, limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_stopping.IsCancellationRequested)
        {
            _logger.LogInformation("The empty folder made for an archive that did not start could not be taken away: {ExceptionType}", ex.GetType().Name);
        }
    }

    /// <summary>Where an archive goes, in words.</summary>
    private static string WhereArchiveGoes(ArchiveEncryption encryption, string name) => encryption == ArchiveEncryption.None
        ? $"In \"{ArchivesFolderName}\" at the top of your Drive, as \"{name}\""
        : $"At the top of your Drive, as the encrypted folder \"{name}\"";

    private static string? NameProblemOf(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name != name.Trim())
        {
            return "Give the archive a name, without spaces at either end.";
        }

        if (!DADrive.Sync.Linux.FileSystem.Client.NameValidator.IsValid(name))
        {
            return "That name cannot be used on the Drive. Choose another.";
        }

        return string.Equals(name, FolderHeader.FileName, StringComparison.Ordinal) ? $"\"{FolderHeader.FileName}\" is the name of the file that marks an encrypted folder. Choose another name." : null;
    }

    /// <summary>Why the name cannot be had in a Drive folder (something there has it), or null if it can.</summary>
    private async Task<string?> NameTakenProblemAsync(string parentId, string name, string where, CancellationToken cancellationToken)
    {
        await foreach (var item in Browser().EnumerateAsync(parentId, cancellationToken).ConfigureAwait(false))
        {
            if (!item.Held && string.Equals(item.Name, name, StringComparison.Ordinal))
            {
                return $"There is already something called \"{name}\" {where}. Choose another name.";
            }
        }

        return null;
    }

    /// <summary>
    /// The folder "Archives" at the top of the Drive: its ID, or none if it is not there; or why plain archives cannot go
    /// into what is there under that name (a file, or an encrypted folder).
    /// </summary>
    private async Task<(string? Id, string? Problem)> FindArchivesFolderAsync(IDriveBackend backend, CancellationToken cancellationToken)
    {
        await foreach (var item in Browser().EnumerateAsync(backend.RootFolderId, cancellationToken).ConfigureAwait(false))
        {
            if (item.Held || !string.Equals(item.Name, ArchivesFolderName, StringComparison.Ordinal))
            {
                continue;
            }

            if (!item.IsFolder)
            {
                return (null, $"There is a file called \"{ArchivesFolderName}\" at the top of your Drive, where plain archives go. Rename it first. Encrypted archives also need a plain Archives folder.");
            }

            if (IsEncryptedFolderOnDrive(item.Id) || TopFolderKnown(item.Id) == true)
            {
                return (null, $"\"{ArchivesFolderName}\" at the top of your Drive is one of your encrypted folders, and plain archives go into a plain folder of that name. Rename it first. Encrypted archives also need a plain Archives folder.");
            }

            return (item.Id, null);
        }

        return (null, null);
    }

    /// <summary>
    /// Brings an archive up to date again: it is synced until it is, then stopped. For one with its own code whose key is
    /// not here, the code is needed. Answers once it has started.
    /// </summary>
    public async Task UpdateArchiveAsync(int folderId, string? code, bool passphrase, CancellationToken cancellationToken)
    {
        var folder = ArchiveOf(folderId);
        if (!folder.Paused)
        {
            return;
        }

        if (await LocalFolderGoneAsync(folder, cancellationToken).ConfigureAwait(false) is { } gone)
        {
            throw new ServiceException(gone);
        }

        // An update of a copy that is not there has nothing to end with: it stood at "Its folder is not there".
        if (_backend is { } backend && _backendReady && _otherAccount is null
            && ArchiveCopyText(await LookAtArchiveCopyAsync(folder, backend, cancellationToken).ConfigureAwait(false)) is { } noCopy)
        {
            throw new ServiceException(noCopy);
        }

        if (folder.Archive is { OwnCode: true } && !ArchiveKeyHere(folder))
        {
            if (code is not { Length: > 0 })
            {
                throw new ServiceException(ArchiveNeedsCodeText);
            }

            await UnlockForSessionAsync(folder, code, passphrase, cancellationToken).ConfigureAwait(false);
        }

        if (folder.Encrypted)
        {
            await ListEncryptedArchiveAsync(folderId, cancellationToken, verify: true).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (folder.Archive is { OwnCode: true })
        {
            // Keep the key for the duration of the run so it can continue after a restart.
            KeepUnlockedKey(folder);
        }

        await SetFolderPausedAsync(folderId, paused: false, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Archive {FolderId} is being brought up to date", folderId);
    }

    /// <summary>
    /// Stops an archive's update before it ends, at the user's word: nothing runs for it until the next Update, which
    /// goes on from there. What went up stays on the Drive, and the archive keeps the date of its last update that
    /// ended. A change the archive refuses (made to its copy on the Drive) or any lasting failure kept its update running,
    /// mirroring the folder, removals too, at every start of DA Drive, and the refusal's own advice, "Stop the update",
    /// named nothing that did it (review of 01a6a8d, finding 6). A key kept for the run only is forgotten, as when it ends.
    /// </summary>
    public async Task StopArchiveUpdateAsync(int folderId, CancellationToken cancellationToken)
    {
        var folder = ArchiveOf(folderId);
        if (folder.Paused)
        {
            return;
        }

        await SetFolderPausedAsync(folderId, paused: true, cancellationToken).ConfigureAwait(false);
        if (folder.Archive is { OwnCode: true, ForgetKey: true })
        {
            Unkeep(folder.RemoteFolderId);
        }

        _logger.LogInformation("Archive {FolderId}: its update was stopped before it ended", folderId);
        OnChanged();
    }

    /// <summary>Why an archive's local folder cannot be synced now (it is not there), or null if it can.</summary>
    private async Task<string?> LocalFolderGoneAsync(SyncFolder folder, CancellationToken cancellationToken)
    {
        try
        {
            var there = await Task.Run(() => Directory.Exists(folder.LocalPath), CancellationToken.None).WaitAsync(LocalCheckLimit, cancellationToken).ConfigureAwait(false);

            return there ? null : $"The folder {folder.LocalPath} is not there (moved, renamed, or on a disk that is not connected). Put it back where it was, then update the archive.";
        }
        catch (TimeoutException)
        {
            return $"The folder {folder.LocalPath} did not answer in time (is it on a network share that is gone?).";
        }
    }

    /// <summary>
    /// Opens an archive with a code of its own on this computer: until DA Drive stops, or (<paramref name="keep"/>) from
    /// now on, its key kept in the keyring as for any encrypted folder.
    /// </summary>
    public async Task UnlockArchiveAsync(int folderId, string code, bool passphrase, bool keep, CancellationToken cancellationToken)
    {
        var folder = ArchiveOf(folderId);
        if (folder.Archive is not { OwnCode: true })
        {
            throw new ServiceException("Only an archive with a code of its own is unlocked with its code.");
        }

        if (!ArchiveKeyHere(folder))
        {
            await UnlockForSessionAsync(folder, code, passphrase, cancellationToken).ConfigureAwait(false);
        }

        if (keep)
        {
            await KeepArchiveKeyAsync(folderId, cancellationToken).ConfigureAwait(false);
        }

        if (!folder.Paused)
        {
            // In a run that could not go on without its key (its key was not here when DA Drive started): the key is
            // kept for the run, as for an update, and the run goes on.
            await GoOnWithRunAsync(folderId, cancellationToken).ConfigureAwait(false);
        }

        OnChanged();
    }

    /// <summary>An archive in a run whose engine did not start for want of its key, now here: started.</summary>
    private async Task GoOnWithRunAsync(int folderId, CancellationToken cancellationToken)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            SyncFolder? folder;
            bool running;
            lock (_lock)
            {
                folder = _folders.Folders.FirstOrDefault(f => f.Id == folderId);
                running = _engines.ContainsKey(folderId);
            }

            if (folder is { Paused: false, Archive: not null } && !running)
            {
                KeepUnlockedKey(folder);
                await StartEngineAsync(folder, _stopping.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            _changes.Release();
        }
    }

    /// <summary>Puts away the key of an archive unlocked for this session only.</summary>
    public void LockArchive(int folderId)
    {
        var folder = ArchiveOf(folderId);
        lock (_lock)
        {
            _unlocked.Remove(folder.RemoteFolderId);
        }

        OnChanged();
    }

    /// <summary>Keeps the key of an archive with a code of its own on this computer from now on. It must be here now (unlocked, or in a run).</summary>
    public async Task KeepArchiveKeyAsync(int folderId, CancellationToken cancellationToken)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var folder = ArchiveOf(folderId);
            if (folder.Archive is not { OwnCode: true } archive)
            {
                return;
            }

            if (!ArchiveKeyHere(folder))
            {
                throw new ServiceException("Unlock the archive with its code first: its key is not on this computer now.");
            }

            KeepUnlockedKey(folder);
            SaveFolders(_folders with { Folders = [.. _folders.Folders.Select(f => f.Id == folderId ? f with { Archive = archive with { ForgetKey = false } } : f)] });
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>
    /// Forgets the key of an archive with a code of its own on this computer: now, or, while it is being brought up to
    /// date, when that run ends. From then on it opens only with its code.
    /// </summary>
    public async Task ForgetArchiveKeyAsync(int folderId, CancellationToken cancellationToken)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var folder = ArchiveOf(folderId);
            if (folder.Archive is not { OwnCode: true } archive)
            {
                throw new ServiceException("Only an archive with a code of its own has a key to forget: one locked with your DA Drive code opens with that code.");
            }

            SaveFolders(_folders with { Folders = [.. _folders.Folders.Select(f => f.Id == folderId ? f with { Archive = archive with { ForgetKey = true } } : f)] });
            if (folder.Paused)
            {
                Unkeep(folder.RemoteFolderId);
                lock (_lock)
                {
                    _unlocked.Remove(folder.RemoteFolderId);
                }
            }
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>Takes an archive off the list. Its copy on the Drive, and the folder here, stay as they are.</summary>
    public async Task RemoveArchiveAsync(int folderId, CancellationToken cancellationToken)
    {
        var folder = ArchiveOf(folderId);
        await RemoveFolderAsync(folderId, cancellationToken).ConfigureAwait(false);
        lock (_lock)
        {
            _unlocked.Remove(folder.RemoteFolderId);
        }

        _logger.LogInformation("Archive {FolderId} was taken off the list; its copy on the Drive stays", folderId);
        OnChanged();
    }

    /// <summary>What to keep of an archive with a code of its own, besides the code: its header, with which the code opens it whatever becomes of the Drive's copy.</summary>
    public ArchiveSheet ArchiveSheetOf(int folderId)
    {
        var folder = ArchiveOf(folderId);
        if (folder.Archive is not { OwnCode: true } archive)
        {
            throw new ServiceException("An archive locked with your DA Drive code is on your recovery sheet (Account, DA Drive code), with the code.");
        }

        string? header;
        string? check;
        lock (_lock)
        {
            var kept = _encrypted.GetValueOrDefault(folder.RemoteFolderId) ?? _unlocked.GetValueOrDefault(folder.RemoteFolderId);
            header = archive.Header ?? (kept is null ? null : FolderHeader.ToText(kept.Header));
            check = kept?.Folder.Key.Check;
        }

        return header is null
            ? throw new ServiceException("This computer does not have the archive's header. Unlock it with its code first.")
            : new ArchiveSheet(folder.RemoteFolderName, WhereArchiveGoes(ArchiveEncryption.OwnCode, folder.RemoteFolderName), header, check, OwnCode: true);
    }

    /// <summary>
    /// Opens an encrypted folder at the top of the Drive with a code of its own (an archive's), for the Drive page, until
    /// DA Drive stops: one that is not on this computer's list of archives (made on another computer, or taken off the
    /// list), or one that is and whose key is not kept.
    /// </summary>
    public async Task UnlockDriveFolderAsync(string remoteId, string code, bool passphrase, CancellationToken cancellationToken)
    {
        SyncFolder? listed;
        lock (_lock)
        {
            listed = _folders.Folders.FirstOrDefault(f => f.RemoteFolderId == remoteId);
        }

        if (listed is { Archive: { OwnCode: true } })
        {
            await UnlockArchiveAsync(listed.Id, code, passphrase, keep: false, cancellationToken).ConfigureAwait(false);

            return;
        }

        if (listed is { Encrypted: true, Archive.OwnCode: false })
        {
            if (!ArchiveKeyHere(listed))
            {
                await UnlockForSessionAsync(listed, code, passphrase, cancellationToken).ConfigureAwait(false);
                OnChanged();
            }

            return;
        }

        if (listed is not null || IsEncryptedFolderKeptHere(remoteId))
        {
            throw new ServiceException("This computer has that folder's key already.");
        }

        var backend = ReadyForEncryption(needsCode: false).Backend;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(EncryptedSetUpLimit);
        try
        {
            if (await NotTheEncryptedFolderItselfAsync(RawClient(backend), backend, remoteId, budget.Token).ConfigureAwait(false) is { } notIt)
            {
                throw new ServiceException(notIt);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ServiceException("The Drive did not answer in time. Try again.");
        }

        var (key, header) = await OpenWithOwnCodeAsync(backend, remoteId, keptHeader: null, expectedFolderId: null, code, passphrase, cancellationToken).ConfigureAwait(false);
        lock (_lock)
        {
            if (!ReferenceEquals(_backend, backend))
            {
                throw new ServiceException("The account changed before the folder could be opened.");
            }

            _unlocked[remoteId] = new KeptEncryptedFolder(new EncryptedFolder(remoteId, key) { PrivateRecords = true }, header);
        }

        _logger.LogInformation("An encrypted folder was opened with a code of its own for this session");
        OnChanged();
    }

    private bool IsEncryptedFolderKeptHere(string remoteId)
    {
        lock (_lock)
        {
            return _encrypted.ContainsKey(remoteId) || _unlocked.ContainsKey(remoteId);
        }
    }

    /// <summary>An archive on the list, by its number.</summary>
    private SyncFolder ArchiveOf(int folderId)
    {
        ThrowIfOtherAccount();
        lock (_lock)
        {
            return _folders.Folders.FirstOrDefault(f => f.Id == folderId && f.Archive is not null) ?? throw new ServiceException(NotAnArchive);
        }
    }

    /// <summary>Whether an archive's key is on this computer now: kept, in a run, or unlocked for this session.</summary>
    private bool ArchiveKeyHere(SyncFolder folder) => !folder.Encrypted || IsEncryptedFolderKeptHere(folder.RemoteFolderId);

    /// <summary>An archive opened with its code for this session: its key, from its header, if the code opens it.</summary>
    private async Task UnlockForSessionAsync(SyncFolder folder, string code, bool passphrase, CancellationToken cancellationToken)
    {
        var backend = ReadyForEncryption(needsCode: false).Backend;
        var (key, header) = await OpenWithOwnCodeAsync(backend, folder.RemoteFolderId, folder.Archive?.Header, folder.EncryptedFolderId, code, passphrase, cancellationToken).ConfigureAwait(false);
        lock (_lock)
        {
            if (!ReferenceEquals(_backend, backend) || !_folders.Folders.Any(f => f.Id == folder.Id && f.RemoteFolderId == folder.RemoteFolderId))
            {
                throw new ServiceException(NotAnArchive);
            }

            _unlocked[folder.RemoteFolderId] = new KeptEncryptedFolder(new EncryptedFolder(folder.RemoteFolderId, key) { PrivateRecords = folder.Archive?.OwnCode == true }, header);
        }

        _logger.LogInformation("Archive {FolderId} was unlocked with its code", folder.Id);
    }

    /// <summary>A key unlocked for the session, kept in the keyring from now on (for a run, or on the user's word).</summary>
    private void KeepUnlockedKey(SyncFolder folder)
    {
        KeptEncryptedFolder? unlocked;
        lock (_lock)
        {
            unlocked = _unlocked.GetValueOrDefault(folder.RemoteFolderId);
        }

        if (unlocked is null)
        {
            // Kept already (or in a run).
            return;
        }

        if (folder.Archive is { LegacyRecords: true })
        {
            _records?.ProtectArchive(folder.RemoteFolderId, unlocked.Folder.Names);
        }

        Keep(folder.RemoteFolderId, unlocked.Folder.Key, unlocked.Header, archive: true, privateRecords: folder.Archive?.OwnCode == true);
        lock (_lock)
        {
            _unlocked.Remove(folder.RemoteFolderId);
        }
    }

    /// <summary>
    /// Opens an encrypted folder's header with a code of its own: the Drive's copy, or the one kept here. The key is taken
    /// only from a header whose folder ID is the one written down for it (where one is), and only if the folder's items
    /// open with it.
    /// </summary>
    private async Task<(FolderKey Key, byte[] Header)> OpenWithOwnCodeAsync(IDriveBackend backend, string remoteId, string? keptHeader, string? expectedFolderId, string typed, bool passphrase, CancellationToken cancellationToken)
    {
        var code = await ReadCodeAsync(typed, passphrase, choosing: false, backend, cancellationToken).ConfigureAwait(false);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(EncryptedSetUpLimit);
        try
        {
            var drive = RawClient(backend);
            var found = await ReadHeaderAsync(drive, remoteId, budget.Token).ConfigureAwait(false);
            string? why = null;
            foreach (var header in new[] { found?.Content, FolderHeader.FromText(keptHeader) }.OfType<byte[]>().DistinctBy(Convert.ToBase64String))
            {
                FolderKey key;
                try
                {
                    key = await Task.Run(() => FolderHeader.Open(code, header, budget.Token), budget.Token).ConfigureAwait(false);
                }
                catch (FolderHeaderException ex)
                {
                    why ??= ex.Problem == FolderHeaderProblem.NotOpened ? null : ex.Message;
                    continue;
                }

                if (expectedFolderId is { } own && !string.Equals(own, key.IdText, StringComparison.Ordinal))
                {
                    why = "The header in the folder on the Drive opens with that code, but it is not this archive's own.";
                    continue;
                }

                using (var names = new NameCipher(key))
                {
                    var (opened, items) = await NamesOpenedAsync(drive, remoteId, names, budget.Token).ConfigureAwait(false);
                    if (items > 0 && opened == 0)
                    {
                        why = "The folder's header opens with that code, but the items in the folder do not open with the key it gives: it is another folder's header.";
                        continue;
                    }
                }

                return (key, header);
            }

            throw new ServiceException(why ?? (found is null && keptHeader is null
                ? "The folder's header file is not on the Drive, and this computer has no copy of it, so the code cannot open it."
                : "That code does not open this folder. Check it against where you wrote it down: a generated code is eight groups of four letters and digits, and a passphrase is exactly as you chose it."));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ServiceException("The Drive did not answer in time. Try again.");
        }
        catch (Exception ex) when (ex is not (ServiceException or OperationCanceledException))
        {
            _logger.LogWarning("An encrypted folder could not be opened with its own code: {ExceptionType}", ex.GetType().Name);
            throw new ServiceException("The folder could not be read on the Drive. Try again.");
        }
    }

    /// <summary>A code typed for an archive: generated (eight groups of four), or a passphrase, as the DA Drive code is read.</summary>
    /// <param name="choosing">A passphrase chosen now, for something new: it must be strong enough.</param>
    private static async Task<DADriveCode> ReadCodeAsync(string? typed, bool passphrase, bool choosing, IDriveBackend backend, CancellationToken cancellationToken)
    {
        if (typed is not { Length: > 0 })
        {
            throw new ServiceException(passphrase ? "Type the passphrase." : "Type the code.");
        }

        if (passphrase && Passphrase.Problem(typed) is { } problem)
        {
            throw new ServiceException(problem);
        }

        DADriveCode code;
        try
        {
            if (passphrase && choosing && System.Text.Encoding.UTF8.GetByteCount(typed) > Passphrase.MostBytesChosen)
            {
                throw new ServiceException($"A passphrase is at most {Passphrase.MostBytesChosen:N0} bytes long (as UTF-8: about as many letters of the Latin alphabet, a third as many in some scripts).");
            }

            if (passphrase && choosing && !(await Task.Run(() => Passphrase.Estimate(typed), cancellationToken).ConfigureAwait(false)).Accepted)
            {
                throw new ServiceException("Use at least 16 characters and 70 estimated bits. Add unrelated words or randomly chosen characters.");
            }

            code = passphrase ? DADriveCode.FromPassphrase(typed, backend.AccountId) : DADriveCode.Parse(typed) ?? throw new ServiceException(NotACode);
        }
        catch (ArgumentException)
        {
            throw new ServiceException("Enter complete Unicode characters.");
        }

        return code;
    }

    /// <summary>
    /// The archives found up to date are stopped: called with every change of state. Up to date is the engine's own word
    /// that nothing is left to sync on either side, after it has looked through the whole folder (see
    /// <see cref="FolderStatusOf"/>): never said while an item keeps failing.
    /// </summary>
    private void NoteArchives()
    {
        List<int> done;
        lock (_lock)
        {
            if (_stopping.IsCancellationRequested)
            {
                return;
            }

            done = [.. _folders.Folders.Where(f => f.Archive is not null && !f.Paused && !_archivesFinishing.Contains(f.Id) && FolderStatusOf(f) == FolderStatus.UpToDate).Select(f => f.Id)];
            _archivesFinishing.UnionWith(done);
        }

        foreach (var id in done)
        {
            _ = Task.Run(() => FinishArchiveAsync(id));
        }
    }

    /// <summary>An archive found up to date: written down as done, and stopped until it is brought up to date again.</summary>
    private async Task FinishArchiveAsync(int folderId)
    {
        var finished = false;
        try
        {
            await _changes.WaitAsync(_stopping.Token).ConfigureAwait(false);
            try
            {
                SyncFolder? folder;
                bool upToDate;
                string? omitted;
                lock (_lock)
                {
                    folder = _folders.Folders.FirstOrDefault(f => f.Id == folderId);
                    omitted = _engines.GetValueOrDefault(folderId)?.Skipped;
                    upToDate = folder is { Archive: not null, Paused: false } && FolderStatusOf(folder) == FolderStatus.UpToDate;
                }

                if (!upToDate || folder?.Archive is not { } archive)
                {
                    return;
                }

                var now = DateTime.UtcNow;
                var done = folder with { Paused = true, PausedSinceUtc = now, Archive = archive with { DoneUtc = now, Omitted = omitted } };
                // Completion tells the user it is safe to quit or change the source. Stop watching and close
                // the databases first, including the content records needed by the next update.
                await StopEarlierCopyWorkAsync(folderId).ConfigureAwait(false);
                if (!await StopEngineAsync(folderId).ConfigureAwait(false))
                {
                    // ForgetWhenStoppedAsync restarts unfinished archives once their old engine stops.
                    return;
                }

                try
                {
                    SaveFolders(_folders with { Folders = [.. _folders.Folders.Select(f => f.Id == folderId ? done : f)] });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ServiceException)
                {
                    // There is no running engine to report a failure now. Keep the previous date and show why.
                    _logger.LogWarning("Cannot save completion of archive {FolderId}: {ExceptionType}", folderId, ex.GetType().Name);
                    lock (_lock)
                    {
                        _folderProblems[folderId] = ("DA Drive could not save the archive's completion. Check the local disk and restart DA Drive to retry.", Missing: false);
                    }

                    OnChanged();
                    return;
                }

                if (archive is { OwnCode: true, ForgetKey: true })
                {
                    Unkeep(folder.RemoteFolderId);
                }

                finished = true;
                _logger.LogInformation("Archive {FolderId} is all on the Drive: stopped until it is brought up to date again", folderId);
            }
            finally
            {
                _changes.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // DA Drive is stopping: the archive goes on at the next start, and ends then.
        }
        finally
        {
            lock (_lock)
            {
                _archivesFinishing.Remove(folderId);
            }
        }

        if (finished)
        {
            OnChanged();
            await ListEncryptedArchiveAsync(folderId, _stopping.Token).ConfigureAwait(false);
        }
    }

    /// <summary>What the app is told of an archive. Called under <see cref="_lock"/>.</summary>
    private ArchiveInfo? ArchiveInfoOf(SyncFolder folder)
    {
        if (folder.Archive is not { } archive)
        {
            return null;
        }

        var encryption = !folder.Encrypted ? ArchiveEncryption.None : archive.OwnCode ? ArchiveEncryption.OwnCode : ArchiveEncryption.DriveCode;
        var inKeyring = _encrypted.ContainsKey(folder.RemoteFolderId);

        // One locked with the DA Drive code opens wherever the code is: an update has its key again from its header (as
        // any encrypted folder's), and the Drive page opens it with the code. Its own key missing from the keyring (an
        // item that could not be read) is then no reason to ask for the code, which is here: pasting it again changes
        // nothing, and the archive could be neither updated nor downloaded (check of the review fixes, point 1).
        var here = !folder.Encrypted || inKeyring || _unlocked.ContainsKey(folder.RemoteFolderId) || (!archive.OwnCode && _code is not null);

        return new ArchiveInfo(archive.CreatedUtc, archive.DoneUtc, encryption, here, !archive.OwnCode || (inKeyring && !archive.ForgetKey), archive.ForgetKey,
            folder.Paused ? _archiveCopiesGone.GetValueOrDefault(folder.Id) : ArchiveCopy.There);
    }
}
