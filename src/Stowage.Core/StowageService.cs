// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared;
using Proton.Drive.Sdk.Sync.Shared.SyncActivity;
using Stowage.Core.Backend;
using Stowage.Core.Configuration;
using Stowage.Core.Sync;
using Stowage.Ipc;
using Stowage.Secrets;
using Stowage.Sync.Journal;
using Stowage.Sync.Linux.FileSystem;
using Stowage.Sync.Safety;

namespace Stowage.Core;

/// <summary>
/// What the sync service does, in one place: the account, the sync folders and an engine for each, the removal
/// gate, the change journal, transfers from the Drive browser, and the state the app shows.
/// </summary>
/// <remarks>
/// Every public method returns promptly or within a fixed time. Work that can take long (signing in, syncing,
/// transfers) runs in the background and shows up in the state. All changes are serialised through one lock,
/// held only for bookkeeping, never across a wait.
/// </remarks>
public sealed class StowageService : IAsyncDisposable
{
    private const int MaxActivity = 300;
    private const int PreviewCountLimit = 10_000;

    private static readonly TimeSpan EngineStopLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan BrowserCallLimit = TimeSpan.FromSeconds(60);

    private readonly StowagePaths _paths;
    private readonly IBackendProvider _provider;
    private readonly ISecretStore _keyring;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly FolderSyncOptions _folderOptions;
    private readonly Lock _lock = new();
    private readonly Dictionary<int, FolderSync> _engines = [];
    private readonly Dictionary<int, string> _folderProblems = [];
    private readonly LinkedList<ActivityInfo> _activity = new();
    private readonly Dictionary<int, TransferInfo> _transfers = [];
    private readonly SemaphoreSlim _changes = new(1, 1);

    private AppSettings _settings = new();
    private SyncFolderList _folders = SyncFolderList.Empty;
    private SecretVault? _vault;
    private string? _problem;
    private IDriveBackend? _backend;
    private CancellationTokenSource? _signIn;
    private string? _signInUrl;
    private string? _signInError;
    private StorageUse? _storage;
    private ChangeJournal? _journal;
    private int _nextTransferId = 1;

    public StowageService(StowagePaths paths, IBackendProvider provider, ISecretStore keyring, ILoggerFactory loggerFactory, FolderSyncOptions? folderOptions = null)
    {
        _paths = paths;
        _provider = provider;
        _keyring = keyring;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<StowageService>();
        _folderOptions = folderOptions ?? new FolderSyncOptions();

        Gate = new RemovalGate(SyncRootIdentities, new LinuxRootInspector(), loggerFactory.CreateLogger<RemovalGate>(), BrakeOptions(_settings));
        Gate.FolderRemovalHeld += (_, _) => OnChanged();
        Gate.MassRemovalHeld += (_, _) => OnChanged();
    }

    /// <summary>Something the app shows has changed. Raised often; the listener should coalesce.</summary>
    public event EventHandler? Changed;

    public RemovalGate Gate { get; }

    /// <summary>Loads the settings and folders, opens the vault, restores the last session and starts syncing.</summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _paths.EnsureExist();
        _settings = (JsonFile.Read<AppSettings>(_paths.SettingsFile) ?? new AppSettings()).Validated();
        _folders = JsonFile.Read<SyncFolderList>(_paths.FoldersFile) ?? SyncFolderList.Empty;
        Gate.SetBrakeOptions(BrakeOptions(_settings));

        if (_provider.Kind != "test")
        {
            // Opened once: on KDE every attempt while the wallet is closed queues another unlock window.
            try
            {
                _vault = await SecretVault.OpenAsync(_keyring, _paths.VaultDirectory, _logger, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SecretStoreUnavailableException or VaultKeyMissingException)
            {
                _problem = ex is VaultKeyMissingException
                    ? "The keyring has no key for the sign-in stored on this computer. Sign in again to start afresh."
                    : $"The desktop keyring could not be used ({ex.Message}). You can use Stowage, but you will have to sign in each time it starts.";
                _logger.LogWarning("The vault could not be opened: {Message}", ex.Message);
            }
        }

        ApplyJournalSetting();

        var backend = await _provider.RestoreAsync(_vault, cancellationToken).ConfigureAwait(false);
        if (backend is not null)
        {
            await UseBackendAsync(backend, cancellationToken).ConfigureAwait(false);
        }

        OnChanged();
    }

    /// <summary>Stops everything, waiting at most a few seconds for each engine.</summary>
    public async Task StopAsync()
    {
        _signIn?.Cancel();

        await StopEnginesAsync().ConfigureAwait(false);

        if (_journal is not null)
        {
            await _journal.DisposeAsync().ConfigureAwait(false);
            _journal = null;
        }

        if (_backend is not null)
        {
            await _backend.DisposeAsync().ConfigureAwait(false);
            _backend = null;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    public ServiceState GetState()
    {
        lock (_lock)
        {
            var folders = _folders.Folders.Select(f => new FolderInfo(
                    f.Id,
                    f.LocalPath,
                    f.RemoteFolderId,
                    f.RemoteFolderName,
                    f.Paused,
                    FolderStatusOf(f),
                    _folderProblems.GetValueOrDefault(f.Id)))
                .ToList();

            var heldFolders = Gate.HeldFolderRemovals.Select(h => new HeldFolderRemovalInfo(h.RemoteFolderId, h.Name, h.HeldSinceUtc)).ToList();
            var heldMass = Gate.HeldMassRemovals.Select(h => new HeldMassRemovalInfo(h.Direction.ToString(), h.ItemsHeld, h.FilesHeld, h.HeldSinceUtc)).ToList();

            return new ServiceState(
                OverallStatusOf(folders, heldFolders.Count + heldMass.Count > 0),
                new AccountInfo(
                    _backend is not null,
                    _backend?.AccountName,
                    _provider.Kind,
                    _signIn is not null,
                    _signInUrl,
                    _signInError,
                    _storage?.UsedBytes,
                    _storage?.TotalBytes),
                folders,
                [.. _activity],
                heldFolders,
                heldMass,
                [.. _transfers.Values.OrderByDescending(t => t.Id)],
                new SettingsInfo(
                    _settings.JournalEnabled,
                    _settings.JournalRetentionDays,
                    _settings.MassRemovalThreshold,
                    _settings.MassRemovalWindowMinutes,
                    _settings.MassRemovalQuietMinutes),
                _problem);
        }
    }

    // --- Account

    /// <summary>Starts signing in. The state shows the page to open, and later the result.</summary>
    public async Task BeginSignInAsync()
    {
        if (_backend is not null)
        {
            throw new ServiceException("Already signed in");
        }

        var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        lock (_lock)
        {
            if (_signIn is not null)
            {
                throw new ServiceException("A sign-in is already under way");
            }

            _signIn = cancel;
            _signInUrl = null;
            _signInError = null;
        }

        OnChanged();

        try
        {
            var start = await _provider.BeginSignInAsync(_vault, cancel.Token).ConfigureAwait(false);
            lock (_lock)
            {
                _signInUrl = start.Url;
            }

            OnChanged();
            _ = FinishSignInAsync(start.Completion, cancel);
        }
        catch (Exception ex)
        {
            var message = ex is ServiceException ? ex.Message : $"Signing in could not start: {ex.Message}";
            EndSignIn(cancel, ex is OperationCanceledException ? null : message);

            throw ex as ServiceException ?? new ServiceException(message);
        }
    }

    public void CancelSignIn()
    {
        _signIn?.Cancel();
    }

    /// <summary>
    /// Signs out: syncing stops, the sync folders are forgotten (their files stay where they are, on both sides),
    /// and the stored session is removed.
    /// </summary>
    public async Task SignOutAsync(CancellationToken cancellationToken)
    {
        var backend = _backend;
        if (backend is null)
        {
            return;
        }

        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopEnginesAsync().ConfigureAwait(false);

            foreach (var folder in _folders.Folders)
            {
                DeleteEngineState(folder.Id);
            }

            SaveFolders(SyncFolderList.Empty);

            lock (_lock)
            {
                _backend = null;
                _storage = null;
                _activity.Clear();
                _transfers.Clear();
            }

            await backend.DisposeAsync().ConfigureAwait(false);
            await _provider.SignOutAsync(backend, _vault, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    // --- Sync folders

    public async Task<FolderPreview> PreviewFolderAsync(string localPath, string remoteFolderId, CancellationToken cancellationToken)
    {
        var problem = CheckNewFolder(localPath, remoteFolderId, out _);
        if (problem is not null)
        {
            return new FolderPreview(problem, 0, false, 0);
        }

        var local = await Task.Run(() => LocalTreeCounter.Count(localPath, PreviewCountLimit, cancellationToken), cancellationToken).ConfigureAwait(false);

        int remote;
        try
        {
            remote = (await Browser().ListAsync(remoteFolderId, cancellationToken).WaitAsync(BrowserCallLimit, cancellationToken).ConfigureAwait(false)).Count;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new FolderPreview("The Drive folder could not be read", local, local >= PreviewCountLimit, 0);
        }

        return new FolderPreview(null, local, local >= PreviewCountLimit, remote);
    }

    public async Task<FolderInfo> AddFolderAsync(string localPath, string remoteFolderId, string remoteFolderName, CancellationToken cancellationToken)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var problem = CheckNewFolder(localPath, remoteFolderId, out var localFolderId);
            if (problem is not null)
            {
                throw new ServiceException(problem);
            }

            try
            {
                await Browser().ListAsync(remoteFolderId, cancellationToken).WaitAsync(BrowserCallLimit, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new ServiceException("The Drive folder could not be found");
            }

            var folder = new SyncFolder(_folders.NextId, Path.TrimEndingDirectorySeparator(Path.GetFullPath(localPath)), localFolderId, remoteFolderId, remoteFolderName);
            SaveFolders(new SyncFolderList(_folders.NextId + 1, [.. _folders.Folders, folder]));

            await StartEngineAsync(folder, cancellationToken).ConfigureAwait(false);
            OnChanged();

            return GetState().Folders.Single(f => f.Id == folder.Id);
        }
        finally
        {
            _changes.Release();
        }
    }

    /// <summary>Stops syncing a folder and forgets it. Its files stay where they are, here and on the Drive.</summary>
    public async Task RemoveFolderAsync(int folderId, CancellationToken cancellationToken)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopEngineAsync(folderId).ConfigureAwait(false);
            SaveFolders(_folders with { Folders = [.. _folders.Folders.Where(f => f.Id != folderId)] });
            DeleteEngineState(folderId);
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    public async Task SetFolderPausedAsync(int folderId, bool paused, CancellationToken cancellationToken)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var folder = _folders.Folders.SingleOrDefault(f => f.Id == folderId) ?? throw new ServiceException("No such sync folder");
            if (folder.Paused == paused)
            {
                return;
            }

            var updated = folder with { Paused = paused };
            SaveFolders(_folders with { Folders = [.. _folders.Folders.Select(f => f.Id == folderId ? updated : f)] });

            if (paused)
            {
                await StopEngineAsync(folderId).ConfigureAwait(false);
            }
            else
            {
                await StartEngineAsync(updated, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    public void SyncNow()
    {
        lock (_lock)
        {
            foreach (var engine in _engines.Values)
            {
                engine.SyncNow();
            }
        }
    }

    // --- Held removals

    public void ConfirmFolderRemoval(string remoteFolderId)
    {
        Gate.ConfirmRemoval(remoteFolderId);
        SyncNow();
        OnChanged();
    }

    public void ConfirmMassRemoval(string direction)
    {
        if (!Enum.TryParse<RemovalDirection>(direction, out var parsed))
        {
            throw new ServiceException("Unknown direction");
        }

        Gate.ConfirmMassRemoval(parsed);
        SyncNow();
        OnChanged();
    }

    // --- Settings and journal

    public async Task UpdateSettingsAsync(SettingsInfo requested, CancellationToken cancellationToken)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var settings = new AppSettings
            {
                JournalEnabled = requested.JournalEnabled,
                JournalRetentionDays = requested.JournalRetentionDays,
                MassRemovalThreshold = requested.MassRemovalThreshold,
                MassRemovalWindowMinutes = requested.MassRemovalWindowMinutes,
                MassRemovalQuietMinutes = requested.MassRemovalQuietMinutes,
            }.Validated();

            JsonFile.Write(_paths.SettingsFile, settings);
            var journalWasOn = _settings.JournalEnabled;
            _settings = settings;
            Gate.SetBrakeOptions(BrakeOptions(settings));

            if (journalWasOn && !settings.JournalEnabled && _journal is not null)
            {
                var journal = _journal;
                _journal = null;
                await journal.DisposeAsync().ConfigureAwait(false);
            }

            ApplyJournalSetting();
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>Deletes the change journal's history and its key. Recording continues afresh if the journal is on.</summary>
    public async Task WipeJournalAsync(CancellationToken cancellationToken)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_journal is not null)
            {
                await _journal.DisposeAsync().ConfigureAwait(false);
                _journal = null;
            }

            ChangeJournal.Wipe(_paths.JournalDirectory);
            _vault?.Delete(ChangeJournal.KeyName);
            ApplyJournalSetting();
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    // --- Drive browser

    public string DriveRoot() => (_backend ?? throw new ServiceException("Not signed in")).RootFolderId;

    public async Task<IReadOnlyList<DriveItemInfo>> ListDriveAsync(string folderId, CancellationToken cancellationToken)
    {
        var items = await Browse(b => b.ListAsync(folderId, cancellationToken), cancellationToken).ConfigureAwait(false);

        return items
            .OrderByDescending(i => i.IsFolder)
            .ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(i => new DriveItemInfo(i.Id, i.ParentId, i.Name, i.IsFolder, i.Size, i.ModifiedUtc))
            .ToList();
    }

    public Task<string> CreateDriveFolderAsync(string parentId, string name, CancellationToken cancellationToken)
    {
        ThrowIfBadName(name);

        return Browse(b => b.CreateFolderAsync(parentId, name, cancellationToken), cancellationToken);
    }

    public Task RenameDriveItemAsync(string id, string newName, CancellationToken cancellationToken)
    {
        ThrowIfBadName(newName);

        return Browse(async b => { await b.RenameAsync(id, newName, cancellationToken).ConfigureAwait(false); return 0; }, cancellationToken);
    }

    public Task MoveDriveItemAsync(string id, string newParentId, CancellationToken cancellationToken) =>
        Browse(async b => { await b.MoveAsync(id, newParentId, cancellationToken).ConfigureAwait(false); return 0; }, cancellationToken);

    public Task TrashDriveItemAsync(string id, CancellationToken cancellationToken) =>
        Browse(async b => { await b.TrashAsync(id, cancellationToken).ConfigureAwait(false); return 0; }, cancellationToken);

    /// <summary>Starts an upload; its progress shows in the state's transfers.</summary>
    public int StartUpload(string localPath, string parentId)
    {
        if (!File.Exists(localPath))
        {
            throw new ServiceException("The file to upload is not there");
        }

        var browser = Browser();

        return StartTransfer(Path.GetFileName(localPath), TransferDirection.Upload, (progress, ct) => browser.UploadAsync(localPath, parentId, progress, ct));
    }

    /// <summary>Starts a download into a local folder; the file appears there under its name once complete.</summary>
    public int StartDownload(string id, string name, string localFolder)
    {
        ThrowIfBadName(name);
        if (!Directory.Exists(localFolder))
        {
            throw new ServiceException("The folder to download into is not there");
        }

        var target = Path.Combine(localFolder, name);
        if (File.Exists(target) || Directory.Exists(target))
        {
            throw new ServiceException($"There is already something called \"{name}\" in that folder");
        }

        var browser = Browser();

        return StartTransfer(name, TransferDirection.Download, (progress, ct) => browser.DownloadAsync(id, target, progress, ct));
    }

    private static RemovalBrakeOptions BrakeOptions(AppSettings settings) => new()
    {
        Threshold = settings.MassRemovalThreshold,
        Window = TimeSpan.FromMinutes(settings.MassRemovalWindowMinutes),
        QuietPeriod = TimeSpan.FromMinutes(settings.MassRemovalQuietMinutes),
    };

    private static void ThrowIfBadName(string name)
    {
        if (!Stowage.Sync.Linux.FileSystem.Client.NameValidator.IsValid(name))
        {
            throw new ServiceException("That name cannot be used");
        }
    }

    private static TransferDirection DirectionOf(SyncActivityItem<long> item) => item.ActivityType switch
    {
        SyncActivityType.Upload => TransferDirection.Upload,
        SyncActivityType.Download => TransferDirection.Download,
        SyncActivityType.Create => item.Replica == Replica.Remote ? TransferDirection.Upload : TransferDirection.Download,
        SyncActivityType.Delete => item.Replica == Replica.Remote ? TransferDirection.RemoveFromDrive : TransferDirection.RemoveHere,
        _ => TransferDirection.Other,
    };

    private static ActivityStatus StatusOf(SyncActivityItem<long> item) => item.Status switch
    {
        SyncActivityItemStatus.InProgress => item.Stage == SyncActivityStage.Preparation ? ActivityStatus.Waiting : ActivityStatus.InProgress,
        SyncActivityItemStatus.Succeeded or SyncActivityItemStatus.Warning => ActivityStatus.Done,
        SyncActivityItemStatus.Failed => ActivityStatus.Failed,
        SyncActivityItemStatus.Skipped => ActivityStatus.Skipped,
        _ => ActivityStatus.Cancelled,
    };

    private static OverallStatus OverallStatusOf(IReadOnlyList<FolderInfo> folders, bool removalsHeld)
    {
        if (folders.Count == 0)
        {
            return OverallStatus.NotSyncing;
        }

        if (removalsHeld || folders.Any(f => f.Status is FolderStatus.Missing))
        {
            return OverallStatus.NeedsAttention;
        }

        if (folders.Any(f => f.Status is FolderStatus.Failed))
        {
            return OverallStatus.Failed;
        }

        if (folders.Any(f => f.Status is FolderStatus.Syncing))
        {
            return OverallStatus.Syncing;
        }

        if (folders.Any(f => f.Status is FolderStatus.Starting))
        {
            return OverallStatus.Starting;
        }

        return folders.All(f => f.Status is FolderStatus.Paused) ? OverallStatus.Paused : OverallStatus.UpToDate;
    }

    private IReadOnlyCollection<SyncRootIdentity> SyncRootIdentities()
    {
        lock (_lock)
        {
            return [.. _folders.Folders.Where(f => !f.Paused).Select(f => new SyncRootIdentity(f.LocalPath, f.LocalFolderId))];
        }
    }

    private FolderStatus FolderStatusOf(SyncFolder folder)
    {
        if (folder.Paused)
        {
            return FolderStatus.Paused;
        }

        if (_folderProblems.ContainsKey(folder.Id))
        {
            return new LinuxRootInspector().IsInPlace(new SyncRootIdentity(folder.LocalPath, folder.LocalFolderId)) ? FolderStatus.Failed : FolderStatus.Missing;
        }

        if (!_engines.TryGetValue(folder.Id, out var engine))
        {
            return _backend is null ? FolderStatus.Stopped : FolderStatus.Starting;
        }

        return engine.Status switch
        {
            SyncStatus.Idle => FolderStatus.UpToDate,
            SyncStatus.DetectingUpdates or SyncStatus.Synchronizing => FolderStatus.Syncing,
            SyncStatus.Paused => FolderStatus.Paused,
            SyncStatus.Failed => FolderStatus.Failed,
            SyncStatus.Initializing => FolderStatus.Starting,
            SyncStatus.Offline => FolderStatus.Failed,
            _ => FolderStatus.Stopped,
        };
    }

    /// <summary>Why a folder cannot be synced with a Drive folder, or null if it can.</summary>
    private string? CheckNewFolder(string localPath, string remoteFolderId, out long localFolderId)
    {
        localFolderId = 0;

        if (_backend is null)
        {
            return "Sign in first";
        }

        if (string.IsNullOrWhiteSpace(localPath) || !Path.IsPathRooted(localPath))
        {
            return "Choose a folder";
        }

        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localPath));
        var info = new DirectoryInfo(path);

        if (!info.Exists)
        {
            return "That folder does not exist";
        }

        if (info.LinkTarget is not null)
        {
            return "That is a link to a folder, not a folder. Choose the folder it leads to.";
        }

        var home = Path.TrimEndingDirectorySeparator(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        string[] systemFolders = ["/", "/bin", "/boot", "/dev", "/etc", "/lib", "/lib64", "/opt", "/proc", "/root", "/run", "/sbin", "/srv", "/sys", "/tmp", "/usr", "/var", home];
        if (systemFolders.Contains(path, StringComparer.Ordinal))
        {
            return "That folder holds too much that should not be synced. Choose a folder inside it.";
        }

        if (IsSameOrInside(path, _paths.DataDirectory) || IsSameOrInside(_paths.DataDirectory, path) || IsSameOrInside(path, _paths.ConfigDirectory))
        {
            return "That folder holds Stowage's own records and cannot be synced.";
        }

        if (path.Split('/').Any(part => part is ".Trash" || part.StartsWith(".Trash-", StringComparison.Ordinal)) || IsSameOrInside(path, Path.Combine(home, ".local", "share", "Trash")))
        {
            return "Folders in the Trash cannot be synced.";
        }

        foreach (var other in _folders.Folders)
        {
            if (IsSameOrInside(path, other.LocalPath) || IsSameOrInside(other.LocalPath, path))
            {
                return $"That folder overlaps one that is already synced ({other.LocalPath}).";
            }

            if (other.RemoteFolderId == remoteFolderId)
            {
                return $"That Drive folder is already synced with {other.LocalPath}.";
            }
        }

        var volume = new LinuxVolumeInfoProvider(_loggerFactory.CreateLogger<LinuxVolumeInfoProvider>());
        if (!volume.IsNtfsFileSystem(path))
        {
            return "That folder is on a file system Stowage does not sync (ext4 and btrfs are supported).";
        }

        var identity = new LinuxFileSystemIdentityProvider(_loggerFactory.CreateLogger<LinuxFileSystemIdentityProvider>());
        if (!identity.TryGetIdFromPath(path, out localFolderId))
        {
            return "That folder could not be read.";
        }

        return null;

        static bool IsSameOrInside(string path, string folder) =>
            path == folder || path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + "/", StringComparison.Ordinal);
    }

    private IDriveBrowser Browser() => (_backend ?? throw new ServiceException("Not signed in")).Browser;

    private async Task<T> Browse<T>(Func<IDriveBrowser, Task<T>> call, CancellationToken cancellationToken)
    {
        var browser = Browser();
        try
        {
            return await call(browser).WaitAsync(BrowserCallLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new ServiceException("The Drive did not answer in time");
        }
        catch (Exception ex) when (ex is not (ServiceException or OperationCanceledException))
        {
            _logger.LogWarning("A Drive browser request failed: {ExceptionType}", ex.GetType().Name);

            throw new ServiceException(ex.Message);
        }
    }

    private int StartTransfer(string name, TransferDirection direction, Func<IProgress<double>, CancellationToken, Task> run)
    {
        int id;
        lock (_lock)
        {
            id = _nextTransferId++;
            _transfers[id] = new TransferInfo(id, name, direction, ActivityStatus.InProgress, 0, null);
        }

        OnChanged();

        var progress = new Progress<double>(value => UpdateTransfer(id, t => t with { Progress = value }));
        _ = Task.Run(async () =>
        {
            try
            {
                await run(progress, CancellationToken.None).ConfigureAwait(false);
                UpdateTransfer(id, t => t with { Status = ActivityStatus.Done, Progress = 1 });
            }
            catch (Exception ex)
            {
                _logger.LogWarning("A transfer failed: {ExceptionType}", ex.GetType().Name);
                UpdateTransfer(id, t => t with { Status = ActivityStatus.Failed, Error = ex.Message });
            }
        });

        return id;
    }

    private void UpdateTransfer(int id, Func<TransferInfo, TransferInfo> change)
    {
        lock (_lock)
        {
            if (_transfers.TryGetValue(id, out var transfer))
            {
                _transfers[id] = change(transfer);
            }

            // Only the latest few finished ones are kept.
            foreach (var old in _transfers.Values.Where(t => t.Status is not ActivityStatus.InProgress).OrderByDescending(t => t.Id).Skip(20).ToList())
            {
                _transfers.Remove(old.Id);
            }
        }

        OnChanged();
    }

    private async Task FinishSignInAsync(Task<IDriveBackend> completion, CancellationTokenSource cancel)
    {
        try
        {
            var backend = await completion.ConfigureAwait(false);
            await UseBackendAsync(backend, CancellationToken.None).ConfigureAwait(false);
            EndSignIn(cancel, null);
        }
        catch (OperationCanceledException)
        {
            EndSignIn(cancel, cancel.IsCancellationRequested ? null : "Signing in took too long");
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Signing in failed: {ExceptionType}", ex.GetType().Name);
            EndSignIn(cancel, $"Signing in failed: {ex.Message}");
        }
    }

    private void EndSignIn(CancellationTokenSource cancel, string? error)
    {
        lock (_lock)
        {
            if (_signIn == cancel)
            {
                _signIn = null;
                _signInUrl = null;
                _signInError = error;
            }
        }

        cancel.Dispose();
        OnChanged();
    }

    private async Task UseBackendAsync(IDriveBackend backend, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _backend = backend;
        }

        _ = RefreshStorageAsync(backend);

        foreach (var folder in _folders.Folders.Where(f => !f.Paused))
        {
            await StartEngineAsync(folder, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task RefreshStorageAsync(IDriveBackend backend)
    {
        try
        {
            var storage = await backend.GetStorageUseAsync(CancellationToken.None).WaitAsync(BrowserCallLimit).ConfigureAwait(false);
            lock (_lock)
            {
                _storage = storage;
            }

            OnChanged();
        }
        catch (Exception ex)
        {
            _logger.LogInformation("Storage use could not be read: {ExceptionType}", ex.GetType().Name);
        }
    }

    private async Task StartEngineAsync(SyncFolder folder, CancellationToken cancellationToken)
    {
        var backend = _backend;
        if (backend is null)
        {
            return;
        }

        var engine = new FolderSync(
            folder,
            backend,
            Gate,
            () => _journal,
            Path.Combine(_paths.EngineStateDirectory, folder.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            _loggerFactory,
            _folderOptions);

        engine.StatusChanged += (_, _) => OnChanged();
        engine.ActivityChanged += (_, item) => RecordActivity(folder.Id, item);
        engine.RootGone += (_, _) =>
        {
            lock (_lock)
            {
                _folderProblems[folder.Id] = "The folder is not where it was. Put it back, or remove it from the list.";
            }

            OnChanged();
        };

        bool started;
        try
        {
            started = await engine.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The sync engine for sync folder {FolderId} failed to start", folder.Id);
            started = false;
        }

        lock (_lock)
        {
            if (started)
            {
                _engines[folder.Id] = engine;
                _folderProblems.Remove(folder.Id);
            }
            else
            {
                _folderProblems[folder.Id] = new LinuxRootInspector().IsInPlace(new SyncRootIdentity(folder.LocalPath, folder.LocalFolderId))
                    ? "Syncing could not start for this folder."
                    : "The folder is not where it was, or is not the folder that was set up. Put it back, or remove it from the list.";
            }
        }
    }

    private async Task StopEngineAsync(int folderId)
    {
        FolderSync? engine;
        lock (_lock)
        {
            _engines.Remove(folderId, out engine);
            _folderProblems.Remove(folderId);
        }

        if (engine is not null)
        {
            await engine.StopAsync(EngineStopLimit).ConfigureAwait(false);
        }
    }

    private async Task StopEnginesAsync()
    {
        FolderSync[] engines;
        lock (_lock)
        {
            engines = [.. _engines.Values];
            _engines.Clear();
        }

        // Side by side, each with its own limit, so stopping takes at most that long in all.
        await Task.WhenAll(engines.Select(e => e.StopAsync(EngineStopLimit))).ConfigureAwait(false);
    }

    private void DeleteEngineState(int folderId)
    {
        var directory = Path.Combine(_paths.EngineStateDirectory, folderId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException ex)
        {
            _logger.LogWarning("Could not delete the records of a removed sync folder: {Message}", ex.Message);
        }
    }

    private void SaveFolders(SyncFolderList folders)
    {
        JsonFile.Write(_paths.FoldersFile, folders);
        lock (_lock)
        {
            _folders = folders;
        }
    }

    private void ApplyJournalSetting()
    {
        if (!_settings.JournalEnabled || _journal is not null)
        {
            return;
        }

        var key = _vault?.GetOrCreateKey(ChangeJournal.KeyName);
        if (key is null)
        {
            // Without the vault there is nowhere safe for the journal's key, so no journal.
            if (_provider.Kind != "test")
            {
                _logger.LogWarning("The change journal is on but cannot record without the keyring");

                return;
            }

            key = System.Security.Cryptography.SHA256.HashData("stowage-test-journal"u8);
        }

        _journal = new ChangeJournal(
            _paths.JournalDirectory,
            key,
            new ChangeJournalOptions { Retention = TimeSpan.FromDays(_settings.JournalRetentionDays) },
            _loggerFactory.CreateLogger<ChangeJournal>());
    }

    private void RecordActivity(int folderId, SyncActivityItem<long> item)
    {
        if (item.ActivityType is SyncActivityType.FetchUpdates)
        {
            return;
        }

        var info = new ActivityInfo(
            folderId,
            item.Name,
            item.RelativeParentFolderPath,
            DirectionOf(item),
            StatusOf(item),
            item.Progress.Maximum > 0 ? item.Progress.Value / item.Progress.Maximum : 0,
            item.Size,
            item.Status is SyncActivityItemStatus.Failed ? item.ErrorMessage ?? item.ErrorCode.ToString() : null,
            DateTime.UtcNow,
            item.NodeType == Proton.Drive.Sdk.Sync.Shared.Trees.FileSystem.NodeType.Directory);

        lock (_lock)
        {
            // One line per item: an update replaces the line it updates.
            for (var node = _activity.First; node is not null; node = node.Next)
            {
                if (node.Value.FolderId == folderId && node.Value.Name == info.Name && node.Value.Folder == info.Folder && node.Value.Direction == info.Direction)
                {
                    _activity.Remove(node);
                    break;
                }
            }

            _activity.AddFirst(info);
            while (_activity.Count > MaxActivity)
            {
                _activity.RemoveLast();
            }
        }

        OnChanged();
    }

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
