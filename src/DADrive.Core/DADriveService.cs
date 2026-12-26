// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.SyncActivity;
using DADrive.Core.Backend;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Core.Configuration;
using DADrive.Core.Encrypted;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using DADrive.Core.Integrity;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.Interop;
using DADrive.Core.Logging;
using DADrive.Core.Sync;
using DADrive.Ipc;
using DADrive.Secrets;
using DADrive.Sync.Journal;
using DADrive.Sync.Safety;

namespace DADrive.Core;

/// <summary>
/// What the sync service does, in one place: the account, the sync folders and an engine for each, the removal
/// gate, the change journal, transfers from the Drive browser, and the state the app shows.
/// </summary>
/// <remarks>
/// Every public method returns promptly or within a fixed time. Work that can take long (signing in, syncing,
/// transfers) runs in the background and shows up in the state. All changes are serialised through one lock,
/// held only for bookkeeping, never across a wait.
/// </remarks>
public sealed partial class DADriveService : IAsyncDisposable
{
    /// <summary>The most lines of finished work (done, failed, skipped) kept in the activity list.</summary>
    private const int MaxActivity = 300;

    /// <summary>The most lines of work still on its way (waiting, in progress) kept in the activity list, beside those.</summary>
    private const int MaxActivityOnItsWay = 100;

    /// <summary>The most folders that failed to list kept track of, over all sync folders.</summary>
    private const int ListingFailuresKept = 1000;

    private const string DriveFolderGoneText = "The folder on your Drive that this one is synced with is no longer there: it was deleted on the Drive, or it or a folder above it was moved to the Drive's trash. Nothing is removed from this computer because of that. Restore it from the trash in Proton's web app and syncing goes on by itself, or remove this folder from the list.";

    private const string RecordDamagedText = "DA Drive's own record of what is synced in this folder is damaged, so the folder cannot be synced as it is. Nothing in the folder or on your Drive is lost or changed. To sync it again, take it off the list and add it again: the files that are on both sides are compared first, and those that are the same are not sent again.";

    /// <summary>The same for an encrypted folder, which is added again only with one side empty.</summary>
    private const string EncryptedRecordDamagedText = "DA Drive's own record of what is synced in this encrypted folder is damaged, so the folder cannot be synced as it is. Nothing in the folder or on your Drive is lost or changed. DA Drive does not compare the two sides of an encrypted folder, so to sync it again: stop syncing it, move its files aside, and add it again into an empty folder. Its files then come down from your Drive; move back in whatever had not gone up yet.";

    private const string NotInPlace = "The folder is not where it was, or is not the folder that was set up. Put it back, or remove it from the list.";

    /// <summary>How each of two sync folders whose Drive folders became one inside the other says so (ends it, as <see cref="IsApartProblem"/> knows it).</summary>
    private const string OverlapEnd = "Two sync folders would then sync the same files, so neither is synced. Move it back out on the Drive, or remove one of the two from the list, and syncing goes on by itself.";

    private static string OverlapText(SyncFolder other, bool inside) => inside
        ? $"The folder on your Drive that this one is synced with was moved into the one that {other.LocalPath} is synced with, on the web or by another computer. {OverlapEnd}"
        : $"The folder on your Drive that this one is synced with now holds the one that {other.LocalPath} is synced with: it was moved there on the web or by another computer. {OverlapEnd}";

    private static bool IsApartProblem(string message) => message.EndsWith(OverlapEnd, StringComparison.Ordinal);

    /// <summary>How a sync folder that shares files on the disk with another says so (ends it, as <see cref="IsSameFilesProblem"/> knows it).</summary>
    private const string SameFilesEnd = "Two sync folders would then sync the same files, so this one is not synced. Unmount it, or remove one of the two from the list, and syncing goes on by itself.";

    private static string SameFilesText(SyncFolder other) =>
        $"This folder and {other.LocalPath} share files on the disk: one of the two is shown inside the other, or at a second place, by a mount (“mount --bind”). {SameFilesEnd}";

    private static bool IsSameFilesProblem(string message) => message.EndsWith(SameFilesEnd, StringComparison.Ordinal);

    private const int PreviewCountLimit = 10_000;

    /// <summary>How long an engine is given to stop before it is let go of (and kept track of until it has stopped).</summary>
    internal TimeSpan EngineStopLimit { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a sign-in waits for the session before it to be closed here.</summary>
    private static readonly TimeSpan SessionCloseLimit = TimeSpan.FromSeconds(30);

    /// <summary>The closing of a session the server ended; done when none is being closed.</summary>
    private Task _sessionClosing = Task.CompletedTask;

    private const string StillStoppingProblem = "Syncing this folder is still stopping from before; it starts again once that is done.";
    private const string StillStartingProblem = "This folder's disk did not answer in time, so it is not synced. Syncing starts once it answers.";

    /// <summary>How long a sync folder's disk is given to answer while its engine starts; every other change waits meanwhile.</summary>
    private static readonly TimeSpan FolderStartLimit = TimeSpan.FromSeconds(30);

    /// <summary>How often a sync folder that is not where it was is looked for, and how long its disk is given to answer each time.</summary>
    private static readonly TimeSpan MissingLookEvery = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan BrowserCallLimit = TimeSpan.FromSeconds(60);

    /// <summary>How long the preview of a new sync folder counts the Drive folder's items.</summary>
    private static readonly TimeSpan PreviewReadLimit = TimeSpan.FromSeconds(20);

    /// <summary>How long the folder chosen to sync may take to be looked at: a share that has not answered by then is gone.</summary>
    private static readonly TimeSpan LocalCheckLimit = TimeSpan.FromSeconds(10);

    /// <summary>How long a cancelled transfer is given to stop by itself before its place goes to the next one.</summary>
    private static readonly TimeSpan TransferLetGoAfter = TimeSpan.FromSeconds(3);

    /// <summary>How long the Drive may take, in all, to answer what is checked before a folder is added (the app waits 90 s).</summary>
    private static readonly TimeSpan DriveChecksLimit = TimeSpan.FromSeconds(45);

    /// <summary>
    /// How long a file the engine held back (it had only just changed) counts as still to go up. Proton's engine
    /// tries such files again a minute after its pass; one with no news for longer than this went some other way
    /// (it was removed before it could go up, say), so the folder is not left saying it is syncing.
    /// </summary>
    private static readonly TimeSpan HeldBackFor = TimeSpan.FromMinutes(2);

    private readonly DADrivePaths _paths;
    private readonly IBackendProvider _provider;
    private readonly ISecretStore _keyring;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly FolderSyncOptions _folderOptions;
    private readonly IDetailedLog? _detailedLog;
    private readonly Lock _lock = new();
    private readonly Dictionary<int, FolderSync> _engines = [];

    /// <summary>Engines that did not stop within the limit and are still stopping, by sync folder.</summary>
    private readonly Dictionary<int, FolderSync> _stillStopping = [];

    /// <summary>
    /// Folders whose adding was given up ("Cancel" in the wizard) while their engine had not stopped yet: not started
    /// again, and taken off the list once it has (<see cref="ForgetWhenStoppedAsync"/>). They stayed, and were started
    /// again, though the wizard had said the folder was not added.
    /// </summary>
    private readonly HashSet<int> _removeWhenStopped = [];

    internal const string RemovedWhenStoppedText = "Adding this folder was cancelled: it is taken off the list as soon as its sync has stopped.";

    /// <summary>Engine starts that overran their time and have not come back from the disk yet, by sync folder.</summary>
    private readonly Dictionary<int, Task<PreparedEngine>> _stillStarting = [];

    /// <summary>
    /// For each engine start that is out: what ends it when the folder is no longer to be started (paused, removed,
    /// signed out, the clocks apart). A start can be at the comparison before a first sync for hours; without this it
    /// went on reading files and asking the Drive after the folder was paused or removed, and then started an engine
    /// for it. Under the lock.
    /// </summary>
    private readonly Dictionary<int, CancellationTokenSource> _starts = [];

    /// <summary>Ends the start of a folder's engine that is still out, if one is: nothing of it is used.</summary>
    private void CancelStart(int folderId)
    {
        CancellationTokenSource? start;
        lock (_lock)
        {
            _starts.TryGetValue(folderId, out start);
        }

        try
        {
            start?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Over already.
        }
    }


    /// <summary>Folders the engines could not list, since when and why; the most kept is <see cref="ListingFailuresKept"/>.</summary>
    private readonly Dictionary<(int FolderId, string Path), (DateTime Since, string Reason)> _listingFailures = [];

    /// <summary>Sync folders for which no Trash can be used, with why (checked as each engine starts).</summary>
    private readonly Dictionary<int, string> _trashProblems = [];

    /// <summary>Each running folder's content record (what its files held when last seen whole).</summary>
    private readonly Dictionary<int, ContentRecords> _content = [];

    /// <summary>Each running folder's background check for silent corruption.</summary>
    private readonly Dictionary<int, IntegrityCheck> _checks = [];

    /// <summary>Files found damaged, by folder and file ID.</summary>
    private readonly Dictionary<(int FolderId, long FileId), IntegrityFinding> _damaged = [];

    /// <summary>The one limit on how fast every sync folder's check reads, together.</summary>
    private ReadRate? _checkRate;
    private readonly ReadRate _fasterCheckRate = new(40L * 1024 * 1024);

    /// <summary>Damaged files whose Drive copy is being put back, by folder and file ID.</summary>
    private readonly HashSet<(int FolderId, long FileId)> _restoring = [];
    /// <summary>
    /// Why a folder is not syncing, and whether that is because it is missing (or not the folder set up). Worked out when
    /// the problem is found, so that showing it never waits on the disk under the lock.
    /// </summary>
    private readonly Dictionary<int, (string Message, bool Missing)> _folderProblems = [];

    /// <summary>The sync folders that are not where they were and are being looked for (<see cref="StartWhenBackAsync"/>).</summary>
    private readonly HashSet<int> _awaitedBack = [];

    /// <summary>The sync folders whose files on both sides are being compared before their first sync, and how far that is.</summary>
    private readonly Dictionary<int, AdoptionProgress> _comparing = [];

    /// <summary>The sync folders whose Drive folder is gone from the Drive and is being asked for (<see cref="StartWhenOnDriveAgainAsync"/>).</summary>
    private readonly HashSet<int> _awaitedOnDrive = [];

    /// <summary>The sync folders whose Drive folder is inside another's, or holds it, waiting for the two to be apart (<see cref="StartWhenApartAsync"/>).</summary>
    private readonly HashSet<int> _awaitedApart = [];

    /// <summary>Engines whose folder went away before they were taken into use: stopped as soon as they are.</summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<FolderSync, object> _goneEarly = [];
    private readonly LinkedList<ActivityInfo> _activity = new();

    /// <summary>Files the engine has held back because they had only just changed, and when it said so.</summary>
    private readonly Dictionary<(int FolderId, string Folder, string Name), DateTime> _heldBack = [];

    /// <summary>What each sync folder's engine keeps failing to sync, for a reason that does not pass by itself.</summary>
    private readonly Sync.FailingItems _failing = new();

    /// <summary>Whether a look is due at whether what is kept in <see cref="_failing"/> has lapsed. Under the lock.</summary>
    private bool _failingLapseDue;
    private readonly Dictionary<int, TransferInfo> _transfers = [];

    /// <summary>Whether the list of sync folders was read from the disk as it was written, at this start: only then does an item's absence from it mean anything.</summary>
    private bool _foldersReadWhole;

    /// <summary>How to stop each transfer still running or waiting.</summary>
    private readonly Dictionary<int, TransferPause> _transferPauses = [];
    private readonly Dictionary<int, CancellationTokenSource> _transferCancels = [];

    /// <summary>How many transfers from the Drive page run at once; the rest wait.</summary>
    private readonly TransferSlots _transferSlots = new(3);
    private readonly SemaphoreSlim _changes = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();

    private AppSettings _settings = new();
    private SyncFolderList _folders = SyncFolderList.Empty;
    // The IPC listener is available before startup reads the persisted folder list.
    private readonly TaskCompletionSource<bool> _initialFoldersRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SecretVault? _vault;
    private string? _problem;
    private IDriveBackend? _backend;

    /// <summary>The backend's session is up: engines can run and the Drive can be browsed.</summary>
    private bool _backendReady;
    private string? _accountNotice;
    private CancellationTokenSource? _signIn;

    /// <summary>
    /// Whether <see cref="StartAsync"/> has ended. Until then the stored session may still be resumed (opening the keyring
    /// can wait minutes for the user), so a sign-in is not taken: it would make a second session beside it.
    /// </summary>
    private volatile bool _startEnded;

    /// <summary>Syncing waits: this computer's clock and Proton's differ too much (<see cref="HoldForClock"/>).</summary>
    private volatile bool _clockHeld;
    private string? _signInUrl;
    private string? _signInError;
    private bool _signInCancelled;
    private StorageUse? _storage;

    /// <summary>The invitations to the user not answered yet, as last found; null until they are looked for.</summary>
    private IReadOnlyList<InvitationNoticeInfo>? _invitations;
    private ChangeJournal? _journal;

    /// <summary>The list of sync folders could not be read at start; until a folder is added again.</summary>
    private string? _foldersNotice;

    /// <summary>The list of sync folders could not be read from the disk: it is not written over until it has been.</summary>
    private bool _foldersUnreadable;

    /// <summary>The settings could not be read at start; until they are saved again.</summary>
    private string? _settingsNotice;

    /// <summary>Why the change journal is not recording though it is on; null when it is, or is off.</summary>
    private string? _journalNotice;
    private int _nextTransferId = 1;

    /// <summary>Keeps what is held for the user's answer across restarts; from <see cref="StartAsync"/> on.</summary>
    private SafetyStore? _safety;

    /// <summary>
    /// The held Drive items as last known, the parts of items the user accepted as they are, and the account they are on:
    /// kept while no session is open.
    /// </summary>
    private (string AccountId, IReadOnlyList<HeldDriveItem> Items, IReadOnlyList<(string LinkId, Proton.Drive.Sdk.Nodes.UnverifiedPart Part)> Accepted)? _heldItems;

    /// <summary>
    /// Folders whose files are all to be checked for damage again soon: what was found before is not known, as the record
    /// of it could not be read.
    /// </summary>
    private readonly HashSet<int> _recheckContent = [];

    /// <summary>
    /// The damaged-file records of sync folders not known at this start, because the list of sync folders could not be
    /// read: kept as they were, and written back with every save, for the start that reads the list again (third
    /// review, S45). Under <see cref="_lock"/>.
    /// </summary>
    private IReadOnlyList<DamagedFileRecord> _damagedSetAside = [];

    /// <param name="detailedLog">The log's detailed mode, turned on and off by the setting; none in tests.</param>
    public DADriveService(
        DADrivePaths paths,
        IBackendProvider provider,
        ISecretStore keyring,
        ILoggerFactory loggerFactory,
        FolderSyncOptions? folderOptions = null,
        IDetailedLog? detailedLog = null)
    {
        _paths = paths;
        _detailedLog = detailedLog;
        _provider = provider;
        _keyring = keyring;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<DADriveService>();
        _folderOptions = folderOptions ?? new FolderSyncOptions();

        Gate = new RemovalGate(SyncRootIdentities, new LinuxRootInspector(), loggerFactory.CreateLogger<RemovalGate>(), BrakeOptions(_settings));
        Gate.FolderRemovalHeld += (_, _) => OnChanged();
        Gate.MassRemovalHeld += (_, _) => OnChanged();
        Gate.StateChanged += (_, _) => _safety?.Changed();
    }

    /// <summary>Something the app shows has changed. Raised often; the listener should coalesce.</summary>
    public event EventHandler? Changed;

    public RemovalGate Gate { get; }

    /// <summary>Loads the settings and folders, opens the vault, restores the last session and starts syncing.</summary>
    /// <summary>How every report of a folder no longer being watched begins.</summary>
    private const string WatchingStoppedPrefix = "Changes in this folder are not being noticed";

    /// <summary>How long after the start the change journal's old history is first dropped. Shorter in tests (set before the start).</summary>
    internal TimeSpan JournalPruneDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How many times one of the service's own files is read before a read error is taken as lasting.</summary>
    private const int ReadAttempts = 3;

    /// <summary>How long between those reads. Set before the start.</summary>
    internal TimeSpan ReadRetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How often held Drive items are read again, while there are any.</summary>
    internal static TimeSpan RecheckInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How long one round of reading held items again may take.</summary>
    private static readonly TimeSpan RecheckLimit = TimeSpan.FromMinutes(5);

    /// <summary>How often Proton is asked for its time while syncing waits for the clocks to agree.</summary>
    internal static TimeSpan ClockProbeInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How long a folder must keep failing to be listed before the user is told.</summary>
    internal static TimeSpan ListingFailureShownAfter { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How often the time each sync folder's engine runs is counted (<see cref="RemovalGate.CountRunningTime"/>).</summary>
    internal static TimeSpan RunningTimeStep { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How long a restore's download may go without progress before it is given up. Shorter in tests.</summary>
    internal TimeSpan RestoreStallLimit { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long the disk is given to put a restored file in place, before anything is counted for its size: a minute,
    /// and a second for every 20 MB of it. The folder's changes wait meanwhile (third review, U19).
    /// </summary>
    internal TimeSpan RestoreLocalLimit { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The sync folders whose restored file the disk did not put in place in time: let go of, and the folder's engine
    /// started only once that has ended. Under <see cref="_lock"/>.
    /// </summary>
    private readonly Dictionary<int, Task> _restoresLetGo = [];

    /// <summary>Whether a file, by ID, is held as damaged in a folder (found so, or saved over while held).</summary>
    private bool IsHeldAsDamaged(int folderId, long fileId)
    {
        lock (_lock)
        {
            return _damaged.Any(d => d.Key.FolderId == folderId && (d.Key.FileId == fileId || d.Value.SavedOverBy == fileId));
        }
    }

    /// <summary>Files being put back from the Drive, by folder and file ID: the damage check does not open them meanwhile.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(int FolderId, long FileId), byte> _leftAlone = new();

    /// <summary>For tests: run once a restore is past the point where Stop can end it, before the file is put right.</summary>
    internal Func<Task>? PastRestoreStopPoint { get; set; }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await StartCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _initialFoldersRead.TrySetResult(false);
            _startEnded = true;
            OnChanged();

            // A folder with files on demand whose removal began and did not end is never synced; its removal is
            // finished now, by itself.
            _ = Task.Run(FinishRemovalsBegunAsync);
        }
    }

    /// <summary>The keyring could not be used when the vault was last opened: it can be tried again (<see cref="RetryKeyringAsync"/>).</summary>
    private volatile bool _keyringUnavailable;

    /// <summary>
    /// The keyring answered and has no key for what is kept on this computer: another keyring is in use in this
    /// session, or the keyring was reset. The key may yet be reached (<see cref="RetryKeyringAsync"/>), or what was
    /// kept is set aside on the user's word (<see cref="StartAfreshAsync"/>).
    /// </summary>
    private volatile bool _vaultKeyMissing;

    internal const string VaultKeyMissingText =
        "The desktop keyring has no key for what DA Drive keeps on this computer (your sign-in, your DA Drive code, the keys of encrypted folders)."
        + " That happens when another keyring is in use in this session than the one DA Drive was set up with, when the keyring's question was closed, or when the keyring was reset."
        + " If the keyring it was set up with can be unlocked, do that and choose \"Try the keyring again\"."
        + " If it is gone for good, choose \"Start afresh on this computer\": you then sign in again, and paste your DA Drive code again for your encrypted folders. Your files are not touched either way.";

    /// <summary>Opens the vault, whose key is in the desktop keyring; without it, says why in words that tell the user what to do.</summary>
    /// <param name="afresh">After what was kept was set aside: the new vault's key goes under a name of its own (see <see cref="SecretVault.OpenAsync"/>).</param>
    private async Task OpenVaultAsync(CancellationToken cancellationToken, bool afresh = false)
    {
        try
        {
            _vault = await SecretVault.OpenAsync(_keyring, _paths.VaultDirectory, _logger, cancellationToken, afresh).ConfigureAwait(false);
            _keyringUnavailable = false;
            _vaultKeyMissing = false;
            _problem = null;
        }
        catch (VaultKeyMissingException ex)
        {
            _vaultKeyMissing = true;
            _keyringUnavailable = false;
            _problem = VaultKeyMissingText;
            _logger.LogWarning("The vault could not be opened: {ExceptionType}", ex.GetType().Name);
        }
        catch (SecretStoreUnavailableException ex)
        {
            _vaultKeyMissing = false;
            _keyringUnavailable = true;
            _problem = KeyringProblemText(ex.Problem);

            // What the keyring's library said goes to the log, not to the user: it is not written for them.
            _logger.LogWarning("The vault could not be opened: the keyring could not be used ({Problem}): {Said}", ex.Problem, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder the vault is in cannot be used (left owned by another user after one run as root, a full
            // disk): said as what it is, with the same way on as for a keyring that could not be used. Without this
            // the start ended here, nothing was said, and signing in was refused with advice that did not fit.
            _vaultKeyMissing = false;
            _keyringUnavailable = true;
            _problem = VaultFolderProblemText(_paths.VaultDirectory, ex);
            _logger.LogWarning("The vault could not be opened: its folder could not be used ({ExceptionType})", ex.GetType().Name);
        }
    }

    /// <summary>Why the folder DA Drive keeps its secrets in could not be used, and what to do, for the user.</summary>
    internal static string VaultFolderProblemText(string folder, Exception exception) =>
        $"DA Drive cannot use the folder it keeps its secrets in ({folder}): "
        + (exception is UnauthorizedAccessException
            ? "this user account is not allowed to read or write it (it may belong to another user, after DA Drive was once run as root)."
            : "it could not be read or written (the disk may be full, or not answering).")
        + " DA Drive does not sign in without it. Once that is put right, choose \"Try the keyring again\" on the first screen, or restart DA Drive.";

    /// <summary>
    /// DA Drive does not sign in without the keyring (the owner's rule): a sign-in held in memory only would be a
    /// second, weaker way of running, with nothing to keep the DA Drive code or what was seen signed.
    /// </summary>
    internal const string NeedsKeyringText =
        "DA Drive does not sign in without it: your sign-in, your DA Drive code and the keys of encrypted folders are kept under a key that only the keyring holds, and nowhere else."
        + " Once that is put right, choose \"Try the keyring again\" on the first screen, or restart DA Drive.";

    /// <summary>Why the keyring could not be used, and that nothing goes without it, for the user.</summary>
    internal static string KeyringProblemText(KeyringProblem problem)
    {
        var why = problem switch
        {
            KeyringProblem.NotInstalled => "The desktop keyring cannot be used: the library for it (libsecret) is not installed on this computer.",
            KeyringProblem.NoService => "No keyring answered in this desktop session (GNOME Keyring or KDE Wallet is not running in it; a remote desktop session often has none of its own).",
            KeyringProblem.NoKeyringYet => "The desktop has no keyring to keep secrets in yet, or its question about making or unlocking one was closed (it cannot be shown while the screen is locked).",
            KeyringProblem.NoAnswer => "The desktop's question about its keyring was not answered in time.",
            _ => "The desktop keyring refused to keep DA Drive's key.",
        };

        return why + " " + NeedsKeyringText;
    }

    /// <summary>
    /// Tries the keyring again, when it could not be used at the start, and returns at once: the state says "starting"
    /// while it is tried (the desktop may ask to unlock it), and a sign-in stored before is then resumed. Only on the
    /// user's word: each try can put a question on the screen. Nobody is signed in meanwhile: without the keyring
    /// there is no sign-in (<see cref="BeginSignInAsync"/>).
    /// </summary>
    public Task RetryKeyringAsync() => OpenVaultAgain(afresh: false);

    /// <summary>
    /// When the keyring has no key for what is kept on this computer: sets all of that aside (renamed, not deleted)
    /// and starts with a new key. Only on the user's word: the sign-in, the DA Drive code and the folder keys kept
    /// here are no longer used after it. Nothing of the user's files, or of the list of sync folders, is touched.
    /// </summary>
    public Task StartAfreshAsync() => OpenVaultAgain(afresh: true);

    private Task OpenVaultAgain(bool afresh)
    {
        lock (_lock)
        {
            if (!_startEnded)
            {
                throw new ServiceException("DA Drive is still starting: if your desktop asks to unlock its keyring, unlock it.");
            }

            if (_vault is not null || !(afresh ? _vaultKeyMissing : _keyringUnavailable || _vaultKeyMissing))
            {
                throw new ServiceException(afresh ? "There is nothing to start afresh: the keyring has the key for what is kept on this computer." : "The keyring is in use already");
            }

            _startEnded = false;
        }

        OnChanged();
        _ = Task.Run(async () =>
        {
            try
            {
                if (afresh && SecretVault.SetAside(_paths.VaultDirectory) is { } aside)
                {
                    _logger.LogWarning("What was kept under a key the keyring no longer has was set aside, on the user's word, as {Name}", Path.GetFileName(aside));
                }

                await OpenVaultAsync(_stopping.Token, afresh).ConfigureAwait(false);
                if (_vault is not null)
                {
                    ApplyJournalSetting();
                    if (await _provider.RestoreAsync(_vault, _stopping.Token).ConfigureAwait(false) is { } backend)
                    {
                        await UseBackendAsync(backend, _stopping.Token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Quitting.
            }
            catch (Exception ex)
            {
                _logger.LogWarning("After the keyring was tried again, the stored sign-in could not be resumed: {ExceptionType}", ex.GetType().Name);
            }
            finally
            {
                _startEnded = true;
                OnChanged();
            }
        });

        return Task.CompletedTask;
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        _paths.EnsureExist();
        ClearRestoreDownloads();

        // Records of folder downloads whose folder is gone (removed, or given its name by hand): nothing to resume.
        // The folders may be on a share that no longer answers: not waited for.
        _ = Task.Run(() => FolderDownloadRecord.ForgetGone(_paths.FolderDownloadsDirectory), CancellationToken.None);
        var (settings, settingsAside, _) = await ReadOwnFileAsync<AppSettings>(_paths.SettingsFile, _ => true, cancellationToken).ConfigureAwait(false);
        _settings = (settings ?? new AppSettings()).Validated();
        _detailedLog?.Set(_settings.DetailedLog);
        var (folders, foldersAside, foldersUnreadable) = await ReadOwnFileAsync<SyncFolderList>(
            _paths.FoldersFile, list => list.Folders is not null && list.Folders.All(f => f is { OnDemand: false }), cancellationToken).ConfigureAwait(false);
        _folders = folders ?? SyncFolderList.Empty;
        _foldersReadWhole = !foldersUnreadable && foldersAside is null;

        if (foldersUnreadable)
        {
            // The disk would not give it: it is left as it is, and not written over, until a restart reads it.
            _foldersUnreadable = true;
            _folders = SyncFolderList.Empty with { NextId = FirstUnusedFolderId(1) };
            _foldersNotice = "The list of sync folders could not be read from the disk, so nothing is synced. It is left as it is: restart DA Drive to try again. Until then no folder can be added, as that would write over it.";
        }
        else if (foldersAside is not null)
        {
            // Which sync folders there were is not known, so none is synced; their numbers are not given out again.
            _folders = SyncFolderList.Empty with { NextId = FirstUnusedFolderId(1) };
            _foldersNotice = $"The list of sync folders was damaged, so nothing is synced. It is kept as {Path.GetFileName(foldersAside)}. Nothing in your folders is lost. Adding a folder again over its files compares the two sides first, so that nothing is doubled; an encrypted folder is added again only into an empty folder, and its files come down from your Drive.";
        }

        if (!_foldersUnreadable)
        {
            // Also when the main list was damaged and set aside: this list says by itself whose its folders are, and
            // is not written over with an empty one by the first save. (It was not read then, and the next save of
            // the main list wrote it empty: the folders were gone from the list, their stores left behind.)
            await ReadOnDemandFoldersAsync(mainListKnown: foldersAside is null, cancellationToken).ConfigureAwait(false);
        }

        if (!_foldersUnreadable)
        {
            await ReadArchivesAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // Sign-out can reset an unreadable sync list. Never let it write an empty archive list over one
            // that we could not load alongside that list.
            _archiveListUnavailable = File.Exists(_paths.ArchivesFile);
        }

        if (!_foldersUnreadable)
        {
            await ReadLaterFoldersAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // As the archives' list: not written over with an empty one while the others cannot be read.
            _laterListUnavailable = File.Exists(_paths.LaterFoldersFile);
        }

        _initialFoldersRead.TrySetResult(true);

        if (settingsAside is not null)
        {
            _settingsNotice = $"Settings could not be read, so the defaults are used. The old file is kept as {Path.GetFileName(settingsAside)}.";
        }
        Gate.SetBrakeOptions(BrakeOptions(_settings));
        TakeUpSafetyRecord();
        TakeUpProtonChange();
        _ = PruneJournalDailyAsync();
        _ = KeepRemindersFreshAsync();
        _ = GiveBackMemoryWhenQuietAsync();
        _ = WatchProgressAsync();
        _ = CountRunningTimeAsync();
        _ = RecheckHeldItemsRegularlyAsync();
        _ = LookAboveDriveFoldersRegularlyAsync();
        _ = LookAtArchiveCopiesRegularlyAsync();
        _ = ReadRecordsWhileHeldAsync();

        if (_provider.Kind != "test")
        {
            // Opened once: on KDE every attempt while the wallet is closed queues another unlock window. (And again only
            // when the user asks: RetryKeyringAsync.)
            await OpenVaultAsync(cancellationToken).ConfigureAwait(false);
        }

        ApplyJournalSetting();

        var backend = await _provider.RestoreAsync(_vault, cancellationToken).ConfigureAwait(false);
        if (backend is not null)
        {
            await UseBackendAsync(backend, cancellationToken).ConfigureAwait(false);
        }

        OnChanged();
    }

    /// <summary>
    /// Takes up what was held for the user's answer when the service last ran, before any engine starts, so that none
    /// of it goes through in the meantime. If that could not be read, every removal is held until the user answers,
    /// and every file is checked for damage again.
    /// </summary>
    private void TakeUpSafetyRecord()
    {
        var record = SafetyStore.Load(_paths.SafetyFile, _logger, out var damaged);
        var unsaved = SafetyStore.EndedUnsaved(_paths.SafetyFile, _paths.SafetyUnsavedSpareMark, record.KeepsSavedMark && !damaged);
        if (unsaved)
        {
            _logger.LogWarning("DA Drive stopped last time with a change to what it holds not saved: every removal is held until the user answers");
        }

        // A record that cannot be written now (a disk that is still full) could not have taken the last change either,
        // nor the mark of it, if the computer was turned off since (the runtime folder's mark goes with it): what was
        // held is not known (review of 2e7d00a, finding 4).
        var cannotSave = !SafetyStore.CanSave(_paths.SafetyFile);
        if (cannotSave)
        {
            _logger.LogWarning("What DA Drive holds cannot be saved (its folder cannot be written, or the disk is full): every removal is held until the user answers");
        }

        _safety = new SafetyStore(_paths.SafetyFile, SafetySnapshot, _logger, _folderOptions.SafetySaveDelay, _paths.SafetyUnsavedSpareMark);

        Gate.Restore(record.Removals ?? RemovalGateState.Empty);

        lock (_lock)
        {
            var folderIds = _folders.Folders.Select(f => f.Id).ToHashSet();
            foreach (var found in (record.DamagedFiles ?? []).Where(d => folderIds.Contains(d.FolderId)))
            {
                _damaged[(found.FolderId, found.FileId)] = new IntegrityFinding(found.FileId, found.Path, found.Problem, found.FoundUtc, found.SavedOverBy);
            }

            // With the list of sync folders unreadable, none is known: what was found damaged in them is kept as it was,
            // not dropped by the first save. So is the mark to check them all again.
            if (_foldersUnreadable)
            {
                _damagedSetAside = [.. (record.DamagedFiles ?? []).Where(d => !folderIds.Contains(d.FolderId))];
            }

            _recheckContent.UnionWith((record.RecheckContent ?? []).Where(id => folderIds.Contains(id) || _foldersUnreadable));

            if (record.HeldItemsAccountId is { } account)
            {
                var items = record.HeldDriveItems ?? [];
                _heldItems = (
                    account,
                    [.. items.Select(h => new HeldDriveItem(h.Id, h.ParentId, h.Reason, h.SinceUtc, h.SaidGoneUtc, [.. (h.Acceptable ?? []).Select(p => new Proton.Drive.Sdk.Nodes.UnverifiedPart(p.Name, p.Fingerprint))]))],
                    [.. (record.AcceptedParts ?? []).Select(a => (a.Id, new Proton.Drive.Sdk.Nodes.UnverifiedPart(a.Name, a.Fingerprint)))]);
                foreach (var held in items.Where(h => h.Location is not null))
                {
                    _heldPlaces[held.Id] = (held.Location!, held.IsFolder ?? false);
                }
            }

            if (damaged)
            {
                _recheckContent.UnionWith(folderIds);
            }
        }

        if (damaged || unsaved || cannotSave)
        {
            Gate.HoldAllRemovals(_folders.Folders.Select(f => f.Id));
        }
    }

    /// <summary>
    /// Reads a file of DA Drive's own. One that cannot be read is set aside under another name (it is never overwritten,
    /// so nothing in it is lost), and <paramref name="setAsideAs"/> says where.
    /// </summary>
    /// <summary>
    /// Reads one of the service's own files. A file the disk will not give (a passing error is tried again) is left as it
    /// is and said to be unreadable; one that reads but is not what it should be (damaged, or not valid) is set aside
    /// under another name, so that it is kept, and nothing is read from it.
    /// </summary>
    private async Task<(T? Value, string? SetAsideAs, bool Unreadable)> ReadOwnFileAsync<T>(string path, Func<T, bool> isValid, CancellationToken cancellationToken)
        where T : class
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var value = JsonFile.Read<T>(path);
                if (value is null ? File.Exists(path) : !isValid(value))
                {
                    throw new System.Text.Json.JsonException("Not a valid record");
                }

                return (value, null, false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < ReadAttempts)
                {
                    await Task.Delay(ReadRetryDelay, cancellationToken).ConfigureAwait(false);

                    continue;
                }

                _logger.LogWarning("{File} could not be read from the disk ({ExceptionType}); it is left as it is", Path.GetFileName(path), ex.GetType().Name);

                return (null, null, true);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException)
            {
                _logger.LogWarning("{File} is damaged ({ExceptionType})", Path.GetFileName(path), ex.GetType().Name);

                var aside = path + ".damaged-" + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);
                try
                {
                    File.Move(path, aside);

                    return (null, aside, false);
                }
                catch (Exception moveException) when (moveException is IOException or UnauthorizedAccessException)
                {
                    // It stays where it is; it is not written over, as nothing is saved until the user changes something.
                    _logger.LogWarning("{File} could not be set aside ({ExceptionType})", Path.GetFileName(path), moveException.GetType().Name);

                    return (null, path, false);
                }
            }
        }
    }

    /// <summary>
    /// The first sync folder number from <paramref name="from"/> on that no records are kept under: a number is never
    /// given to a new folder while an old one's engine records or content record could still be there.
    /// </summary>
    private int FirstUnusedFolderId(int from)
    {
        var id = Math.Max(from, 1);
        while (Directory.Exists(Path.Combine(_paths.EngineStateDirectory, id.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            || Directory.Exists(Path.Combine(_paths.OnDemandDirectory, id.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            || Directory.Exists(_paths.ArchiveEngineOf(id))
            || Directory.Exists(_paths.LaterEngineOf(id))
            || HasContentRecord(id))
        {
            id++;
        }

        return id;

        // A record that cannot be read is still there: the number stays taken.
        bool HasContentRecord(int folderId)
        {
            try
            {
                return _vault?.Read(ContentRecords.ItemName(folderId)) is not null;
            }
            catch (Exception ex) when (ex is VaultItemUnreadableException or IOException)
            {
                return true;
            }
        }
    }

    private static IReadOnlyList<UnverifiedPartRecord>? PartRecords(HeldDriveItem item) =>
        item.Acceptable is { Count: > 0 } parts ? [.. parts.Select(p => new UnverifiedPartRecord(p.Name, p.Fingerprint))] : null;

    /// <summary>What is held for the user's answer, as it is now, for saving.</summary>
    private SafetyRecord SafetySnapshot()
    {
        var removals = Gate.Export();
        lock (_lock)
        {
            if (_backend is { } backend)
            {
                _heldItems = (backend.AccountId, backend.HeldItems, backend.AcceptedParts);
            }

            return new SafetyRecord
            {
                KeepsSavedMark = true,
                Removals = removals,
                DamagedFiles = [.. _damaged.Select(d => new DamagedFileRecord(d.Key.FolderId, d.Value.FileId, d.Value.Path, d.Value.Problem, d.Value.FoundUtc, d.Value.SavedOverBy)), .. _damagedSetAside],
                RecheckContent = [.. _recheckContent.Order()],
                HeldItemsAccountId = _heldItems?.AccountId,
                HeldDriveItems = _heldItems is { } held
                    ? [.. held.Items.Select(h => _heldPlaces.TryGetValue(h.Id, out var place)
                        ? new HeldItemRecord(h.Id, h.ParentId, h.Reason, h.SinceUtc, place.Location, place.IsFolder, h.SaidGoneUtc, PartRecords(h))
                        : new HeldItemRecord(h.Id, h.ParentId, h.Reason, h.SinceUtc, SaidGoneUtc: h.SaidGoneUtc, Acceptable: PartRecords(h)))]
                    : [],
                AcceptedParts = _heldItems is { } accepted ? [.. accepted.Accepted.Select(a => new AcceptedPartRecord(a.LinkId, a.Part.Name, a.Part.Fingerprint))] : [],
            };
        }
    }

    /// <summary>Stops everything, waiting at most a few seconds for each engine.</summary>
    public async Task StopAsync()
    {
        _signIn?.Cancel();

        // An upload of the Drive page that is just ending is let end, and is recorded: cut off there, Proton had it and
        // nothing here knew. (A sync folder's uploads have the same wait as its engine stops.) Two seconds at most, and
        // none at all while none is ending.
        using var ending = _backend is { } uploading ? await uploading.QuietUploadsAsync().ConfigureAwait(false) : null;
        await _stopping.CancelAsync().ConfigureAwait(false);
        await KeepUploadsAtTheEndAsync().ConfigureAwait(false);

        // Unmounted first: a program waiting on a file is told at once, and nothing is left mounted to hang anyone.
        await StopMountsAsync().ConfigureAwait(false);
        await StopEnginesAsync().ConfigureAwait(false);

        // A change of Proton's being written down lands now, not in the next run.
        await ProtonChangeWrittenAsync().ConfigureAwait(false);

        // What was recorded since the last save is kept (within a limit); it goes to the Drive at the next start.
        SaveRecords();

        // And what the encrypted folders' cards say was not made by DA Drive, as it stands now.
        SaveNotOursNow();

        if (_safety is not null)
        {
            await _safety.DisposeAsync().ConfigureAwait(false);
        }

        if (_journal is not null)
        {
            await _journal.DisposeAsync().ConfigureAwait(false);
            _journal = null;
        }

        if (_backend is { } backend)
        {
            Unsubscribe(backend);
            _backend = null;
            _backendReady = false;
            await backend.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    public ServiceState GetState()
    {
        lock (_lock)
        {
            // Read before anything the start sets (a problem with the keyring, the folders): the start sets those
            // outside this lock, and a state that says "started" must already hold them.
            var started = _startEnded;
            var declined = Gate.DeclinedRemovals;
            var folders = _folders.Folders.Select(f => new FolderInfo(
                    f.Id,
                    f.ShownPath,
                    f.RemoteFolderId,
                    f.RemoteFolderName,
                    f.Paused,
                    FolderStatusOf(f),
                    _comparing.TryGetValue(f.Id, out var comparing)
                        ? comparing.Waiting
                            ? $"The files here could not all be compared with those already on your Drive: Proton could not be reached, or a folder could not be read. DA Drive goes on with it shortly, by itself. Nothing in this folder is synced until it is done, so that nothing is sent again or kept twice ({comparing.Compared:N0} compared so far)."
                            : $"Comparing the files here with those already on your Drive, so that what is the same is not sent again or kept twice: {comparing.Compared:N0} compared so far, {comparing.Same:N0} of them the same. Syncing starts when this is done."
                        : _folderProblems.TryGetValue(f.Id, out var problem) ? problem.Message
                        : f is { Paused: true, Archive: not null } && ArchiveCopyText(_archiveCopiesGone.GetValueOrDefault(f.Id)) is { } noCopy ? noCopy
                        : f is { Paused: true, Encrypted: true, Archive.Listed: false } ? "Other computers may not find this archive. Update it to retry writing its discovery file."
                        : !f.Paused && !_engines.ContainsKey(f.Id) && _backend is not null && RecordsWaitOf(f) is { } wait ? wait.Text
                        : null,
                    declined.GetValueOrDefault(f.Id),
                    f.Paused && f.Archive is { } archive ? archive.Omitted : NotSyncedIn(f.Id),
                    f.Encrypted,
                    EncryptionNoteOf(f),
                    f.Encrypted ? NotEncryptedShownIn(f.Id) : null,
                    f.Encrypted ? _encrypted.GetValueOrDefault(f.RemoteFolderId)?.Folder.Key.Check : null,
                    f.Paused ? f.PausedSinceUtc : null,
                    ItemsLeftIn(f)?.Left,
                    ItemsLeftIn(f)?.Most,
                    EarlierCopy: EarlierCopyOf(f),
                    DamageCheckedUtc: _content.GetValueOrDefault(f.Id)?.LastWhole.FinishedUtc,
                    CheckingForDamage: _checks.GetValueOrDefault(f.Id)?.Checking == true,
                    DamageCheckRead: _checks.GetValueOrDefault(f.Id) is { Checking: true } check ? check.ReadThisPass : _content.GetValueOrDefault(f.Id)?.LastWhole.Files ?? 0,
                    DamageCheckTotal: _content.GetValueOrDefault(f.Id)?.Count ?? 0,
                    FoundEncryptedId: _engines.GetValueOrDefault(f.Id)?.EncryptedInside.Min(StringComparer.Ordinal),
                    OnDemand: OnDemandInfoOf(f),
                    Archive: ArchiveInfoOf(f),
                    ComparingWithDrive: _engines.GetValueOrDefault(f.Id)?.IsComparingWithDrive == true,
                    Exclusions: f.Exclusions,
                    MovedExclusion: _engines.GetValueOrDefault(f.Id)?.MovedExclusion,
                    WaitingForWriters: f.OnDemand ? WaitingForWritersCount(f.Id) : 0))
                .ToList();

            // "Syncing" with nothing found to sync and nothing on its way is the engine looking for changes: said so,
            // apart from syncing (seen on a real account: a minute of "syncing" after a start, with nothing to show).
            var transferring = _activity.Where(a => a.Status is ActivityStatus.InProgress or ActivityStatus.Waiting).Select(a => a.FolderId).ToHashSet();
            folders = [.. folders.Select(f => f.Status == FolderStatus.Syncing && f.ItemsLeft is not > 0 && !transferring.Contains(f.Id) ? f with { Checking = true } : f)];

            // Archives are listed apart from the sync folders (the Archive page): stopped between runs by design, they
            // are no reason to remind anyone of anything; a run counts as syncing does, and a copy gone from the Drive is
            // for the user to know.
            var archives = folders.Where(f => f.Archive is not null).ToList();
            var hiddenActivity = archives.Where(f => f.Archive is { Encryption: ArchiveEncryption.OwnCode, KeyHere: false }).Select(f => f.Id).ToHashSet();
            folders = [.. folders.Where(f => f.Archive is null)];
            var reminder = Reminders.Describe(
                DateTime.UtcNow,
                _backend is null ? _folders.SignedOutSinceUtc : null,
                folders.Count,
                // By the name the user sees: a folder with files on demand syncs its store (".../store"), shown at another place.
            [.. _folders.Folders.Where(f => f.Paused && f.Archive is null).Select(f => (Path.GetFileName(Path.TrimEndingDirectorySeparator(f.ShownPath)), f.PausedSinceUtc))]);

            var allHeldFolders = Gate.HeldFolderRemovals;
            var heldFolders = allHeldFolders.OrderBy(h => h.HeldSinceUtc).Take(ServiceState.ListedAtMost).Select(h => new HeldFolderRemovalInfo(h.RemoteFolderId, h.Name, h.HeldSinceUtc, h.FolderId)).ToList();
            var heldMass = Gate.HeldMassRemovals.Select(h => new HeldMassRemovalInfo(h.Direction.ToString(), h.FolderId, h.ItemsHeld, h.FilesHeld, h.HeldSinceUtc, h.Replaced, h.Shown)).ToList();

            // Before the session has started, why it has not; once it has, that Proton does not answer any more.
            var connectionProblem = _backend?.ConnectionProblem;

            // Folders set up but no account: the session ended (signed out elsewhere, say). Nothing syncs until
            // the user signs in again, and the reason is the problem to show.
            var signedOutWithFolders = _backend is null && folders.Count > 0;
            string?[] problems = [ProtonChangeProblem(), _foldersNotice, _settingsNotice, _journalNotice, _problem, _accountNotice, connectionProblem, signedOutWithFolders ? _signInError : null, ClockProblem(), reminder];
            var problem = problems.Any(p => p is not null) ? string.Join(" ", problems.OfType<string>()) : null;

            // The first few only, with how many there are: the state's size must not depend on what a server can cause.
            var damaged = _damaged
                .OrderBy(d => d.Value.FoundUtc)
                .Take(ServiceState.ListedAtMost)
                .Select(d => new DamagedFileInfo(d.Key.FolderId, d.Value.Path, Describe(d.Value), d.Value.FoundUtc, _restoring.Contains(d.Key)))
                .ToList();

            var allHeldItems = _backend?.HeldItems ?? _heldItems?.Items ?? [];
            var heldItems = allHeldItems.Take(ServiceState.ListedAtMost).Select(DescribeHeldItem).ToList();
            var records = DescribeRecords();
            var heldPrograms = HeldProgramsInfo();

            return new ServiceState(
                OverallStatusOf([.. folders, .. archives.Where(a => !a.Paused), .. archives.Where(a => a.Archive!.Copy != ArchiveCopy.There).Select(a => a with { Status = FolderStatus.Missing })], heldFolders.Count + heldMass.Count + damaged.Count + heldItems.Count + records.HeldChangeCount + (heldPrograms?.Count ?? 0) > 0 || _protonChange is { SyncAnyway: false }, connectionProblem is not null, signedOutWithFolders, reminder is not null),
                new AccountInfo(
                    _backend is not null,
                    _backend?.AccountName,
                    _provider.Kind,
                    _signIn is not null,
                    _signInUrl,
                    _signInError,
                    _storage?.UsedBytes,
                    _storage?.TotalBytes,
                    !started,
                    _keyringUnavailable && _vault is null,
                    _otherAccount,
                    _vaultKeyMissing && _vault is null),
                folders,
                ActivityToShow(hiddenActivity),
                heldFolders,
                heldMass,
                [.. _transfers.Values.Where(IsListed).OrderByDescending(t => t.Id)],
                new SettingsInfo(
                    _settings.JournalEnabled,
                    _settings.JournalRetentionDays,
                    _settings.MassRemovalThreshold,
                    _settings.MassRemovalWindowMinutes,
                    _settings.DetailedLog,
                    _detailedLog?.Location,
                    _settings.DamageCheckDays,
                    _settings.FasterDamageCheck,
                    _settings.CheckEditorRoles,
                    _settings.InvitationNotices,
                    _settings.AllowedPrograms,
                    _settings.BlockedPrograms,
                    _settings.CacheGiB, _settings.SealedCache, _settings.UploadKiB, _settings.DownloadKiB),
                problem,
                damaged,
                heldItems,
                _driveCheckInfo,
                _damaged.Count,
                allHeldItems.Count,
                BuildInfo.Version,
                allHeldFolders.Count,
                records,
                DescribeCode(),
                reminder,
                DescribeProtonChange(),
                DescribeRestore(),
                [.. (_backend?.ChangedKeys ?? []).Take(ServiceState.ListedAtMost)],
                _invitations,
                [.. (_backend?.EditorsToConfirm ?? []).Take(ServiceState.ListedAtMost)],
                _invitationsLooked,
                heldPrograms,
                OpenFailuresInfo(),
                archives,
                _refusedDeletions.Count == 0 ? null : [.. _refusedDeletions],
                RefusedMovesInfo(),
                KeptCopiesInfo());
        }
    }

    /// <summary>
    /// What is said of a folder left paused, or of an account left signed out, changes with the days: the state is
    /// worked out anew every hour while there is something of the kind, so that it is said when its day comes.
    /// </summary>
    private async Task KeepRemindersFreshAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromHours(1), _stopping.Token).ConfigureAwait(false);
                if (_folders.Folders.Count > 0 && (_backend is null || _folders.Folders.Any(f => f.Paused)))
                {
                    OnChanged();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    /// <summary>What to say when this computer's clock and Proton's differ by more than signatures may be moved; called under the lock.</summary>
    private string? ClockProblem()
    {
        if (_backend?.ClockSkew is not { } skew)
        {
            return null;
        }

        var minutes = (int)Math.Round(skew.Duration().TotalMinutes);
        var how = skew > TimeSpan.Zero ? "behind" : "ahead of";

        return $"This computer's clock is about {minutes} minutes {how} Proton's, so nothing is synced: what is signed with a wrong date comes back held as not checking out. Set the clock to the right time (\"set automatically\" in your desktop's settings); syncing starts again by itself.";
    }

    private static string Describe(IntegrityFinding finding) => (finding.Problem switch
    {
        IntegrityProblem.ContentChanged =>
            "Its content changed while its size and time stayed as they were. A failing disk can do that; so can a program that puts a file's old time back after changing it (an encrypted container, by default): then keep this version. The copy on your Drive is not affected.",
        _ => "The disk could not read it, which a failing disk can do. The copy on your Drive is not affected.",
    }) + (finding.SavedOverBy is null ? string.Empty
        : " It has since been saved over, perhaps with the damage in it: Keep uploads it as it is now; Restore puts the Drive's copy back and moves this one to the Trash.");

    // --- Account

    /// <summary>
    /// Starts signing in and returns at once. The state shows the page to open as soon as Proton has given a
    /// sign-in code, and later the result.
    /// </summary>
    public Task BeginSignInAsync()
    {
        if (!_startEnded)
        {
            throw new ServiceException("DA Drive is still starting: if your desktop asks to unlock its keyring, unlock it. Then sign in, if you still need to.");
        }

        if (_backend is not null)
        {
            throw new ServiceException("Already signed in");
        }

        // No sign-in without the vault, so without the keyring that holds its key. (The Test Drive has no account and
        // keeps no secret: it never opens a vault.)
        if (_provider.Kind != "test" && _vault is null)
        {
            throw new ServiceException(_vaultKeyMissing ? VaultKeyMissingText : _problem ?? NeedsKeyringText);
        }

        var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        lock (_lock)
        {
            if (_signIn is not null)
            {
                cancel.Dispose();

                throw new ServiceException("A sign-in is already under way");
            }

            _signIn = cancel;
            _signInCancelled = false;
            _signInUrl = null;
            _signInError = null;
        }

        OnChanged();
        _ = SignInAsync(cancel);

        return Task.CompletedTask;
    }

    private async Task SignInAsync(CancellationTokenSource cancel)
    {
        SignInStart start;
        try
        {
            await SessionClosedAsync(cancel.Token).ConfigureAwait(false);
            start = await _provider.BeginSignInAsync(_vault, cancel.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var message = ex is OperationCanceledException ? null
                : ex is ServiceException or SignInException ? ex.Message
                : $"Signing in could not start: {Failures.Describe(ex)}";
            _logger.LogWarning("Signing in could not start: {ExceptionType}", ex.GetType().Name);
            EndSignIn(cancel, message);

            return;
        }

        lock (_lock)
        {
            if (_signIn == cancel)
            {
                _signInUrl = start.Url;
            }
        }

        OnChanged();
        await FinishSignInAsync(start.Completion, cancel).ConfigureAwait(false);
    }

    public void CancelSignIn()
    {
        var signIn = _signIn;
        if (signIn is not null)
        {
            _signInCancelled = true;
            signIn.Cancel();
        }
    }

    /// <summary>
    /// Signs out: syncing stops, the sync folders are forgotten (their files stay where they are, on both sides),
    /// and the stored session is removed.
    /// </summary>
    public Task SignOutAsync(CancellationToken cancellationToken) => SignOutAsync(forgetSetUp: false, cancellationToken);

    /// <summary>
    /// Signs out: the session, the DA Drive code, the keys of the encrypted folders, the change records and the
    /// journal go from this computer. The sync folders stay set up, with what DA Drive knows of what is synced in
    /// them, and go on when the same account signs in again: set up anew over the same files, every file would be
    /// taken for two. With <paramref name="forgetSetUp"/> they are taken off the list too, as signing out always did.
    /// </summary>
    public async Task SignOutAsync(bool forgetSetUp, CancellationToken cancellationToken)
    {
        var backend = _backend;
        if (backend is null)
        {
            return;
        }

        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_backend != backend)
            {
                return;
            }

            // No upload of the Drive page ends from here on, and one just ending is recorded, before the records are put
            // away (see StopAsync).
            using var ending = await backend.QuietUploadsAsync().ConfigureAwait(false);
            Unsubscribe(backend);
            await StopEnginesAsync().ConfigureAwait(false);

            // Signed out, nothing of the account is shown: folders with files on demand are unmounted (their stores
            // stay, for the same account to sign in again, as the files of a folder synced in full stay where they are).
            // They stayed mounted, with what had been downloaded readable through them.
            await UnmountAllAsync().ConfigureAwait(false);

            var kept = forgetSetUp ? 0 : _folders.Folders.Count(f => f.Archive is null);
            var archives = _folders.Folders.Where(f => f.Archive is not null).ToList();
            var forgetAll = forgetSetUp && archives.Count == 0;
            var storeKept = false;
            var storeMovedLater = false;
            if (forgetSetUp)
            {
                foreach (var folder in _folders.Folders.Where(f => f.Archive is null))
                {
                    if (!forgetAll)
                    {
                        Gate.ForgetFolder(folder.Id);
                        _records?.ForgetFolder(folder.Id);
                        _records?.ForgetStarted(folder.RemoteFolderId);
                    }

                    var forgotten = await ForgetFolderAsync(folder).ConfigureAwait(false);
                    storeKept |= forgotten == Forgotten.StoreKept;
                    storeMovedLater |= forgotten == Forgotten.Later && folder.OnDemand;
                }
            }

            // The code goes, as every secret does. Change records stay with the folders that stay, as what is synced in
            // them does: the folders do not sync again until the code is pasted again and the records go on where they
            // were (a change made on the Drive meanwhile is then held like any other), or the user says to sync without
            // them. Forgotten, as they were, a change made meanwhile was taken as found when they were joined again.
            var recordsWereOn = !forgetAll && (_folders.RecordsWereOn || _records is not null || _recordsKeptUnusable || RecordsKeptFor(backend));
            ForgetLeftovers(engineRecordsToo: forgetAll);
            if (forgetAll)
            {
                ForgetRecords();
            }
            else
            {
                KeepRecordsForNextSignIn(backend);
            }

            ForgetCodeKept();
            LetGoOfEncryptedFolders(forget: true);

            if (_foldersUnreadable && !_archiveListUnavailable && !_laterListUnavailable)
            {
                // Nothing of the account is kept, the list that could not be read included.
                try
                {
                    File.Delete(_paths.FoldersFile);
                    File.Delete(_paths.OnDemandFoldersFile);
                    _foldersUnreadable = false;
                    _foldersNotice = null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning("The list of sync folders that could not be read could not be deleted either ({ExceptionType})", ex.GetType().Name);
                }
            }

            SaveFolders(forgetAll ? SyncFolderList.Empty with { NextId = _folders.NextId } : _folders with
            {
                Folders = forgetSetUp ? archives : _folders.Folders,
                SignedOutSinceUtc = DateTime.UtcNow,
                RecordsWereOn = recordsWereOn,
            });

            lock (_lock)
            {
                _records = null;
                ClearRecordsRunState();
                _recordsKeptUnusable = false;
                _code = null;
                _codeProblem = null;
                _backend = null;
                _backendReady = false;
                _storage = null;
                _invitations = null;
                _invitationsRead = null;
                ResetTrashListing();
                _accountNotice = null;
                _folderProblems.Clear();
                _archiveCopiesGone.Clear();
                _signInError = kept == 0 ? null : (kept == 1
                    ? "Signed out. The sync folder is still set up here and is synced again when you sign in"
                    : $"Signed out. The {kept} sync folders are still set up here and are synced again when you sign in")
                    + (_folders.AccountName is { } whose ? $" to {whose}." : " to the same account.")
                    + (_folders.Folders.Any(f => f.Encrypted) ? " An encrypted folder needs your DA Drive code pasted again then (Account, DA Drive code)." : string.Empty);
                _activity.Clear();
                _heldBack.Clear();
                _failing.Forget();
                ForgetTransfers();

                _heldItems = null;
                _openFailures.Clear();
                _refusedMoves.Clear();
                ForgetDriveCheck();
                _restore?.Cancel.Cancel();
                _restore = null;
            }

            ForgetListings();

            if (forgetAll)
            {
                // The sync folders are forgotten, so what was held about them is too.
                Gate.Reset();
            }

            // What was held of the account's Drive items is gone from memory above: said to what saves it, whether the
            // folders stay or not. (Said only when they went, the saved list kept those items unless something else
            // happened to have it saved, and they were then shown again at the next start: a test of this failed on
            // one machine in a dozen runs.)
            _safety?.Changed();

            // Signing out needs the backend (it ends the session at Proton), so it goes before the backend is closed.
            try
            {
                if (!await _provider.SignOutAsync(backend, _vault, cancellationToken).ConfigureAwait(false))
                {
                    lock (_lock)
                    {
                        _signInError = "Signed out on this computer, but Proton did not confirm that the session has ended: it did not answer in time, or could not be reached. To be sure, end it in Proton's web settings (Security, Sessions).";
                    }
                }
            }
            finally
            {
                await backend.DisposeAsync().ConfigureAwait(false);
            }

            if (storeKept)
            {
                lock (_lock)
                {
                    _signInError = (_signInError ?? SignedOutText) + StoreKeptText;
                }
            }

            if (storeMovedLater)
            {
                // Not "could not be moved": it is moved, a moment from now (ForgetAfterStopAsync, which takes this
                // back when it has, or says that it could not). It said the files could not be moved back, and went
                // on saying so after they had been.
                lock (_lock)
                {
                    _signInError = (_signInError ?? SignedOutText) + StoreMovedLaterText;
                }
            }

            // Nothing of the account is kept: the journal (names and history) and its key, any download for a restore,
            // and the detailed log (names), which starts afresh if it is on.
            if (_journal is not null)
            {
                await _journal.DisposeAsync().ConfigureAwait(false);
                _journal = null;
            }

            ChangeJournal.Wipe(_paths.JournalDirectory);
            _vault?.Delete(ChangeJournal.KeyName);
            ApplyJournalSetting();
            ClearRestoreDownloads();
            ClearFolderDownloadRecords();
            Unfinished?.ForgetAll();
            _detailedLog?.Set(false);
            _detailedLog?.Set(_settings.DetailedLog);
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
        var (localProblem, _) = await CheckNewFolderWithinAsync(localPath, remoteFolderId, cancellationToken).ConfigureAwait(false);
        var problem = localProblem
            ?? await CheckDriveFolderOverlapAsync(remoteFolderId, cancellationToken).ConfigureAwait(false);
        if (problem is not null)
        {
            return new FolderPreview(problem, 0, false, 0);
        }

        int local;
        HashSet<string> localNames;
        try
        {
            // Within a limit, like the check above, and left to finish on its own past it: the folder may have stopped
            // answering since.
            local = await Task.Run(() => LocalTreeCounter.Count(localPath, PreviewCountLimit, asSyncRoot: true, cancellationToken), CancellationToken.None)
                .WaitAsync(LocalCheckLimit, cancellationToken).ConfigureAwait(false);

            // Names at the top of the local folder, to find those the Drive folder has too: Proton's engine takes two files of
            // the same name that it has not synced before for different files, however alike, and keeps both.
            localNames = await Task.Run(() => TopNames(localPath), CancellationToken.None)
                .WaitAsync(LocalCheckLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return new FolderPreview("That folder did not answer in time (is it on a network share that is gone?).", 0, false, 0);
        }

        // Counted as the items come, up to the limit and for a while at most: a large folder takes long to read whole.
        var remote = 0;
        var sameNames = 0;
        var capped = false;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(PreviewReadLimit);
        try
        {
            await foreach (var item in Browser().EnumerateAsync(remoteFolderId, limit.Token).ConfigureAwait(false))
            {
                if (localNames.Contains(item.Name))
                {
                    sameNames++;
                }

                if (++remote >= PreviewCountLimit)
                {
                    capped = true;
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (remote == 0)
            {
                return new FolderPreview("The Drive folder could not be read in time", local, local >= PreviewCountLimit, 0);
            }

            capped = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new FolderPreview("The Drive folder could not be read", local, local >= PreviewCountLimit, 0);
        }

        return new FolderPreview(null, local, local >= PreviewCountLimit, remote, capped, sameNames);
    }

    /// <summary>The names at the top of a local folder, up to the preview's limit.</summary>
    private static HashSet<string> TopNames(string path)
    {
        try
        {
            return [.. new DirectoryInfo(path).EnumerateFileSystemInfos().Take(PreviewCountLimit).Select(i => i.Name)];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <param name="archive">For an archive (made by <see cref="ArchiveFolderAsync"/>): what is kept of it beside the folder.</param>
    public async Task<FolderInfo> AddFolderAsync(string localPath, string remoteFolderId, string remoteFolderName, CancellationToken cancellationToken, SyncArchive? archive = null, string? exclusions = null)
    {
        if (remoteFolderId == Methods.Computers) throw new ServiceException("Choose a folder inside a computer.");
        exclusions = FolderRules.Normalize(exclusions);
        ThrowIfOtherAccount();
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_foldersUnreadable)
            {
                throw new ServiceException("The list of sync folders could not be read, and adding one would write over it. Restart DA Drive to try reading it again.");
            }

            // Every question to the Drive within one limit, well inside what the app waits.
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(DriveChecksLimit);
            var (localProblem, root) = await CheckNewFolderWithinAsync(localPath, remoteFolderId, cancellationToken).ConfigureAwait(false);
            var problem = localProblem
                ?? await CheckDriveFolderOverlapAsync(remoteFolderId, budget.Token).ConfigureAwait(false)
                ?? await EncryptedProblemOfPlainAddAsync(remoteFolderId, budget.Token).ConfigureAwait(false);
            if (problem is not null)
            {
                throw new ServiceException(problem);
            }

            // The folder itself is read, not what is in it: a large folder takes long to read whole.
            try
            {
                await Browser().AncestryAsync(remoteFolderId, budget.Token).WaitAsync(BrowserCallLimit, budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ServiceException("The Drive did not answer in time. Try again.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new ServiceException("The Drive folder could not be found");
            }

            // Given up meanwhile (Cancel in the wizard): nothing is saved.
            cancellationToken.ThrowIfCancellationRequested();
            var id = FirstUnusedFolderId(_folders.NextId);
            var folder = new SyncFolder(id, Path.TrimEndingDirectorySeparator(Path.GetFullPath(localPath)), root.FolderId, remoteFolderId, remoteFolderName, LocalFileSystemId: root.FileSystemId, Archive: archive, Exclusions: exclusions, ComputerShare: ComputerShare(remoteFolderId), ComputerRoot: ComputerRoot(remoteFolderId));
            SaveFolders(_folders with { NextId = id + 1, Folders = [.. _folders.Folders, folder], AccountId = _backend!.AccountId, AccountName = _backend.AccountName });
            _foldersNotice = null;
            StartRecordsForNewFolder(folder);

            return await StartNewFolderAsync(folder, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _changes.Release();
        }
    }

    /// <summary>
    /// Why the Drive folder cannot be synced alongside those that are, if it cannot: it is inside one of them, or one of
    /// them is inside it. Two engines would then sync the same items to two places on this computer, and a removal
    /// seen by one would come back to the other as a removal on the Drive.
    /// </summary>
    private async Task<string?> CheckDriveFolderOverlapAsync(string remoteFolderId, CancellationToken cancellationToken)
    {
        var others = _folders.Folders;
        if (others.Count == 0)
        {
            return null;
        }

        // All of it within one limit, well inside what the app waits: one folder after another, each with a limit of
        // its own, could take longer than the app waits, and the app would say it failed while it went on.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(DriveChecksLimit);
        try
        {
            return await CheckDriveFolderOverlapWithinAsync(remoteFolderId, others, budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return "The Drive did not answer in time. Try again.";
        }
    }

    private async Task<string?> CheckDriveFolderOverlapWithinAsync(string remoteFolderId, IReadOnlyList<SyncFolder> others, CancellationToken cancellationToken)
    {

        try
        {
            var browser = Browser();
            var above = await browser.AncestryAsync(remoteFolderId, cancellationToken).WaitAsync(BrowserCallLimit, cancellationToken).ConfigureAwait(false);
            foreach (var other in others)
            {
                if (above.Contains(other.RemoteFolderId))
                {
                    return $"That Drive folder is inside one that is already synced, with {other.LocalPath}.";
                }

                // Of one that is in the trash, where it was: put back, it is there again, and syncs again. One deleted for
                // good is nowhere.
                var otherAbove = await browser.AncestryThroughTrashAsync(other.RemoteFolderId, cancellationToken).WaitAsync(BrowserCallLimit, cancellationToken).ConfigureAwait(false);
                if (otherAbove.Contains(remoteFolderId))
                {
                    return $"That Drive folder holds one that is already synced, with {other.LocalPath}.";
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Whether the Drive folder overlaps a synced one could not be checked: {ExceptionType}", ex.GetType().Name);

            return "Whether that Drive folder overlaps one that is already synced could not be checked. Try again.";
        }

        return null;
    }

    /// <summary>Stops syncing a folder and forgets it. Its files stay where they are, here and on the Drive.</summary>
    /// <param name="keepFetched">For a folder with files on demand: what was downloaded stays, as ordinary files where it was shown.</param>
    public async Task RemoveFolderAsync(int folderId, CancellationToken cancellationToken, bool keepFetched = true)
    {
        ThrowIfOtherAccount();
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RemoveFolderHeldAsync(folderId, keepFetched).ConfigureAwait(false);
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>
    /// For a folder that was just added, when the app gave the request up while it was starting ("Cancel" in the
    /// add-folder wizard, pressed during "Start syncing"): the start is waited for, briefly, or ended, and the folder
    /// is taken off the list again, so that Cancel means the folder was not added. Its files, here and on the Drive,
    /// are as they were. Called holding <see cref="_changes"/>.
    /// </summary>
    /// <returns>Never: it throws, as a request given up does.</returns>
    private async Task<FolderInfo> StartNewFolderAsync(SyncFolder folder, CancellationToken requestToken)
    {
        // Saved: it starts, whether the app that asked is still waiting or not. Unless the app says it no longer wants it.
        var starting = StartEngineAsync(folder, _stopping.Token);
        try
        {
            await starting.WaitAsync(requestToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (requestToken.IsCancellationRequested && !_stopping.IsCancellationRequested)
        {
            _logger.LogInformation("Adding sync folder {FolderId} was given up while it was starting: it is taken off the list again", folder.Id);
            CancelStart(folder.Id);
            try
            {
                await starting.WaitAsync(EngineStopLimit).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                // Ended, or still on its way out: the removal below deals with either.
            }

            try
            {
                await RemoveFolderHeldAsync(folder.Id).ConfigureAwait(false);
            }
            catch (ServiceException)
            {
                // Its engine has not stopped yet: taken off the list once it has, and not started again meanwhile.
                lock (_lock)
                {
                    _removeWhenStopped.Add(folder.Id);
                    _folderProblems[folder.Id] = (RemovedWhenStoppedText, Missing: false);
                }

                _logger.LogInformation("Sync folder {FolderId} is taken off the list once its engine has stopped", folder.Id);
            }

            OnChanged();

            throw;
        }

        OnChanged();

        // An archive is listed apart from the sync folders.
        var state = GetState();

        return state.Folders.Concat(state.Archives ?? []).Single(f => f.Id == folder.Id);
    }

    /// <summary>Takes a folder off the list and forgets what was kept for it. Called holding <see cref="_changes"/>.</summary>
    private async Task RemoveFolderHeldAsync(int folderId, bool keepFetched = true)
    {
        // Asked for before the list of sync folders was read (the service takes requests a moment before that), or
        // for a number that is no folder's: nothing is done. It wrote the list as it was just then, which was empty:
        // the start then took the empty list for the whole of it, and every encrypted folder's key went from the vault.
        if (!_startEnded || !_folders.Folders.Any(f => f.Id == folderId))
        {
            throw new ServiceException(_startEnded ? "No such sync folder" : "DA Drive is still starting. Try again in a moment.");
        }

        await EndRestoreOfRemovedFolderAsync(folderId).ConfigureAwait(false);
        await StopEarlierCopyWorkAsync(folderId).ConfigureAwait(false);
        {
            var stopped = await StopEngineAsync(folderId).ConfigureAwait(false);
            lock (_lock)
            {
                stopped &= !IsStillStopping(folderId);
            }

            if (!stopped)
            {
                // Its records are not deleted under an engine still using them, nor the folder taken from the list the
                // removal gate checks.
                throw new ServiceException("Syncing this folder has not stopped yet. Try removing it again in a moment.");
            }

            var removed = _folders.Folders.SingleOrDefault(f => f.Id == folderId);
            if (removed is { OnDemand: true })
            {
                bool wasMounted;
                lock (_lock)
                {
                    wasMounted = _mounts.ContainsKey(folderId);
                }

                // Unmounted, and what was downloaded kept, before the folder leaves the list: should it not unmount, it stays.
                try
                {
                    await LetGoOfOnDemandAsync(removed, keepFetched).ConfigureAwait(false);
                }
                catch (ServiceException) when (_folders.Folders.FirstOrDefault(f => f.Id == folderId) is { Removing: null } asItWas && !_stopping.IsCancellationRequested)
                {
                    // Refused before anything of it was touched: the folder is as it was, and goes on as it did (it
                    // was left stopped and unmounted until DA Drive was started again).
                    if (!asItWas.Paused)
                    {
                        await StartEngineAsync(asItWas, _stopping.Token).ConfigureAwait(false);
                    }
                    else if (wasMounted)
                    {
                        QueueMount(asItWas);
                    }

                    throw;
                }
            }

            SaveFolders(_folders with { Folders = [.. _folders.Folders.Where(f => f.Id != folderId)] });
            lock (_lock)
            {
                if (removed?.Archive is { OwnCode: true })
                {
                    ClearPrivateActivity(folderId);
                }

                _removeWhenStopped.Remove(folderId);
            }

            // A folder whose engine start has not come back from its disk can be removed all the same (the disk may
            // never answer). Its records are then deleted when the start does come back, not under it.
            bool stillStarting;
            lock (_lock)
            {
                stillStarting = _stillStarting.TryGetValue(folderId, out var starting) && !starting.IsCompleted;
            }

            if (!stillStarting)
            {
                DeleteEngineState(folderId);
            }

            Gate.ForgetFolder(folderId);
            if (removed is not null)
            {
                ForgetEncryptedFolder(removed);
            }

            if (_records is { } records && removed is not null)
            {
                records.ForgetFolder(folderId);
                records.ForgetStarted(removed.RemoteFolderId);
                lock (_lock)
                {
                    _recordsLearning.Remove(folderId);
                }

                ClearStartingProblemIfNoneWaits(records);
            }
        }
    }

    public async Task SetFolderPausedAsync(int folderId, bool paused, CancellationToken cancellationToken)
    {
        ThrowIfOtherAccount();
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var folder = _folders.Folders.SingleOrDefault(f => f.Id == folderId) ?? throw new ServiceException("No such sync folder");
            if (folder.Paused == paused)
            {
                return;
            }

            var updated = folder with { Paused = paused, PausedSinceUtc = paused ? DateTime.UtcNow : null };
            SaveFolders(_folders with { Folders = [.. _folders.Folders.Select(f => f.Id == folderId ? updated : f)] });

            if (paused)
            {
                await StopEarlierCopyWorkAsync(folderId).ConfigureAwait(false);
                await StopEngineAsync(folderId).ConfigureAwait(false);
            }
            else
            {
                // Saved as resumed: it starts, whether the app that asked is still waiting or not.
                await StartEngineAsync(updated, _stopping.Token).ConfigureAwait(false);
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

    /// <summary>
    /// Has the held Drive items read again, in the background: an item held for a cause that has passed (a key since
    /// listed, a clock since set right) then syncs, and leaves the list.
    /// </summary>
    public void RecheckHeldItems() => _ = RecheckHeldItemsAsync(_stopping.Token);

    /// <summary>
    /// The same, on the user's own word ("check again"): someone not proven an editor so far is looked for anew, not
    /// only after the wait since the last look that did not prove them.
    /// </summary>
    public void RecheckHeldItemsOnUsersWord()
    {
        _backend?.LookForEditorsAgain();
        RecheckHeldItems();
    }

    private async Task RecheckHeldItemsAsync(CancellationToken cancellationToken)
    {
        var backend = _backend;
        if (backend is null || !_backendReady || SyncWaits || backend.HeldItems.Count == 0)
        {
            return;
        }

        try
        {
            await backend.RecheckHeldItemsAsync(cancellationToken).WaitAsync(RecheckLimit, cancellationToken).ConfigureAwait(false);
            SyncNow();

            // And once more when the engine is sure to read the change feed again (see ReleaseAsync).
            LookSoon();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("The held items could not be read again: {ExceptionType}", ex.GetType().Name);
        }
    }

    /// <summary>
    /// Takes a held item as it is, on the user's word: a file's version for its current one when they put it back
    /// themselves (a version restored on the web), or an item whose signatures do not check out when they know where it
    /// came from (an old upload, or one signed with a key they no longer have), exactly as it is now. The item is read
    /// again, in the background, and syncs as any change if nothing else holds it (for a version put back: the version here
    /// is replaced with that one, and the one replaced goes to the Trash). Answers at once.
    /// </summary>
    public void AcceptHeldDriveItem(string id)
    {
        var backend = _backend;
        if (backend is null || !_backendReady)
        {
            throw new ServiceException("Not signed in to Proton");
        }

        if (!backend.AcceptEarlierVersion(id) && !backend.AcceptUnverified(id))
        {
            throw new ServiceException("That item is not held for something you can accept. Look at the list again.");
        }

        lock (_lock)
        {
            _heldItems = (backend.AccountId, backend.HeldItems, backend.AcceptedParts);
        }

        _safety?.Changed();
        _ = RecheckAcceptedAsync(backend, id, _stopping.Token);
    }

    private async Task RecheckAcceptedAsync(IDriveBackend backend, string id, CancellationToken cancellationToken)
    {
        try
        {
            await backend.RecheckHeldItemAsync(id, cancellationToken).WaitAsync(RecheckLimit, cancellationToken).ConfigureAwait(false);
            SyncNow();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Read again with the others, every hour, or when the user asks.
            _logger.LogInformation("The accepted item could not be read again: {ExceptionType}", ex.GetType().Name);
        }
    }

    private async Task RecheckHeldItemsRegularlyAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(RecheckInterval, _stopping.Token).ConfigureAwait(false);
                await RecheckHeldItemsAsync(_stopping.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    // --- Held removals

    public void ConfirmFolderRemoval(string remoteFolderId)
    {
        if (!Gate.ConfirmRemoval(remoteFolderId))
        {
            OnChanged();

            throw new ServiceException("That folder is no longer waiting for an answer");
        }

        SyncNow();
        OnChanged();
    }

    /// <summary>The user's "keep it on the Drive" for a held folder: it stays, and is not asked about again.</summary>
    public void DeclineFolderRemoval(string remoteFolderId)
    {
        if (!Gate.DeclineFolderRemoval(remoteFolderId))
        {
            OnChanged();

            throw new ServiceException("That folder is no longer waiting for an answer");
        }

        OnChanged();
    }

    /// <summary>The user's "keep them" for the mass removal they were shown: those stay, without asking again.</summary>
    /// <param name="shown">What stood for what was shown; refused if what is held is no longer that.</param>
    public void DeclineMassRemoval(string direction, int folderId, int items, string? shown = null)
    {
        if (!Enum.TryParse<RemovalDirection>(direction, out var parsed))
        {
            throw new ServiceException("Unknown direction");
        }

        var declined = Gate.DeclineMassRemoval(parsed, folderId, items, shown);
        OnChanged();
        ThrowIfHeldChanged(declined, parsed, folderId, shown);
    }

    /// <summary>What an answer says when what is held changed while the question was open.</summary>
    internal const string HeldChangedText = "What is held changed while the question was open, so nothing was done. Look at it again.";

    private void ThrowIfHeldChanged(int answered, RemovalDirection direction, int folderId, string? shown)
    {
        if (answered == 0 && shown is not null && Gate.HeldMassRemovals.Any(h => h.Direction == direction && h.FolderId == folderId))
        {
            throw new ServiceException(HeldChangedText);
        }
    }

    /// <summary>What the user said no to in a sync folder is asked about again.</summary>
    public void AskAgain(int folderId)
    {
        Gate.AskAgain(folderId);
        OnChanged();
    }

    /// <summary>
    /// The user's "go ahead" for the mass removal they were shown: those held items in that sync folder go ahead, and only
    /// if they are still what is held (else nothing goes, and the user is asked again). Anything held since waits for
    /// its own answer.
    /// </summary>
    /// <param name="shown">What stood for what was shown (<see cref="HeldMassRemovalInfo.Shown"/>); null for a count only.</param>
    public void ConfirmMassRemoval(string direction, int folderId, int items, string? shown = null)
    {
        if (!Enum.TryParse<RemovalDirection>(direction, out var parsed))
        {
            throw new ServiceException("Unknown direction");
        }

        var released = Gate.ConfirmMassRemoval(parsed, folderId, items, shown);
        if (released > 0)
        {
            SyncNow();
        }

        OnChanged();
        ThrowIfHeldChanged(released, parsed, folderId, shown);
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
                DetailedLog = requested.DetailedLog,
                CacheGiB = requested.CacheGiB,
                SealedCache = requested.SealedCache,
                UploadKiB = requested.UploadKiB,
                DownloadKiB = requested.DownloadKiB,
                DamageCheckDays = requested.DamageCheckDays,
                FasterDamageCheck = requested.FasterDamageCheck,
                CheckEditorRoles = requested.CheckEditorRoles,
                InvitationNotices = requested.InvitationNotices,
                AllowedPrograms = requested.AllowedPrograms ?? _settings.AllowedPrograms,
                BlockedPrograms = requested.BlockedPrograms ?? _settings.BlockedPrograms,
            }.Validated();

            JsonFile.Write(_paths.SettingsFile, settings);
            _settingsNotice = null;
            var journalWasOn = _settings.JournalEnabled;
            var clearCache = _settings.SealedCache && !settings.SealedCache;
            var cacheBudgetChanged = _settings.CacheGiB != settings.CacheGiB;
            _settings = settings;
            if (cacheBudgetChanged && settings.CacheGiB > 0)
            {
                lock (_lock)
                {
                    foreach (var store in _stores.Values) store.CacheChanged();
                }
            }
            if (clearCache)
            {
                try { if (_vault is { } cacheVault) SealedCache.Clear(cacheVault); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _settingsNotice = "The encrypted cache is off, but some old cache files could not be removed.";
                }
            }
            Gate.SetBrakeOptions(BrakeOptions(settings));
            _detailedLog?.Set(settings.DetailedLog);
            if (_backend is { } signedIn)
            {
                signedIn.CheckEditorRoles = settings.CheckEditorRoles;
                if (signedIn is ProtonDriveBackend proton) proton.SetTransferRates(settings.UploadKiB, settings.DownloadKiB);
            }

            if (journalWasOn && !settings.JournalEnabled && _journal is not null)
            {
                var journal = _journal;
                _journal = null;
                await journal.DisposeAsync().ConfigureAwait(false);
            }

            ApplyJournalSetting();
            if (!journalWasOn && _journal is not null)
            {
                // Turned on: it reads every sync folder through once, to know each whole from now.
                HistoryStartingPoint = Task.Run(RecordHistoryStartingPointAsync);
            }
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>
    /// Run for each folder once it has stopped for "Delete checksum records", before anything of it is deleted: a test
    /// puts damage found during the stop here. This service's only; null otherwise.
    /// </summary>
    internal Func<int, Task>? AfterStopForWipe { get; set; }

    public async Task WipeDamageRecordsAsync(CancellationToken cancellationToken)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfOtherAccount();
            if (_backend is null || (_vault is null && _backend.Kind != "test"))
            {
                throw new ServiceException("Sign in and unlock the keyring to delete the damage check records.");
            }

            foreach (var folder in _folders.Folders)
            {
                bool running;
                lock (_lock)
                {
                    if (_damaged.Count != 0 || _restoring.Count != 0)
                    {
                        throw new ServiceException("Resolve the damaged files first. Their checksums are needed for recovery.");
                    }
                    running = _engines.ContainsKey(folder.Id);
                }

                if (running && !await StopEngineAsync(folder.Id).ConfigureAwait(false))
                {
                    throw new ServiceException("A sync folder is still stopping. Try again when it has finished.");
                }

                try
                {
                    if (AfterStopForWipe is { } stopped)
                    {
                        await stopped(folder.Id).ConfigureAwait(false);
                    }

                    // Asked again now that the folder's check has stopped: one under way may have found damage after the
                    // question above, and the record of what that file held is what restores it.
                    lock (_lock)
                    {
                        if (_damaged.Count != 0 || _restoring.Count != 0)
                        {
                            throw new ServiceException("Damage was found while the records were being deleted. Resolve the damaged files first: their checksums are needed for recovery.");
                        }
                    }

                    ContentRecords.Delete(_vault, folder.Id);
                }
                finally
                {
                    if (running)
                    {
                        await StartEngineAsync(folder, _stopping.Token).ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            _changes.Release();
            OnChanged();
        }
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
            if (_journal is not null)
            {
                // Started afresh: it reads every sync folder through once, to know each whole from now.
                HistoryStartingPoint = Task.Run(RecordHistoryStartingPointAsync);
            }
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
        if (_backend is { } backend && folderId == backend.RootFolderId)
        {
            await MarkTopFoldersAsync(backend.Browser, [.. items.Where(i => i.IsFolder && !i.Held).Select(i => i.Id)], cancellationToken).ConfigureAwait(false);
        }

        // Photos as Proton lists them, newest first; a folder's items by name.
        return (Backend.ProtonAccount.ProtonPhotos.Owns(folderId) ? (IEnumerable<DriveItem>)items : items.OrderByDescending(i => i.IsFolder).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase))
            .Select(i => InfoOf(i))
            .ToList();
    }

    /// <summary>
    /// Nothing made, named or moved from the Drive page has the name of an encrypted folder's header file. A file of
    /// that name in a plain folder has every computer that syncs the folder take it for an encrypted one and stop
    /// syncing it, and the Drive page then finds the folder locked, so the file cannot be taken away from DA Drive
    /// again. Sync refuses the name where it uploads (the guard); the Drive page did not.
    /// </summary>
    private static void ThrowIfHeaderName(string? name)
    {
        if (string.Equals(name, DADrive.Encryption.FolderHeader.FileName, StringComparison.Ordinal))
        {
            throw new ServiceException($"\"{DADrive.Encryption.FolderHeader.FileName}\" is the name of the file that marks an encrypted folder: nothing else can have it on the Drive. Give the item another name.");
        }
    }

    public Task<string> CreateDriveFolderAsync(string parentId, string name, CancellationToken cancellationToken)
    {
        ThrowIfBadName(name);
        ThrowIfHeaderName(name);
        ThrowIfClockHeld();

        return CreateAsync();

        async Task<string> CreateAsync()
        {
            var made = await Changing(b => b.CreateFolderAsync(parentId, name, cancellationToken), cancellationToken).ConfigureAwait(false);

            // Made plain at the top here: known plain on this computer, and not asked about.
            if (_backend is { Kind: "proton" } backend && parentId == backend.RootFolderId)
            {
                TopAnswers.Set(made, encrypted: false, "made");
            }

            return made;
        }
    }

    public Task RenameDriveItemAsync(string id, string newName, CancellationToken cancellationToken)
    {
        ThrowIfBadName(newName);
        ThrowIfHeaderName(newName);
        ThrowIfClockHeld();

        return Changing(async b => { await b.RenameAsync(id, newName, cancellationToken).ConfigureAwait(false); return 0; }, cancellationToken);
    }

    /// <param name="isFolder">Whether the item is a folder, as the Drive page has it; null if not said.</param>
    public async Task MoveDriveItemAsync(string id, string newParentId, CancellationToken cancellationToken, bool? isFolder = null)
    {
        // A move signs the name anew, under the new folder.
        ThrowIfClockHeld();
        var destinationAbove = await AboveOutOfTrashAsync(newParentId, cancellationToken).ConfigureAwait(false);
        await ThrowIfOutOfItsSyncFolderAsync(id, newParentId, destinationAbove, cancellationToken).ConfigureAwait(false);
        if (IsEncryptedFolderOnDrive(id) && newParentId != DriveRoot())
        {
            throw new ServiceException("An encrypted folder stays at the top of your Drive: below another folder it would not be synced by any of your computers.");
        }

        // One that has the header's name already (put there in the web app) is not carried into another folder. (An
        // item that cannot be read or verified is refused here, and says so.)
        ThrowIfHeaderName(await Browse(b => b.NameOfAsync(id, cancellationToken), cancellationToken).ConfigureAwait(false));

        if (newParentId != DriveRoot() && isFolder != false && _backend is { Kind: "proton" } backend && _backendReady)
        {
            // Whatever folder is moved below another is asked about first, afresh: an encrypted folder that this
            // computer has never opened is one all the same. A question that is not answered stops the move (third
            // review, E5: it went ahead, and the folder then stopped syncing on every computer until moved back).
            await ThrowIfMaybeEncryptedFolderAsync(backend.Browser, id, cancellationToken).ConfigureAwait(false);
        }
        await Changing(async b => { await b.MoveAsync(id, newParentId, cancellationToken).ConfigureAwait(false); return 0; }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The folder an item is to be moved into, and the folders above it up to the top of the Drive, each read as it is
    /// now. Nothing is moved into a folder that is in the Drive's trash, or below one that is: a folder in the trash
    /// is deleted for good with all that is in it, by when the folder went there, so what was moved into it would not
    /// have waited its own three days (<see cref="TrashRules.DeleteForGoodAfter"/>). A folder in the trash is not
    /// read here (Proton's sync client gives only what is in use), so a line of folders that cannot be read to its
    /// top refuses the move, whatever the reason.
    /// </summary>
    private async Task<IReadOnlyList<string>> AboveOutOfTrashAsync(string folderId, CancellationToken cancellationToken)
    {
        try
        {
            return await Browser().AncestryAsync(folderId, cancellationToken).WaitAsync(BrowserCallLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("The folders above where an item was to be moved could not be read: {ExceptionType}", ex.GetType().Name);

            throw new ServiceException("The folder to move it into could not be read up to the top of your Drive: it, or a folder above it, may be in the trash, and nothing is moved into the trash this way. It was not moved. If the folder is where it should be, try again in a moment.");
        }
    }

    /// <summary>
    /// An item in a sync folder is moved on the Drive page only within that sync folder (the owner, 2026-12-05). Moved
    /// out on the Drive, it is no longer synced: removed from this computer, to the Trash, and kept on the Drive. That
    /// read as a bug ("it never came down, and the original went to the Trash"), and a move never means it. A sync
    /// folder itself may be moved (an encrypted one back to the top of the Drive, as its card says when it was moved
    /// away), but not into another sync folder. Something not in a sync folder moves anywhere.
    /// </summary>
    /// <param name="destinationAbove">The folder the item goes into and the folders above it (<see cref="AboveOutOfTrashAsync"/>).</param>
    private async Task ThrowIfOutOfItsSyncFolderAsync(string id, string newParentId, IReadOnlyList<string> destinationAbove, CancellationToken cancellationToken)
    {
        Dictionary<string, string> synced;
        lock (_lock)
        {
            synced = _folders.Folders.GroupBy(f => f.RemoteFolderId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().LocalPath, StringComparer.Ordinal);
        }

        if (synced.Count == 0)
        {
            return;
        }

        IReadOnlyList<string> itemAbove;
        try
        {
            var browser = Browser();
            itemAbove = await browser.AncestryAsync(id, cancellationToken).WaitAsync(BrowserCallLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Whether a move leaves a sync folder could not be checked: {ExceptionType}", ex.GetType().Name);

            throw new ServiceException("Whether this would move the item out of its sync folder could not be checked, so it was not moved. Try again in a moment.");
        }

        // The item comes first in its own line of folders, the folder it goes into first in the other.
        var to = destinationAbove.FirstOrDefault(synced.ContainsKey);
        if (synced.TryGetValue(id, out var itself))
        {
            if (to is not null)
            {
                throw new ServiceException($"That Drive folder is synced with {itself} on this computer: it is not moved into another sync folder ({synced[to]}).");
            }

            return;
        }

        var from = itemAbove.Skip(1).FirstOrDefault(synced.ContainsKey);
        if (from is not null && !string.Equals(from, to, StringComparison.Ordinal))
        {
            throw new ServiceException($"It is in a sync folder ({synced[from]}), and is moved only within that folder. Moved out of it on the Drive, it would be removed from this computer.");
        }
    }

    public async Task TrashDriveItemAsync(string id, CancellationToken cancellationToken)
    {
        // What a sync folder here is synced with is not thrown away with one click on the Drive page: the folder
        // would stop syncing, with its files left here and their copies in the trash.
        if (_folders.Folders.FirstOrDefault(f => f.RemoteFolderId == id) is { } synced)
        {
            throw new ServiceException(synced.Archive is not null
                ? $"That Drive folder is the archive of {synced.LocalPath} on this computer. To throw it away, take it off the list of archives first (Archive page)."
                : $"That Drive folder is synced with {synced.LocalPath} on this computer. To throw it away, take the folder off the list of sync folders first (Folders page).");
        }

        await ThrowIfHoldsSyncFolderAsync(id, cancellationToken).ConfigureAwait(false);
        await Changing(async b => { await b.TrashAsync(id, cancellationToken).ConfigureAwait(false); return 0; }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// What says whether a path may be uploaded: a regular file. A test that needs a file whose reading never answers
    /// (as on a share that is gone) has only a pipe to stand in for it, and sets this aside for that.
    /// </summary>
    internal Func<string, bool> UploadsOnlyFiles { get; set; } = IsRegularFile;

    /// <summary>Whether a path names a regular file (through a link to one, too). Looked at without opening it for reading.</summary>
    internal static bool IsRegularFile(string path)
    {
        try
        {
            using var fd = DADrive.Sync.Linux.FileSystem.LinuxFs.Open(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, path, DADrive.Sync.Linux.Interop.Libc.O_PATH, "open");

            return DADrive.Sync.Linux.FileSystem.LinuxFs.Describe(fd).Kind == DADrive.Sync.Linux.FileSystem.NodeKind.File;
        }
        catch (IOException)
        {
            // Not to be looked at: the upload says why when it tries to read it.
            return true;
        }
    }

    /// <summary>
    /// Whether a path names a regular file, and which file it is (its device and inode number). A path the user gave
    /// is followed through a link to the file; a name found in a folder is not.
    /// </summary>
    private static bool IsRegularFile(string path, bool followLink, out (ulong Device, ulong Inode) file)
    {
        using var fd = LinuxFs.Open(
            Libc.AT_FDCWD,
            path,
            Libc.O_PATH | (followLink ? 0 : Libc.O_NOFOLLOW),
            "open");
        var raw = LinuxFs.StatRaw(fd);
        file = (raw.Device, raw.Inode);

        return (raw.Mode & Libc.S_IFMT) == Libc.S_IFREG;
    }

    /// <summary>Starts an upload; its progress shows in the state's transfers.</summary>
    public int StartUploadSharedVersion(string path, string id, DrivePlace? place = null)
    {
        ThrowIfClockHeld();
        if (!ProtonDriveBrowser.IsSharedWithMe(id)) throw new ServiceException("Choose a file shared with you.");
        var browser = Browser();
        // A file shared with you keeps its owner's history, under the owner's plan, which is not known here: not guarded
        // (see ThrowIfRestoreWouldEmptyHistoryAsync).
        return StartTransfer(Path.GetFileName(path), TransferDirection.Upload,
            (progress, ct) => browser.UploadNewVersionAsync(id, path, progress, ct), interactive: true,
            activity: new(Path.GetDirectoryName(path), place, NewVersion: true));
    }

    public int StartUpload(string localPath, string parentId, DrivePlace? place = null)
    {
        ThrowIfClockHeld();
        var browser = Browser();

        // The file is looked at by the transfer, not here: it may be on a share that does not answer, and the app is
        // waiting for this call to return. A file that is not there shows as a transfer that failed.
        return StartTransfer(Path.GetFileName(localPath), TransferDirection.Upload, (progress, ct) =>
        {
            if (ProtonDriveBrowser.IsSharedWithMe(parentId))
            {
                ThrowIfHeaderName(Path.GetFileName(localPath));
                return browser.UploadAsync(localPath, parentId, progress, ct);
            }
            if (!File.Exists(localPath))
            {
                throw new ServiceException("The file to upload is not there");
            }

            // A file dialog also offers what is not a file: a device (which never ends, as /dev/zero), a pipe (which
            // waits for someone to write to it), a socket. Seen on a real account: such an upload ran until stopped.
            if (!UploadsOnlyFiles(localPath))
            {
                throw new ServiceException("Only a file can be uploaded: this is a device, a pipe or another special file.");
            }

            ThrowIfHeaderName(Path.GetFileName(localPath));

            return browser.UploadAsync(localPath, parentId, progress, ct);
        }, interactive: true, activity: new(Path.GetDirectoryName(localPath), place));
    }

    /// <summary>How long the request for a folder upload waits for that folder to be opened: one that is there answers in far less.</summary>
    private static readonly TimeSpan UploadFolderOpenWait = TimeSpan.FromSeconds(2);

    /// <summary>What opens the folder of a folder upload. A test has nothing else to stand in for a share that does not answer.</summary>
    internal Func<string, SafeFd> OpensUploadFolder { get; set; } = FolderUpload.OpenFolder;

    /// <summary>What each folder upload on the list was asked for, and what it found, by its transfer: what resuming it goes on with. Under <see cref="_lock"/>.</summary>
    private readonly Dictionary<int, FolderUpload.Asked> _folderUploads = [];

    /// <summary>
    /// Starts the upload of a folder of this computer with everything below it into a folder of the Drive, as one
    /// transfer (see <see cref="FolderUpload"/>). Nothing on the Drive is written over, and nothing goes into a folder of
    /// the same name that is there already: the transfer fails, saying so, and <see cref="ResumeTransfer"/> is how the
    /// user says to add to it.
    /// </summary>
    public int StartUploadFolder(string localFolder, string parentId, DrivePlace? place = null)
    {
        if (!Path.IsPathRooted(localFolder) || Path.GetFileName(Path.TrimEndingDirectorySeparator(localFolder)) is not { Length: > 0 } name)
        {
            throw new ServiceException("Choose a folder to upload.");
        }

        return StartUploadFolder(new FolderUpload.Asked(localFolder, name, parentId, place));
    }

    private int StartUploadFolder(FolderUpload.Asked asked)
    {
        ThrowIfClockHeld();

        void CheckName(string given)
        {
            ThrowIfBadName(given);
            ThrowIfHeaderName(given);
        }

        CheckName(asked.Name);
        var browser = Browser();
        var folder = new FolderUpload(
            asked,
            browser,
            async (into, made, ct) =>
            {
                // The folder itself as New folder makes it (at the top of the Drive it is then known here to be plain).
                // Those in it too, but for the error, which the upload is to see as it is and not in words.
                if (into == asked.ParentId)
                {
                    return await CreateDriveFolderAsync(into, made, ct).ConfigureAwait(false);
                }

                ThrowIfClockHeld();
                var id = await browser.CreateFolderAsync(into, made, ct).WaitAsync(BrowserCallLimit, ct).ConfigureAwait(false);
                _backend?.ChangedHere();
                LookSoon();

                return id;
            },
            (content, path, into, progress, ct) =>
            {
                // Looked at for each file: an upload of many takes long enough for the clock to be found wrong meanwhile.
                ThrowIfClockHeld();

                return browser.UploadOpenFileAsync(content, path, Path.GetFileName(path), into, progress, ct);
            },
            CheckName,
            () => UploadsMoved,
            UploadMoved,
            new FolderUpload.Limits(LocalCheckLimit, ListingStallLimit, UploadStallLimit),
            OpensUploadFolder);

        // Opened now, as it is the one chosen now, and looked through by the transfer, when its turn comes. Nor is the
        // opening waited for to its end: the folder may be on a share that does not answer (see StartUpload).
        folder.Open(UploadFolderOpenWait);

        var over = new CancellationTokenSource();
        var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transfer = StartTransfer(
            asked.Name,
            TransferDirection.Upload,
            async (progress, ct) =>
            {
                var line = await started.Task.ConfigureAwait(false);
                await folder.RunAsync(
                    doing => UpdateTransfer(line, t => t.Status == ActivityStatus.InProgress ? t with { Doing = doing } : t),
                    howFar => UpdateTransfer(line, t => t.Status == ActivityStatus.InProgress ? t with { Doing = null, Folder = howFar } : t),
                    progress,
                    ct).ConfigureAwait(false);
            },
            () => folder.StoppedNote,
            canResume: () => folder.CanResume,
            neverRan: folder.Close,
            outcome: () => folder.Outcome,
            activity: UploadActivity(asked),
            whenOver: () => _ = Task.Run(async () =>
            {
                await over.CancelAsync().ConfigureAwait(false);
                UploadOver(asked, await started.Task.ConfigureAwait(false));
            }));
        lock (_lock)
        {
            _folderUploads[transfer] = asked;
            asked.Line = transfer;
            asked.Over = asked.Settled = asked.StoppedHere = asked.FromBefore = asked.Resuming = false;
            NoteWhereItGoes(asked);
        }

        started.SetResult(transfer);

        // Written down from here on, one that waits its turn too: DA Drive may be closed before it is done.
        _ = KeepUploadAsync(asked, folder.Opening, over.Token);

        return transfer;
    }

    /// <summary>What the activity list says of a folder upload.</summary>
    private static TransferActivity UploadActivity(FolderUpload.Asked asked) =>
        // Resumed, it goes into the folder of its name that is there, which may be an archive: it is one of the folders
        // its line is about, as a folder downloaded is.
        new(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(asked.LocalFolder)), asked.Destination is { } into ? new DrivePlace(asked.Place?.Shown ?? string.Empty, [.. asked.Place?.Folders ?? [], into]) : asked.Place);

    /// <summary>
    /// Starts a download into a local folder, under the name asked for (the file's own, or another the user chose);
    /// the file appears there once complete. Nothing that is there is written over.
    /// </summary>
    public int StartDownload(string id, string name, string localFolder, DrivePlace? place = null)
    {
        ThrowIfBadName(name);
        var target = Path.Combine(localFolder, name);
        var browser = Browser();

        // Looked at by the transfer, as for an upload.
        return StartTransfer(name, TransferDirection.Download, (progress, ct) =>
        {
            if (!Directory.Exists(localFolder))
            {
                throw new ServiceException("The folder to download into is not there");
            }

            if (File.Exists(target) || Directory.Exists(target))
            {
                throw new ServiceException($"There is already something called \"{name}\" in that folder, and DA Drive does not write over it. Download again under another name.");
            }

            var named = new System.Runtime.CompilerServices.StrongBox<bool>();

            return WatchedAsync(progress, ct, (watched, limited) => browser.DownloadAsync(id, target, watched, limited, _ => Volatile.Write(ref named.Value, true)), hasName: () => Volatile.Read(ref named.Value));
        }, interactive: true, activity: new(localFolder, place));
    }

    /// <summary>
    /// How long a download from the Drive page may bring nothing before it is given up. A block's content had only
    /// the caller's own limit, which a download has none of: one that stalled showed as "in progress" until the user
    /// stopped it. Five minutes: Proton hands a file out in blocks of up to 4 MiB, and progress comes block by block.
    /// </summary>
    internal TimeSpan DownloadStallLimit { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a download whose content has all come is given to reach the disk and get its name. The stall limit is
    /// for the Drive, and does not fit here: several gigabytes take longer than five minutes to reach a USB stick,
    /// with nothing to show for it meanwhile, and a whole, checked download was thrown away for it. An hour, so that
    /// a folder that has stopped answering is not waited for without end either.
    /// </summary>
    internal TimeSpan DownloadFinishLimit { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Runs a download with that limit: given up, with a word of its own, when nothing has come for that long.</summary>
    /// <param name="restoring">A version downloaded to be put back (into DA Drive's own folder): said as that.</param>
    /// <param name="hasName">
    /// Whether the file has its name by now, where the download tells: one given up after that is there, whole, and is
    /// not said to have left nothing (review of the changes since 1.0.0-beta.3, finding 3).
    /// </param>
    private async Task WatchedAsync(IProgress<double> progress, CancellationToken cancellationToken, Func<IProgress<double>, CancellationToken, Task> download, bool restoring = false, Func<bool>? hasName = null)
    {
        using var stalled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var limit = DownloadStallLimit;
        stalled.CancelAfter(limit);
        var watch = new StallWatch(stalled, limit, DownloadFinishLimit, progress.Report, progress as IFileProgress);
        try
        {
            // Not waited for beyond the limit: a write to a share that has gone never returns, and takes no notice of
            // being told to stop. The download is then let go of: it checks the same token before it gives the file
            // its name, so whatever it does later comes to nothing.
            var running = download(watch, stalled.Token);
            _ = running.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            await running.WaitAsync(stalled.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ServiceException(hasName?.Invoke() == true
                ? "It is saved under its name, but the folder you chose did not say in time that it was written through (a share that stopped answering just then): after a power cut it could be missing."
                : restoring
                ? "The version made no progress for some minutes (nothing came from the Drive, or the disk DA Drive keeps it on until it goes up again did not take it), so putting it back was given up. Nothing was changed on the Drive. Try again."
                : watch.AllCame
                ? "All of it came from the Drive, but the folder you chose did not take it in time (a share that stopped answering, or a very slow or full disk), so the download was given up. Nothing was kept. Try again, or download to another folder."
                : "The download made no progress for some minutes (nothing came from the Drive, or the folder it was being written to stopped answering), so it was given up. Nothing was kept. Try again.");
        }
    }

    /// <summary>How many files of folder downloads are fetched at once, all folder downloads together.</summary>
    private readonly SemaphoreSlim _folderFileSlots = new(FolderDownload.FilesAtOnce, FolderDownload.FilesAtOnce);

    /// <summary>
    /// Starts the download of a folder with everything below it into a local folder, as one transfer (see
    /// <see cref="FolderDownload"/>): the folder appears there under its name once all of it has arrived, and under
    /// that name with ".part" behind it until then. Nothing that is there is written over.
    /// </summary>
    /// <remarks>
    /// A download that did not all arrive keeps what it brought, and a record of it (<see cref="FolderDownloadRecord"/>):
    /// started again into the same folder, by <see cref="ResumeTransfer"/> or as a new download, it goes on from there.
    /// </remarks>
    public int StartDownloadFolder(string id, string name, string localFolder, DrivePlace? place = null)
    {
        ThrowIfBadName(name);
        var browser = Browser();
        var records = _backend is { } backend
            ? new FolderDownloadRecords(_paths.FolderDownloadsDirectory, backend.AccountId, _folderDownloadsUnderWay, _folderOptions.Trash ?? new DesktopTrash())
            : null;
        var download = new FolderDownload(browser, _folderFileSlots, ListingStallLimit, DownloadStallLimit, records);

        var transfer = StartTransfer(
            name,
            TransferDirection.Download,
            async (progress, ct) =>
            {
                await download.RunAsync(id, name, localFolder, progress, ct).ConfigureAwait(false);
                if (download.Kept > 0)
                {
                    _logger.LogInformation("A folder download was resumed: {Kept} files an earlier run had brought were kept", download.Kept);
                }
            },
            () => download.StoppedNote,
            download.LetGo,
            canResume: () => download.CanResume,
            asItIsNow: download.AsItIsNow,
            activity: new(localFolder, place));
        lock (_lock)
        {
            _folderDownloads[transfer] = (id, name, localFolder, place);
        }

        SayHowFar(download, transfer);

        // Its folder, said to be left behind, removed after all: the line says so, and offers no Resume. Removed before
        // the line was said, the line is said so to begin with (asItIsNow, above).
        download.RemovedLate = () => UpdateTransfer(transfer, t => t.Status is ActivityStatus.Cancelled or ActivityStatus.Failed ? download.AsItIsNow(t) : t);

        return transfer;
    }

    private void SayHowFar(FolderDownload download, int transfer) =>
        download.HowFar = howFar => UpdateTransfer(transfer, t => t.Status == ActivityStatus.InProgress ? t with { Folder = howFar } : t);

    /// <summary>The working folders of the folder downloads under way: one download at a time into each.</summary>
    private readonly HashSet<string> _folderDownloadsUnderWay = new(StringComparer.Ordinal);

    /// <summary>What each folder download on the list was asked for, by its transfer: what resuming it starts again. Under <see cref="_lock"/>.</summary>
    private readonly Dictionary<int, (string Id, string Name, string LocalFolder, DrivePlace? Place)> _folderDownloads = [];

    /// <summary>
    /// Starts a folder download that did not all arrive again, into the same folder: what it brought is kept where it is
    /// as it came and the Drive still has it, and the rest is fetched. Or a folder upload that did not all go up: into the
    /// very folder on the Drive it went into, or was told is there, which gets what it does not have. Its line on the list is taken by the new one's.
    /// </summary>
    public int ResumeTransfer(int id)
    {
        Func<int>? again = null;
        FolderUpload.Asked? upload = null;
        lock (_lock)
        {
            if (_transfers.TryGetValue(id, out var transfer) && transfer.CanResume)
            {
                upload = _folderUploads.GetValueOrDefault(id);
                again = _folderDownloads.TryGetValue(id, out var down) ? () => StartDownloadFolder(down.Id, down.Name, down.LocalFolder, down.Place)
                    : _folderUploads.TryGetValue(id, out var up) ? () =>
                    {
                        up.Again = true;

                        return StartUploadFolder(up);
                    }
                    : null;
                if (again is not null)
                {
                    // Taken: pressed again before the new line is there, it would be started twice.
                    _transfers[id] = transfer with { CanResume = false };
                    if (upload is not null)
                    {
                        upload.Resuming = true;
                    }
                }
            }
        }

        int resumed;
        try
        {
            resumed = (again ?? throw new ServiceException("That transfer cannot be resumed."))();
        }
        catch when (again is not null)
        {
            // Not started (the clock is held, say): it can still be.
            UpdateTransfer(id, t => t with { CanResume = true });
            if (upload is not null)
            {
                upload.Resuming = false;
            }

            throw;
        }

        lock (_lock)
        {
            _transfers.Remove(id);
            _transferLines.Remove(id);
            _folderDownloads.Remove(id);
            _folderUploads.Remove(id);
        }

        OnChanged();

        return resumed;
    }

    // --- Versions of a file

    /// <summary>
    /// The versions the Drive keeps of a file, the newest first, and whether that is all of them as far as can be told
    /// (<see cref="DriveVersionList.Complete"/>): the Drive page says so where it is not.
    /// </summary>
    public async Task<DriveVersionsInfo> ListDriveVersionsAsync(string fileId, CancellationToken cancellationToken)
    {
        var versions = await Browse(b => b.ListVersionsAsync(fileId, cancellationToken), cancellationToken).ConfigureAwait(false)
            ?? throw new ServiceException("This Drive keeps no earlier versions of files.");

        return new DriveVersionsInfo([.. versions.Select(v => new DriveVersionInfo(v.Id, v.CreatedUtc, v.StoredBytes, v.Current))], versions.Complete);
    }

    /// <summary>
    /// Starts downloading one version of a file into a folder, under a name that is free there; its progress shows in
    /// the state's transfers. The file on the Drive and in any sync folder is left as it is.
    /// </summary>
    public int StartDownloadVersion(string id, string versionId, string name, string localFolder, DrivePlace? place = null)
    {
        ThrowIfBadName(name);
        var target = Path.Combine(localFolder, name);
        var browser = Browser();

        return StartTransfer(name, TransferDirection.Download, (progress, ct) =>
        {
            if (!Directory.Exists(localFolder))
            {
                throw new ServiceException("The folder to download into is not there");
            }

            if (File.Exists(target) || Directory.Exists(target))
            {
                throw new ServiceException($"There is already something called \"{name}\" in that folder, and DA Drive does not write over it. Download again under another name.");
            }

            var named = new System.Runtime.CompilerServices.StrongBox<bool>();

            return WatchedAsync(progress, ct, (watched, limited) => browser.DownloadVersionAsync(id, versionId, target, watched, limited, (_, _) => Volatile.Write(ref named.Value, true)), hasName: () => Volatile.Read(ref named.Value));
        }, activity: new(localFolder, place));
    }

    /// <summary>
    /// Starts making an older version of a file its newest again: the old version is downloaded (and checked, as any
    /// download is) and put on the Drive as a new version, made and signed now. The versions in between stay, so
    /// this can itself be undone.
    /// </summary>
    /// <remarks>
    /// Not by asking the Drive to make the old version current, as Proton's web app does. That brings back something
    /// signed earlier than what every DA Drive of the user's has seen for the file, which is exactly what a server
    /// rolling a file back looks like: they hold it. A new version is a change like any other, and syncs.
    /// </remarks>
    public int StartRestoreVersion(string id, string versionId, string name, DrivePlace? place = null)
    {
        ThrowIfBadName(name);
        ThrowIfClockHeld();
        var browser = Browser();

        return StartTransfer(name, TransferDirection.Upload, async (progress, ct) =>
        {
            // Plain content, in DA Drive's own folder (cleared at every start), and gone as soon as it has gone up.
            Directory.CreateDirectory(_paths.RestoreDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var fetched = Path.Combine(_paths.RestoreDirectory, Guid.NewGuid().ToString("N"));
            try
            {
                await ThrowIfRestoreWouldEmptyHistoryAsync(browser, id, versionId, ct).ConfigureAwait(false);

                // Watched as any download is: a block that stalls gave up nothing, and the row said "Uploading" until Stop.
                await WatchedAsync(new Progress<double>(p => progress.Report(p / 2)), ct, (watched, limited) => browser.DownloadVersionAsync(id, versionId, fetched, watched, limited), restoring: true).ConfigureAwait(false);

                // For the note below: which versions there are before this one is made.
                var listed = _journal is null ? null : await ListedBeforeAsync(browser, id, ct).ConfigureAwait(false);
                var made = await browser.UploadNewVersionAsync(id, fetched, new Progress<double>(p => progress.Report(0.5 + (p / 2))), ct).ConfigureAwait(false);
                NoteVersionRestored(id, made, versionId, listed);
            }
            finally
            {
                try
                {
                    File.Delete(fetched);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning("A version downloaded to be restored could not be deleted ({ExceptionType}); it goes at the next start", ex.GetType().Name);
                }
            }
        }, activity: new(null, place, Done: "An earlier version was made the newest again"));
    }

    /// <summary>
    /// Restores of one file's versions on the Drive page that may each have pushed its oldest version out for good, an
    /// hour at most: Proton keeps only so many versions, and drops the oldest at a new one. Restored again and again,
    /// by any program running as you, versions emptied the file's history of what it held before, with nothing to wait
    /// out, where deleting for good waits three days (security review of 18 December). A person picking a version, and
    /// then another, is not kept waiting. Kept while DA Drive runs.
    /// </summary>
    private const int RestoresPushingOutPerHour = 3;

    private readonly Dictionary<string, List<long>> _restoresPushingOut = new(StringComparer.Ordinal);

    /// <summary>
    /// Refuses a version restored from the Drive page that is the file's version now (only another copy of it, pushing
    /// the oldest out where the file has as many as the plan keeps), and more than <see cref="RestoresPushingOutPerHour"/>
    /// restores of a file in an hour that may each push its oldest out. Versions that cannot be listed are not risked; a
    /// Drive that keeps none is not asked.
    /// </summary>
    private async Task ThrowIfRestoreWouldEmptyHistoryAsync(IDriveBrowser browser, string id, string restoring, CancellationToken cancellationToken)
    {
        DriveVersionList? listed;
        try
        {
            listed = await browser.ListVersionsAsync(id, cancellationToken).WaitAsync(BrowserCallLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw new ServiceException("The file's versions could not be listed, so no new version was made: one could have pushed its oldest version out for good. Try again in a moment.");
        }

        if (listed is null)
        {
            return;
        }

        if (listed.FirstOrDefault(v => v.Current)?.Id == restoring)
        {
            throw new ServiceException("That is the file's version now: restoring it would only make another copy of it.");
        }

        // Whether a new version pushes the oldest out: by the plan's limit, as last read (a plan with none: never; not
        // known: taken as so).
        var limits = await LimitsAsync(cancellationToken).ConfigureAwait(false);
        var most = limits?.MaxVersions;
        if (limits is { MaxVersions: null } || (most is { } kept && listed.Complete && listed.Count(v => !v.Current) < kept))
        {
            return;
        }

        lock (_lock)
        {
            if (!_restoresPushingOut.TryGetValue(id, out var times))
            {
                _restoresPushingOut[id] = times = [];
            }

            times.RemoveAll(at => System.Diagnostics.Stopwatch.GetElapsedTime(at) >= TimeSpan.FromHours(1));
            if (times.Count >= RestoresPushingOutPerHour)
            {
                var plan = most is { } limit ? $"Your plan keeps at most {limit} earlier versions of a file" : "Proton keeps only so many earlier versions of a file";
                throw new ServiceException($"Versions of this file were restored {RestoresPushingOutPerHour} times in the last hour. {plan}, so each restore can delete the oldest for good. Wait an hour before restoring another, or download the version you want instead.");
            }

            times.Add(System.Diagnostics.Stopwatch.GetTimestamp());
        }
    }

    /// <summary>The versions the Drive lists of a file, for telling the one a restore makes from those there before; null if they cannot be listed.</summary>
    private static async Task<IReadOnlyList<DriveVersion>?> ListedBeforeAsync(IDriveBrowser browser, string id, CancellationToken cancellationToken)
    {
        try
        {
            return await browser.ListVersionsAsync(id, cancellationToken).WaitAsync(BrowserCallLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// Notes in the Drive history, where it is on, that the version a restore on the Drive page made holds what the
    /// version restored held, as putting a folder back notes it for its own (review of beta.3: it was not, so a later
    /// put-back of the folder to a moment the file had that version put another copy of it up). The version is the one
    /// the upload's answer names, the server's word: not noted if it names the version restored, or one that was listed
    /// before the upload, or if the versions could not be listed.
    /// </summary>
    private void NoteVersionRestored(string id, string? made, string from, IReadOnlyList<DriveVersion>? listedBefore)
    {
        if (_journal is not { } journal || made is null)
        {
            return;
        }

        if (listedBefore is null || made == from || listedBefore.Any(v => v.Id == made))
        {
            _logger.LogInformation("A version restored on the Drive page was not noted in the Drive history: which version was made could not be told from those there before");

            return;
        }

        journal.RecordSameVersion(id, made, from);
    }

    private static RemovalBrakeOptions BrakeOptions(AppSettings settings) => new()
    {
        Threshold = settings.MassRemovalThreshold,
        Window = TimeSpan.FromMinutes(settings.MassRemovalWindowMinutes),
    };

    private static void ThrowIfBadName(string name)
    {
        if (!DADrive.Sync.Linux.FileSystem.Client.NameValidator.IsValid(name))
        {
            throw new ServiceException("That name cannot be used");
        }
    }

    /// <summary>
    /// Whether the engine brought a file down into a folder with files on demand as one shown here only: there, a file
    /// from the Drive is made as a placeholder, and its content comes only through a fetch (an open, or Keep), which the
    /// engine reports as a hydration of its own.
    /// </summary>
    private bool ShownOnly(int folderId, SyncActivityItem<long> item) =>
        DirectionOf(item) == TransferDirection.Download
        && item.NodeType != Proton.Drive.Sdk.Sync.Shared.Trees.FileSystem.NodeType.Directory
        && item.Source != SyncActivitySource.OnDemandFileHydration
        && _folders.Folders.Any(f => f.Id == folderId && f.OnDemand);

    private static TransferDirection DirectionOf(SyncActivityItem<long> item) => item.ActivityType switch
    {
        SyncActivityType.Upload => TransferDirection.Upload,
        SyncActivityType.Download => TransferDirection.Download,
        SyncActivityType.Create => item.Replica == Replica.Remote ? TransferDirection.Upload : TransferDirection.Download,
        SyncActivityType.Delete => item.Replica == Replica.Remote ? TransferDirection.RemoveFromDrive : TransferDirection.RemoveHere,
        SyncActivityType.Move or SyncActivityType.Rename => item.Replica == Replica.Remote ? TransferDirection.MoveOnDrive : TransferDirection.MoveHere,
        _ => TransferDirection.Other,
    };

    private static ActivityStatus StatusOf(SyncActivityItem<long> item) => item.Status switch
    {
        SyncActivityItemStatus.InProgress => item.Stage == SyncActivityStage.Preparation ? ActivityStatus.Waiting : ActivityStatus.InProgress,
        SyncActivityItemStatus.Succeeded or SyncActivityItemStatus.Warning => ActivityStatus.Done,
        SyncActivityItemStatus.Failed => ActivityStatus.Failed,

        // Held back because it changed moments ago (it may still be being written); it goes up shortly.
        SyncActivityItemStatus.Skipped when IsHeldBack(item) => ActivityStatus.Waiting,
        SyncActivityItemStatus.Skipped => ActivityStatus.Skipped,
        _ => ActivityStatus.Cancelled,
    };

    private static OverallStatus OverallStatusOf(IReadOnlyList<FolderInfo> folders, bool removalsHeld, bool unreachable, bool signedOut, bool reminded = false)
    {
        if (folders.Count == 0)
        {
            return OverallStatus.NotSyncing;
        }

        if (signedOut)
        {
            return OverallStatus.NeedsAttention;
        }

        if (unreachable && !removalsHeld)
        {
            return OverallStatus.Offline;
        }

        if (removalsHeld || reminded || folders.Any(f => f.Status is FolderStatus.Missing or FolderStatus.Incomplete))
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

    /// <summary>
    /// The sync folders whose being in place the removal gate checks: those not paused, and those paused whose engine has
    /// not stopped yet (it is taken off the list when its stop has ended, or let go of: third review, S45). Pausing saves
    /// the folder as paused before its engine is stopped, and an engine that overran its stop may still ask.
    /// </summary>
    private IReadOnlyCollection<SyncRootIdentity> SyncRootIdentities()
    {
        lock (_lock)
        {
            return [.. _folders.Folders.Where(f => !f.Paused || _engines.ContainsKey(f.Id) || _stillStopping.ContainsKey(f.Id)).Select(f => f.Root)];
        }
    }

    private FolderStatus FolderStatusOf(SyncFolder folder)
    {
        if (folder.Paused)
        {
            return FolderStatus.Paused;
        }

        if (_comparing.ContainsKey(folder.Id))
        {
            // Not a problem, however long it takes: the folder is on its way to syncing.
            return FolderStatus.Starting;
        }

        if (_folderProblems.TryGetValue(folder.Id, out var problem))
        {
            return problem.Missing ? FolderStatus.Missing : FolderStatus.Failed;
        }

        if (!_engines.ContainsKey(folder.Id) && _backend is not null && RecordsWaitOf(folder) is { } wait)
        {
            // Reading the starting point is on the way to syncing; records not running is for the user to answer.
            return wait.Learning ? FolderStatus.Starting : FolderStatus.Incomplete;
        }

        if (!_engines.TryGetValue(folder.Id, out var engine))
        {
            return _backend is null ? FolderStatus.Stopped : SyncWaits ? FolderStatus.Paused : FolderStatus.Starting;
        }

        return engine.Status switch
        {
            // Idle, with changes left: between two of the engine's tries at an item (never "up to date" while one is left).
            SyncStatus.Idle => IsHoldingBack(folder.Id) ? FolderStatus.Syncing
                : IsIncomplete(folder.Id) ? FolderStatus.Incomplete
                : engine.LeftWhenIdle || engine.IsScanning || engine.HoldsChangesBack || !engine.DriveFeedRead || IsWaitingOnRecords(folder.Id)
                    || _checks.GetValueOrDefault(folder.Id)?.CatchingUp == true ? FolderStatus.Syncing
                : FolderStatus.UpToDate,
            SyncStatus.DetectingUpdates or SyncStatus.Synchronizing => FolderStatus.Syncing,
            SyncStatus.Paused => FolderStatus.Paused,
            SyncStatus.Failed => FolderStatus.Failed,
            SyncStatus.Initializing => FolderStatus.Starting,
            SyncStatus.Offline => FolderStatus.Failed,
            _ => FolderStatus.Stopped,
        };
    }

    /// <summary>
    /// Whether something in a sync folder that should be synced is not, and will not be by waiting: "up to date" is
    /// not said of it. What is left out by design (links, other disks, temporary files) does not count. Called under the lock.
    /// </summary>
    private bool IsIncomplete(int folderId) =>
        NeedsListing(folderId)
        || HoldsArchiveChange(folderId)
        || _failing.Describe(folderId) is not null
        || WaitingForWritersIn(folderId) is not null
        || _listingFailures.Any(f => f.Key.FolderId == folderId && ShowListingFailure(folderId, f.Value.Since))
        || (_engines.TryGetValue(folderId, out var engine) && (engine.HasUnreadable || engine.Unverified.Count > 0))
        || _checks.GetValueOrDefault(folderId)?.NotRead.Count > 0;

    /// <summary>Why a folder cannot be synced with a Drive folder, or null if it can.</summary>
    /// <summary>
    /// <see cref="CheckNewFolder"/>, given up after a few seconds: the folder may be on a network share that no longer
    /// answers, and every other change waits while this one is being made. A check given up is left to finish on its own.
    /// </summary>
    private async Task<(string? Problem, SyncRootIdentity Root)> CheckNewFolderWithinAsync(string localPath, string remoteFolderId, CancellationToken cancellationToken)
    {
        try
        {
            return await Task.Run(() => (CheckNewFolder(localPath, remoteFolderId, out var root), root), CancellationToken.None)
                .WaitAsync(LocalCheckLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return ("That folder did not answer in time (is it on a network share that is gone?).", new SyncRootIdentity(localPath, 0));
        }
    }

    private string? CheckNewFolder(string localPath, string remoteFolderId, out SyncRootIdentity root)
    {
        root = new SyncRootIdentity(localPath, 0);
        if (_laterListUnavailable)
        {
            return LaterFoldersUnavailable;
        }

        if (_backend is null)
        {
            return "Sign in first";
        }

        if (!_backendReady)
        {
            return "Not connected to the Drive yet";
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

        // DA Drive's own folders, in neither direction: not one of them, not inside one, and not a folder that holds
        // one. (Its settings folder was refused only from inside: "~/.config" as a sync folder was taken, and each
        // computer's list of sync folders and its settings, the limit on removals among them, then came from the
        // other. Its log folder was not looked at: a log that changes with every sync goes up without end.)
        foreach (var own in (string[])[_paths.DataDirectory, _paths.ConfigDirectory, _paths.LogDirectory])
        {
            if (Overlap(path, own))
            {
                return "That folder is, holds or is inside one of DA Drive's own folders (its settings, its records or its log) and cannot be synced.";
            }
        }

        if (path.Split('/').Any(part => part is ".Trash" || part.StartsWith(".Trash-", StringComparison.Ordinal)) || IsSameOrInside(path, Path.Combine(home, ".local", "share", "Trash")))
        {
            return "Folders in the Trash cannot be synced.";
        }

        foreach (var other in _folders.Folders)
        {
            if (other.MountPath is { } shown && (IsSameOrInside(path, shown) || IsSameOrInside(shown, path)))
            {
                return $"That folder overlaps a folder with files on demand ({shown}).";
            }

            if (IsSameOrInside(path, other.LocalPath) || IsSameOrInside(other.LocalPath, path) || IsInsideByIdentity(path, other.LocalPath) || IsInsideByIdentity(other.LocalPath, path))
            {
                return other.Archive is not null
                    ? $"That folder overlaps one that is archived ({other.LocalPath}). Bring that archive up to date instead (Archive page), or remove it from the list there first."
                    : $"That folder overlaps one that is already synced ({other.LocalPath}).";
            }

            if (OverlapOnDisk(path, other.LocalPath))
            {
                return $"That folder overlaps one that is already synced ({other.LocalPath}): on the disk, one of the two is inside the other, shown at another place by a mount (“mount --bind”).";
            }

            if (other.RemoteFolderId == remoteFolderId)
            {
                return $"That Drive folder is already synced with {other.LocalPath}.";
            }
        }

        // A historical copy may be writing plaintext from an encrypted folder. Neither its working
        // folder nor its final destination may become part of a sync while that is happening.
        if (CopyBeingMadeAt(path) is { } copying)
        {
            return copying;
        }

        var volume = new LinuxVolumeInfoProvider(_loggerFactory.CreateLogger<LinuxVolumeInfoProvider>());
        if (!volume.IsNtfsFileSystem(path))
        {
            return "That folder is on a file system DA Drive does not sync (ext4 and btrfs are supported).";
        }

        if (!LinuxRootInspector.TryIdentify(path, out root))
        {
            return "That folder could not be read.";
        }

        return null;

        static bool IsSameOrInside(string path, string folder) =>
            path == folder || path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + "/", StringComparison.Ordinal);

        // By how the paths are written, and by what the folders are: a folder reached through a link somewhere above
        // it ("~/Documents" leading to "/data/Documents") is the same folder under another path, and went past every
        // comparison of texts.
        static bool Overlap(string one, string other) =>
            IsSameOrInside(one, other) || IsSameOrInside(other, one) || IsInsideByIdentity(one, other) || IsInsideByIdentity(other, one)
            || OverlapOnDisk(one, other);
    }

    /// <summary>
    /// Whether two folders are one inside the other on their disk, whatever paths they are reached by: a folder shown at
    /// a second path by a bind mount (<c>mount --bind</c>) is where it is on the disk, which neither its file ID nor the
    /// folders above the second path tell. Touches the disk: not under the lock, and not without a limit.
    /// </summary>
    private static bool OverlapOnDisk(string one, string other) =>
        DiskPlace.TryFind(one, out var first) && DiskPlace.TryFind(other, out var second)
        && (first.IsSameOrInside(second) || second.IsSameOrInside(first));

    /// <summary>
    /// The other sync folder this one shares files with on the disk (a bind mount of one inside the other, made or
    /// moved after they were set up), if any. Asked at every start. Touches the disk: not under the lock.
    /// </summary>
    private static SyncFolder? SharingFilesOnDisk(SyncFolder folder, IEnumerable<SyncFolder> folders)
    {
        if (!DiskPlace.TryFind(folder.LocalPath, out var place))
        {
            return null;
        }

        foreach (var other in folders)
        {
            if (other.Id != folder.Id && DiskPlace.TryFind(other.LocalPath, out var otherPlace) && (place.IsSameOrInside(otherPlace) || otherPlace.IsSameOrInside(place)))
            {
                return other;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether a folder is the other, or lies in it, going up from it folder by folder and asking each what it is.
    /// Up means the folder each one is really in ("..", which the kernel resolves from where the folder is), not the
    /// path's text shortened by a name: for a link that leads into another sync folder ("~/Docs" to
    /// "/data/Sync/Docs"), the text's parents are the link's, and none of them is the folder the target lies in.
    /// Touches the disk: not under the lock, and not without a limit where a folder may be on a share.
    /// </summary>
    private static bool IsInsideByIdentity(string inner, string outer)
    {
        if (!LinuxRootInspector.TryIdentify(outer, out var target))
        {
            return false;
        }

        var at = Path.TrimEndingDirectorySeparator(inner);
        (long Folder, ulong FileSystem)? below = null;
        for (var depth = 0; depth < 200; depth++, at += "/..")
        {
            if (!LinuxRootInspector.TryIdentify(at, out var here))
            {
                return false;
            }

            if (here.FolderId == target.FolderId && here.FileSystemId == target.FileSystemId)
            {
                return true;
            }

            // The top: the folder above it is itself.
            if (below == (here.FolderId, here.FileSystemId))
            {
                return false;
            }

            below = (here.FolderId, here.FileSystemId);
        }

        return false;
    }

    private IDriveBrowser Browser()
    {
        var backend = _backend ?? throw new ServiceException("Not signed in");
        ThrowIfOtherAccount();

        // Proton's library sends nothing more once Proton refused this app, until DA Drive is started again: a request
        // would wait out its limit for nothing.
        if (backend.ProtonChange is { Kind: ProtonChangeKind.AppRefused })
        {
            throw new ServiceException("Proton no longer accepts this version of DA Drive, so the Drive cannot be reached with it. Update DA Drive.");
        }

        return _backendReady ? backend.Browser : throw new ServiceException(backend.ConnectionProblem ?? "Not connected to the Drive yet");
    }

    /// <summary>A change made through the Drive page: once it is made, the sync folders look at the Drive soon.</summary>
    private async Task<T> Changing<T>(Func<IDriveBrowser, Task<T>> call, CancellationToken cancellationToken)
    {
        var result = await Browse(call, cancellationToken).ConfigureAwait(false);
        _backend?.ChangedHere();
        LookSoon();

        return result;
    }

    /// <summary>When DA Drive itself last changed something on the Drive (a tick count), and whether a look is under way.</summary>
    private long _ownChangeAt;
    private int _lookingSoon;

    /// <summary>
    /// DA Drive itself changed something on the Drive: the sync folders look at the Drive now, not at their next
    /// reading of its change feed, up to a minute and a half away. A change made on the Drive page inside a sync
    /// folder then shows in the folder within seconds.
    /// </summary>
    /// <remarks>
    /// Two looks: one at once, and one when the engine is sure to read the change feed again (it reads it at most
    /// once in its throttle time, so the first look may find it read just before the change). However many changes
    /// are made, one run of this is under way at a time, and Proton is asked no more often than the engine's own
    /// throttle allows.
    /// </remarks>
    private void LookSoon()
    {
        lock (_lock)
        {
            // No sync folder, nothing to look with: a folder made on the Drive to be synced next is the usual case.
            if (_engines.Count == 0)
            {
                return;
            }
        }

        Interlocked.Exchange(ref _ownChangeAt, Environment.TickCount64);
        if (Interlocked.Exchange(ref _lookingSoon, 1) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                long seen;
                do
                {
                    seen = Interlocked.Read(ref _ownChangeAt);
                    await Task.Delay(_folderOptions.LookAfterOwnChange ?? TimeSpan.FromSeconds(2), _stopping.Token).ConfigureAwait(false);
                    var throttle = LookNow();
                    await Task.Delay(throttle + TimeSpan.FromSeconds(1), _stopping.Token).ConfigureAwait(false);
                    LookNow();
                }
                while (Interlocked.Read(ref _ownChangeAt) != seen);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                Interlocked.Exchange(ref _lookingSoon, 0);
            }
        });
    }

    /// <summary>Asks every engine for a pass; answers with the longest of their change-feed throttle times.</summary>
    private TimeSpan LookNow()
    {
        var throttle = TimeSpan.Zero;
        lock (_lock)
        {
            foreach (var engine in _engines.Values)
            {
                engine.LookNow();
                throttle = engine.EventsThrottle > throttle ? engine.EventsThrottle : throttle;
            }
        }

        return throttle;
    }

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
            // With where it failed: the log leaves out an error's text that names a file, and Proton's IDs.
            _logger.LogWarning(ex, "A Drive browser request failed: {ExceptionType}", ex.GetType().Name);

            throw new ServiceException(Failures.Describe(ex));
        }
    }

    /// <summary>
    /// Starts a transfer from the Drive page. A few run at once and the rest wait their turn; each can be stopped
    /// (<see cref="CancelTransfer"/>). A failure stays on the list until it is cleared, so it cannot go unseen.
    /// </summary>
    /// <param name="stoppedNote">Asked when the transfer was stopped: what to say beside that it was (where what had arrived is), or null.</param>
    /// <param name="letGo">Called when the transfer was stopped and did not end in time: it holds nothing of what others wait for from then on.</param>
    /// <param name="pastStopping">
    /// Whether the transfer has gone past the point where Stop can still end it (a restore that is putting the file
    /// right): it is then waited for to its end, and its line says how it ended, not "Stopped".
    /// </param>
    /// <param name="canResume">Asked when the transfer was stopped or failed: whether it can be started again from where it got to.</param>
    /// <param name="asItIsNow">Given the line as it is said when the transfer was stopped or failed: the line as it is to read, if what it says has changed since.</param>
    /// <param name="neverRan">Called if the transfer ends without <paramref name="run"/> having been called (stopped while it waited its turn): to let go of what it was given.</param>
    /// <param name="outcome">Asked when the transfer ended well: what it found, for one started to find something out (<see cref="TransferInfo.Outcome"/>).</param>
    /// <param name="activity">What the activity list says of it. None, and it is not told of there (a private copy, a comparison).</param>
    /// <param name="whenOver">Called when it is over and its line says how it ended.</param>
    internal int StartTransfer(string name, TransferDirection direction, Func<IProgress<double>, CancellationToken, Task> run, Func<string?>? stoppedNote = null, Action? letGo = null, Func<bool>? pastStopping = null, Func<bool>? canResume = null, Func<TransferInfo, TransferInfo>? asItIsNow = null, Action? neverRan = null, bool interactive = false, Func<string?>? outcome = null, TransferActivity? activity = null, Action? whenOver = null)
    {
        asItIsNow ??= static line => line;
        int id;
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        TransferPause? pause = null;
        lock (_lock)
        {
            id = _nextTransferId++;
            if (interactive)
            {
                pause = _transferPauses[id] = new TransferPause(state =>
                    UpdateTransfer(id, t => t.Status == ActivityStatus.InProgress ? t with { Pause = state } : t), TimeProvider.System);
            }
            _transfers[id] = new TransferInfo(id, name, direction, ActivityStatus.Waiting, 0, null);
            _transferCancels[id] = cancel;
            if (activity is not null)
            {
                _transferLines[id] = new TransferLine(activity, _transfers[id], OwnCodeArchivesIn(activity.Place));
            }
        }

        OnChanged();

        var progress = new FileTransferProgress((value, file) =>
        {
            // The Drive page's uploads wait in the same queue of Proton's library as a put-back's (see UploadMoved). For a
            // transfer that brings a file down first and then puts it up, the part coming down counts too: no harm, it
            // only keeps an upload waiting behind it from being given up meanwhile.
            if (direction == TransferDirection.Upload && value > 0 && file?.Checking != true)
            {
                UploadMoved();
            }

            UpdateTransfer(id, t => t.Status == ActivityStatus.InProgress ? t with { Progress = value, File = file } : t);
        }, TimeProvider.System) { Pause = pause };
        // Its place among the running transfers: held while it runs, given up while it is paused, and given back once
        // when it ends, whichever of the two it is doing then.
        var place = new Lock();
        var hasSlot = false;
        var ended = false;
        if (pause is not null)
        {
            pause.Parked = () =>
            {
                lock (place)
                {
                    if (!hasSlot)
                    {
                        return;
                    }

                    hasSlot = false;
                }

                _transferSlots.Release();
            };
            pause.Unparked = async token =>
            {
                await _transferSlots.WaitAsync(token, first: true).ConfigureAwait(false);
                bool late;
                lock (place)
                {
                    // Ended (stopped, and let go of) as the place came: given straight back.
                    late = ended;
                    hasSlot = !late;
                }

                if (late)
                {
                    _transferSlots.Release();
                }
            };
        }

        _ = Task.Run(async () =>
        {
            var ran = false;
            try
            {
                await _transferSlots.WaitAsync(cancel.Token).ConfigureAwait(false);
                lock (place)
                {
                    hasSlot = true;
                }

                UpdateTransfer(id, t => t.Status == ActivityStatus.Waiting ? t with { Status = ActivityStatus.InProgress } : t);

                // On a thread of its own, and not waited for past a cancel: the file may be on a share that no longer
                // answers, and a transfer stuck there must not keep its place from the transfers after it for good.
                ran = true;
                var running = Task.Run(() => run(progress, cancel.Token), CancellationToken.None);
                try
                {
                    await running.WaitAsync(cancel.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested && !running.IsCompleted && pastStopping?.Invoke() == true)
                {
                    // Too late to stop: waited for to its end, and said as it ended. It said "Stopped" while the
                    // damaged file went to the Trash and the Drive's copy took its place.
                    await running.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested && !running.IsCompleted)
                {
                    // Given a moment to end by itself, then let go of: what it does later is neither shown nor waited for.
                    _ = running.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                    await Task.WhenAny(running, Task.Delay(TransferLetGoAfter)).ConfigureAwait(false);
                    if (!running.IsCompleted)
                    {
                        _logger.LogWarning("A cancelled transfer did not stop in time and was let go of");
                        letGo?.Invoke();
                    }

                    throw;
                }

                // Done, also where Stop came as it ended: it did go through.
                UpdateTransfer(id, t => t.Status is ActivityStatus.InProgress or ActivityStatus.Cancelled ? t with { Status = ActivityStatus.Done, Progress = 1, Error = null, Outcome = outcome?.Invoke() } : t);
                if (direction == TransferDirection.Upload && _backend is { } used)
                {
                    // What was put on the Drive from the Drive page shows in how much of it is used.
                    _ = RefreshStorageAsync(used);
                    LookSoon();
                }
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                // Shown as stopped already, if it was stopped from the Drive page: what there is to say of it is added.
                var resumable = canResume?.Invoke() == true;
                UpdateTransfer(id, t => t.Status is ActivityStatus.InProgress or ActivityStatus.Waiting or ActivityStatus.Cancelled ? asItIsNow(t with { Status = ActivityStatus.Cancelled, Error = t.Error ?? stoppedNote?.Invoke(), CanResume = resumable }) : t);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("A transfer failed: {ExceptionType}", ex.GetType().Name);
                var tooLate = pastStopping?.Invoke() == true;
                var resumable = canResume?.Invoke() == true;
                var error = pause?.Expired == true
                    ? "This file was paused for an hour. Start the transfer again."
                    : Failures.Describe(ex, direction switch { TransferDirection.Upload => true, TransferDirection.Download => false, _ => null });
                UpdateTransfer(id, t => t.Status == ActivityStatus.InProgress || (tooLate && t.Status == ActivityStatus.Cancelled) ? asItIsNow(t with { Status = ActivityStatus.Failed, Error = error, CanResume = resumable }) : t);
            }
            finally
            {
                bool held;
                lock (place)
                {
                    held = hasSlot;
                    hasSlot = false;
                    ended = true;
                }

                if (held)
                {
                    _transferSlots.Release();
                }

                lock (_lock)
                {
                    _transferCancels.Remove(id);
                    _transferPauses.Remove(id);
                }

                cancel.Dispose();

                // Stopped while it waited its turn: what it was given to work with is let go of here, as it never ran.
                if (!ran)
                {
                    neverRan?.Invoke();
                }

                whenOver?.Invoke();
            }
        });

        return id;
    }

    internal void PauseTransfer(int id, bool paused)
    {
        TransferPause? control;
        lock (_lock) control = _transferPauses.GetValueOrDefault(id);
        control?.Request(paused);
    }

    /// <summary>
    /// Stops a transfer, running or waiting. It shows as stopped at once; a request stuck on the network is let go of,
    /// and what it does later is not shown.
    /// </summary>
    public void CancelTransfer(int id)
    {
        CancellationTokenSource? cancel;
        lock (_lock)
        {
            _transferCancels.TryGetValue(id, out cancel);
            if (_folderUploads.TryGetValue(id, out var upload))
            {
                upload.StoppedHere = true;
            }
        }

        if (cancel is not null)
        {
            StopTransfer(cancel);
        }

        UpdateTransfer(id, t => t.Status is ActivityStatus.InProgress or ActivityStatus.Waiting ? t with { Status = ActivityStatus.Cancelled } : t);
    }

    /// <summary>
    /// Asks a transfer to stop, and returns: what the stop sets off (the transfer's own ending, a folder download's
    /// tidy-up on a disk that may no longer answer) runs on the thread pool, not on the caller's thread, which may be
    /// the one asking for the app's state, or hold the service's lock. Seen in review: Stop itself could hang.
    /// </summary>
    private static void StopTransfer(CancellationTokenSource cancel)
    {
        try
        {
            _ = cancel.CancelAsync();
        }
        catch (ObjectDisposedException)
        {
            // Over already.
        }
    }

    /// <summary>
    /// Takes every finished transfer off the list, failed ones included (they have been seen). One that is not shown now
    /// (<see cref="IsListed"/>) has not been, and stays; so does one that is being resumed, until its next run is there.
    /// </summary>
    public void ClearTransfers()
    {
        lock (_lock)
        {
            foreach (var done in _transfers.Values.Where(t => t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting) && IsListed(t) && _folderUploads.GetValueOrDefault(t.Id) is not { Resuming: true }).ToList())
            {
                _transfers.Remove(done.Id);
                _folderDownloads.Remove(done.Id);
                if (_folderUploads.Remove(done.Id, out var upload) && upload.Line == done.Id)
                {
                    ForgetUploads([upload]);
                }
            }
        }

        OnChanged();
    }

    private void UpdateTransfer(int id, Func<TransferInfo, TransferInfo> change)
    {
        lock (_lock)
        {
            var ended = false;

            // Cleared from the list right after it was stopped, a transfer may still say how it ended (that it did go
            // through, say): its line in the activity list goes by that.
            var line = _transferLines.GetValueOrDefault(id);
            var listed = _transfers.TryGetValue(id, out var transfer);
            if ((transfer ?? line?.Last) is { } before)
            {
                var changed = change(before);
                if (IsOver(changed)) changed = changed with { Pause = PauseState.Unavailable, Doing = null, Folder = null };
                if (listed) _transfers[id] = changed;
                ended = IsOver(changed) && !IsOver(before);
                line?.Update(changed);
            }

            // Of those finished, the latest few are kept, and failures until they are cleared (the most recent hundred).
            // Looked at when a transfer ends, which is when there is one more of them: it was sorted out at every
            // step of every transfer's progress. What is kept of a folder download to resume it by goes with its
            // line: it stayed (review of the changes since 1.0.0-beta.3, performance). A folder upload that can be
            // resumed is none of them: it stays until it is done, or cleared.
            if (ended)
            {
                var finished = _transfers.Values.Where(t => IsOver(t) && !MayBeResumed(t)).OrderByDescending(t => t.Id).ToList();
                var dropped = finished.Where(t => t.Status != ActivityStatus.Failed).Skip(20)
                    .Concat(finished.Where(t => t.Status == ActivityStatus.Failed).Skip(ServiceState.ListedAtMost));
                foreach (var old in dropped.ToList())
                {
                    _transfers.Remove(old.Id);
                    _folderDownloads.Remove(old.Id);
                    if (_folderUploads.Remove(old.Id, out var upload) && upload.Line == old.Id)
                    {
                        ForgetUploads([upload]);
                    }
                }

                TrimTransferLines();
            }
        }

        static bool IsOver(TransferInfo transfer) => transfer.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting);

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
            EndSignIn(cancel, _signInCancelled ? null : "Signing in took too long. Try again.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Signing in failed: {ExceptionType}", ex.GetType().Name);
            EndSignIn(cancel, ex is SignInException ? ex.Message : $"Signing in failed: {Failures.Describe(ex)}");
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

    /// <summary>
    /// Takes the backend into use. Whose sync folders these are is settled first, before anything can see the
    /// backend; the engines start once it is ready, which for a resumed Proton session can be later, when Proton
    /// can be reached.
    /// </summary>
    private async Task UseBackendAsync(IDriveBackend backend, CancellationToken cancellationToken)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (_backend is not null)
        {
            // Never two accounts' sessions at once: the engines of the one in use could no longer be stopped.
            _changes.Release();
            _logger.LogWarning("A second session was refused: one is already in use");
            await backend.DisposeAsync().ConfigureAwait(false);

            throw new ServiceException("Already signed in");
        }

        backend.ConnectionChanged += OnBackendConnectionChanged;
        backend.HeldItemsChanged += OnHeldItemsChanged;
        backend.ChangedKeysChanged += OnChangedKeysChanged;
        backend.EditorsProven += OnEditorsProven;
        backend.Ended += OnBackendEnded;
        backend.CheckEditorRoles = _settings.CheckEditorRoles;
        if (backend is ProtonDriveBackend proton) proton.SetTransferRates(_settings.UploadKiB, _settings.DownloadKiB);

        if (backend.Browser is ProtonDriveBrowser devices && _folders.AccountId == backend.AccountId)
            foreach (var folder in _folders.Folders) devices.RememberComputer(folder.RemoteFolderId, folder.ComputerShare, folder.ComputerRoot);
        var ready = backend.WaitUntilReadyAsync(_stopping.Token);

        try
        {
            lock (_lock)
            {
                // A session that ended by itself leaves its transfers listed, as stopped, and their lines in the activity
                // list: for whoever signs in again, not for somebody else.
                if (_transfersOf is { } whose && whose != backend.AccountId)
                {
                    ForgetTransfers();
                }

                _transfersOf = backend.AccountId;
            }

            TakeUpUnfinishedUploads(backend.AccountId);
            if (AnotherAccountThanSetUp(backend) is { } other)
            {
                // Not the account this computer is set up for (the browser was signed in to another, most likely).
                // Nothing of what is set up is taken up or removed, and nothing is synced, until the user says which
                // account the computer is for. Which account signed in is the server's word: it is asked about, not acted on.
                _logger.LogWarning("Signed in to another account than the one this computer is set up for; nothing is synced until the user chooses");
                lock (_lock)
                {
                    _otherAccount = other;
                    _backend = backend;
                    _backendReady = ready.IsCompletedSuccessfully;
                }

                if (ready.IsCompletedSuccessfully)
                {
                    return;
                }
            }
            else
            {
                TakeIntoUse(backend);
                lock (_lock)
                {
                    _backend = backend;
                    _backendReady = ready.IsCompletedSuccessfully;
                }

                QueueMountsOfSession();
            }

            if (ready.IsCompletedSuccessfully)
            {
                await StartSyncingAsync(backend, cancellationToken).ConfigureAwait(false);

                return;
            }
        }
        finally
        {
            _changes.Release();
        }

        _ = StartWhenReadyAsync(backend, ready);
    }

    private async Task StartWhenReadyAsync(IDriveBackend backend, Task ready)
    {
        try
        {
            await ready.ConfigureAwait(false);
            await _changes.WaitAsync(_stopping.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The session ended before it could be resumed. That may have happened before anyone was listening
            // for it, so it is dealt with here too (whichever comes first does it).
            _logger.LogInformation("The Drive did not become ready: {ExceptionType}", ex.GetType().Name);
            OnBackendEnded(backend, ex is SignInException ? ex.Message : Failures.Describe(ex));

            return;
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (_backend == backend)
            {
                lock (_lock)
                {
                    _backendReady = true;
                }

                await StartSyncingAsync(backend, _stopping.Token).ConfigureAwait(false);
            }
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
    /// Removes from this computer what was set up for an account, as a sign-out does, without ending a session: the
    /// sync folders off the list (their files stay where they are), the engines' own records of them, the DA Drive
    /// code, the keys of encrypted folders, change records, what was held, the journal and its key, and downloads kept
    /// for a restore. Called holding <see cref="_changes"/>.
    /// </summary>
    private async Task ForgetAccountSetUpAsync()
    {
        await StopEnginesAsync().ConfigureAwait(false);
        await UnmountAllAsync().ConfigureAwait(false);
        var storesKept = 0;
        foreach (var folder in _folders.Folders)
        {
            // One whose engine is still stopping is forgotten when it has stopped. By then this other account is
            // signed in, and its store stays where it is (ForgetAfterStopAsync), which is what is said below.
            if (await ForgetFolderAsync(folder).ConfigureAwait(false) is var forgotten && (forgotten == Forgotten.StoreKept || (forgotten == Forgotten.Later && folder.OnDemand)))
            {
                storesKept++;
            }
        }

        ForgetLeftovers();
        ForgetRecords();
        ForgetCodeKept();
        LetGoOfEncryptedFolders(forget: true);
        SaveFolders(SyncFolderList.Empty with { NextId = _folders.NextId });
        lock (_lock)
        {
            _records = null;
            ClearRecordsRunState();
            _code = null;
            _codeProblem = null;
            _activity.Clear();
            _transferLines.Clear();
            _heldBack.Clear();
            _failing.Forget();
            _heldItems = null;
            _openFailures.Clear();
            _refusedMoves.Clear();
            ForgetDriveCheck();
        }

        ForgetListings();
        Gate.Reset();
        _safety?.Changed();
        if (_journal is not null)
        {
            await _journal.DisposeAsync().ConfigureAwait(false);
            _journal = null;
        }

        ChangeJournal.Wipe(_paths.JournalDirectory);
        _vault?.Delete(ChangeJournal.KeyName);
        ApplyJournalSetting();
        ClearRestoreDownloads();
        ClearFolderDownloadRecords();
        _detailedLog?.Set(false);
        _detailedLog?.Set(_settings.DetailedLog);
        if (storesKept > 0)
        {
            _foldersNotice = $"Some downloaded files of the other account's folders with files on demand could not be moved to where the folders were shown. They are still in {_paths.OnDemandDirectory}.";
        }
    }

    /// <summary>The account signed in is not the one this computer is set up for, and the user has not yet said which it is for. Under the lock.</summary>
    private OtherAccountInfo? _otherAccount;

    /// <summary>What is kept from before is taken up for the account that signed in. Called holding <see cref="_changes"/>.</summary>
    private void TakeIntoUse(IDriveBackend backend)
    {
        KeepFoldersToTheirAccount(backend);
        TakeUpHeldItems(backend);
        TakeUpCode(backend);
        TakeUpEncryptedFolders(backend);
        TakeUpRecords(backend);
    }

    /// <summary>
    /// Whether this computer is set up for another account than the one signing in: it has sync folders, or a DA Drive
    /// code, that were set up with another. With nothing set up there is nothing to ask about.
    /// </summary>
    private OtherAccountInfo? AnotherAccountThanSetUp(IDriveBackend backend)
    {
        if (backend.Kind != "proton")
        {
            return null;
        }

        var hasCode = false;
        string? codeAccount = null;
        try
        {
            hasCode = _vault?.Read(CodeSecretItem) is not null;
            codeAccount = hasCode ? _vault?.ReadString(CodeAccountItem) : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or Secrets.VaultItemUnreadableException or IOException or UnauthorizedAccessException)
        {
            // Not to be read: not a reason to ask, and never one to delete it.
        }

        var foldersOfAnother = _folders.AccountId is { } owner && owner != backend.AccountId && _folders.Folders.Count > 0;
        var codeOfAnother = hasCode && (codeAccount ?? _folders.AccountId) is { } codeOwner && codeOwner != backend.AccountId;

        return foldersOfAnother || codeOfAnother
            ? new OtherAccountInfo(_folders.AccountName, foldersOfAnother ? _folders.Folders.Count(f => f.Archive is null) : 0,
                foldersOfAnother ? _folders.Folders.Count(f => f.Encrypted && f.Archive is null) : 0, hasCode,
                foldersOfAnother ? _folders.Folders.Count(f => f.Archive is not null) : 0,
                foldersOfAnother ? _folders.Folders.Count(f => f.Archive is not null && f.Encrypted) : 0)
            : null;
    }

    private void ThrowIfOtherAccount()
    {
        lock (_lock)
        {
            if (_otherAccount is not null)
            {
                throw new ServiceException("This computer is set up for another Proton account than the one signed in. Say first which account it is for.");
            }
        }
    }

    /// <summary>
    /// The user's answer "sign in as the account this computer is set up for": this session is ended, as one the
    /// server ended would be, and everything set up stays as it is for that account to sign in again.
    /// </summary>
    public Task SignInAsSetUpAccountAsync(CancellationToken cancellationToken)
    {
        IDriveBackend backend;
        string? setUpFor;
        lock (_lock)
        {
            if (_otherAccount is not { } other || _backend is not { } signedIn)
            {
                throw new ServiceException("There is nothing to answer: this computer is set up for the account signed in.");
            }

            (backend, setUpFor) = (signedIn, other.SetUpFor);
            _otherAccount = null;
        }

        OnBackendEnded(backend, setUpFor is null
            ? "Sign in with the Proton account this computer is set up for. If your browser is signed in to another account, sign out of it there first, or use a private window."
            : $"Sign in as {setUpFor}, the Proton account this computer is set up for. If your browser is signed in to another account, sign out of it there first, or use a private window.");

        return Task.CompletedTask;
    }

    /// <summary>
    /// The user's answer "this computer is for the account signed in now": what was set up for the other account is
    /// removed from this computer (its sync folders off the list, their files left where they are; its DA Drive code,
    /// the keys of its encrypted folders, its change records, journal and held items), and this account is taken into use.
    /// </summary>
    public async Task UseThisAccountAsync(CancellationToken cancellationToken)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IDriveBackend backend;
            lock (_lock)
            {
                if (_otherAccount is null || _backend is not { } signedIn)
                {
                    throw new ServiceException("There is nothing to answer: this computer is set up for the account signed in.");
                }

                backend = signedIn;
            }

            await ForgetAccountSetUpAsync().ConfigureAwait(false);
            lock (_lock)
            {
                _otherAccount = null;
                _accountNotice = null;
            }

            TakeIntoUse(backend);
            if (_backendReady)
            {
                await StartSyncingAsync(backend, _stopping.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>
    /// Sync folders are only ever synced with the account they were set up with. Called for the account that is taken
    /// into use, holding <see cref="_changes"/>: a list left from another account (which by now holds no folder, or
    /// the user has said to switch) is made this account's.
    /// </summary>
    private void KeepFoldersToTheirAccount(IDriveBackend backend)
    {
        if (_folders.AccountId is { } owner && owner != backend.AccountId)
        {
            var count = _folders.Folders.Count;
            var encrypted = _folders.Folders.Any(f => f.Encrypted);
            foreach (var folder in _folders.Folders)
            {
                DeleteEngineState(folder.Id);
            }

            SaveFolders(SyncFolderList.Empty with { NextId = _folders.NextId, AccountId = backend.AccountId, AccountName = backend.AccountName });
            Gate.Reset();
            _accountNotice = count == 0 ? null : count == 1
                ? "This is not the account the sync folder was set up with, so it was taken off the list. Its files are untouched."
                : $"This is not the account the {count} sync folders were set up with, so they were taken off the list. Their files are untouched.";
            if (encrypted)
            {
                // As at a sign-out: nothing of the other account's stays in use here.
                _accountNotice += " The other account's DA Drive code and the keys of its encrypted folders are not kept on this computer any more: those folders open with the code you kept elsewhere, signed in to that account.";
            }

            _logger.LogWarning("Signed in to another account; {Count} sync folders taken off the list", count);
        }
        else if (_folders.AccountId is null || _folders.AccountName != backend.AccountName || _folders.SignedOutSinceUtc is not null)
        {
            // Whose they are, by ID and (for saying so, should another account sign in one day) by address.
            SaveFolders(_folders with { AccountId = backend.AccountId, AccountName = backend.AccountName, SignedOutSinceUtc = null });
        }
    }

    /// <summary>
    /// The held Drive items kept from before are listed again if they are on this account, and forgotten if not. Called
    /// holding <see cref="_changes"/>.
    /// </summary>
    private void TakeUpHeldItems(IDriveBackend backend)
    {
        IReadOnlyList<HeldDriveItem>? kept = null;
        IReadOnlyList<(string LinkId, Proton.Drive.Sdk.Nodes.UnverifiedPart Part)>? accepted = null;
        lock (_lock)
        {
            if (_heldItems is { } held && held.AccountId != backend.AccountId)
            {
                _heldItems = null;
                _heldPlaces.Clear();
            }

            kept = _heldItems?.Items;
            accepted = _heldItems?.Accepted;
            _heldItems = (backend.AccountId, kept ?? backend.HeldItems, accepted ?? backend.AcceptedParts);
        }

        // What the user accepted first: the items read from now on are let through on it.
        if (accepted is { Count: > 0 })
        {
            backend.RestoreAcceptedParts(accepted);
        }

        if (kept is { Count: > 0 })
        {
            backend.RestoreHeldItems(kept);
        }

        _safety?.Changed();
    }

    /// <summary>The backend is ready: start syncing. Called holding <see cref="_changes"/>.</summary>
    private async Task StartSyncingAsync(IDriveBackend backend, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            // Not the account the sync folders are for: nothing of them is synced with this one.
            if (_otherAccount is not null)
            {
                return;
            }
        }

        _ = KeepStorageUseFreshAsync(backend);
        _ = KeepInvitationsFreshAsync(backend);

        if (backend.ClockSkew is not null)
        {
            HoldForClock(backend);

            return;
        }

        _clockHeld = false;

        // A sign seen before the backend was taken up (at sign-in) is taken up here, and so is Proton taking this app
        // again after a refusal kept from before.
        await SettleProtonChangeAsync(backend).ConfigureAwait(false);

        if (_protonChange is { SyncAnyway: false })
        {
            return;
        }

        foreach (var folder in _folders.Folders.Where(f => !f.Paused))
        {
            await StartEngineAsync(folder, cancellationToken).ConfigureAwait(false);
        }
    }

    private void OnBackendConnectionChanged(object? sender, EventArgs e)
    {
        if (sender is IDriveBackend backend)
        {
            _ = FollowClockAsync(backend);
            _ = FollowProtonChangeAsync(backend);
            if (backend.ConnectionProblem is not null && _backendReady)
            {
                _ = LookWhileUnreachableAsync(backend);
            }
        }

        OnChanged();
    }

    private int _lookingWhileUnreachable;

    /// <summary>
    /// While Proton does not answer a started session, the sync folders are asked to look at the Drive now and then:
    /// that Proton answers again is learned from a request that is answered, and the engine's own next one may be a
    /// minute and a half away. Each look is the engine's own, no more often than its throttle allows.
    /// </summary>
    private async Task LookWhileUnreachableAsync(IDriveBackend backend)
    {
        if (Interlocked.Exchange(ref _lookingWhileUnreachable, 1) != 0)
        {
            return;
        }

        try
        {
            while (_backend == backend && backend.ConnectionProblem is not null)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), _stopping.Token).ConfigureAwait(false);
                LookNow();
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            Interlocked.Exchange(ref _lookingWhileUnreachable, 0);
        }
    }

    /// <summary>
    /// While this computer's clock and Proton's differ by more than signatures may be moved, nothing is synced: what is
    /// signed then is dated wrong, and comes back held as an earlier version, or as not yet valid, for good. Syncing
    /// starts again once they agree. Called holding <see cref="_changes"/>.
    /// </summary>
    private void HoldForClock(IDriveBackend backend)
    {
        if (_clockHeld)
        {
            return;
        }

        _clockHeld = true;
        _logger.LogWarning("This computer's clock and Proton's differ too much: syncing waits until they agree");
        _ = ProbeClockAsync(backend);
    }

    /// <summary>Stops or starts syncing as the clocks come to differ, or agree again.</summary>
    private async Task FollowClockAsync(IDriveBackend backend)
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
            if (_backend != backend || !_backendReady)
            {
                return;
            }

            if (backend.ClockSkew is not null && !_clockHeld)
            {
                HoldForClock(backend);
                await StopEnginesAsync().ConfigureAwait(false);
            }
            else if (backend.ClockSkew is null && _clockHeld)
            {
                _clockHeld = false;
                _logger.LogInformation("This computer's clock and Proton's agree again: syncing starts");
                await StartSyncingAsync(backend, _stopping.Token).ConfigureAwait(false);
            }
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

    /// <summary>While syncing waits for the clocks, Proton is asked now and then, so that its time is known again.</summary>
    private async Task ProbeClockAsync(IDriveBackend backend)
    {
        try
        {
            while (_clockHeld && _backend == backend)
            {
                await Task.Delay(ClockProbeInterval, _stopping.Token).ConfigureAwait(false);
                try
                {
                    await backend.GetStorageUseAsync(_stopping.Token).WaitAsync(BrowserCallLimit, _stopping.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !_stopping.IsCancellationRequested)
                {
                    // Asked again later; any answer at all gives the time.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    private void ThrowIfClockHeld()
    {
        if (_clockHeld)
        {
            throw new ServiceException("This computer's clock is too far from Proton's, so nothing is changed on your Drive until it is set right.");
        }
    }

    /// <summary>An item on the Drive was held: it is kept, so that it is still listed after a restart.</summary>
    private void OnHeldItemsChanged(object? sender, EventArgs e)
    {
        lock (_lock)
        {
            if (_backend is { } backend)
            {
                _heldItems = (backend.AccountId, backend.HeldItems, backend.AcceptedParts);
            }
        }

        _safety?.Changed();
        OnChanged();
    }

    /// <summary>
    /// The session ended on Proton's side. Syncing stops and the stored session is forgotten, but the sync folders
    /// stay on the list: signing in again with the same account carries on where it left off.
    /// </summary>
    private void OnBackendEnded(object? sender, string reason)
    {
        if (sender is not IDriveBackend backend)
        {
            return;
        }

        // A sign-in that starts while this session is still being closed waits for that (SessionClosedAsync).
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            _sessionClosing = closed.Task;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _changes.WaitAsync(_stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                closed.TrySetResult();

                return;
            }

            try
            {
                if (_backend != backend)
                {
                    return;
                }

                Unsubscribe(backend);
                await StopEnginesAsync().ConfigureAwait(false);
                await UnmountAllAsync().ConfigureAwait(false);

                // The code and the change records stay in the vault, for the account they are for, and are taken up
                // from there by whoever signs in next (which need not be the same account): nothing of them stays in use.
                LetGoOfRecordsAndCode();
                LetGoOfEncryptedFolders(forget: false);

                lock (_lock)
                {
                    // What is held stays listed until the user signs in again (or signs out).
                    _heldItems = (backend.AccountId, backend.HeldItems, backend.AcceptedParts);
                    _openFailures.Clear();
                    _refusedMoves.Clear();
                    _backend = null;
                    _backendReady = false;
                    _storage = null;
                    _invitations = null;
                    _invitationsRead = null;
                    ResetTrashListing();
                    _signInError = reason;

                    // The session is over: nothing more goes to or comes from the Drive under it. (The transfers stay
                    // listed, as stopped.) Not run here, under the lock: what a stop sets off.
                    foreach (var cancel in _transferCancels.Values)
                    {
                        StopTransfer(cancel);
                    }
                }

                try
                {
                    await _provider.SessionEndedAsync(backend, _vault, CancellationToken.None).WaitAsync(EngineStopLimit).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Forgetting the ended session failed: {ExceptionType}", ex.GetType().Name);
                }

                await backend.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                closed.TrySetResult();
                _changes.Release();
            }

            OnChanged();
        });
    }

    /// <summary>
    /// Waits, for a limited time, until a session the server ended has been closed here: what it kept (when each item
    /// was last seen signed) is saved by then, so the session that follows reads all of it. A sign-in started in the
    /// moment between "signed out" showing and that save would otherwise start from an older record, and take a name
    /// or version put back by the server for a new one.
    /// </summary>
    private async Task SessionClosedAsync(CancellationToken cancellationToken)
    {
        Task closing;
        lock (_lock)
        {
            closing = _sessionClosing;
        }

        try
        {
            await closing.WaitAsync(SessionCloseLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("The session before was not closed in time; signing in goes on without waiting for it");
        }
    }

    private void Unsubscribe(IDriveBackend backend)
    {
        backend.ConnectionChanged -= OnBackendConnectionChanged;
        backend.HeldItemsChanged -= OnHeldItemsChanged;
        backend.ChangedKeysChanged -= OnChangedKeysChanged;
        backend.EditorsProven -= OnEditorsProven;
        backend.Ended -= OnBackendEnded;
    }

    /// <summary>Someone was proven an editor of one of the user's shares: what they signed, held till now, is read again.</summary>
    private void OnEditorsProven(object? sender, EventArgs e) => RecheckHeldItems();

    /// <summary>Another's keys were found changed, or trusted again: the app shows which wait for the user's word.</summary>
    private void OnChangedKeysChanged(object? sender, EventArgs e) => OnChanged();

    /// <summary>The backend whose storage use is kept fresh, so that it is asked by one round only.</summary>
    private IDriveBackend? _storageUseFor;

    /// <summary>How often Proton is asked how much of the Drive is used, while signed in: what syncs changes it.</summary>
    private static readonly TimeSpan StorageUseEvery = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Asks how much of the Drive is used when the account is taken up, and again every so often for as long as it is
    /// the account in use: the figure on the Account page is otherwise the one from sign-in for good.
    /// </summary>
    private async Task KeepStorageUseFreshAsync(IDriveBackend backend)
    {
        // Syncing is started again after a hold (the clock, a change of Proton's, the user's word): one round for a backend.
        if (Interlocked.Exchange(ref _storageUseFor, backend) == backend)
        {
            return;
        }

        try
        {
            while (_backend == backend)
            {
                await RefreshStorageAsync(backend).ConfigureAwait(false);
                await Task.Delay(StorageUseEvery, _stopping.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    /// <summary>
    /// How long after the last delete from the trash Proton is asked once more how much of the Drive is used. Proton
    /// counts what was deleted a little after it says it is deleted (seen on a real account: asked right away, the
    /// figure was the one from before, and stayed on the Account page until the next regular look).
    /// </summary>
    internal TimeSpan StorageSettlesAfter { get; set; } = TimeSpan.FromSeconds(30);

    private CancellationTokenSource? _storageLookAgain;

    /// <summary>
    /// After items were deleted for good: the figure is asked for at once, and once more a while after the last of
    /// them (a trash emptied a hundred items at a time is asked about once at its end, not a hundred times).
    /// </summary>
    private async Task RefreshStorageAfterDeletingAsync(IDriveBackend backend)
    {
        var again = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        Interlocked.Exchange(ref _storageLookAgain, again)?.Cancel();
        try
        {
            await RefreshStorageAsync(backend).ConfigureAwait(false);
            await Task.Delay(StorageSettlesAfter, again.Token).ConfigureAwait(false);
            if (_backend == backend)
            {
                await RefreshStorageAsync(backend).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping, or more was deleted since: that delete asks again.
        }
        finally
        {
            Interlocked.CompareExchange(ref _storageLookAgain, null, again);
            again.Dispose();
        }
    }

    private async Task RefreshStorageAsync(IDriveBackend backend)
    {
        try
        {
            var storage = await backend.GetStorageUseAsync(CancellationToken.None).WaitAsync(BrowserCallLimit).ConfigureAwait(false);
            lock (_lock)
            {
                if (_backend != backend)
                {
                    // An answer for an account that is no longer the one in use: not shown as this one's.
                    return;
                }

                _storage = storage;
            }

            OnChanged();
        }
        catch (Exception ex)
        {
            _logger.LogInformation("Storage use could not be read: {ExceptionType}", ex.GetType().Name);
        }
    }

    /// <summary>
    /// Starts a sync folder's engine. Called holding <see cref="_changes"/>, so every other change waits for it: the
    /// folder's disk is given a limited time to answer. One that does not is let go of: the folder's card says so,
    /// the change in hand goes on, and the engine is taken up when (and if) its start comes back.
    /// </summary>
    private async Task StartEngineAsync(SyncFolder folder, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _folders).Folders.FirstOrDefault(f => f.Id == folder.Id) is { Removing: not null } || folder.Removing is not null)
        {
            // Its removal began and has not ended: part of its store may be gone, which an engine would take for files
            // the user deleted. It is never started again; its removal is finished (FinishRemovalsBegunAsync, or the
            // user's "Stop syncing").
            lock (_lock)
            {
                _folderProblems[folder.Id] = (RemovalPendingText, Missing: false);
            }

            return;
        }

        var backend = _backend;
        if (backend is null || !_backendReady || SyncWaits)
        {
            // Started once the backend is ready, the clocks agree, and Proton has changed nothing this build cannot follow.
            return;
        }

        lock (_lock)
        {
            if (_restoresLetGo.ContainsKey(folder.Id))
            {
                // A restored file is still being put in place: started once it has (LetGoOfRestore).
                return;
            }

            if (RecordsWaitOf(folder) is not null)
            {
                // Its change records' starting point is being read, or records were on and are not now: started once
                // it no longer waits (StartFoldersWaitingForRecordsAsync), or by the user's word (SyncWithoutRecordsCheckAsync).
                return;
            }
        }

        lock (_lock)
        {
            if (_removeWhenStopped.Contains(folder.Id))
            {
                // Its adding was cancelled: it goes, it does not start.
                return;
            }

            if (_folderProblems.TryGetValue(folder.Id, out var said) && IsApartProblem(said.Message))
            {
                // Its Drive folder and another sync folder's are one inside the other: started once they are apart
                // (StartWhenApartAsync), or one of the two is taken off the list.
                return;
            }

            if (IsStillStopping(folder.Id))
            {
                // Two engines on one folder's records would each act on what the other did: started once the old one has
                // stopped (ForgetWhenStoppedAsync).
                _folderProblems[folder.Id] = (StillStoppingProblem, Missing: false);

                return;
            }

            if (_stillStarting.TryGetValue(folder.Id, out var earlier) && !earlier.IsCompleted)
            {
                // The same: its start from before has not come back from the disk yet (TakeUpWhenStartedAsync).
                _folderProblems[folder.Id] = (StillStartingProblem, Missing: false);

                return;
            }
        }

        // A start of its own for this go, ended when the folder is paused or removed, or the account goes.
        var start = new CancellationTokenSource();
        lock (_lock)
        {
            _starts[folder.Id] = start;
        }

        var preparing = Task.Run(() => PrepareEngineAsync(folder, backend, cancellationToken, start.Token), CancellationToken.None);
        PreparedEngine prepared;
        try
        {
            prepared = await preparing.WaitAsync(_folderOptions.StartLimit ?? FolderStartLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException || (ex is OperationCanceledException && !preparing.IsCompleted))
        {
            lock (_lock)
            {
                _stillStarting[folder.Id] = preparing;
                _folderProblems[folder.Id] = (StillStartingProblem, Missing: false);
            }

            _logger.LogWarning("Sync folder {FolderId} did not answer in time while its engine was starting; it is not synced until it does", folder.Id);
            _ = TakeUpWhenStartedAsync(folder.Id, backend, preparing, start);
            if (ex is OperationCanceledException)
            {
                throw;
            }

            return;
        }
        catch
        {
            EndOfStart(folder.Id, start);

            throw;
        }

        EndOfStart(folder.Id, start);
        TakeUp(prepared);
    }

    /// <summary>A start has come back: its token is no longer the folder's.</summary>
    private void EndOfStart(int folderId, CancellationTokenSource start)
    {
        lock (_lock)
        {
            if (_starts.GetValueOrDefault(folderId) == start)
            {
                _starts.Remove(folderId);
            }
        }

        start.Dispose();
    }

    /// <summary>Whether an engine could not start because its own record of the folder (its databases) cannot be read as one.</summary>
    private static bool IsDamagedRecord(Exception exception)
    {
        for (Exception? at = exception; at is not null; at = at.InnerException)
        {
            if (at.GetType().Name == "SqliteException")
            {
                return true;
            }
        }

        return exception is AggregateException many && many.InnerExceptions.Any(IsDamagedRecord);
    }

    /// <summary>A sync folder's engine as far as its disk has to answer for it: started, or why not.</summary>
    /// <param name="Problem">Why no engine was made though the folder is where it was set up (an encrypted folder whose key is not here); null otherwise.</param>
    /// <param name="Inside">The sync folder whose Drive folder this one's was found inside: no engine was made, and that one is stopped too.</param>
    private sealed record PreparedEngine(SyncFolder Folder, FolderSync? Engine, ContentRecords? Content, bool Started, bool InPlace, string? TrashProblem, string? Problem = null, SyncFolder? Inside = null);

    /// <summary>
    /// Everything about starting a folder's engine that waits on the folder's disk. Changes nothing that is shared (but
    /// the folder's content record, opened once and kept): <see cref="TakeUp"/> does that, when the result is used.
    /// </summary>
    /// <param name="whileWanted">Cancelled when the folder is no longer to be started: see <see cref="_starts"/>.</param>
    private async Task<PreparedEngine> PrepareEngineAsync(SyncFolder folder, IDriveBackend backend, CancellationToken cancellationToken, CancellationToken whileWanted)
    {
        if (_folderOptions.BeforeEngineStart is { } before)
        {
            await before(folder.LocalPath).ConfigureAwait(false);
        }

        // A folder set up before its file system was recorded gets it recorded, if it is still the folder that was set
        // up by its ID (saved by TakeUp).
        if (folder.LocalFileSystemId == 0 && LinuxRootInspector.TryIdentify(folder.LocalPath, out var now) && now.FolderId == folder.LocalFolderId)
        {
            folder = folder with { LocalFileSystemId = now.FileSystemId };
        }

        if (!new LinuxRootInspector().IsInPlace(folder.Root))
        {
            return new PreparedEngine(folder, null, null, Started: false, InPlace: false, null);
        }

        // Each step from here looks whether the folder is still to be started (a Cancel in the wizard, a Remove): they
        // did not, and a removed folder's state folder was made again, and its content record opened again.
        whileWanted.ThrowIfCancellationRequested();

        // The same files on the disk as another sync folder: a bind mount of one inside the other, made (or its folder
        // moved) since the two were set up. Neither path nor file ID says so, where each lies on its disk does. Looked
        // at again with the folder's own path (StartWhenBackAsync) until the two are apart.
        if (SharingFilesOnDisk(folder, Volatile.Read(ref _folders).Folders) is { } sharing)
        {
            return new PreparedEngine(folder, null, null, Started: false, InPlace: false, null, SameFilesText(sharing));
        }

        // Proton's engine starts on a folder that is in the Drive's trash as on any other, and then says nothing and
        // syncs nothing: asked first, and said.
        if (await DriveFolderStateAsync(folder.RemoteFolderId, backend, cancellationToken).ConfigureAwait(false) == DriveFolderState.Gone)
        {
            return new PreparedEngine(folder, null, null, Started: false, InPlace: true, null, DriveFolderGoneText);
        }

        // Moved into another sync folder's Drive folder on the web, or by another computer, while DA Drive was not
        // looking: both would sync the same files. Asked at every start; the other way round (another moved into this
        // one) is found by that one's start, and by this one's engine as soon as a listing reaches it.
        whileWanted.ThrowIfCancellationRequested();
        if (await InsideAnotherAsync(folder, backend, cancellationToken).ConfigureAwait(false) is { } outer)
        {
            return new PreparedEngine(folder, null, null, Started: false, InPlace: true, null, OverlapText(outer, inside: true), outer);
        }

        // A sync folder set up as encrypted is never synced as a plain one: without its key, or away from the top of
        // the Drive, it is not synced at all, and its card says why.
        EncryptedFolder? encrypted = null;
        whileWanted.ThrowIfCancellationRequested();
        if (folder.Encrypted)
        {
            (encrypted, var keyProblem) = await KeyForAsync(folder, backend, cancellationToken).ConfigureAwait(false);
            var problem = keyProblem ?? await EncryptedPlaceProblemAsync(folder, backend, cancellationToken).ConfigureAwait(false);
            if (encrypted is null || problem is not null)
            {
                return new PreparedEngine(folder, null, null, Started: false, InPlace: true, null, problem);
            }

            var stateDirectory = EngineStateOf(folder.Id);
            whileWanted.ThrowIfCancellationRequested();
            TakeUpNotOurs(folder, syncedBefore: Directory.Exists(stateDirectory) && Directory.EnumerateFileSystemEntries(stateDirectory).Any(entry => !entry.StartsWith(NotOursFile(folder.Id), StringComparison.Ordinal)));
        }

        // Read and decrypted outside the lock, which the state is read under (called holding _changes, so no other
        // start of this folder can come between).
        ContentRecords? content;
        lock (_lock)
        {
            _content.TryGetValue(folder.Id, out content);
        }

        whileWanted.ThrowIfCancellationRequested();
        if (content is null)
        {
            var opened = ContentRecords.Open(_vault, folder.Id, _loggerFactory.CreateLogger<ContentRecords>(), _folderOptions.ContentRecordsSaveDelay);
            lock (_lock)
            {
                _content[folder.Id] = opened;
            }

            content = opened;
        }

        lock (_lock)
        {
            if (_recheckContent.Remove(folder.Id))
            {
                content.MakePassDue();
                _safety?.Changed();
            }
        }

        var recordsLayers = RecordsLayers(folder);
        var engine = new FolderSync(
            folder,
            backend,
            Gate,
            () => _journal,
            EngineStateOf(folder.Id),
            _loggerFactory,
            _folderOptions,
            content,
            (fileId, path) => UploadRefusal(folder.Id, fileId, path),
            recordsLayers.Files,
            recordsLayers.Events)
        {
            Encrypted = encrypted,
            EncryptionWitness = encrypted is null ? null : new FolderWitness(this, folder.Id),
            DriveEventsWatch = recordsLayers.Watch,
            FolderRemovalRefusal = path => DamageInFolder(folder.Id, path),
            IsNameOfAnEncryptedFolder = encrypted is null ? OpensWithAKeyHere : null,
            IsOtherSyncFolder = id => Volatile.Read(ref _folders).Folders.Any(f => f.Id != folder.Id && f.RemoteFolderId == id),
            OnDemand = folder.OnDemand ? StoreFor(folder, content) : null,
        };

        engine.EncryptedInsideChanged += (_, _) => OnChanged();
        engine.OtherSyncFolderInside += (_, id) => _ = Task.Run(() => StopWhereOverlappingAsync(folder.Id, engine, id));

        engine.StatusChanged += (_, _) =>
        {
            EndWhatIsNoLongerOnItsWay(folder.Id);
            OnChanged();
        };
        engine.LeftWhenIdleChanged += (_, _) =>
        {
            EndWhatIsNoLongerOnItsWay(folder.Id);
            OnChanged();
        };
        engine.SkippedChanged += (_, _) => OnChanged();
        engine.UnverifiedChanged += (_, _) => OnChanged();
        engine.BeginListing = () => BeginListing(folder.Id);
        engine.ComparingWithDriveChanged += (_, _) => OnChanged();
        engine.ActivityChanged += (_, item) => RecordActivity(folder.Id, item);
        engine.ActivityChanged += (_, item) =>
        {
            // An item of a name the engine made for a copy it keeps: the copy is kept (see KeptCopies).
            if (item.Status is SyncActivityItemStatus.Succeeded && engine.Kept.Took(item.Name) is { } made)
            {
                RecordKeptCopy(folder.Id, item.RelativeParentFolderPath is { Length: > 0 } below ? Path.Combine(below, item.Name) : item.Name, made.Why);
            }
        };
        engine.Kept.Kept += (path, why, _) => RecordKeptCopy(
            folder.Id,
            path.StartsWith(folder.LocalPath + "/", StringComparison.Ordinal) ? path[(folder.LocalPath.Length + 1)..] : Path.GetFileName(path),
            why);
        engine.FileMatched += (path, size, unchanged) => RecordMatched(folder.Id, path, size, unchanged);
        engine.WatchingProblem += (_, problem) =>
        {
            lock (_lock)
            {
                if (problem is not null)
                {
                    _folderProblems.TryAdd(folder.Id, (problem, Missing: false));
                }
                else if (_folderProblems.TryGetValue(folder.Id, out var shown) && shown.Message.StartsWith(WatchingStoppedPrefix, StringComparison.Ordinal))
                {
                    _folderProblems.Remove(folder.Id);
                }
            }

            OnChanged();
        };
        engine.Comparing += (_, progress) =>
        {
            lock (_lock)
            {
                if (progress is { } at)
                {
                    _comparing[folder.Id] = at;
                }
                else
                {
                    _comparing.Remove(folder.Id);
                }
            }

            OnChanged();
        };
        engine.FileWritten += (_, path) =>
        {
            IntegrityCheck? check;
            lock (_lock)
            {
                _checks.TryGetValue(folder.Id, out check);
            }

            check?.CheckSoon(path);
        };
        engine.RootGone += (_, _) => _ = Task.Run(() => StopWhereGoneAsync(folder.Id, engine));
        engine.DriveFolderGone += (_, _) => _ = Task.Run(() => StopWhereDriveFolderGoneAsync(folder.Id, engine));

        bool started;
        string? startProblem = null;
        try
        {
            started = await engine.StartAsync(cancellationToken, whileWanted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (whileWanted.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // No longer wanted while it was starting (at its first comparison, most likely): no engine was made.
            _logger.LogInformation("The start of sync folder {FolderId} was ended: it is no longer to be started", folder.Id);
            await engine.DisposeAsync().ConfigureAwait(false);

            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The sync engine for sync folder {FolderId} failed to start", folder.Id);
            started = false;
            if (ex is Sync.FolderStartRefusedException refused)
            {
                startProblem = refused.Message;
            }
            else if (IsDamagedRecord(ex))
            {
                startProblem = folder.Encrypted ? EncryptedRecordDamagedText : RecordDamagedText;
            }
        }

        if (_folderOptions.AfterEngineStart is { } afterStart)
        {
            await afterStart(folder.LocalPath).ConfigureAwait(false);
        }

        // Looked at before taking the lock: the disk may be slow, or gone.
        var inPlace = started || new LinuxRootInspector().IsInPlace(folder.Root);
        var trashProblem = started ? (_folderOptions.Trash ?? new DesktopTrash()).Check(folder.LocalPath) : null;

        return new PreparedEngine(folder, engine, content, started, inPlace, trashProblem, startProblem);
    }

    /// <summary>Takes a prepared engine into use, or says on the folder's card why it is not syncing. Called holding <see cref="_changes"/>.</summary>
    private void TakeUp(PreparedEngine prepared)
    {
        var (folder, engine, content, started, inPlace, trashProblem, _, _) = prepared;
        if (_folders.Folders.FirstOrDefault(f => f.Id == folder.Id) is { LocalFileSystemId: 0 } listed && folder.LocalFileSystemId != 0)
        {
            SaveFolders(_folders with { Folders = [.. _folders.Folders.Select(f => f.Id == folder.Id ? listed with { LocalFileSystemId = folder.LocalFileSystemId } : f)] });
            _logger.LogInformation("Recorded the file system of sync folder {FolderId}", folder.Id);
        }

        if (engine is null)
        {
            lock (_lock)
            {
                if (prepared.Problem == DriveFolderGoneText)
                {
                    SayDriveFolderGone(folder.Id);
                }
                else if (prepared.Inside is { } outer)
                {
                    SayApart(folder.Id, prepared.Problem!);
                    _ = Task.Run(() => HoldAlsoWhenFreeAsync(outer.Id, folder, otherInside: false));
                }
                else if (prepared.Problem is { } sharing && IsSameFilesProblem(sharing))
                {
                    SayMissing(folder.Id, sharing);
                }
                else if (prepared.Problem is { } why)
                {
                    _folderProblems[folder.Id] = (why, Missing: false);
                }
                else
                {
                    SayMissing(folder.Id);
                }
            }

            _logger.LogWarning(
                prepared.Problem is null ? "Sync folder {FolderId} is not the folder that was set up; it is not synced"
                : prepared.Inside is not null ? "The Drive folder of sync folder {FolderId} is inside another sync folder's; neither is synced"
                : IsSameFilesProblem(prepared.Problem) ? "Sync folder {FolderId} shares files on the disk with another sync folder (a bind mount); it is not synced"
                : "Sync folder {FolderId} cannot be synced as things are",
                folder.Id);

            return;
        }

        lock (_lock)
        {
            if (trashProblem is null)
            {
                _trashProblems.Remove(folder.Id);
            }
            else
            {
                _trashProblems[folder.Id] = trashProblem;
            }

            if (started)
            {
                _engines[folder.Id] = engine;
                if (folder.Encrypted)
                {
                    ScheduleHeaderCheck(folder.Id);
                }

                // Whatever was said of the folder while it was not syncing is over. Not so a failure of watching it
                // that came while the engine started: that is of the engine now running, and stays until watching resumes.
                if (!(_folderProblems.TryGetValue(folder.Id, out var shown) && shown.Message.StartsWith(WatchingStoppedPrefix, StringComparison.Ordinal)))
                {
                    _folderProblems.Remove(folder.Id);
                }

                // Archive updates verify ambiguous files inside the engine listing (LateAdoption.CheckArchiveAsync).
                // A concurrent background check could treat the very edit being archived as damage and hold its upload.
                if (folder.Archive is null)
                {
                    var integrity = _folderOptions.Integrity ?? new IntegrityCheckOptions();
                    _checkRate ??= new ReadRate(integrity.BytesPerSecond);
                    var check = new IntegrityCheck(
                        folder.LocalPath,
                        content!,
                        integrity,
                        () => engine.Status is not SyncStatus.Idle,
                        finding => OnDamagedFile(folder.Id, finding),
                        _loggerFactory.CreateLogger<IntegrityCheck>(),
                        seen => ForgetDamagedFilesGone(folder.Id, seen),
                        folder.LocalFolderId,
                        _checkRate)
                    {
                        Exclude = ExclusionsOf(folder),
                        LeftAlone = fileId => !_leftAlone.IsEmpty && _leftAlone.ContainsKey((folder.Id, fileId)),
                        HeldAsDamaged = fileId => IsHeldAsDamaged(folder.Id, fileId),
                        Progressed = OnChanged,
                        Interval = () => _settings.DamageCheckDays == 30 ? integrity.Interval : TimeSpan.FromDays(_settings.DamageCheckDays),
                        ScheduledRate = () => _settings.FasterDamageCheck ? _fasterCheckRate : _checkRate,
                    };
                    _checks[folder.Id] = check;
                    check.Start();
                }

                if (folder.OnDemand)
                {
                    QueueMount(folder);
                }

                if (_goneEarly.Remove(engine))
                {
                    // Its folder went away while it started: it stops as soon as this change is through.
                    _ = Task.Run(() => StopWhereGoneAsync(folder.Id, engine));
                }
                else if (_insideEarly.TryGetValue(engine, out var inner))
                {
                    // Another sync folder's Drive folder was found inside its own while it started: the same.
                    _insideEarly.Remove(engine);
                    _ = Task.Run(() => StopWhereOverlappingAsync(folder.Id, engine, inner));
                }
            }
            else if (inPlace)
            {
                _folderProblems[folder.Id] = (prepared.Problem ?? "Syncing could not start for this folder. DA Drive tries again from time to time.", Missing: false);

                // Tried again by itself: it waited for a pause and resume, or a restart (third review, S45).
                if (_startRetried.Add(folder.Id))
                {
                    _ = Task.Run(() => StartAgainAsync(folder.Id));
                }
            }
            else
            {
                SayMissing(folder.Id);
            }
        }
    }

    /// <summary>The sync folders whose engine failed to start while the folder was in place, and is tried again. Under <see cref="_lock"/>.</summary>
    private readonly HashSet<int> _startRetried = [];

    /// <summary>How long after an engine failed to start it is tried again, one after the other; the last is kept to.</summary>
    private static readonly TimeSpan[] StartAgainAfter = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1)];

    /// <summary>
    /// A sync folder in place whose engine failed to start is started again now and then, for as long as it is wanted,
    /// not syncing, and not said to be missing (which has a look of its own).
    /// </summary>
    private async Task StartAgainAsync(int folderId)
    {
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                await Task.Delay(_folderOptions.StartAgainAfter ?? StartAgainAfter[Math.Min(attempt, StartAgainAfter.Length - 1)], _stopping.Token).ConfigureAwait(false);
                await _changes.WaitAsync(_stopping.Token).ConfigureAwait(false);
                try
                {
                    SyncFolder? folder;
                    lock (_lock)
                    {
                        folder = _folders.Folders.SingleOrDefault(f => f.Id == folderId);
                        if (folder is null || folder.Paused || _engines.ContainsKey(folderId) || _awaitedBack.Contains(folderId))
                        {
                            return;
                        }
                    }

                    _logger.LogInformation("Starting sync folder {FolderId} again after its start failed", folderId);
                    await StartEngineAsync(folder, _stopping.Token).ConfigureAwait(false);
                    lock (_lock)
                    {
                        if (_engines.ContainsKey(folderId))
                        {
                            return;
                        }
                    }
                }
                finally
                {
                    _changes.Release();
                }

                OnChanged();
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
        finally
        {
            lock (_lock)
            {
                _startRetried.Remove(folderId);
            }

            OnChanged();
        }
    }

    /// <summary>
    /// Says that a sync folder is not where it was, and has it looked for until it is back or no longer wanted.
    /// Called holding <see cref="_lock"/>.
    /// </summary>
    /// <param name="sharing">What the folder says instead when it is in place, but shares files on the disk with another sync folder; or of the earlier copy of it at its path.</param>
    /// <param name="earlierCopy">What is at its path is an earlier copy of it (see <see cref="EarlierCopyAt"/>): said as missing, with a choice.</param>
    private void SayMissing(int folderId, string? sharing = null, bool earlierCopy = false)
    {
        _folderProblems[folderId] = (sharing ?? NotInPlace, Missing: sharing is null || earlierCopy);
        if (_awaitedBack.Add(folderId))
        {
            _ = Task.Run(() => StartWhenBackAsync(folderId));
        }
    }

    /// <summary>
    /// A sync folder went from its path while it was syncing (moved, renamed, removed, its disk unplugged): the folder
    /// says so at once and its engine is stopped, so that nothing is done to whatever is at the path now. Nothing is
    /// removed from the Drive for it. It syncs again when it is back (<see cref="StartWhenBackAsync"/>).
    /// </summary>
    private async Task StopWhereGoneAsync(int folderId, FolderSync engine)
    {
        lock (_lock)
        {
            if (_engines.GetValueOrDefault(folderId) == engine)
            {
                SayMissing(folderId);
            }
            else
            {
                // Still starting, or already let go of: TakeUp looks here.
                _goneEarly.AddOrUpdate(engine, this);

                return;
            }
        }

        _logger.LogWarning("Sync folder {FolderId} is no longer where it was; it is not synced until it is back", folderId);
        OnChanged();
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
            lock (_lock)
            {
                if (_engines.GetValueOrDefault(folderId) != engine)
                {
                    return;
                }
            }

            await StopEngineAsync(folderId, missing: true).ConfigureAwait(false);
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>
    /// Looks every few seconds for a sync folder that is not where it was, and starts syncing it once the folder that
    /// was set up is at its path again. A disk that does not answer is given a limited time, and is not asked a second
    /// time while the first look is still out. Ends when the folder syncs, is paused or is taken off the list. A folder
    /// that shares files on the disk with another sync folder is looked at the same way, until the two are apart (one
    /// unmounted, or taken off the list).
    /// </summary>
    private async Task StartWhenBackAsync(int folderId)
    {
        var every = _folderOptions.MissingLookEvery ?? MissingLookEvery;
        Task<(string? Why, ulong? Copy)>? looking = null;
        try
        {
            while (true)
            {
                await Task.Delay(every, _stopping.Token).ConfigureAwait(false);
                if (StillAwaitedBack(folderId) is not { } folder)
                {
                    return;
                }

                // Not looked at while a choice for an earlier copy of it at its path is carried out.
                EarlierCopyState? copy;
                lock (_lock)
                {
                    copy = _earlierCopies.GetValueOrDefault(folderId);
                }

                if (copy is { Working: true })
                {
                    continue;
                }

                // What keeps it from syncing here, if anything: not in place (an earlier copy of it there, or not), or
                // the same files as another's.
                looking ??= Task.Run(() => LookAt(folder, copy?.FileSystemId));
                if (await Task.WhenAny(looking, Task.Delay(MissingLookEvery, _stopping.Token)).ConfigureAwait(false) != looking)
                {
                    continue;
                }

                var (why, copyAt) = looking.IsCompletedSuccessfully ? looking.Result : ((string?)NotInPlace, (ulong?)null);
                looking = null;
                if (why is not null)
                {
                    var changed = false;
                    lock (_lock)
                    {
                        // Said as it is now: in place but sharing files, or shared and gone since; an earlier copy of
                        // it come, or gone. One waiting for "Go ahead" keeps saying so while the copy is the same.
                        if (StillAwaitedBack(folderId) is not null && _folderProblems.TryGetValue(folderId, out var said))
                        {
                            var stays = copyAt is { } at && _earlierCopies.TryGetValue(folderId, out var kept) && kept.FileSystemId == at;
                            if (copyAt is { } found && !stays)
                            {
                                _earlierCopies[folderId] = new EarlierCopyState(found);
                                _logger.LogInformation("What is at the path of sync folder {FolderId} is an earlier copy of it", folderId);
                            }
                            else if (copyAt is null)
                            {
                                _earlierCopies.Remove(folderId);
                            }

                            if (!stays && said.Message != why)
                            {
                                _folderProblems[folderId] = (why, Missing: why == NotInPlace || copyAt is not null);
                                changed = true;
                            }
                            else if (!stays && copyAt is not null)
                            {
                                changed = true;
                            }
                        }
                    }

                    if (changed)
                    {
                        OnChanged();
                    }

                    continue;
                }

                await _changes.WaitAsync(_stopping.Token).ConfigureAwait(false);
                try
                {
                    if (StillAwaitedBack(folderId) is not { } now)
                    {
                        return;
                    }

                    // Back: it no longer says that it is missing, whatever else keeps it from syncing right now (no
                    // connection, a wrong clock): that is said by itself, and it is started when that is over.
                    _logger.LogInformation("Sync folder {FolderId} is back where it was", folderId);
                    lock (_lock)
                    {
                        _folderProblems.Remove(folderId);
                    }

                    await StartEngineAsync(now, _stopping.Token).ConfigureAwait(false);
                }
                finally
                {
                    _changes.Release();
                }

                OnChanged();
            }
        }
        catch (Exception ex)
        {
            lock (_lock)
            {
                _awaitedBack.Remove(folderId);
            }

            if (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Looking for sync folder {FolderId} to come back failed: {ExceptionType}", folderId, ex.GetType().Name);
            }
        }
    }

    /// <summary>
    /// What keeps a folder that is not syncing from syncing at its path, if anything: not in place (with the earlier copy
    /// of it there, if that is what is there), or the same files as another sync folder's. Touches the disk.
    /// </summary>
    private (string? Why, ulong? Copy) LookAt(SyncFolder folder, ulong? knownCopy)
    {
        if (!new LinuxRootInspector().IsInPlace(folder.Root))
        {
            return EarlierCopyAt(folder, knownCopy) is { } earlier ? (EarlierCopyText, earlier) : (NotInPlace, null);
        }

        return SharingFilesOnDisk(folder, Volatile.Read(ref _folders).Folders) is { } sharing ? (SameFilesText(sharing), null) : (null, null);
    }

    /// <summary>The folder, if it is still on the list, not paused, not syncing and said to be missing (or to share files with another); otherwise it is no longer looked for.</summary>
    private SyncFolder? StillAwaitedBack(int folderId)
    {
        lock (_lock)
        {
            var folder = _folders.Folders.FirstOrDefault(f => f.Id == folderId);
            if (folder is { Paused: false } && !_engines.ContainsKey(folderId) && _folderProblems.TryGetValue(folderId, out var problem)
                && (problem.Message == NotInPlace || IsSameFilesProblem(problem.Message) || _earlierCopies.ContainsKey(folderId)))
            {
                return folder;
            }

            _awaitedBack.Remove(folderId);
            if (!(folder is { Paused: false } && _earlierCopies.TryGetValue(folderId, out var copy) && copy.Working))
            {
                _earlierCopies.Remove(folderId);
            }

            return null;
        }
    }

    /// <summary>How long the Drive is given to say whether a sync folder's Drive folder is there.</summary>
    private static readonly TimeSpan DriveFolderAskLimit = TimeSpan.FromSeconds(10);

    private enum DriveFolderState
    {
        There,

        /// <summary>Deleted on the Drive, or in its trash.</summary>
        Gone,

        /// <summary>The Drive did not say. Never taken for either of the others.</summary>
        Unknown,
    }

    /// <summary>Whether a sync folder's Drive folder is on the Drive, asked of the Drive with a limit.</summary>
    private async Task<DriveFolderState> DriveFolderStateAsync(string remoteFolderId, IDriveBackend backend, CancellationToken cancellationToken)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(DriveFolderAskLimit);
            await RawClient(backend).GetInfoAsync(NodeInfo<string>.Directory().WithId(remoteFolderId), limit.Token)
                .WaitAsync(DriveFolderAskLimit + TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);

            // In the trash with a folder above it: the folder itself is not, and Proton takes what is written into it,
            // but nobody sees it on the Drive, and once that folder above has had its three days in the trash it can be
            // deleted for good with all of it, however new (security review of 18 December). Gone, as the folder itself
            // would be.
            if (await backend.Browser.InTrashOrBelowAsync(remoteFolderId, limit.Token)
                .WaitAsync(DriveFolderAskLimit + TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false))
            {
                return DriveFolderState.Gone;
            }

            return DriveFolderState.There;
        }
        catch (FileSystemClientException ex) when (ex.ErrorCode is FileSystemErrorCode.ObjectNotFound or FileSystemErrorCode.PathNotFound or FileSystemErrorCode.DirectoryNotFound)
        {
            return DriveFolderState.Gone;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Whether a sync folder's Drive folder is there could not be asked: {ExceptionType}", ex.GetType().Name);

            return DriveFolderState.Unknown;
        }
    }

    /// <summary>
    /// Says that a sync folder's Drive folder is gone from the Drive, and has the Drive asked now and then whether it
    /// is back. Called holding <see cref="_lock"/>.
    /// </summary>
    private void SayDriveFolderGone(int folderId)
    {
        _folderProblems[folderId] = (DriveFolderGoneText, Missing: true);
        if (_awaitedOnDrive.Add(folderId))
        {
            _ = Task.Run(() => StartWhenOnDriveAgainAsync(folderId));
        }
    }

    /// <summary>
    /// Refuses to throw away a Drive folder that holds one of this computer's sync folders or archives: sync would go on
    /// writing into the trash, where nobody sees it, and the folder could later be deleted for good with all of it,
    /// however new (security review of 18 December). A folder whose place cannot be told is not thrown away either.
    /// One whose Drive folder is in the trash itself is where it was: put back, it is in that folder again. One whose
    /// Drive folder was deleted for good is in none, and stops nothing: until 26 December nothing at all could be thrown
    /// away while it was on the list.
    /// </summary>
    private async Task ThrowIfHoldsSyncFolderAsync(string id, CancellationToken cancellationToken)
    {
        List<Configuration.SyncFolder> folders;
        lock (_lock)
        {
            folders = [.. _folders.Folders];
        }

        foreach (var folder in folders)
        {
            IReadOnlyList<string> above;
            try
            {
                above = await Browse(browser => browser.AncestryThroughTrashAsync(folder.RemoteFolderId, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                _logger.LogInformation("Where a sync folder's Drive folder is could not be told before throwing an item away: {ExceptionType}", ex.GetType().Name);
                throw new ServiceException("DA Drive could not check that this folder holds none of the folders synced on this computer, so it was not thrown away. Try again in a moment.");
            }

            if (above.Skip(1).Contains(id, StringComparer.Ordinal))
            {
                throw new ServiceException(folder.Archive is not null
                    ? $"That Drive folder holds the archive of {folder.LocalPath} on this computer. To throw it away, take that archive off the list first (Archive page)."
                    : $"That Drive folder holds the folder synced with {folder.LocalPath} on this computer. To throw it away, take that folder off the list of sync folders first (Folders page).");
            }
        }
    }

    /// <summary>
    /// Asks now and then whether a folder above each syncing folder's Drive folder was moved to the trash (on the web, or
    /// by another computer): such a folder is stopped as one whose Drive folder is gone, and syncs again once restored.
    /// Asked at every start too (see DriveFolderStateAsync).
    /// </summary>
    private async Task LookAboveDriveFoldersRegularlyAsync()
    {
        var every = _folderOptions.DriveFolderAboveLookEvery ?? TimeSpan.FromMinutes(10);
        try
        {
            while (true)
            {
                await Task.Delay(every, _stopping.Token).ConfigureAwait(false);
                if (_backend is not { } backend || !_backendReady)
                {
                    continue;
                }

                List<(int Id, string Remote, FolderSync Engine)> syncing;
                lock (_lock)
                {
                    syncing = [.. _engines
                        .Select(e => (Folder: _folders.Folders.FirstOrDefault(f => f.Id == e.Key), Engine: e.Value))
                        .Where(e => e.Folder is { Archive: null })
                        .Select(e => (e.Folder!.Id, e.Folder.RemoteFolderId, e.Engine))];
                }

                foreach (var (id, remote, engine) in syncing)
                {
                    bool inTrash;
                    try
                    {
                        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
                        limit.CancelAfter(DriveFolderAskLimit);
                        inTrash = await backend.Browser.InTrashOrBelowAsync(remote, limit.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !_stopping.IsCancellationRequested)
                    {
                        // Not told: asked again next time.
                        _logger.LogInformation("Whether a folder above a sync folder's Drive folder is in the trash could not be asked: {ExceptionType}", ex.GetType().Name);
                        continue;
                    }

                    if (inTrash)
                    {
                        await StopWhereDriveFolderGoneAsync(id, engine).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    /// <summary>
    /// The Drive folder a sync folder is synced with was deleted on the Drive or moved to its trash, while syncing:
    /// the folder says so and its engine is stopped. Nothing is removed from this computer. It syncs again once the
    /// folder is back on the Drive (<see cref="StartWhenOnDriveAgainAsync"/>).
    /// </summary>
    private async Task StopWhereDriveFolderGoneAsync(int folderId, FolderSync engine)
    {
        _logger.LogWarning("The Drive folder of sync folder {FolderId} is gone from the Drive; it is not synced until it is back", folderId);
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
            lock (_lock)
            {
                if (_engines.GetValueOrDefault(folderId) != engine)
                {
                    return;
                }
            }

            await StopEngineAsync(folderId, driveFolderGone: true).ConfigureAwait(false);
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>
    /// Asks the Drive every couple of minutes whether a sync folder's Drive folder, found gone, is back (restored from
    /// the trash), and starts syncing the folder once it is. Ends when the folder syncs, is paused or is taken off
    /// the list.
    /// </summary>
    private async Task StartWhenOnDriveAgainAsync(int folderId)
    {
        var every = _folderOptions.DriveFolderLookEvery ?? TimeSpan.FromMinutes(2);
        try
        {
            while (true)
            {
                await Task.Delay(every, _stopping.Token).ConfigureAwait(false);
                if (StillAwaitedOnDrive(folderId) is not { } folder)
                {
                    return;
                }

                if (_backend is not { } backend || !_backendReady
                    || await DriveFolderStateAsync(folder.RemoteFolderId, backend, _stopping.Token).ConfigureAwait(false) != DriveFolderState.There)
                {
                    continue;
                }

                await _changes.WaitAsync(_stopping.Token).ConfigureAwait(false);
                try
                {
                    if (StillAwaitedOnDrive(folderId) is not { } now)
                    {
                        return;
                    }

                    _logger.LogInformation("The Drive folder of sync folder {FolderId} is on the Drive again", folderId);
                    lock (_lock)
                    {
                        _folderProblems.Remove(folderId);
                    }

                    await StartEngineAsync(now, _stopping.Token).ConfigureAwait(false);
                }
                finally
                {
                    _changes.Release();
                }

                OnChanged();
            }
        }
        catch (Exception ex)
        {
            lock (_lock)
            {
                _awaitedOnDrive.Remove(folderId);
            }

            if (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Asking for the Drive folder of sync folder {FolderId} failed: {ExceptionType}", folderId, ex.GetType().Name);
            }
        }
    }

    private SyncFolder? StillAwaitedOnDrive(int folderId)
    {
        lock (_lock)
        {
            var folder = _folders.Folders.FirstOrDefault(f => f.Id == folderId);
            if (folder is { Paused: false } && !_engines.ContainsKey(folderId) && _folderProblems.TryGetValue(folderId, out var problem) && problem.Message == DriveFolderGoneText)
            {
                return folder;
            }

            _awaitedOnDrive.Remove(folderId);

            return null;
        }
    }

    /// <summary>
    /// Whether a sync folder's Drive folder lies inside another sync folder's, as the Drive says now: that one, or null.
    /// Null too when the Drive does not answer within its limit: the other folder's start, or its engine's listings
    /// (<see cref="OtherSyncFoldersGuard"/>), find it then.
    /// </summary>
    private async Task<SyncFolder?> InsideAnotherAsync(SyncFolder folder, IDriveBackend backend, CancellationToken cancellationToken)
    {
        var others = Volatile.Read(ref _folders).Folders.Where(f => f.Id != folder.Id).ToList();
        if (others.Count == 0)
        {
            return null;
        }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(DriveFolderAskLimit);
            var above = await backend.Browser.AncestryAsync(folder.RemoteFolderId, limit.Token)
                .WaitAsync(DriveFolderAskLimit + TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);

            return others.FirstOrDefault(other => above.Contains(other.RemoteFolderId));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation("Whether sync folder {FolderId}'s Drive folder lies in another's could not be asked: {ExceptionType}", folder.Id, ex.GetType().Name);

            return null;
        }
    }

    /// <summary>
    /// Says that a sync folder's Drive folder and another's are one inside the other, and has the Drive asked now and
    /// then whether they are apart again. Called holding <see cref="_lock"/>.
    /// </summary>
    private void SayApart(int folderId, string text)
    {
        _folderProblems[folderId] = (text, Missing: false);
        if (_awaitedApart.Add(folderId))
        {
            _ = Task.Run(() => StartWhenApartAsync(folderId));
        }
    }

    /// <summary>Engines that found another sync folder's Drive folder inside their own before they were taken into use: stopped as soon as they are.</summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<FolderSync, string> _insideEarly = [];

    /// <summary>
    /// A listing by a sync folder's engine reached another sync folder's Drive folder, moved into this one's on the web
    /// or by another computer (sync-failure review of 6 December, item 9). Both folders stop, and say why: two engines
    /// would sync the same files to two places here, and what one removed the other would take for a removal on the
    /// Drive. They sync again once the two are apart (<see cref="StartWhenApartAsync"/>).
    /// </summary>
    private async Task StopWhereOverlappingAsync(int folderId, FolderSync engine, string innerLinkId)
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
            SyncFolder? folder;
            SyncFolder? inner;
            bool running;
            lock (_lock)
            {
                folder = _folders.Folders.FirstOrDefault(f => f.Id == folderId);
                inner = _folders.Folders.FirstOrDefault(f => f.Id != folderId && f.RemoteFolderId == innerLinkId);
                var current = _engines.GetValueOrDefault(folderId);
                running = current == engine;
                if (folder is not { Paused: false } || inner is null || (current is not null && !running))
                {
                    // Taken off the list or paused, or another engine of it runs by now; or the other folder was taken
                    // off the list, and its Drive folder is this one's to sync now.
                    return;
                }

                if (!running && _stillStarting.TryGetValue(folderId, out var starting) && !starting.IsCompleted)
                {
                    // Its start has not come back from the disk yet: stopped as soon as it is taken up (TakeUp).
                    _insideEarly.AddOrUpdate(engine, innerLinkId);

                    return;
                }
            }

            _logger.LogWarning("The Drive folder of sync folder {InnerId} is inside that of sync folder {FolderId}; neither is synced until they are apart", inner.Id, folderId);
            if (running)
            {
                await StopEngineAsync(folderId, apart: OverlapText(inner, inside: false)).ConfigureAwait(false);
            }
            else
            {
                lock (_lock)
                {
                    SayApart(folderId, OverlapText(inner, inside: false));
                }
            }

            await HoldAlsoAsync(inner.Id, folder, otherInside: true).ConfigureAwait(false);
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>The other of two sync folders found one inside the other at a start (<see cref="TakeUp"/>): stopped too.</summary>
    private async Task HoldAlsoWhenFreeAsync(int otherId, SyncFolder by, bool otherInside)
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
            await HoldAlsoAsync(otherId, by, otherInside).ConfigureAwait(false);
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>
    /// Stops the other of two sync folders whose Drive folders are one inside the other, and has it say why; one that
    /// is not syncing says so too, unless something else is said of it already (it is missing, say), or it is paused.
    /// Called holding <see cref="_changes"/>.
    /// </summary>
    /// <param name="by">The sync folder it was found with.</param>
    /// <param name="otherInside">Whether the other's Drive folder is the one inside.</param>
    private async Task HoldAlsoAsync(int otherId, SyncFolder by, bool otherInside)
    {
        var text = OverlapText(by, otherInside);
        lock (_lock)
        {
            if (_folders.Folders.FirstOrDefault(f => f.Id == otherId) is not { Paused: false } || !_folders.Folders.Any(f => f.Id == by.Id))
            {
                return;
            }

            if (!_engines.ContainsKey(otherId))
            {
                if (!_folderProblems.ContainsKey(otherId))
                {
                    SayApart(otherId, text);
                }

                return;
            }
        }

        await StopEngineAsync(otherId, apart: text).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks the Drive every couple of minutes whether a sync folder's Drive folder, found inside another sync folder's
    /// or holding it, is apart from the others again (moved back, or one of the two taken off the list), and starts
    /// syncing the folder once it is. Ends when the folder syncs, is paused or is taken off the list.
    /// </summary>
    private async Task StartWhenApartAsync(int folderId)
    {
        var every = _folderOptions.DriveFolderLookEvery ?? TimeSpan.FromMinutes(2);
        try
        {
            while (true)
            {
                await Task.Delay(every, _stopping.Token).ConfigureAwait(false);
                if (StillAwaitedApart(folderId) is not { } folder)
                {
                    return;
                }

                if (_backend is not { } backend || !_backendReady)
                {
                    continue;
                }

                string? still;
                try
                {
                    still = await OverlapNowAsync(folder, backend, _stopping.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !_stopping.IsCancellationRequested)
                {
                    _logger.LogInformation("Whether sync folder {FolderId}'s Drive folder is apart from the others could not be asked: {ExceptionType}", folderId, ex.GetType().Name);
                    continue;
                }

                if (still is not null)
                {
                    lock (_lock)
                    {
                        // Said as it is now: the other folder may be another by now.
                        if (_folderProblems.TryGetValue(folderId, out var said) && IsApartProblem(said.Message))
                        {
                            _folderProblems[folderId] = (still, Missing: false);
                        }
                    }

                    continue;
                }

                await _changes.WaitAsync(_stopping.Token).ConfigureAwait(false);
                try
                {
                    if (StillAwaitedApart(folderId) is not { } now)
                    {
                        return;
                    }

                    _logger.LogInformation("The Drive folder of sync folder {FolderId} is apart from the other sync folders' again", folderId);
                    lock (_lock)
                    {
                        _folderProblems.Remove(folderId);
                    }

                    await StartEngineAsync(now, _stopping.Token).ConfigureAwait(false);
                }
                finally
                {
                    _changes.Release();
                }

                OnChanged();
            }
        }
        catch (Exception ex)
        {
            lock (_lock)
            {
                _awaitedApart.Remove(folderId);
            }

            if (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Asking whether the Drive folder of sync folder {FolderId} is apart from the others failed: {ExceptionType}", folderId, ex.GetType().Name);
            }
        }
    }

    private SyncFolder? StillAwaitedApart(int folderId)
    {
        lock (_lock)
        {
            var folder = _folders.Folders.FirstOrDefault(f => f.Id == folderId);
            if (folder is { Paused: false } && !_engines.ContainsKey(folderId) && _folderProblems.TryGetValue(folderId, out var problem) && IsApartProblem(problem.Message))
            {
                return folder;
            }

            _awaitedApart.Remove(folderId);

            return null;
        }
    }

    /// <summary>
    /// What a sync folder says while its Drive folder lies inside another sync folder's, or holds one, as the Drive says
    /// now; null when it is apart from all of them. A Drive folder that is gone from the Drive (in its trash, say) holds
    /// nothing a sync folder lists. Throws when the Drive does not answer within the limit.
    /// </summary>
    private async Task<string?> OverlapNowAsync(SyncFolder folder, IDriveBackend backend, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(DriveChecksLimit);
        var others = Volatile.Read(ref _folders).Folders.Where(f => f.Id != folder.Id).ToList();
        var above = await AncestryOrNoneAsync(folder.RemoteFolderId).ConfigureAwait(false);
        if (others.FirstOrDefault(other => above.Contains(other.RemoteFolderId)) is { } outer)
        {
            return OverlapText(outer, inside: true);
        }

        foreach (var other in others)
        {
            if ((await AncestryOrNoneAsync(other.RemoteFolderId).ConfigureAwait(false)).Contains(folder.RemoteFolderId))
            {
                return OverlapText(other, inside: false);
            }
        }

        return null;

        async Task<IReadOnlyList<string>> AncestryOrNoneAsync(string id)
        {
            try
            {
                return await backend.Browser.AncestryAsync(id, budget.Token).WaitAsync(BrowserCallLimit, budget.Token).ConfigureAwait(false);
            }
            catch (FileSystemClientException ex) when (ex.ErrorCode is FileSystemErrorCode.ObjectNotFound or FileSystemErrorCode.PathNotFound or FileSystemErrorCode.DirectoryNotFound)
            {
                return [];
            }
        }
    }


    /// <summary>
    /// Waits for an engine start that overran its time to come back from the disk. If the folder should still be syncing
    /// with the same account and nothing else has started it, the engine is taken up then; otherwise it is stopped.
    /// </summary>
    private async Task TakeUpWhenStartedAsync(int folderId, IDriveBackend backend, Task<PreparedEngine> preparing, CancellationTokenSource start)
    {
        PreparedEngine? prepared = null;
        try
        {
            prepared = await preparing.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (start.IsCancellationRequested)
        {
            // Ended because the folder was paused or removed meanwhile.
        }
        catch (Exception ex)
        {
            _logger.LogWarning("The late start of sync folder {FolderId} failed: {ExceptionType}", folderId, ex.GetType().Name);
        }

        // A start that was ended is not used, even if it came through all the same: what it was given to work with
        // (the folder's content records) was closed when the folder was stopped.
        var ended = start.IsCancellationRequested;
        EndOfStart(folderId, start);

        lock (_lock)
        {
            if (_stillStarting.GetValueOrDefault(folderId) == preparing)
            {
                _stillStarting.Remove(folderId);
            }

            if (_folderProblems.TryGetValue(folderId, out var problem) && problem.Message.StartsWith(StillStartingProblem, StringComparison.Ordinal))
            {
                _folderProblems.Remove(folderId);
            }
        }

        var taken = false;
        try
        {
            await _changes.WaitAsync(_stopping.Token).ConfigureAwait(false);
            try
            {
                var wanted = _backend == backend && _backendReady && !SyncWaits
                    && _folders.Folders.Any(f => f.Id == folderId && !f.Paused)
                    && !_engines.ContainsKey(folderId);
                if (wanted && prepared is not null && !ended)
                {
                    TakeUp(prepared);
                    taken = true;
                }
                else if (wanted)
                {
                    // Wanted again (paused and resumed while the start was out), or the start failed: started anew,
                    // once what the ended start may have got going has stopped.
                    if (prepared is { Started: true, Engine: { } stale })
                    {
                        if (!await stale.StopAsync(EngineStopLimit).ConfigureAwait(false))
                        {
                            lock (_lock)
                            {
                                _stillStopping[folderId] = stale;
                            }

                            _ = ForgetWhenStoppedAsync(folderId, stale);
                        }

                        prepared = null;
                    }

                    await StartEngineAsync(_folders.Folders.First(f => f.Id == folderId), _stopping.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                _changes.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }

        if (!taken && prepared is { Started: true, Engine: { } unwanted })
        {
            // Not wanted any more (the folder was removed or paused, or the account changed meanwhile): nothing of it is used.
            if (!await unwanted.StopAsync(EngineStopLimit).ConfigureAwait(false))
            {
                lock (_lock)
                {
                    _stillStopping[folderId] = unwanted;
                }

                _ = ForgetWhenStoppedAsync(folderId, unwanted);
            }
        }

        if (!taken && !_folders.Folders.Any(f => f.Id == folderId))
        {
            // Removed while its start was out: what was kept for it goes now.
            await CloseContentRecordsAsync([folderId]).ConfigureAwait(false);
            bool stopped;
            lock (_lock)
            {
                stopped = !IsStillStopping(folderId);
            }

            if (stopped)
            {
                DeleteEngineState(folderId);
            }
        }

        OnChanged();
    }

    /// <summary>Stops a folder's engine and check; false if the engine did not stop in time and was let go of.</summary>
    /// <param name="missing">The engine is stopped because its folder is not where it was: the folder goes on saying so.</param>
    /// <param name="driveFolderGone">The engine is stopped because the folder's Drive folder is gone from the Drive: the folder goes on saying so.</param>
    /// <param name="apart">The engine is stopped because the folder's Drive folder and another sync folder's are one inside the other: what the folder goes on saying.</param>
    private async Task<bool> StopEngineAsync(int folderId, bool missing = false, bool driveFolderGone = false, string? apart = null)
    {
        // A start that is still out ends here too: it must not go on comparing, or bring an engine, for a folder that
        // was just stopped.
        CancelStart(folderId);
        FolderSync? engine;
        lock (_lock)
        {
            _engines.Remove(folderId, out engine);
            _folderProblems.Remove(folderId);
            if (missing)
            {
                SayMissing(folderId);
            }
            else if (driveFolderGone)
            {
                SayDriveFolderGone(folderId);
            }
            else if (apart is not null)
            {
                SayApart(folderId, apart);
            }
            foreach (var failure in _listingFailures.Keys.Where(k => k.FolderId == folderId).ToList())
            {
                _listingFailures.Remove(failure);
            }

            _failing.Forget(folderId);
        }

        var stopped = engine is null || await engine.StopAsync(EngineStopLimit).ConfigureAwait(false);
        if (!stopped)
        {
            lock (_lock)
            {
                _stillStopping[folderId] = engine!;
            }

            _ = ForgetWhenStoppedAsync(folderId, engine!);
        }

        await StopChecksAsync([folderId]).ConfigureAwait(false);
        await CloseContentRecordsAsync([folderId]).ConfigureAwait(false);

        return stopped;
    }

    /// <summary>
    /// Waits for an engine that overran its stop to stop after all; the folder can then start again, and be removed. If
    /// it should be syncing by then, it is started.
    /// </summary>
    private async Task ForgetWhenStoppedAsync(int folderId, FolderSync engine)
    {
        await engine.StillStopping.ConfigureAwait(false);
        lock (_lock)
        {
            if (_stillStopping.GetValueOrDefault(folderId) == engine)
            {
                _stillStopping.Remove(folderId);
            }

            if (_folderProblems.TryGetValue(folderId, out var problem) && problem.Message.StartsWith(StillStoppingProblem, StringComparison.Ordinal))
            {
                _folderProblems.Remove(folderId);
            }
        }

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
            bool remove;
            lock (_lock)
            {
                remove = _removeWhenStopped.Contains(folderId);
            }

            if (remove)
            {
                // Its adding was cancelled while it had not stopped: it goes now, as the Cancel said.
                try
                {
                    await RemoveFolderHeldAsync(folderId).ConfigureAwait(false);
                    lock (_lock)
                    {
                        _removeWhenStopped.Remove(folderId);
                        _folderProblems.Remove(folderId);
                    }
                }
                catch (ServiceException)
                {
                    // Not stopped after all (another engine of it is stopping): taken off when that one has. Or gone
                    // from the list already: nothing left to do.
                    lock (_lock)
                    {
                        if (!_folders.Folders.Any(f => f.Id == folderId))
                        {
                            _removeWhenStopped.Remove(folderId);
                            _folderProblems.Remove(folderId);
                        }
                    }
                }
            }
            else if (_folders.Folders.FirstOrDefault(f => f.Id == folderId) is { Paused: false } folder && !_engines.ContainsKey(folderId))
            {
                await StartEngineAsync(folder, _stopping.Token).ConfigureAwait(false);
            }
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

    /// <summary>Whether an engine of the folder's from before is still stopping. Called under the lock.</summary>
    private bool IsStillStopping(int folderId) => _stillStopping.TryGetValue(folderId, out var old) && !old.StillStopping.IsCompleted;

    internal void OnDamagedFile(int folderId, IntegrityFinding finding)
    {
        lock (_lock)
        {
            // Found again on a later pass: it stays as first found.
            if (!_damaged.TryAdd((folderId, finding.FileId), finding))
            {
                return;
            }
        }

        _safety?.Changed();
        OnChanged();
    }

    /// <summary>
    /// At the end of a check pass, for each file found damaged that the pass did not see: if another file is now in its
    /// place (most editors save by renaming a new file over the old one), the finding stays, marked as saved over, since
    /// the new file may carry the damage on; if nothing is, it was removed or replaced by a download, and there is
    /// nothing to ask about. Returns the IDs of the files still held, whose records Restore needs.
    /// </summary>
    private IReadOnlySet<long> ForgetDamagedFilesGone(int folderId, IReadOnlySet<long> seen)
    {
        List<IntegrityFinding> gone;
        lock (_lock)
        {
            gone = [.. _damaged.Where(d => d.Key.FolderId == folderId && !seen.Contains(d.Key.FileId)).Select(d => d.Value)];
        }

        var changed = false;
        foreach (var finding in gone)
        {
            // Unknown (the disk did not say): the finding stays as it is.
            if (!TryGetFileIdAt(finding.Path, out var inItsPlace))
            {
                continue;
            }

            lock (_lock)
            {
                if (!_damaged.ContainsKey((folderId, finding.FileId)))
                {
                    continue;
                }

                if (inItsPlace is { } id)
                {
                    if (finding.SavedOverBy != id)
                    {
                        _damaged[(folderId, finding.FileId)] = finding with { SavedOverBy = id };
                        changed = true;
                    }
                }
                else
                {
                    _damaged.Remove((folderId, finding.FileId));
                    changed = true;
                }
            }
        }

        if (changed)
        {
            _safety?.Changed();
            OnChanged();
        }

        lock (_lock)
        {
            return _damaged.Keys.Where(k => k.FolderId == folderId).Select(k => k.FileId).ToHashSet();
        }

        // The ID of the file at a path, or null if there is none; false if that could not be told.
        static bool TryGetFileIdAt(string path, out long? id)
        {
            id = null;
            try
            {
                if (LinuxFs.TryDescribeAt(Libc.AT_FDCWD, path, out var stat) && stat.Kind == NodeKind.File)
                {
                    id = stat.Id;
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <summary>Only a completed comparison may dismiss the releases waiting when it began.</summary>
    private Action? BeginListing(int folderId)
    {
        if (_records is not { } records) return null;
        var waiting = records.WaitingForListing(folderId);
        if (waiting.Count == 0) return null;

        return () =>
        {
            int[] possibleOwners;
            lock (_lock)
            {
                if (!ReferenceEquals(records, _records)) return;

                // An archive is never compared with the Drive: one counted among the owners of a change from older
                // state, which says no folder, kept it waiting for good (review of f7db3f5).
                possibleOwners = [.. _folders.Folders.Where(f => f.Archive is null).Select(f => f.Id)];
            }

            records.Listed(waiting, possibleOwners);
            OnChanged();
        };
    }

    /// <summary>
    /// Whether a sync folder is to be compared with the Drive for a change that never reached it. A change from older
    /// state says no folder: it is not asked of an archive, which cannot be compared. Called under the lock.
    /// </summary>
    private bool NeedsListing(int folderId) =>
        _records?.NeedsListing(folderId, includeUnowned: _folders.Folders.FirstOrDefault(f => f.Id == folderId)?.Archive is null) == true;

    // A folder goes to Trash as a unit. Keep unresolved damage in place, including a replacement
    // under the same name, until the user can choose Restore or Keep.
    private string? DamageInFolder(int folderId, string path)
    {
        var prefix = Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar;
        lock (_lock)
        {
            return _damaged.Any(d => d.Key.FolderId == folderId && d.Value.Path.StartsWith(prefix, StringComparison.Ordinal))
                ? "This folder contains a file held for damage. Choose Restore or Keep in DA Drive before removing it."
                : null;
        }
    }

    /// <summary>
    /// A file found damaged is held: its content is not uploaded until the user has chosen what to do. So is a file
    /// saved over it, and any file in its place, as most editors save by renaming a new file over the old one.
    /// </summary>
    private string? UploadRefusal(int folderId, long fileId, string path)
    {
        lock (_lock)
        {
            var held = _damaged.Any(d => d.Key.FolderId == folderId
                && (d.Key.FileId == fileId || d.Value.SavedOverBy == fileId || string.Equals(d.Value.Path, path, StringComparison.Ordinal)));

            return held ? "Held: this file changed on the disk without being edited. Choose Restore or Keep in DA Drive." : null;
        }
    }

    // --- Damaged files

    /// <summary>
    /// The records of folder downloads that did not all arrive (the names of what they brought): they go with the
    /// account. A folder download is not resumed after a sign-out; what it brought stays where it is.
    /// </summary>
    private void ClearFolderDownloadRecords()
    {
        try
        {
            if (Directory.Exists(_paths.FolderDownloadsDirectory))
            {
                Directory.Delete(_paths.FolderDownloadsDirectory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The records of folder downloads could not be deleted ({ExceptionType})", ex.GetType().Name);
        }
    }

    /// <summary>Downloads for restores that a crash or a stop left behind: plain content, so not kept.</summary>
    private void ClearRestoreDownloads()
    {
        try
        {
            if (Directory.Exists(_paths.RestoreDirectory))
            {
                Directory.Delete(_paths.RestoreDirectory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Downloads left by an earlier restore could not be deleted ({ExceptionType})", ex.GetType().Name);
        }
    }

    /// <summary>
    /// Starts putting the Drive's copy back into a file found damaged on the disk, and returns at once: it shows as a
    /// download in the state's transfers, and the file stays held until it is done. The damaged file is kept in the
    /// Trash, and the Drive's content (checked as every download is, and against what was recorded when the file was
    /// synced) is written into the same file, with the time it had, so that there is nothing to sync.
    /// </summary>
    public int StartRestoreDamagedFile(int folderId, string path)
    {
        var (folder, finding) = DamagedFile(folderId, path);
        var backend = _backend is { } b && _backendReady ? b : throw new ServiceException("Not connected to the Drive.");
        var record = RecordOf(folderId, finding.FileId)
            ?? throw new ServiceException("There is no record of what this file held, so the right copy cannot be told. Keep this version, or restore the file from a backup.");

        lock (_lock)
        {
            if (!_restoring.Add((folderId, finding.FileId)))
            {
                throw new ServiceException("That file is being restored already.");
            }
        }

        OnChanged();

        var pastStopping = new StrongBox<bool>();

        return StartTransfer(Path.GetFileName(path), TransferDirection.Download, async (progress, stop) =>
        {
            try
            {
                await RestoreAsync(backend, folder, path, finding, record, progress, stop, pastStopping).ConfigureAwait(false);
            }
            finally
            {
                lock (_lock)
                {
                    _restoring.Remove((folderId, finding.FileId));
                }

                OnChanged();
            }
        }, pastStopping: () => Volatile.Read(ref pastStopping.Value), activity: new(Path.GetDirectoryName(path), new DrivePlace(folder.RemoteFolderName, [folder.RemoteFolderId]), Done: "Damaged here: put back from your Drive"));
    }

    /// <param name="pastStopping">Set once Stop can no longer end it: from there it goes on to its end.</param>
    /// <param name="stop">
    /// Stop on the transfer's line. Up to the moment the file here is touched it ends the restore, and nothing is
    /// changed. (It was not looked at: the line said "Stopped", the download went on, and minutes later the damaged
    /// file went to the Trash and the Drive's copy was written in all the same.)
    /// </param>
    private async Task RestoreAsync(IDriveBackend backend, SyncFolder folder, string path, IntegrityFinding finding, ContentRecord record, IProgress<double> progress, CancellationToken stop, StrongBox<bool> pastStopping)
    {
        // Given up when nothing comes for a while, not after a fixed time: a large file takes as long as it takes.
        using var stalled = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token, stop);
        stalled.CancelAfter(RestoreStallLimit);
        var remoteId = await FindOnDriveAsync(backend, folder, path, stalled.Token).ConfigureAwait(false)
            ?? throw new ServiceException("This file is not on your Drive, so there is no good copy to put back. Keep this version, or restore it from a backup.");

        var download = Path.Combine(_paths.RestoreDirectory, Guid.NewGuid().ToString("N"));
        var downloadLetGo = false;
        Directory.CreateDirectory(_paths.RestoreDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var downloading = new StallWatch(stalled, RestoreStallLimit, DownloadFinishLimit, value => progress.Report(value * 0.9));

            // Let go of when it stalls, not waited for: a write stuck on a disk that has stopped answering (a home folder
            // on a share) did not come back (fifth review, U34). What it does later comes to nothing: the file is
            // deleted below, and the restore has given up.
            var fetching = backend.Browser.DownloadAsync(remoteId, download, downloading, stalled.Token);
            _ = fetching.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            await fetching.WaitAsync(stalled.Token).ConfigureAwait(false);
            using var wanted = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token, stop);
            if (!await Task.Run(() => HashOf(download, wanted.Token).AsSpan().SequenceEqual(record.Sha256), wanted.Token).ConfigureAwait(false))
            {
                throw new ServiceException("The copy on your Drive is not the version this file was synced with: it was changed elsewhere since. Keep this version, or download the Drive's from the Drive page.");
            }

            // The folder list stays as it is while the file is put right; the engine is stopped, so that it never sees
            // it half done.
            await _changes.WaitAsync(wanted.Token).ConfigureAwait(false);
            try
            {
                // The last moment at which Stop still means "leave the file as it is".
                stop.ThrowIfCancellationRequested();
                Volatile.Write(ref pastStopping.Value, true);
                if (PastRestoreStopPoint is { } past)
                {
                    await past().ConfigureAwait(false);
                }
                lock (_lock)
                {
                    if (!_damaged.TryGetValue((folder.Id, finding.FileId), out var current) || current.SavedOverBy != finding.SavedOverBy)
                    {
                        throw new ServiceException("The file changed while its copy was being downloaded, so it was left as it is. Look at it again, then choose.");
                    }
                }

                if (!await StopEngineAsync(folder.Id).ConfigureAwait(false))
                {
                    throw new ServiceException("Syncing this folder did not stop in time, so the file was left as it is. Try again in a moment.");
                }

                var letGo = false;
                try
                {
                    // Not waited for without end, holding every other change: on the failing disk a restore is for, the
                    // write can stop answering. Let go of then; the folder starts syncing again once it has ended.
                    // The folder's damage check, whichever runs, leaves the file alone for as long as this runs, even let
                    // go of: its looks would break the restore's lease (review of c844157, finding 1).
                    var fileId = finding.SavedOverBy ?? finding.FileId;
                    var restoring = Task.Run(
                        () =>
                        {
                            _leftAlone[(folder.Id, fileId)] = 0;
                            try
                            {
                                return ContentRestorer.Restore(folder.LocalPath, path, fileId, download, record.LastWriteTimeUtc, _folderOptions.Trash ?? new DesktopTrash());
                            }
                            finally
                            {
                                _leftAlone.TryRemove((folder.Id, fileId), out _);
                            }
                        },
                        CancellationToken.None);
                    long unreadable;
                    try
                    {
                        var size = new FileInfo(download).Length;
                        unreadable = await restoring.WaitAsync(RestoreLocalLimit + TimeSpan.FromSeconds(size / (20 * 1024 * 1024)), _stopping.Token).ConfigureAwait(false);
                    }
                    catch (DADrive.Sync.Linux.FileSystem.ContentRestorer.RefusedException refused)
                    {
                        // Left as it is, for a reason the user is to hear; the file stays held.
                        throw new ServiceException(refused.Message);
                    }
                    catch (TimeoutException)
                    {
                        letGo = true;
                        downloadLetGo = true;
                        LetGoOfRestore(folder.Id, restoring, download, () =>
                        {
                            // Put in place after all: the file is no longer the damaged one.
                            lock (_lock)
                            {
                                _damaged.Remove((folder.Id, finding.FileId));
                            }

                            _safety?.Changed();
                        });

                        throw new ServiceException("This computer's disk did not finish putting the file back in time, so DA Drive stopped waiting for it. Look at the file once the disk answers again; syncing this folder starts again once it has.");
                    }

                    if (unreadable > 0)
                    {
                        _logger.LogWarning("A damaged file was restored; {Bytes} bytes of it could not be read and are blank in its copy in the Trash", unreadable);
                    }

                    lock (_lock)
                    {
                        _damaged.Remove((folder.Id, finding.FileId));
                    }

                    _safety?.Changed();
                }
                finally
                {
                    if (!letGo && CurrentFolder(folder.Id) is { Paused: false } current)
                    {
                        await StartEngineAsync(current, CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                _changes.Release();
            }
        }
        catch (OperationCanceledException) when (!_stopping.IsCancellationRequested)
        {
            throw new ServiceException("The download from your Drive stopped making progress, so the file was left as it is. Try again later.");
        }
        finally
        {
            // One a write let go of still reads is deleted once it has ended (LetGoOfRestore).
            if (!downloadLetGo)
            {
                DeleteRestoreDownload(download);
            }
        }
    }

    private void DeleteRestoreDownload(string download)
    {
        try
        {
            File.Delete(download);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("A restore's download could not be deleted ({ExceptionType}); it goes at the next start", ex.GetType().Name);
        }
    }

    /// <summary>
    /// A restore whose write did not end in time: its folder's engine is not started until it has (it would see the
    /// file half done), and is started then, if the folder is wanted. Its download is deleted once it is no longer read.
    /// </summary>
    /// <param name="restored">Called once the write has ended well.</param>
    private void LetGoOfRestore(int folderId, Task restoring, string download, Action restored)
    {
        _logger.LogWarning("Putting a restored file in place did not end in time; it is let go of, and its folder waits for it");
        lock (_lock)
        {
            _restoresLetGo[folderId] = restoring;
        }

        _ = restoring.ContinueWith(
            async done =>
            {
                if (done.IsCompletedSuccessfully)
                {
                    _logger.LogInformation("A restore that was let go of ended: the file is put back");
                    restored();
                }
                else if (done.Exception?.InnerException is { } failed)
                {
                    // The file stays held as damaged. Why, in the detailed log: the refusals say no names, but other errors may.
                    _logger.LogWarning("A restore that was let go of ended without putting the file back ({ExceptionType})", failed.GetType().Name);
                    _logger.LogDebug("The restore that was let go of: {Message}", failed.Message);
                }

                DeleteRestoreDownload(download);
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
                    lock (_lock)
                    {
                        if (_restoresLetGo.GetValueOrDefault(folderId) == restoring)
                        {
                            _restoresLetGo.Remove(folderId);
                        }
                    }

                    if (CurrentFolder(folderId) is { Paused: false } current)
                    {
                        await StartEngineAsync(current, _stopping.Token).ConfigureAwait(false);
                    }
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
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
    }

    /// <summary>The SHA-256 of a file, read as a stream: files of any size.</summary>
    private static byte[] HashOf(string path, CancellationToken cancellationToken)
    {
        using var file = File.OpenRead(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        int read;
        while ((read = file.Read(buffer)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
        }

        return hash.GetHashAndReset();
    }

    /// <summary>Passes progress on, and puts off the limit each time some comes.</summary>
    private sealed class StallWatch(CancellationTokenSource limit, TimeSpan stallLimit, TimeSpan finishLimit, Action<double> report, IFileProgress? file = null) : IFileProgress
    {
        public TransferPause? Pause => file?.Pause;

        public void StartFile(long size, bool checking = false)
        {
            if (Pause is { } pause)
            {
                pause.Watch = paused =>
                {
                    try { limit.CancelAfter(paused ? Timeout.InfiniteTimeSpan : stallLimit); }
                    catch (ObjectDisposedException) { }
                };
            }
            file?.StartFile(size, checking);
        }

        /// <summary>All of the content has come: what is left is the disk's part (see <see cref="DownloadFinishLimit"/>).</summary>
        public bool AllCame { get; private set; }

        public void Report(double value)
        {
            try
            {
                AllCame |= value >= 1;
                limit.CancelAfter(AllCame ? finishLimit : stallLimit);
            }
            catch (ObjectDisposedException)
            {
                // Over already.
            }

            report(value);
        }
    }

    /// <summary>
    /// Keeps a file found damaged as it is: the hold is lifted and the file is given a new time, so that the engine
    /// uploads it as a new version, as it would any edit.
    /// </summary>
    public async Task KeepDamagedFileAsync(int folderId, string path, CancellationToken cancellationToken)
    {
        var (folder, finding) = DamagedFile(folderId, path);

        // The file's new time first, and within a limit: reached from the sync folder without following any link, and
        // only if it is still the file that was listed. A disk that does not answer leaves the file held, and says so.
        bool touched;
        try
        {
            touched = await Task.Run(() => ContentRestorer.Touch(folder.LocalPath, path, finding.SavedOverBy ?? finding.FileId, DateTime.UtcNow), CancellationToken.None)
                .WaitAsync(LocalCheckLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new ServiceException("The file's folder did not answer in time, so the file is left as it is. Try again in a moment.");
        }

        // Not given its new time (moved or renamed since, or its time could not be changed): it would not go up, and with
        // its size and time as recorded nothing would say so. It stays held (review of 2e7d00a, finding 6).
        if (!touched)
        {
            throw new ServiceException("The file is not where it was found any more (moved or renamed), or its time could not be changed, so it was left held as it is. Put it back where it was, then choose again.");
        }

        lock (_lock)
        {
            _damaged.Remove((folderId, finding.FileId));
        }

        _safety?.Changed();

        // The engine may have refused this file's upload while it was held, and would then look again only on its next
        // pass, a minute or more away: it is asked to look now.
        lock (_lock)
        {
            if (_engines.TryGetValue(folderId, out var engine))
            {
                engine.SyncNow();
            }
        }

        OnChanged();
    }

    private (SyncFolder Folder, IntegrityFinding Finding) DamagedFile(int folderId, string path)
    {
        lock (_lock)
        {
            var folder = _folders.Folders.FirstOrDefault(f => f.Id == folderId) ?? throw new ServiceException("No such sync folder.");
            var finding = _damaged.Where(d => d.Key.FolderId == folderId && d.Value.Path == path).Select(d => d.Value).FirstOrDefault()
                ?? throw new ServiceException("That file is not listed as damaged.");

            return (folder, finding);
        }
    }

    private SyncFolder? CurrentFolder(int folderId)
    {
        lock (_lock)
        {
            return _folders.Folders.FirstOrDefault(f => f.Id == folderId);
        }
    }

    /// <summary>What was recorded for a file: from the folder's open record, or read from the vault if its engine is not running.</summary>
    private ContentRecord? RecordOf(int folderId, long fileId)
    {
        var records = ContentRecordsOf(folderId) ?? ContentRecords.Open(_vault, folderId, _logger, _folderOptions.ContentRecordsSaveDelay);

        return records.TryGet(fileId, out var record) ? record : null;
    }

    /// <summary>The Drive item at the same place in the folder's Drive folder as the local file, found by its names.</summary>
    private static async Task<string?> FindOnDriveAsync(IDriveBackend backend, SyncFolder folder, string path, CancellationToken cancellationToken)
    {
        var parts = Path.GetRelativePath(folder.LocalPath, path).Split('/');
        var current = folder.RemoteFolderId;

        for (var i = 0; i < parts.Length; i++)
        {
            var last = i == parts.Length - 1;
            var items = await backend.Browser.ListAsync(current, cancellationToken).ConfigureAwait(false);
            var match = items.FirstOrDefault(item => item.Name == parts[i] && item.IsFolder != last);
            if (match is null)
            {
                return null;
            }

            current = match.Id;
        }

        return current;
    }

    private async Task StopChecksAsync(IEnumerable<int> folderIds)
    {
        var stopping = new List<IntegrityCheck>();
        lock (_lock)
        {
            foreach (var folderId in folderIds)
            {
                if (_checks.Remove(folderId, out var check))
                {
                    stopping.Add(check);
                }
            }
        }

        await Task.WhenAll(stopping.Select(c => c.DisposeAsync().AsTask())).ConfigureAwait(false);
    }

    /// <summary>The folder's content record, while its engine runs (for tests and the integrity check).</summary>
    internal ContentRecords? ContentRecordsOf(int folderId)
    {
        lock (_lock)
        {
            return _content.GetValueOrDefault(folderId);
        }
    }

    /// <summary>The folder's engine, while it runs (for tests).</summary>
    internal Sync.FolderSync? EngineOf(int folderId)
    {
        lock (_lock)
        {
            return _engines.GetValueOrDefault(folderId);
        }
    }

    /// <summary>Saves and closes the content records of folders whose engines have stopped.</summary>
    private async Task CloseContentRecordsAsync(IEnumerable<int> folderIds)
    {
        var closing = new List<ContentRecords>();
        lock (_lock)
        {
            foreach (var folderId in folderIds)
            {
                if (_content.Remove(folderId, out var content))
                {
                    closing.Add(content);

                    // A store outlives its engine: what is fetched from now on is not told to a record that is closed.
                    if (_stores.TryGetValue(folderId, out var store) && ReferenceEquals(store.ContentWitness, content))
                    {
                        store.ContentWitness = null;
                    }
                }
            }
        }

        await Task.WhenAll(closing.Select(c => c.DisposeAsync().AsTask())).ConfigureAwait(false);
    }

    private async Task StopEnginesAsync()
    {
        FolderSync[] engines;
        int[] folderIds;
        int[] starting;
        lock (_lock)
        {
            engines = [.. _engines.Values];
            folderIds = [.. _content.Keys];
            starting = [.. _starts.Keys];
            _engines.Clear();
        }

        // Starts that are still out end with the engines.
        foreach (var folderId in starting)
        {
            CancelStart(folderId);
        }

        // Side by side, each with its own limit, so stopping takes at most that long in all. One that overruns is kept
        // track of until it has stopped.
        var stopped = await Task.WhenAll(engines.Select(e => e.StopAsync(EngineStopLimit))).ConfigureAwait(false);
        foreach (var (engine, inTime) in engines.Zip(stopped))
        {
            if (!inTime)
            {
                lock (_lock)
                {
                    _stillStopping[engine.Folder.Id] = engine;
                }

                _ = ForgetWhenStoppedAsync(engine.Folder.Id, engine);
            }
        }
        await StopChecksAsync(folderIds).ConfigureAwait(false);
        await CloseContentRecordsAsync(folderIds).ConfigureAwait(false);
    }

    // Held under _changes. Folder IDs are never reused, including across sign-outs. Keep
    // both kinds of engine record out of the general sweep until the engine closes them.
    private readonly HashSet<int> _forgettingAfterStop = [];

    private const string SignedOutText = "Signed out.";

    /// <summary>Said after a sign-out that could not move a folder's downloaded files to where it was shown.</summary>
    private string StoreKeptText => $" Some downloaded files could not be moved back. Their stores were kept in {_paths.OnDemandDirectory}.";

    /// <summary>Said after a sign-out while a folder with files on demand had not stopped syncing; taken back when its files have been moved.</summary>
    private string StoreMovedLaterText => $" A folder with files on demand had not stopped syncing yet. What was downloaded into it is moved to where it was shown as soon as it has; until then it is in {_paths.OnDemandDirectory}.";

    /// <summary>What became of a folder that was to be forgotten.</summary>
    private enum Forgotten
    {
        /// <summary>Forgotten, with nothing of it left in DA Drive's own folder.</summary>
        Done,

        /// <summary>Forgotten, but its store could not be taken apart and is left in DA Drive's own folder.</summary>
        StoreKept,

        /// <summary>Its engine is still stopping: forgotten once it has (<see cref="ForgetAfterStopAsync"/>).</summary>
        Later,
    }

    private async Task<Forgotten> ForgetFolderAsync(SyncFolder folder)
    {
        lock (_lock)
        {
            if (IsStillStopping(folder.Id))
            {
                _forgettingAfterStop.Add(folder.Id);
                _ = ForgetAfterStopAsync(folder, _folders.AccountId, _stillStopping[folder.Id].StillStopping);

                return Forgotten.Later;
            }
        }

        return await CleanUpForgottenFolderAsync(folder, detached: false).ConfigureAwait(false) ? Forgotten.StoreKept : Forgotten.Done;
    }

    private async Task ForgetAfterStopAsync(SyncFolder folder, string? owner, Task stopped)
    {
        try
        {
            await stopped.WaitAsync(_stopping.Token).ConfigureAwait(false);
            await _changes.WaitAsync(_stopping.Token).ConfigureAwait(false);
            try
            {
                // A failed save may have left the original folder on the list. Never remove
                // a listed folder here, or publish old files into a newly chosen sync root.
                if (_folders.Folders.Any(f => f.Id == folder.Id))
                {
                    return;
                }

                var storeKept = false;
                if (folder.MountPath is { } shown && ((_backend is not null && _backend.AccountId != owner)
                    || _folders.Folders.Any(f => Overlaps(shown, f.ShownPath))))
                {
                    _foldersNotice = $"The earlier folder's downloaded files were kept in {_paths.OnDemandDirectory}.";
                    DeleteEngineState(folder.Id, wasOnDemand: true);
                }
                else
                {
                    storeKept = await CleanUpForgottenFolderAsync(folder, detached: true).ConfigureAwait(false);
                }

                // What the sign-out said was still to come has come (or could not be done, which is said in its place).
                lock (_lock)
                {
                    _forgettingAfterStop.Remove(folder.Id);
                    if (folder.OnDemand && _signInError is { } said && said.Contains(StoreMovedLaterText, StringComparison.Ordinal))
                    {
                        if (storeKept && !said.Contains(StoreKeptText, StringComparison.Ordinal))
                        {
                            said += StoreKeptText;
                        }

                        if (_forgettingAfterStop.Count == 0)
                        {
                            said = said.Replace(StoreMovedLaterText, string.Empty, StringComparison.Ordinal);
                        }

                        _signInError = said == SignedOutText ? null : said;
                    }
                }
            }
            finally
            {
                _forgettingAfterStop.Remove(folder.Id);
                _changes.Release();
            }

            OnChanged();
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            // Quitting. Keep the store.
        }
        catch (Exception ex)
        {
            _logger.LogWarning("A folder could not be forgotten after its engine stopped: {ExceptionType}", ex.GetType().Name);
        }

        static bool Overlaps(string one, string other) => one == other
            || one.StartsWith(Path.TrimEndingDirectorySeparator(other) + "/", StringComparison.Ordinal)
            || other.StartsWith(Path.TrimEndingDirectorySeparator(one) + "/", StringComparison.Ordinal);
    }

    private async Task<bool> CleanUpForgottenFolderAsync(SyncFolder folder, bool detached)
    {
        var kept = false;
        if (folder.OnDemand)
        {
            try
            {
                await LetGoOfOnDemandAsync(folder, keepFetched: true, detached).ConfigureAwait(false);
            }
            catch (ServiceException ex)
            {
                kept = true;
                _logger.LogWarning("A folder with files on demand could not be let go of when forgetting it: {ExceptionType}", ex.GetType().Name);
                _logger.LogDebug("A folder with files on demand could not be let go of when forgetting it: {Said}", ex.Message);
            }
        }

        DeleteEngineState(folder.Id, wasOnDemand: folder.OnDemand);

        return kept;
    }

    /// <summary>
    /// What signing out must also take, besides the folders on the list: files set aside as damaged (they hold paths,
    /// Drive folder names and the account ID), and the records of sync folders no longer on the list (one set aside).
    /// </summary>
    /// <param name="engineRecordsToo">Also the engine's records of the sync folders on the list: not when they stay set up.</param>
    private void ForgetLeftovers(bool engineRecordsToo = true)
    {
        try
        {
            foreach (var aside in ((string[])[_paths.ConfigDirectory, _paths.DataDirectory]).Where(Directory.Exists).SelectMany(d => Directory.GetFiles(d, "*.damaged-*")))
            {
                File.Delete(aside);
            }

            var retained = new HashSet<int>(_forgettingAfterStop);
            if (!engineRecordsToo)
            {
                retained.UnionWith(_folders.Folders.Select(f => f.Id));
            }

            foreach (var records in ((string[])[_paths.EngineStateDirectory, _paths.LaterEngineDirectory]).Where(Directory.Exists).SelectMany(Directory.GetDirectories))
            {
                if (int.TryParse(Path.GetFileName(records), out var id) && retained.Contains(id))
                {
                    continue;
                }

                Directory.Delete(records, recursive: true);
            }

            // What each file held when it was last synced goes with its folder, and stays with a folder that stays: a
            // damaged file found before signing out is restored against it, and without it whatever has rotted since
            // would be recorded afresh as good. (All of it was deleted here from when signing out forgot the folders.)
            if (retained.Count == 0)
            {
                _vault?.DeleteAll("content-");
            }
            else
            {
                _vault?.DeleteAllBut("content-", [.. retained.Select(ContentRecords.ItemName)]);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Not everything left from earlier could be deleted at sign-out ({ExceptionType})", ex.GetType().Name);
        }
    }

    private void DeleteEngineState(int folderId, bool wasOnDemand = false)
    {
        lock (_lock)
        {
            foreach (var key in _damaged.Keys.Where(k => k.FolderId == folderId).ToList())
            {
                _damaged.Remove(key);
            }

            _recheckContent.Remove(folderId);
        }

        _safety?.Changed();

        try
        {
            ContentRecords.Delete(_vault, folderId);
        }
        catch (IOException ex)
        {
            _logger.LogWarning("Could not delete the content record of a removed sync folder: {ExceptionType}", ex.GetType().Name);
        }

        var directory = wasOnDemand ? _paths.OnDemandEngineOf(folderId) : EngineStateOf(folderId);
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException ex)
        {
            _logger.LogWarning("Could not delete the records of a removed sync folder: {ExceptionType}", ex.GetType().Name);
        }
    }

    private void SaveFolders(SyncFolderList folders)
    {
        if (_laterListUnavailable && (folders.Folders.Any(f => f.HiddenFromEarlier)
            || folders.Folders.ExceptBy(_folders.Folders.Select(f => f.Id), f => f.Id).Any()))
        {
            throw new ServiceException(LaterFoldersUnavailable);
        }

        if (_foldersUnreadable)
        {
            // Not written over: what it holds is not known.
            _logger.LogWarning("The list of sync folders is not saved: it could not be read");
            lock (_lock)
            {
                _folders = folders;
            }

            return;
        }

        // Folders with files on demand in their own file, which earlier versions do not read (see OnDemandFoldersFile);
        // the next number stays in the list every version reads, so that none gives an on-demand folder's number out again.
        // Each list says whose its folders are. This one is written first: should DA Drive be ended between the two
        // writes, the folders with files on demand are as they are meant to be, with their account, and the main list
        // is a write behind in things that concern only it.
        // Those no earlier version may see first, in a list of their own (see LaterFoldersFile), and in none of the others.
        var later = folders.Folders.Where(f => f.HiddenFromEarlier).ToList();
        if (_laterListUnavailable)
        {
            // Not written over: it could not be read with the sync list this time, and what it holds is not known here.
            _logger.LogWarning("The list of folders an earlier version may not see is not saved: it could not be read with the list of sync folders");
        }
        else if (later.Count > 0 || File.Exists(_paths.LaterFoldersFile))
        {
            JsonFile.Write(_paths.LaterFoldersFile, later.Count == 0 ? SyncFolderList.Empty : folders with { Folders = later });
        }

        var onDemand = folders.Folders.Where(f => f.OnDemand && !f.HiddenFromEarlier).ToList();
        if (onDemand.Count > 0 || File.Exists(_paths.OnDemandFoldersFile))
        {
            JsonFile.Write(_paths.OnDemandFoldersFile, new OnDemandFolderList(onDemand, onDemand.Count > 0 ? folders.AccountId : null, onDemand.Count > 0 ? folders.AccountName : null));
        }

        var archives = folders.Folders.Where(f => f.Archive is not null && !f.HiddenFromEarlier).ToList();
        if (_archiveListUnavailable)
        {
            // Not written over: it could not be read with the sync list this time, and what it holds is not known here.
            _logger.LogWarning("The list of archives is not saved: it could not be read with the list of sync folders");
        }
        else if (archives.Count > 0 || File.Exists(_paths.ArchivesFile))
        {
            JsonFile.Write(_paths.ArchivesFile, archives.Count == 0 ? SyncFolderList.Empty : folders with { Folders = archives });
        }

        JsonFile.Write(_paths.FoldersFile, folders with { Folders = [.. folders.Folders.Where(f => !f.OnDemand && f.Archive is null && !f.HiddenFromEarlier)] });
        lock (_lock)
        {
            _folders = folders;
        }
    }

    /// <summary>
    /// Opens the change journal if it is on and not open. A journal that cannot be opened (its key or files damaged)
    /// stays off, with a notice: it never stops the service from starting or a setting from being saved.
    /// </summary>
    private void ApplyJournalSetting()
    {
        if (!_settings.JournalEnabled)
        {
            _journalNotice = null;

            return;
        }

        if (_journal is not null)
        {
            return;
        }

        try
        {
            var key = _vault?.GetOrCreateKey(ChangeJournal.KeyName);
            if (key is null)
            {
                // Without the vault there is nowhere safe for the journal's key, so no journal.
                if (_provider.Kind != "test")
                {
                    _logger.LogWarning("The change journal is on but cannot record without the keyring");

                    return;
                }

                key = SHA256.HashData("dadrive-test-journal"u8);
            }

            _journal = new ChangeJournal(
                _paths.JournalDirectory,
                key,
                new ChangeJournalOptions { Retention = TimeSpan.FromDays(_settings.JournalRetentionDays) },
                _loggerFactory.CreateLogger<ChangeJournal>());
            _journalNotice = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("The change journal could not be opened ({ExceptionType}); it is off for now", ex.GetType().Name);
            _journalNotice = "The Drive history could not be opened (its key or files are damaged), so it is not recording. Wipe it in Settings to start it afresh.";
        }
    }

    /// <summary>
    /// Drops the journal's detail older than its retention, a few minutes after the start and then once a day, for as
    /// long as the service runs.
    /// </summary>
    /// <summary>
    /// Every minute, tells the removal gate which sync folders' engines run: a held removal lapses only after a day of
    /// its engine running without asking for it, never for time the folder was paused, offline, signed out or asleep.
    /// </summary>
    private async Task CountRunningTimeAsync()
    {
        try
        {
            while (true)
            {
                int[] running;
                lock (_lock)
                {
                    // Only engines that can ask now: one that is offline, paused or starting asks for nothing, and a
                    // removal held must not lapse for that.
                    running = [.. _engines
                        .Where(e => e.Value.Status is SyncStatus.Idle or SyncStatus.DetectingUpdates or SyncStatus.Synchronizing)
                        .Select(e => e.Key)];
                }

                Gate.CountRunningTime(running);
                await Task.Delay(RunningTimeStep, _stopping.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    /// <summary>
    /// Keeps track of folders the engine could not list. Proton's engine removes nothing, in the whole sync folder, while
    /// one waits to be listed, so one that keeps failing is worth telling the user about (a moment's failure is not).
    /// </summary>
    private void RecordListing(int folderId, SyncActivityItem<long> item)
    {
        var path = item.RelativeParentFolderPath is { Length: > 0 } parent ? Path.Combine(parent, item.Name) : item.Name;
        var changed = false;
        lock (_lock)
        {
            if (item.Status is SyncActivityItemStatus.Failed)
            {
                if (_listingFailures.Count < ListingFailuresKept)
                {
                    changed = _listingFailures.TryAdd((folderId, path), (DateTime.UtcNow, Failures.Describe(item.ErrorCode, item.ErrorMessage)));
                }
            }
            else if (item.Status is SyncActivityItemStatus.Succeeded or SyncActivityItemStatus.Skipped)
            {
                changed = _listingFailures.Remove((folderId, path));
            }
        }

        if (changed)
        {
            OnChanged();
        }
    }

    /// <summary>What a sync folder's engine cannot list or leaves out, in words for the user; null if nothing. Called under the lock.</summary>
    // A one-shot archive would otherwise be allowed to finish before the normal grace period expires.
    private bool ShowListingFailure(int folderId, DateTime since) =>
        DateTime.UtcNow - since >= ListingFailureShownAfter || _folders.Folders.Any(f => f.Id == folderId && f.Archive is not null);

    /// <summary>
    /// Whether an archive has a change to its copy on the Drive held by change records (made on the web, a phone, or by
    /// the server, and recorded by no DA Drive): its update does not end, however long the change has been held. Past
    /// the first moments a held change no longer kept a folder from being "up to date" (it is shown for the user on the
    /// Account page), so an archive's update ended and was dated with its copy on the Drive not as the folder is
    /// (review of 01a6a8d, finding 5). Called under the lock.
    /// </summary>
    private bool HoldsArchiveChange(int folderId) =>
        _records is { } records && _folders.Folders.FirstOrDefault(f => f.Id == folderId)?.Archive is not null
        && records.HoldsIn(folderId);

    private string? NotSyncedIn(int folderId)
    {
        var parts = new List<string>();
        if (NeedsListing(folderId))
        {
            parts.Add("A change accepted by change records has not reached this folder. Choose Compare with the Drive to check the folder again.");
        }

        if (HoldsArchiveChange(folderId))
        {
            parts.Add("A change to the archive's copy on the Drive, made in Proton's web app, on a phone or by the server, is held by change records (the Account page names it), and an archive never takes changes from the Drive. The update ends once the change is undone on the Drive (the Drive page shows it).");
        }

        if (_trashProblems.TryGetValue(folderId, out var trashProblem))
        {
            parts.Add(trashProblem);
        }

        // A synced file not compared with the Drive yet, with no record to vouch for it (see FolderSync.Unverified), and
        // one the damage check could not read (see IntegrityCheck.NotRead): named, as nothing yet shows they are synced.
        if (_engines.TryGetValue(folderId, out var waiting) && waiting.Unverified is { Count: > 0 } unverified)
        {
            parts.Add(unverified.Count == 1
                ? $"A file here has not been compared with the Drive yet: {unverified[0]}. It is compared again every minute."
                : $"{unverified.Count} files here have not been compared with the Drive yet, among them {unverified[0]}. They are compared again every minute.");
        }

        if (_checks.GetValueOrDefault(folderId)?.NotRead is { Count: > 0 } notRead)
        {
            var first = notRead.Order(StringComparer.Ordinal).First();
            parts.Add(notRead.Count == 1
                ? $"A file here could not be read to check it for damage: {first} (this computer does not allow it to be read). It is checked again from time to time."
                : $"{notRead.Count} files here could not be read to check them for damage, among them {first}. They are checked again from time to time.");
        }

        if (_engines.TryGetValue(folderId, out var engine) && engine.Skipped is { } skipped)
        {
            parts.Add(skipped);
        }

        if (_failing.Describe(folderId) is { } notSynced)
        {
            parts.Add(notSynced);
        }

        if (WaitingForWritersIn(folderId) is { } writing)
        {
            parts.Add(writing);
        }

        var failing = _listingFailures
            .Where(f => f.Key.FolderId == folderId && ShowListingFailure(folderId, f.Value.Since))
            .OrderBy(f => f.Key.Path, StringComparer.Ordinal)
            .ToList();
        if (failing.Count > 0)
        {
            var (path, reason) = (failing[0].Key.Path, failing[0].Value.Reason);
            parts.Add(failing.Count == 1
                ? $"A folder could not be read: {path} ({reason}). Until it can, nothing removed on one side is removed on the other, anywhere in this sync folder."
                : $"{failing.Count} folders could not be read, {path} among them ({reason}). Until they can, nothing removed on one side is removed on the other, anywhere in this sync folder.");
        }

        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    private async Task PruneJournalDailyAsync()
    {
        try
        {
            await Task.Delay(JournalPruneDelay, _stopping.Token).ConfigureAwait(false);
            while (true)
            {
                if (_journal is { } journal)
                {
                    try
                    {
                        await journal.PruneAsync(_stopping.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning("The change journal's old history could not be dropped ({ExceptionType}); it is tried again tomorrow", ex.GetType().Name);
                    }
                }

                await Task.Delay(TimeSpan.FromDays(1), _stopping.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
    }

    private void ClearPrivateActivity(int folderId)
    {
        for (var node = _activity.First; node is not null;)
        {
            var next = node.Next;
            if (node.Value.FolderId == folderId)
            {
                _activity.Remove(node);
            }

            node = next;
        }
    }

    private void RecordActivity(int folderId, SyncActivityItem<long> item)
    {
        if (item.ActivityType is SyncActivityType.FetchUpdates)
        {
            RecordListing(folderId, item);

            return;
        }

        if (SaysNothing(item))
        {
            return;
        }

        bool? toDrive = DirectionOf(item) switch
        {
            TransferDirection.Upload => true,
            TransferDirection.Download => false,
            _ => null,
        };
        var info = new ActivityInfo(
            folderId,
            item.Name,
            item.RelativeParentFolderPath,
            DirectionOf(item),
            StatusOf(item),
            item.Progress.Maximum > 0 ? item.Progress.Value / item.Progress.Maximum : 0,
            item.Size,
            item.Status is SyncActivityItemStatus.Failed ? Failures.Describe(item.ErrorCode, item.ErrorMessage, toDrive) : null,
            DateTime.UtcNow,
            item.NodeType == Proton.Drive.Sdk.Sync.Shared.Trees.FileSystem.NodeType.Directory,
            item.OldName,
            item.OldRelativeParentFolderPath,
            item.IsNewVersion,
            ShownOnly(folderId, item));

        var heldBack = IsHeldBack(item);
        NoteItemChanged(folderId, item.RelativeParentFolderPath ?? string.Empty);
        var path = item.RelativeParentFolderPath is { Length: > 0 } below ? Path.Combine(below, item.Name) : item.Name;
        _failing.Record(
            folderId,
            path,
            failed: item.Status is SyncActivityItemStatus.Failed,
            ended: item.Status is not SyncActivityItemStatus.InProgress,
            item.ErrorCode,
            item.ErrorMessage,
            toDrive);
        WatchFailingLapse();
        lock (_lock)
        {
            // Any later news of a held-back file (it went up, failed, was removed) ends its wait.
            var key = (folderId, info.Folder, info.Name);
            if (heldBack)
            {
                _heldBack[key] = info.UpdatedUtc;
            }
            else
            {
                _heldBack.Remove(key);
            }

            // One line per item: an update replaces the line it updates.
            ActivityInfo? replaced = null;
            for (var node = _activity.First; node is not null; node = node.Next)
            {
                if (node.Value.FolderId == folderId && node.Value.Name == info.Name && node.Value.Folder == info.Folder && node.Value.Direction == info.Direction)
                {
                    replaced = node.Value;
                    _activity.Remove(node);
                    break;
                }
            }

            // A file of sync's going up that got further, or is up: uploads waiting behind it are moving (see UploadMoved).
            // Not the same said again: that is no sign of anything moving.
            if (toDrive == true && !info.IsFolder && ((info.Status == ActivityStatus.InProgress && info.Progress > 0) || info.Status == ActivityStatus.Done)
                && (replaced is null || replaced.Status != info.Status || replaced.Progress != info.Progress))
            {
                UploadMoved();
            }

            _activity.AddFirst(info);
            TrimActivity(_activity, MaxActivity, MaxActivityOnItsWay);
        }

        if (heldBack)
        {
            // Should the engine say no more of it, the folder stops counting it once the wait has lapsed; the app is
            // told then, as nothing else may change in the meantime.
            _ = Task.Delay(HeldBackFor + TimeSpan.FromSeconds(1), _stopping.Token)
                .ContinueWith(_ => OnChanged(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        }

        OnChanged();
    }

    /// <summary>
    /// Has a sync folder's engine list the folder on the Drive again and compare it with what it knows, now (the user
    /// asked, on the Folders page): what the Drive's change feed never brought is synced (see
    /// <see cref="FolderSync.CompareWithDrive"/>). Only a folder that is syncing compares. Answers at once.
    /// </summary>
    public void CompareWithDrive(int folderId)
    {
        FolderSync? engine;
        lock (_lock)
        {
            if (_folders.Folders.FirstOrDefault(f => f.Id == folderId) is not { } folder)
            {
                throw new ServiceException("That sync folder is not on the list.");
            }

            if (folder.Archive is not null)
            {
                throw new ServiceException("An archive is not compared with the Drive: Update makes it a copy of the folder here.");
            }

            engine = _engines.GetValueOrDefault(folderId);
        }

        if (engine?.CompareWithDrive("asked for") != true)
        {
            throw new ServiceException("This folder is not being synced now (paused, missing or still starting), so it cannot be compared with the Drive. Compare it once it syncs.");
        }

        OnChanged();
    }

    /// <summary>
    /// Checks every file in a sync folder for damage now, as the monthly check does, at full speed (the user asked, on
    /// the Folders page). Only a folder that is syncing has a check: a paused or missing one says so. Answers at once.
    /// </summary>
    public void CheckForDamageNow(int folderId)
    {
        IntegrityCheck? check;
        lock (_lock)
        {
            if (!_folders.Folders.Any(f => f.Id == folderId))
            {
                throw new ServiceException("That sync folder is not on the list.");
            }

            check = _checks.GetValueOrDefault(folderId);
        }

        if (check is null)
        {
            throw new ServiceException("This folder is not being synced now (paused, missing or still starting), so it cannot be checked. Check it once it syncs.");
        }

        check.CheckNow();
        OnChanged();
    }

    /// <summary>
    /// A folder up to date has nothing on its way: its lines still "waiting" or "in progress" are taken off the list. The
    /// engine says nothing more of a transfer it drops, and one dropped because the file here was found the same as the
    /// Drive's (copied in while the first download ran) stayed "waiting" for good, beside "up to date" (live, 1.0.0-rc.2).
    /// </summary>
    private void EndWhatIsNoLongerOnItsWay(int folderId)
    {
        lock (_lock)
        {
            if (_folders.Folders.FirstOrDefault(f => f.Id == folderId) is not { } folder || FolderStatusOf(folder) != FolderStatus.UpToDate)
            {
                return;
            }

            for (var node = _activity.First; node is not null;)
            {
                var next = node.Next;
                if (node.Value.FolderId == folderId && node.Value.Status is ActivityStatus.Waiting or ActivityStatus.InProgress)
                {
                    _activity.Remove(node);
                }

                node = next;
            }
        }
    }

    /// <summary>
    /// A file found the same as the Drive's, or unchanged though written over: shown as done, with nothing sent, so that
    /// the work is seen (the owner, 2026-12-07: 304 photos copied in were taken for the Drive's, and the list showed nothing).
    /// </summary>
    private void RecordMatched(int folderId, string relativePath, long size, bool unchanged)
    {
        var name = Path.GetFileName(relativePath);
        var folder = Path.GetDirectoryName(relativePath) ?? string.Empty;
        var info = new ActivityInfo(folderId, name, folder, unchanged ? TransferDirection.Unchanged : TransferDirection.Matched, ActivityStatus.Done, 1, size, null, DateTime.UtcNow);
        lock (_lock)
        {
            // One line per item: a "waiting to download" line of the same file is replaced by this one.
            for (var node = _activity.First; node is not null;)
            {
                var next = node.Next;
                if (node.Value.FolderId == folderId && node.Value.Name == name && node.Value.Folder == folder && node.Value.Status is not ActivityStatus.Done and not ActivityStatus.Failed)
                {
                    _activity.Remove(node);
                }
                else if (node.Value.FolderId == folderId && node.Value.Name == name && node.Value.Folder == folder && node.Value.Direction == info.Direction)
                {
                    _activity.Remove(node);
                }

                node = next;
            }

            _activity.AddFirst(info);
            TrimActivity(_activity, MaxActivity, MaxActivityOnItsWay);
        }

        OnChanged();
    }

    /// <summary>
    /// Keeps the newest <paramref name="finished"/> lines of finished work and, apart from them, the newest
    /// <paramref name="onItsWay"/> of work still on its way. Under one limit for both, the lines of downloads waiting their
    /// turn in a first sync pushed out every line of work done, and were then taken away themselves once the folder was up
    /// to date: the list was left all but empty (the owner, 2026-12-07: "there was no recent activity shown at all").
    /// </summary>
    internal static void TrimActivity(LinkedList<ActivityInfo> activity, int finished, int onItsWay)
    {
        int done = 0, coming = 0;
        for (var node = activity.First; node is not null;)
        {
            var next = node.Next;
            var isOnItsWay = node.Value.Status is ActivityStatus.Waiting or ActivityStatus.InProgress;
            if (isOnItsWay ? ++coming > onItsWay : ++done > finished)
            {
                activity.Remove(node);
            }

            node = next;
        }
    }

    /// <summary>
    /// An item that was failing and of which the engine says no more (it was deleted, most likely) stops being told of
    /// after a while, with nothing else changing then: so while any is kept, the app is told again now and then.
    /// </summary>
    private void WatchFailingLapse()
    {
        lock (_lock)
        {
            if (_failingLapseDue || !_failing.Any())
            {
                return;
            }

            _failingLapseDue = true;
        }

        _ = Task.Delay(FailingLookEvery ?? Sync.FailingItems.ForgottenAfter + TimeSpan.FromSeconds(1), _stopping.Token).ContinueWith(
            _ =>
            {
                lock (_lock)
                {
                    _failingLapseDue = false;
                }

                _ = ForgetFailingItemsThatAreGoneAsync();
                OnChanged();
                WatchFailingLapse();
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnRanToCompletion,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Whether nothing is at a path: said only where the system says so. One that may not be looked at (a folder above
    /// it that this user may not enter, which is why it fails) is there as far as anyone can tell.
    /// </summary>
    internal static bool IsNotThere(string path)
    {
        try
        {
            _ = File.GetAttributes(path);

            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>How often what is kept as failing is looked at again; as long as an item is quiet before it is looked for, if not given (tests shorten it).</summary>
    internal TimeSpan? FailingLookEvery { get; set; }

    /// <summary>How long the engine has said nothing of a failing item before it is looked for on this computer (tests shorten it): see <see cref="Sync.FailingItems.ForgottenAfter"/>.</summary>
    internal TimeSpan FailingQuietAfter
    {
        get => _failing.QuietAfter;
        set => _failing.QuietAfter = value;
    }

    /// <summary>How long the look for failing items that are gone is given: their folder may be on a share that no longer answers.</summary>
    private static readonly TimeSpan GoneLookLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The failing items the engine has said nothing of for a while are looked for on this computer, and those that are
    /// no longer where they were (deleted, or moved away: of which the engine says nothing more) are forgotten. Without
    /// it they would be told of for as long as the engine may leave between two tries, an hour, after they are gone.
    /// Off the caller's thread and within a limit; a folder that is not there itself (a share that is away) says
    /// nothing of what was in it.
    /// </summary>
    private async Task ForgetFailingItemsThatAreGoneAsync()
    {
        try
        {
            var quiet = _failing.Quiet();
            if (quiet.Count == 0)
            {
                return;
            }

            Dictionary<int, string> roots;
            lock (_lock)
            {
                roots = _folders.Folders.ToDictionary(f => f.Id, f => f.LocalPath);
            }

            var looking = Task.Run(() =>
            {
                var there = new Dictionary<int, bool>();
                var gone = new List<(int FolderId, string Path)>();
                foreach (var item in quiet)
                {
                    if (!roots.TryGetValue(item.FolderId, out var root) || Path.IsPathRooted(item.Path) || item.Path.Split('/').Contains(".."))
                    {
                        continue;
                    }

                    if (!there.TryGetValue(item.FolderId, out var rootThere))
                    {
                        there[item.FolderId] = rootThere = Directory.Exists(root);
                    }

                    if (rootThere && IsNotThere(Path.Combine(root, item.Path)))
                    {
                        gone.Add(item);
                    }
                }

                return gone;
            });
            _ = looking.ContinueWith(static done => _ = done.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            var changed = false;
            foreach (var (folderId, path) in await looking.WaitAsync(GoneLookLimit, _stopping.Token).ConfigureAwait(false))
            {
                changed |= _failing.Gone(folderId, path);
            }

            if (changed)
            {
                OnChanged();
            }
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            // Not looked at this time (a disk that does not answer, or stopping): they stay told of, and are looked for again.
        }
    }

    private static bool IsHeldBack(SyncActivityItem<long> item) =>
        item.Status is SyncActivityItemStatus.Skipped && item.ErrorCode is FileSystemErrorCode.LastWriteTimeTooRecent;

    /// <summary>
    /// Whether the engine said nothing that can be shown. An operation it puts off (a name clash, a change at the item
    /// or around it not yet looked at, too many requests) is reported with the item's id alone: no name, no folder,
    /// not even whether it is a file. It is tried again on a later pass, and that try is reported in full. Shown, such a
    /// report was a line with no name saying "Skipped" (seen 2026-12-05, after a file was moved on the Drive while it
    /// came down); Proton's own app leaves these reports out of its list too.
    /// </summary>
    internal static bool SaysNothing(SyncActivityItem<long> item) =>
        item.Status is SyncActivityItemStatus.Skipped && string.IsNullOrEmpty(item.Name) && !IsHeldBack(item);

    /// <summary>Whether the folder's engine is holding back files that have yet to go up. Called under the lock.</summary>
    private bool IsHoldingBack(int folderId)
    {
        var now = DateTime.UtcNow;
        foreach (var lapsed in _heldBack.Where(h => now - h.Value > HeldBackFor).Select(h => h.Key).ToList())
        {
            _heldBack.Remove(lapsed);
        }

        return _heldBack.Keys.Any(k => k.FolderId == folderId);
    }

    private void OnChanged()
    {
        NoteArchives();
        Changed?.Invoke(this, EventArgs.Empty);

        // A folder's state, or what is held or failing in it, may have changed with it: looked at when what changed is told.
        NoteItemsChanged([], lookAtFolders: true);
    }
}
