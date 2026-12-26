// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Ipc;

// What the sync service tells the app. Plain records, serialised as JSON; enums travel as their names.

public enum OverallStatus
{
    /// <summary>Not signed in, or no sync folders.</summary>
    NotSyncing,
    Starting,
    UpToDate,
    Syncing,
    Paused,

    /// <summary>Something needs the user: a held removal, a missing folder, a keyring problem.</summary>
    NeedsAttention,
    Offline,
    Failed,
}

public enum FolderStatus
{
    Starting,
    UpToDate,
    Syncing,
    Paused,

    /// <summary>The folder is not where it was, or is not the folder that was set up.</summary>
    Missing,
    Failed,
    Stopped,

    /// <summary>
    /// Nothing is under way, but not everything is synced: an item keeps failing for a reason that does not pass by
    /// itself (no room, not allowed, a name that cannot be used), or a folder cannot be read. The card says which.
    /// </summary>
    Incomplete,
}

public enum TransferDirection
{
    Upload,
    Download,
    RemoveFromDrive,
    RemoveHere,
    Other,

    /// <summary>Moved or renamed on the Drive, as it was here.</summary>
    MoveOnDrive,

    /// <summary>Moved or renamed here, as it was on the Drive.</summary>
    MoveHere,

    /// <summary>A file here found to be the same as the Drive's of its name in its place: taken for it, nothing sent either way.</summary>
    Matched,

    /// <summary>A synced file written over with what it held already (a copy of the same file): no edit, nothing sent.</summary>
    Unchanged,
}

public enum ActivityStatus
{
    Waiting,
    InProgress,
    Done,
    Failed,
    Skipped,
    Cancelled,
}

public sealed record AccountInfo(
    bool SignedIn,
    string? Name,
    string BackendKind,
    bool SignInInProgress,
    string? SignInUrl,
    string? SignInError,
    long? UsedBytes,
    long? TotalBytes,
    bool Starting = false,
    bool KeyringUnavailable = false,
    OtherAccountInfo? OtherAccount = null,
    bool StoredSecretsLocked = false);

/// <summary>
/// The account signed in is not the one this computer is set up for. Nothing is synced and nothing of the set-up is
/// removed until the user says which account the computer is for: sign in as the one it is set up for
/// (<see cref="Methods.SignInAsSetUpAccount"/>), or switch it to this one (<see cref="Methods.UseThisAccount"/>).
/// </summary>
/// <param name="SetUpFor">The address of the account the computer is set up for, as it was when it last signed in; null if not known.</param>
/// <param name="Folders">How many sync folders are set up for it.</param>
/// <param name="EncryptedFolders">How many of them are encrypted folders (their keys are kept here).</param>
/// <param name="HasCode">Whether that account's DA Drive code is kept here.</param>
public sealed record OtherAccountInfo(string? SetUpFor, int Folders, int EncryptedFolders, bool HasCode, int Archives = 0, int EncryptedArchives = 0);

/// <param name="ItemsLeft">
/// While the folder is syncing: how many items still have a change to be synced (files and folders, found changed on
/// either side and not yet carried over), counted up to <see cref="MostItemsCounted"/>. Null when nothing is left, or
/// not known yet.
/// </param>
/// <param name="ItemsToSync">The most <paramref name="ItemsLeft"/> has been since the folder last had nothing left: what the progress is a part of.</param>
/// <param name="Checking">
/// While the folder is <see cref="FolderStatus.Syncing"/>: whether it is only looking for changes (reading the folder
/// again after a start, taking in the Drive's change feed), with nothing found to sync so far and nothing on its way.
/// </param>
public sealed record FolderInfo(
    int Id,
    string LocalPath,
    string RemoteFolderId,
    string RemoteFolderName,
    bool Paused,
    FolderStatus Status,
    string? Problem,
    int Declined = 0,
    string? NotSynced = null,
    bool Encrypted = false,
    string? EncryptionNote = null,
    IReadOnlyList<NotEncryptedItemInfo>? NotEncrypted = null,
    string? EncryptionCheck = null,
    DateTime? PausedSinceUtc = null,
    int? ItemsLeft = null,
    int? ItemsToSync = null,
    bool Checking = false,
    EarlierCopyInfo? EarlierCopy = null,
    DateTime? DamageCheckedUtc = null,
    bool CheckingForDamage = false,
    int DamageCheckRead = 0,
    int DamageCheckTotal = 0,
    string? FoundEncryptedId = null,
    OnDemandInfo? OnDemand = null,
    ArchiveInfo? Archive = null,
    bool ComparingWithDrive = false,
    string? Exclusions = null,
    MovedExclusionInfo? MovedExclusion = null,
    int WaitingForWriters = 0)
{
    /// <summary>The most items counted as left: a folder with more says this number, which then means "more than".</summary>
    public const int MostItemsCounted = 20_000;
}

/// <summary>One example from the last sync pass that found items excluded by a parent move.</summary>
public sealed record MovedExclusionInfo(string Example, DateTime AtUtc);

/// <summary>How an archive is encrypted.</summary>
public enum ArchiveEncryption
{
    /// <summary>Not encrypted: a plain folder, in "Archives" at the top of the Drive.</summary>
    None,

    /// <summary>An encrypted folder at the top of the Drive, locked with the DA Drive code, as any other.</summary>
    DriveCode,

    /// <summary>An encrypted folder at the top of the Drive, locked with a code of its own that only the user has.</summary>
    OwnCode,
}

/// <summary>
/// A sync folder that is an archive: a copy of a local folder on the Drive, made by syncing the folder until it is up to
/// date and then stopping. It is stopped (<see cref="FolderInfo.Paused"/>) between runs, and brought up to date again
/// on the user's word (<see cref="Methods.UpdateArchive"/>). Nothing on this computer is ever changed by it.
/// </summary>
/// <param name="DoneUtc">When all of it was last on the Drive; null until its first run has ended.</param>
/// <param name="KeyHere">For one with its own code: its key is on this computer now (kept, or unlocked until DA Drive stops).</param>
/// <param name="KeyKept">For one with its own code: its key is kept on this computer, in the keyring, beyond this session.</param>
/// <param name="ForgetKey">For one with its own code: its key is to be forgotten here whenever a run ends.</param>
/// <param name="Copy">Whether its copy is still on the Drive, as last asked (while it is not being updated).</param>
public sealed record ArchiveInfo(DateTime CreatedUtc, DateTime? DoneUtc, ArchiveEncryption Encryption, bool KeyHere = true, bool KeyKept = true, bool ForgetKey = false, ArchiveCopy Copy = ArchiveCopy.There);

/// <summary>What the Drive has of an archive.</summary>
public enum ArchiveCopy
{
    /// <summary>It is there, or nothing says that it is not.</summary>
    There,

    /// <summary>It, or a folder above it, is in the Drive's trash.</summary>
    InTrash,

    /// <summary>It was deleted from the Drive for good.</summary>
    Deleted,
}

/// <summary>How the mount of a folder with files on demand stands.</summary>
public enum MountState
{
    /// <summary>Being mounted.</summary>
    Starting,
    Mounted,

    /// <summary>Unmounted outside DA Drive (ejected in a file manager): mounted again when the user asks.</summary>
    Ejected,

    /// <summary>Could not be mounted, or kept ending: mounted again when the user asks; <see cref="OnDemandInfo.Problem"/> says why.</summary>
    Failed,

    /// <summary>Unmounted by DA Drive.</summary>
    Stopped,
}

/// <summary>
/// A folder with files on demand: what is on the Drive is listed in it, and a file's content is downloaded when a
/// program opens it. Its <see cref="FolderInfo.LocalPath"/> is the place it is shown (mounted).
/// </summary>
/// <param name="Problem">Why it is not mounted, in words for the user; null while it is mounted, or being mounted.</param>
public sealed record OnDemandInfo(MountState Mount, string? Problem = null);

/// <summary>
/// What is at a sync folder's path is an earlier copy of the folder (a btrfs snapshot brought back): the folder waits
/// for the user to choose what is done with it (<see cref="EarlierCopyChoice"/>).
/// </summary>
/// <param name="KeepBothOffered">"Keep both" can be chosen: not for an encrypted folder, whose files cannot be compared with the Drive's without fetching them.</param>
/// <param name="Working">A choice is being carried out (the folder compared with the Drive, files put in the Trash).</param>
/// <param name="FilesToTrash">
/// Bringing the folder up to date from the Drive would put this many files here in the Trash, more than removals are
/// let through without asking: it waits for "Go ahead" with this number.
/// </param>
public sealed record EarlierCopyInfo(bool KeepBothOffered, bool Working = false, int? FilesToTrash = null);

/// <summary>What is done with an earlier copy of a sync folder found at its path.</summary>
public enum EarlierCopyChoice
{
    /// <summary>The folder here is brought up to date from the Drive: what differs here goes to the Trash, and the Drive's comes down.</summary>
    FromDrive,

    /// <summary>The Drive is put back as the folder here is: what differs here goes up, what is only on the Drive goes to its trash.</summary>
    ToDrive,

    /// <summary>Both are kept: compared as a folder added again, every file that differs kept twice.</summary>
    KeepBoth,
}

/// <param name="FilesToTrash">For <see cref="EarlierCopyChoice.FromDrive"/> once it has said how many files would go to the Trash: that number, as shown.</param>
public sealed record EarlierCopyAnswer(int FolderId, EarlierCopyChoice Choice, int? FilesToTrash = null);

/// <summary>
/// An item in an encrypted folder on the Drive that DA Drive did not make for it (put there in Proton's web app, most
/// often): it is not synced, and the app shows it so that it can be encrypted into the folder, moved out or removed.
/// </summary>
/// <param name="ParentId">The Drive folder it is in: the Drive page is opened there to show it.</param>
/// <param name="Name">Its name as it is on the Drive. A name Proton's own checks passed, like any name shown.</param>
/// <param name="ContentNotOurs">
/// Its name is one DA Drive made (one of the user's own files, by its name) and what is on the Drive under it is not
/// what DA Drive put there. It can be downloaded as it is or removed; it is not taken into the folder.
/// </param>
public sealed record NotEncryptedItemInfo(string Id, string ParentId, string Name, bool IsFolder, bool ContentNotOurs = false);

/// <param name="NewVersion">For a file sent up or brought down: a new version of one already on the other side, not a new file.</param>
/// <param name="ShownOnly">
/// A file of a folder with files on demand that came from the Drive and is shown here, its content not downloaded (to
/// be fetched when it is opened). "Downloaded" said of it was not so.
/// </param>
/// <param name="Transfer">For a transfer started in the app (on the Drive page, say) and not by a sync folder: what else is said of it. Its FolderId is 0.</param>
public sealed record ActivityInfo(
    int FolderId,
    string Name,
    string Folder,
    TransferDirection Direction,
    ActivityStatus Status,
    double Progress,
    long? Size,
    string? Error,
    DateTime UpdatedUtc,
    bool IsFolder = false,
    string? OldName = null,
    string? OldFolder = null,
    bool NewVersion = false,
    bool ShownOnly = false,
    ActivityTransferInfo? Transfer = null);

/// <summary>What the activity list says of a transfer that the user started, beside what it says of any line.</summary>
/// <param name="Here">The folder of this computer it is from or goes into, in full; null where there is none to name.</param>
/// <param name="There">Where on the Drive, or elsewhere, the other end is, in words for the user.</param>
/// <param name="Said">What it is doing, or what came of it, where it says so itself: said in place of "Uploading" or "Uploaded".</param>
/// <param name="File">How far it is, for one file under way.</param>
/// <param name="Folder">How far it is, for a folder under way.</param>
public sealed record ActivityTransferInfo(string? Here, string There, string? Said = null, FileProgress? File = null, FolderProgress? Folder = null);

/// <param name="FolderId">The sync folder it is in; 0 where not known (held before this was kept).</param>
public sealed record HeldFolderRemovalInfo(string RemoteFolderId, string Name, DateTime SinceUtc, int FolderId = 0);

/// <param name="Direction">"ToDrive" or "ToLocal".</param>
/// <param name="FolderId">The sync folder the removals are in.</param>
/// <param name="Items">How many removals are held: the number to send back when the user says go ahead.</param>
/// <param name="Replaced">How many of them are files that would be replaced by another version rather than removed.</param>
/// <param name="Shown">Stands for exactly the removals held now: sent back with the answer, which is then for those alone.</param>
public sealed record HeldMassRemovalInfo(string Direction, int FolderId, int Items, int Files, DateTime SinceUtc, int Replaced = 0, string? Shown = null);

/// <param name="DetailedLog">Whether everything is logged in full, file names included, for troubleshooting.</param>
/// <param name="DetailedLogPath">Where the detailed log is written while it is on (from the service; not a setting).</param>
/// <param name="InvitationNotices">Whether the app says on the desktop when something is shared with the user. On unless the user turns it off.</param>
public sealed record SettingsInfo(
    bool JournalEnabled,
    int JournalRetentionDays,
    int MassRemovalThreshold,
    int MassRemovalWindowMinutes,
    bool DetailedLog = false,
    string? DetailedLogPath = null,
    int DamageCheckDays = 30,
    bool FasterDamageCheck = false,
    bool CheckEditorRoles = false,
    bool InvitationNotices = true,
    IReadOnlyList<string>? AllowedPrograms = null,
    IReadOnlyList<string>? BlockedPrograms = null,
    int CacheGiB = 0, bool SealedCache = false, int UploadKiB = 0, int DownloadKiB = 0)
{
    /// <summary>Equal when every setting is, the lists by what they hold (a state read again holds new lists).</summary>
    public bool Equals(SettingsInfo? other) =>
        other is not null
        && JournalEnabled == other.JournalEnabled
        && JournalRetentionDays == other.JournalRetentionDays
        && MassRemovalThreshold == other.MassRemovalThreshold
        && MassRemovalWindowMinutes == other.MassRemovalWindowMinutes
        && DetailedLog == other.DetailedLog
        && DetailedLogPath == other.DetailedLogPath
        && CacheGiB == other.CacheGiB && SealedCache == other.SealedCache
        && UploadKiB == other.UploadKiB && DownloadKiB == other.DownloadKiB
        && DamageCheckDays == other.DamageCheckDays
        && FasterDamageCheck == other.FasterDamageCheck
        && CheckEditorRoles == other.CheckEditorRoles
        && InvitationNotices == other.InvitationNotices
        && (AllowedPrograms ?? []).SequenceEqual(other.AllowedPrograms ?? [])
        && (BlockedPrograms ?? []).SequenceEqual(other.BlockedPrograms ?? []);

    public override int GetHashCode() =>
        HashCode.Combine(JournalEnabled, JournalRetentionDays, MassRemovalThreshold, MassRemovalWindowMinutes, DetailedLog, DamageCheckDays, (AllowedPrograms ?? []).Count, (BlockedPrograms ?? []).Count);
}

/// <summary>
/// A program held by the brake of folders with files on demand: it had many files downloaded within a minute, and its
/// opens wait for the user to allow or block it (<see cref="ProgramAnswerRequest"/>).
/// </summary>
/// <param name="Program">Its name, as the system keeps it (15 characters at most).</param>
/// <param name="Folder">Where the user sees the (first) folder it opened files of.</param>
/// <param name="Key">What it is held as, for the answer; null from a service of an earlier version (answer by the name).</param>
/// <param name="Executable">Its program file, in full; null where the system does not say.</param>
/// <param name="CanRemember">
/// Whether DA Drive can remember an answer for it, by its program file: not for a program whose file is not known or
/// runs other programs (an interpreter, such as Python's or a shell), whose answer is for that run only.
/// </param>
/// <param name="Folders">Every folder it opened files of, as <paramref name="Folder"/>; null from an earlier version.</param>
public sealed record HeldProgramInfo(
    string Program,
    string Folder,
    int Opened,
    DateTime SinceUtc,
    string? Key = null,
    string? Executable = null,
    bool CanRemember = false,
    IReadOnlyList<string>? Folders = null);

/// <summary>A file of a folder with files on demand that could not be opened: where it is shown, why, and when.</summary>
public sealed record OpenFailureInfo(string Path, string Why, DateTime AtUtc);

/// <summary>
/// A rename, move or hard link in a folder with files on demand that DA Drive refused, as it would have taken something
/// on the Drive only out of sync: the item, where it is shown; why, in words for the user; whether it was a hard link.
/// </summary>
public sealed record RefusedMoveInfo(string Path, string Why, bool Link, DateTime AtUtc);

/// <summary>
/// A request to delete items in the Drive's trash for good that DA Drive refused, in whole or in part, by a rule of its
/// own: how many items it kept, why (in words for the user), and when. Kept by the service whoever asked, the app or any
/// other program of the user's, for the app to say on the desktop.
/// </summary>
public sealed record RefusedDeletionInfo(int Items, string Why, DateTime AtUtc);

/// <summary>
/// A copy Proton's engine kept of an item, in a sync folder, under a name of its own, so that neither of two versions
/// was lost: where it is (from the sync folder's top), why (<c>name clash</c>, <c>delete conflict</c> or
/// <c>edit conflict</c>), and when. Known from what the engine did, since the service started.
/// </summary>
public sealed record KeptCopyInfo(int FolderId, string Path, string Why, DateTime AtUtc);

/// <summary>
/// The user's answer for a program held (by its <see cref="HeldProgramInfo.Key"/>, or its name): allowed (its opens go
/// on) or blocked (refused). Remembered (an app of an earlier version always asked so), by its program file, where it
/// can be: it is then never held again. Else for this run of it only.
/// </summary>
public sealed record ProgramAnswerRequest(string Program, bool Allow, bool Remember = true);

/// <summary>Forgets a program's remembered answer (an entry of <see cref="SettingsInfo.AllowedPrograms"/> or <see cref="SettingsInfo.BlockedPrograms"/>): it is asked about again.</summary>
public sealed record ForgetProgramRequest(string Program);

/// <summary>
/// "Keep on this computer" (<c>keep</c>), "Free up space" (<c>free</c>) or neither (<c>auto</c>) for items of folders with
/// files on demand, by where they are shown; a folder's mark goes to everything in it.
/// </summary>
public sealed record AvailabilityRequest(IReadOnlyList<string> Paths, string Availability);

/// <summary>A synced file found damaged on disk: its content changed without it being edited, or the disk cannot read it.</summary>
/// <param name="Path">Where it is, in full.</param>
/// <param name="Problem">What is wrong, in words for the user.</param>
/// <param name="Restoring">The Drive's copy is being put back; the transfer shows how far it is.</param>
public sealed record DamagedFileInfo(int FolderId, string Path, string Problem, DateTime SinceUtc, bool Restoring = false);

/// <summary>A download or upload started from the Drive browser.</summary>
/// <param name="CanResume">A folder download that did not all arrive, and kept what it brought, or a folder upload that did not all go up: it can be started again from there.</param>
/// <param name="Outcome">What a transfer that ended well found, where it was started to find something out (a comparison of originals): said in place of "Downloaded".</param>
/// <param name="Doing">What a transfer under way is doing, or how far it is, where it says so itself (a folder upload): said in place of "Uploading…".</param>
public sealed record TransferInfo(int Id, string Name, TransferDirection Direction, ActivityStatus Status, double Progress, string? Error, bool CanResume = false, FileProgress? File = null, PauseState Pause = PauseState.Unavailable, string? Outcome = null, string? Doing = null, FolderProgress? Folder = null);

/// <summary>How far the transfer of a folder is, once its files are on their way.</summary>
/// <param name="Done">How many of its files are where they go, those found to be there already included.</param>
/// <param name="DoneBytes">How much of them is, what there is of those on their way included.</param>
/// <param name="TotalBytes">How much there is of all of them, but for those left out by now.</param>
/// <param name="BytesPerSecond">How fast it goes now (over the last seconds, not since it began); 0 where that cannot be said.</param>
/// <param name="File">Of the files on their way that are large enough to be waited for, the one that moves; the largest, if several do.</param>
/// <param name="OfSmallFiles">
/// The speed is that of small files, and most of what is left is in larger ones, which go many times as fast: it says
/// nothing of the time left.
/// </param>
public sealed record FolderProgress(int Done, int Files, long DoneBytes, long TotalBytes, long BytesPerSecond, FileOnItsWay? File = null, bool OfSmallFiles = false);

/// <param name="Checking">It is being read, to be known by its content, and not transferred yet.</param>
public sealed record FileOnItsWay(string Name, long DoneBytes, long TotalBytes, bool Checking);

/// <summary>
/// Where a transfer that can be paused stands. <see cref="Resuming"/>: the user resumed it, and it waits for one of the
/// places transfers run in, which it gave up when it was paused; it is the first to get one.
/// </summary>
public enum PauseState { Unavailable, Running, Pausing, Paused, Resuming }

/// <summary>One file during an upload check, upload or download. Speed is the average for this pass.</summary>
public sealed record FileProgress(long TotalBytes, bool Checking, long BytesPerSecond);

/// <summary>Everything the app shows, sent whenever it changes.</summary>
/// <param name="Problem">Something that stops the service from working properly, in words for the user.</param>
/// <param name="DamagedFiles">The first of the damaged files (at most <see cref="ServiceState.ListedAtMost"/>); <paramref name="DamagedFileCount"/> says how many there are.</param>
/// <param name="HeldDriveItems">The first of the held Drive items (at most <see cref="ServiceState.ListedAtMost"/>); <paramref name="HeldDriveItemCount"/> says how many there are.</param>
/// <param name="InvitationsLooked">How many times <paramref name="Invitations"/> were looked for since the service started: the app forgets an invitation it said only once it has been missing from a few looks in a row.</param>
/// <param name="ServiceVersion">The service's build (<see cref="BuildInfo.Version"/>); the app restarts a service of another build.</param>
public sealed record ServiceState(
    OverallStatus Status,
    AccountInfo Account,
    IReadOnlyList<FolderInfo> Folders,
    IReadOnlyList<ActivityInfo> Activity,
    IReadOnlyList<HeldFolderRemovalInfo> HeldFolderRemovals,
    IReadOnlyList<HeldMassRemovalInfo> HeldMassRemovals,
    IReadOnlyList<TransferInfo> Transfers,
    SettingsInfo Settings,
    string? Problem,
    IReadOnlyList<DamagedFileInfo>? DamagedFiles = null,
    IReadOnlyList<HeldDriveItemInfo>? HeldDriveItems = null,
    DriveCheckInfo? DriveCheck = null,
    int DamagedFileCount = 0,
    int HeldDriveItemCount = 0,
    string? ServiceVersion = null,
    int HeldFolderRemovalCount = 0,
    RecordsInfo? Records = null,
    CodeInfo? Code = null,
    string? Reminder = null,
    ProtonChangeInfo? ProtonChange = null,
    RestoreInfo? Restore = null,
    IReadOnlyList<string>? ChangedKeys = null,
    IReadOnlyList<InvitationNoticeInfo>? Invitations = null,
    IReadOnlyList<string>? EditorsToConfirm = null,
    int InvitationsLooked = 0,
    IReadOnlyList<HeldProgramInfo>? HeldPrograms = null,
    IReadOnlyList<OpenFailureInfo>? OpenFailures = null,
    IReadOnlyList<FolderInfo>? Archives = null,
    IReadOnlyList<RefusedDeletionInfo>? RefusedDeletions = null,
    IReadOnlyList<RefusedMoveInfo>? RefusedMoves = null,
    IReadOnlyList<KeptCopyInfo>? KeptCopies = null)
{
    /// <summary>
    /// The most items of one kind the state lists. The state goes to the app whole, often, and has a size limit: a
    /// server able to make thousands of items held must not be able to make the app unable to hear its own service.
    /// </summary>
    public const int ListedAtMost = 100;
}

/// <summary>
/// Putting a sync folder on the Drive back as it was at a moment, from the Drive history: looked at first (what it
/// would do), then done on the user's word. One at a time.
/// </summary>
/// <param name="Stage">
/// "looking" (working out what to do), "ready" (said in <paramref name="Text"/>, waiting for the user's word),
/// "running", "done", "stopped" or "failed".
/// </param>
/// <param name="Text">What it would do, is doing or did, in words for the user.</param>
/// <param name="Details">Items it names (what could not be done, examples of what it would do), at most <see cref="ServiceState.ListedAtMost"/>.</param>
/// <param name="Progress">How far it has got, from 0 to 1, while running.</param>
/// <param name="VersionsGone">
/// Files whose version from then the Drive is likely no longer to keep, by its limits for the account and the versions
/// the history saw since: putting back can give them the oldest it still keeps instead (<see cref="RestoreStartRequest.OldestIfGone"/>).
/// </param>
/// <param name="VersionsUnforeseen">
/// The other files given a version back: their version from then is not foreseen gone, but whether it is still kept is
/// found out for sure only as each is put back (Proton did not say its limits, or the history saw fewer versions than
/// were made), so the user's word for those found gone is asked too.
/// </param>
/// <param name="NothingToPutBack">The look found nothing to put back: there is nothing to start.</param>
/// <param name="CopyTo">
/// For a copy of the folder as it was (nothing on the Drive or in the sync folder is changed): the folder on this
/// computer the copy is made in. Null for putting the folder itself back.
/// </param>
/// <param name="CopyPath">For a copy: the copy's own folder, once it is there under its name.</param>
/// <param name="CanResume">For a copy that did not all arrive: starting it again goes on from what arrived.</param>
/// <param name="Reported">
/// Once it has ended: how many items it did not do as asked, or did otherwise (left out, given another version, not
/// fetched, left as they are). <paramref name="Details"/> lists the first of them; the full list is saved on the
/// user's word (<see cref="Methods.SaveRestoreReport"/>).
/// </param>
/// <param name="FolderName">
/// The sync folder's name on this computer, as it was when the folder was looked at. For a restore or copy whose
/// folder has been taken off the sync list since (<paramref name="FolderId"/> is then no folder's): the page shows it
/// by this name, with Stop and what it did, until it is taken away.
/// </param>
/// <param name="ReportId">
/// Once it has ended: a name for the list as it is now, made anew each time a restore or copy ends (a copy taken up
/// again ends with another list, of the same folder and moment). Given back with where to save it
/// (<see cref="ReportSaveRequest"/>), so that the list saved is the one that was on show when the place was chosen.
/// </param>
/// <param name="FromDrive">
/// A copy of a folder of the Drive, worked out from the versions and the trash Proton keeps
/// (<see cref="Methods.LookForDriveCopy"/>), with no sync folder and no Drive history: <paramref name="FolderId"/> is
/// then <see cref="DriveFolder"/>, and <paramref name="FolderName"/> the Drive folder's name once it is read. It is
/// started, stopped and taken away like any copy (<see cref="Methods.StartCopy"/> with that folder number).
/// </param>
public sealed record RestoreInfo(int FolderId, DateTime MomentUtc, string Stage, string Text, IReadOnlyList<string> Details, double? Progress, int VersionsGone = 0, int VersionsUnforeseen = 0, bool NothingToPutBack = false, string? CopyTo = null, string? CopyPath = null, bool CanResume = false, int Reported = 0, string? ReportId = null, string? FolderName = null, bool FromDrive = false)
{
    /// <summary>What <see cref="FolderId"/> is for a copy of a Drive folder (<see cref="FromDrive"/>): no sync folder has it.</summary>
    public const int DriveFolder = -1;
}

/// <summary>
/// A copy of a folder of the Drive as it was at a moment, from the versions and the trash Proton keeps
/// (<see cref="Methods.LookForDriveCopy"/>).
/// </summary>
/// <param name="FolderId">The folder on the Drive: "My files" itself, or a folder in it.</param>
/// <param name="CopyTo">The folder on this computer the copy is made in, as a new folder of its own.</param>
public sealed record DriveCopyRequest(string FolderId, DateTime MomentUtc, string CopyTo);

/// <summary>Putting a folder back in place as previewed.</summary>
/// <param name="OldestIfGone">A file whose version from then the Drive no longer keeps gets the oldest version it still keeps; otherwise it is left as it is.</param>
public sealed record RestoreStartRequest(int FolderId, bool OldestIfGone = false);

/// <summary>Where to save the full list of the last restore or copy: a file that is not there yet.</summary>
/// <param name="ReportId">
/// Which list (<see cref="RestoreInfo.ReportId"/>, as it was when the place was chosen): another one that has taken its
/// place since is not saved under the name chosen for this one.
/// </param>
public sealed record ReportSaveRequest(string Path, string? ReportId = null);

/// <summary>The full list, saved.</summary>
/// <param name="Path">Where it is.</param>
/// <param name="WrittenThrough">
/// The disk said the file and its name were written through. False: the list is there, whole and under its name, but
/// after a power cut it could be missing.
/// </param>
public sealed record ReportSavedInfo(string Path, bool WrittenThrough = true);

/// <summary>Confirm the historical copy at the moment and destination displayed in the preview.</summary>
public sealed record CopyStartRequest(int FolderId, DateTime MomentUtc, string CopyTo, bool OldestIfGone = false);

/// <summary>How long, and how many, old versions of a file Proton keeps for the account, as it says; null where it does not.</summary>
/// <param name="Days">Old versions are kept this many days; 0 keeps none.</param>
/// <param name="MaxVersions">At most this many old versions of one file are kept, besides its current one.</param>
public sealed record VersionLimitsInfo(int? Days, int? MaxVersions);

/// <summary>
/// A public link to an item of the Drive: the whole address, the password after <c>#</c> included. Shown to be copied;
/// never logged.
/// </summary>
/// <param name="HasPassword">A password of the user's is asked for besides the link.</param>
public sealed record DriveLinkInfo(string Url, DateTime CreatedUtc, DateTime? ExpiresUtc, bool HasPassword)
{
    public override string ToString() => "DriveLinkInfo";
}

/// <summary>A link to make or change: when it stops working (null for never), and a password of the user's (null for none).</summary>
/// <param name="KeepExpiry">Changing a link: its expiry stays as it is (<paramref name="ExpiresUtc"/> is not used).</param>
/// <param name="KeepPassword">Changing a link: its password stays as it is (<paramref name="Password"/> is not used).</param>
public sealed record DriveLinkRequest(string Id, DateTime? ExpiresUtc, string? Password, bool KeepExpiry = false, bool KeepPassword = false)
{
    public override string ToString() => "DriveLinkRequest";
}

/// <summary>Someone an item is shared with (a member), or invited to it and not accepted yet (pending).</summary>
/// <param name="Id">The member's or the invitation's own ID.</param>
public sealed record DrivePersonInfo(string Id, string Email, bool Editor, bool Pending, DateTime SinceUtc);

/// <summary>An item to share with a Proton user, as a viewer or an editor.</summary>
public sealed record ShareWithRequest(string Id, string Email, bool Editor);

/// <summary>Someone to take off an item, or whose invitation's email is to be sent again.</summary>
public sealed record PersonRequest(string Id, string PersonId, bool Pending);

/// <summary>Someone to make a viewer or an editor of an item.</summary>
/// <param name="Email">
/// The address the user was shown for that person when they chose: whom the user made an editor is noted under it. Not
/// asked of the server again by the person's ID: the server could then name another address for it.
/// </param>
public sealed record RoleRequest(string Id, string PersonId, bool Pending, bool Editor, string Email = "");

/// <summary>An invitation to an item someone shares with the user, not accepted yet.</summary>
/// <param name="Verified">Its signature is that of the address it says it is from (by the keys DA Drive pinned for it).</param>
/// <param name="Token">What it was when it was read: accepting it gives this back, and is refused if it changed since.</param>
/// <param name="Readable">It could be read here; one that cannot (its name not known) can only be declined.</param>
public sealed record InvitationInfo(string Id, string From, string Name, bool IsFolder, bool Editor, DateTime SinceUtc, bool Verified, string Token = "", bool Readable = true);

/// <summary>
/// A folder at the top of the Drive that this computer cannot place: the user is asked whether it is plain or one of
/// their encrypted folders, once, before anything is put into it from the Drive page.
/// </summary>
public sealed record TopFolderQuestionInfo(string Id, string Name);

/// <summary>The user's word on a folder at the top of the Drive.</summary>
public sealed record TopFolderAnswer(string Id, bool Encrypted);

/// <summary>
/// An invitation to the user not answered yet, as the service last found it (every so often, and whenever the Drive page
/// lists them): for the app to say once, on the desktop, that something was shared with them.
/// </summary>
/// <param name="Verified">Its signature is that of the address it says it is from.</param>
/// <param name="Readable">It could be read here: one that cannot is not known to be a file or a folder, and can only be declined.</param>
/// <param name="Listed">
/// The Drive page's own list found it (the app asked for the invitations, and this was among them): the user has it
/// before them in the window, so it is not said on the desktop. It stays so for as long as the invitation waits.
/// </param>
public sealed record InvitationNoticeInfo(string Id, string From, bool IsFolder, bool Verified, bool Readable = true, bool Listed = false);

/// <summary>An invitation to accept, as it was shown (<see cref="InvitationInfo.Token"/>).</summary>
public sealed record InvitationAnswer(string Id, string Token);

/// <summary>Someone's Proton address.</summary>
public sealed record AddressRequest(string Email);

/// <summary>Whether someone asked about (<see cref="ServiceState.EditorsToConfirm"/>) is an editor of what the user shares, on the user's word.</summary>
public sealed record EditorAnswer(string Email, bool Editor);

/// <summary>A sync folder and a moment to put it back to.</summary>
/// <param name="CopyTo">
/// A folder on this computer to make a copy of the sync folder as it was in, instead of putting the folder itself back:
/// nothing on the Drive or in the sync folder is changed. Null to put the folder back.
/// </param>
public sealed record RestoreRequest(int FolderId, DateTime MomentUtc, string? CopyTo = null);

/// <summary>
/// Proton changed something this build of DA Drive cannot follow (its encryption model, above all): syncing waits for
/// DA Drive to be updated, unless the user chose to sync on (<see cref="Methods.SyncDespiteProtonChange"/>).
/// </summary>
/// <param name="Kind">NewEncryption, AppRefused (Proton refuses this version), UpdateRequired or NewRequirement.</param>
/// <param name="What">What was seen, in DA Drive's words.</param>
public sealed record ProtonChangeInfo(string Kind, string What, DateTime SeenUtc, bool SyncAnyway);

/// <summary>
/// The DA Drive code: made on one of the user's computers and pasted on the others, never sent anywhere. What needs a
/// secret Proton does not have (change records, encrypted folders) is locked with keys taken from it.
/// </summary>
/// <param name="Available">Whether a code can be kept here (a Proton account, and the desktop keyring).</param>
/// <param name="Held">Whether this computer has the code.</param>
/// <param name="Check">Four letters and digits that are the same on every computer with the same code; they say nothing of the code.</param>
/// <param name="Problem">What is wrong with the code kept here, in words for the user, or null.</param>
public sealed record CodeInfo(bool Available, bool Held, string? Check, string? Problem);

/// <summary>
/// Change records: each of the user's computers running DA Drive records the changes it makes on the Drive, locked with
/// a code only they know, and a change in a sync folder that none of them recorded is held for the user to look at.
/// </summary>
/// <param name="Available">Whether they can be used here (a Proton account, and the desktop keyring).</param>
/// <param name="On">Whether this computer keeps them.</param>
/// <param name="Busy">Whether the sync folders' starting point is still being read (until then they are not checked).</param>
/// <param name="ComputerName">This computer's name, as the other computers show it.</param>
/// <param name="OtherComputers">The user's other computers whose records were read.</param>
/// <param name="Problem">What is wrong, in words for the user, or null.</param>
/// <param name="Progress">How far reading the starting point has got, in words, or null.</param>
/// <param name="HeldChanges">The first of the held changes shown (at most <see cref="ServiceState.ListedAtMost"/>); <paramref name="HeldChangeCount"/> says how many.</param>
/// <param name="Waiting">
/// Why sync folders are not synced for the records' sake, in words for the user, or null: their starting point is still
/// being read, or records were on before and are not now. <see cref="Methods.SyncWithoutRecordsCheck"/> syncs them all
/// the same.
/// </param>
/// <param name="WaitingForJoin">The folders wait because records were on before and are not now (not for a starting point).</param>
public sealed record RecordsInfo(
    bool Available,
    bool On,
    bool Busy,
    string? ComputerName,
    IReadOnlyList<RecordsComputerInfo> OtherComputers,
    string? Problem,
    string? Progress,
    IReadOnlyList<HeldChangeInfo> HeldChanges,
    int HeldChangeCount,
    string? Waiting = null,
    bool WaitingForJoin = false);

/// <param name="LastReadUtc">When its records were last read here.</param>
public sealed record RecordsComputerInfo(string Name, DateTime LastReadUtc);

/// <summary>A change in a sync folder that no DA Drive of the user's recorded, held until the user accepts it.</summary>
/// <param name="Folder">The local path of the sync folder it is in.</param>
/// <param name="Name">The item's name (for a removal, the last one known).</param>
/// <param name="Change">"new", "changed", "moved" (renamed or moved), "removed", or "content" (a recorded version whose content on the Drive is not what was recorded).</param>
/// <param name="Token">Stands for the change as shown here: sent back with the answer, which counts only if the item is still held in this very state.</param>
public sealed record HeldChangeInfo(string Id, int FolderId, string Folder, string Name, string Change, DateTime SinceUtc, string Token = "");

/// <param name="Held">The item could not be read (decrypted, or verified): its name is unknown and it is not synced.</param>
/// <param name="Encrypted">The item is an encrypted folder (its own name is plain; what is in it is not).</param>
/// <param name="NotEncrypted">
/// The item is in an encrypted folder and was not made by DA Drive for it: it is as Proton has it (its name is shown,
/// having passed Proton's own checks), not synced, and handled only by the requests made for such items.
/// </param>
/// <param name="ContentNotOurs">
/// The item is in an encrypted folder under a name DA Drive made, with something else under it than DA Drive put
/// there: not synced, and only downloaded as it is or moved to the trash.
/// </param>
/// <param name="TrashedUtc">For an item in the Drive's trash: when it was moved there, as Proton says.</param>
/// <param name="Location">For an item in the Drive's trash, where the listing knows it: the folder it was in and goes back to, as a path from "My files". Null where it is to be asked for with <see cref="Methods.DrivePath"/> of <paramref name="ParentId"/> (which is refused if that folder is gone, or in the trash itself).</param>
/// <param name="Document">"doc" or "sheet" for what looks like a Proton Doc or Sheet (an empty file with the ending Proton's engine gives one): shown as one, and offered to be opened in the browser. Whether it is one is asked of the Drive when it is opened.</param>
/// <param name="Locked">
/// An encrypted folder whose key this computer does not have (its header does not open with the DA Drive code here):
/// what is in it is held. One with a code of its own (an archive's) is opened with <see cref="Methods.UnlockDriveFolder"/>.
/// </param>
public sealed record DriveItemInfo(string Id, string ParentId, string Name, bool IsFolder, long? Size, DateTime? ModifiedUtc, bool Held = false, bool Encrypted = false, bool NotEncrypted = false, bool ContentNotOurs = false, DateTime? TrashedUtc = null, string? Location = null, string? Document = null, bool SharedEditor = false, bool Favourite = false, bool Locked = false, bool InsideEncrypted = false, string? PhotoMatch = null);

/// <summary>What became of items in the Drive's trash that were to be put back, or deleted for good.</summary>
/// <param name="Done">How many were.</param>
/// <param name="Failed">Those that were not, each with why.</param>
public sealed record TrashActionResult(int Done, IReadOnlyList<TrashFailureInfo> Failed);

/// <param name="DeletableFromUtc">
/// For an item not deleted for good only because it has not been in the trash long enough
/// (<see cref="TrashRules.DeleteForGoodAfter"/>): from when it can be. Null for any other reason.
/// </param>
public sealed record TrashFailureInfo(string Id, string Problem, DateTime? DeletableFromUtc = null);

/// <summary>What holds for the Drive's trash in DA Drive, said by the app and kept by the service.</summary>
public static class TrashRules
{
    /// <summary>
    /// How long an item must have been in the Drive's trash, by Proton's word of when it went there, before DA Drive
    /// deletes it for good. Deleting for good is the one thing asked of the service that cannot be undone, and any
    /// program of the user's can ask it: with this, nothing is destroyed through DA Drive sooner than three days
    /// after it left the Drive, days in which it is missing from the Drive and from every sync folder, to be noticed
    /// and restored. Three days cover a weekend away. There is no way round it in DA Drive (whatever the app could
    /// do, a program could); Proton's web app deletes at once.
    /// </summary>
    public static readonly TimeSpan DeleteForGoodAfter = TimeSpan.FromDays(3);

    /// <summary><see cref="DeleteForGoodAfter"/> in words, as in "in the trash for three days".</summary>
    public const string DeleteForGoodAfterWords = "three days";
}

/// <summary>A folder on the Drive and the folders above it, from "My files" down, for opening the Drive page there.</summary>
public sealed record DrivePathInfo(IReadOnlyList<DrivePlaceInfo> Folders);

public sealed record DrivePlaceInfo(string Id, string Name);

/// <summary>An item on the Drive that could not be read and is held: kept as it was here, not synced.</summary>
/// <param name="Problem">What is wrong, in words for the user.</param>
/// <param name="Reason">Why, as a code: "unverified", "unreadable" or "rolled-back". Never text from the server.</param>
/// <param name="Location">The folder it is in, as a path from "My files", when known.</param>
/// <param name="IsFolder">Whether it is a folder, when known.</param>
/// <param name="CanAccept">
/// The user can take it as it is (<see cref="Methods.AcceptHeldDriveItem"/>, on their word): a file held because an
/// earlier version of it was made the current one, which they can do (restoring a version on the web; Reason
/// "rolled-back"), or an item whose signatures do not check out (Reason "unverified"), which they may know to be theirs.
/// </param>
public sealed record HeldDriveItemInfo(string Id, string Reason, DateTime SinceUtc, string? Problem = null, string? Location = null, bool? IsFolder = null, bool CanAccept = false);

/// <summary>
/// The check of the whole Drive: every item read the way syncing reads it, without syncing anything, so that what would
/// be held shows up beforehand.
/// </summary>
/// <param name="Running">Whether a check is under way.</param>
/// <param name="Folders">Folders read so far (or in all, once finished).</param>
/// <param name="Items">Files and folders read so far (or in all).</param>
/// <param name="FinishedUtc">When the last check that went through to the end finished.</param>
/// <param name="Problem">Why the last check stopped before the end, if it did.</param>
/// <param name="NotChecked">The first few folders that could not be read even when tried again (the rest was checked), by path.</param>
/// <param name="NotCheckedCount">How many such folders there were in all.</param>
public sealed record DriveCheckInfo(bool Running, int Folders, int Items, DateTime? FinishedUtc, string? Problem, IReadOnlyList<string>? NotChecked = null, int NotCheckedCount = 0);

/// <summary>What the app learns before adding a sync folder, so it can say what will happen.</summary>
/// <param name="Problem">Why the folder cannot be added, if it cannot.</param>
/// <param name="LocalItems">Files and folders in the local folder, counted up to a limit.</param>
/// <param name="RemoteItems">Items directly in the Drive folder.</param>
/// <param name="SameNames">How many names at the Drive folder's top level the local folder has at its top too.</param>
public sealed record FolderPreview(string? Problem, int LocalItems, bool LocalCountCapped, int RemoteItems, bool RemoteCountCapped = false, int SameNames = 0);

/// <summary>Method names, kept in one place so both ends agree.</summary>
public static class Methods
{
    public const string GetState = "getState";

    /// <summary>Answers at once: the app asks now and then to see that the service is still there.</summary>
    public const string Ping = "ping";

    /// <summary>Starts reading a Drive folder (<see cref="RemoteIdRequest"/>); answers with the listing's number at once.</summary>
    public const string Computers = "computers:root";
    public const string RegisterComputer = "registerComputer";
    public const string StartListing = "startListing";

    /// <summary>What a listing has read since a given item (<see cref="ListingPageRequest"/>): a <see cref="ListingPage"/>.</summary>
    public const string ListingPage = "listingPage";

    /// <summary>Stops a listing (<see cref="ListingIdRequest"/>).</summary>
    public const string StopListing = "stopListing";
    public const string SignIn = "signIn";
    public const string CancelSignIn = "cancelSignIn";
    public const string SignOut = "signOut";

    /// <summary>
    /// Answers "not the account this computer is set up for": this session is ended and everything set up is kept, for
    /// the user to sign in again with the account it is for.
    /// </summary>
    public const string SignInAsSetUpAccount = "signInAsSetUpAccount";

    /// <summary>
    /// Answers "not the account this computer is set up for": the computer is switched to the account signed in. The
    /// other account's sync folders are taken off the list (their files stay), and its DA Drive code and the keys of
    /// its encrypted folders are removed from this computer.
    /// </summary>
    public const string UseThisAccount = "useThisAccount";
    public const string PreviewFolder = "previewFolder";
    public const string AddFolder = "addFolder";

    /// <summary>
    /// How long the app waits for <see cref="AddFolder"/> to answer: the folder's engine is started before it does, which
    /// in a service just started (its code not yet compiled) on a busy computer takes a good many seconds.
    /// </summary>
    public static readonly TimeSpan AddFolderLimit = TimeSpan.FromSeconds(90);

    public const string RemoveFolder = "removeFolder";

    /// <summary>Mounts a folder with files on demand again (<see cref="FolderIdRequest"/>), after it was ejected or failed.</summary>
    public const string MountAgain = "mountAgain";

    public const string CheckCache = "checkCache";

    /// <summary>Keep on this computer, free up space (<see cref="AvailabilityRequest"/>).</summary>
    public const string SetAvailability = "setAvailability";

    /// <summary>Allows or blocks a program held by the brake (<see cref="ProgramAnswerRequest"/>).</summary>
    public const string AnswerProgram = "answerProgram";

    /// <summary>Forgets a program's remembered answer (<see cref="ForgetProgramRequest"/>).</summary>
    public const string ForgetProgram = "forgetProgram";

    /// <summary>
    /// "Upload now" (<see cref="FolderIdRequest"/>): the files of a folder with files on demand whose upload waits for the
    /// program writing them (<see cref="FolderInfo.WaitingForWriters"/>) go up as they are, until the program closes them.
    /// </summary>
    public const string UploadWhileOpen = "uploadWhileOpen";
    public const string SetFolderPaused = "setFolderPaused";
    public const string SyncNow = "syncNow";
    public const string ConfirmFolderRemoval = "confirmFolderRemoval";
    public const string ConfirmMassRemoval = "confirmMassRemoval";
    public const string DeclineFolderRemoval = "declineFolderRemoval";
    public const string DeclineMassRemoval = "declineMassRemoval";
    public const string AskAgain = "askAgain";

    /// <summary>
    /// The versions the Drive keeps of a file (<see cref="RemoteIdRequest"/>); answers with a <see cref="DriveVersionsInfo"/>:
    /// the list, and whether it is all the Drive keeps as far as can be told.
    /// </summary>
    public const string ListVersions = "listVersions";

    /// <summary>Downloads one version of a file (<see cref="VersionDownloadRequest"/>); answers with the transfer's number.</summary>
    public const string DownloadVersion = "downloadVersion";

    /// <summary>Makes an older version of a file its newest again (<see cref="VersionRestoreRequest"/>); answers with the transfer's number.</summary>
    public const string RestoreVersion = "restoreVersion";

    /// <summary>
    /// The address that opens a Proton Doc or Sheet in the browser, for an item of the Drive (<see cref="RemoteIdRequest"/>);
    /// refused for anything the Drive does not call a document.
    /// </summary>
    public const string DocumentAddress = "documentAddress";

    /// <summary>
    /// "doc" or "sheet" if the Drive calls an item (<see cref="RemoteIdRequest"/>) a Proton Doc or Sheet; null for anything
    /// else. Asked by the Drive page of an item that only looks like one (an ending of the two and no size), so that a
    /// file of the user's is not taken for a document by its name.
    /// </summary>
    public const string DocumentKind = "documentKind";

    /// <summary>
    /// The same for a file in a sync folder (<see cref="LocalPathRequest"/>): which document it stands for is asked of
    /// the sync engine and the Drive; nothing is read from the file.
    /// </summary>
    public const string DocumentAddressOfPath = "documentAddressOfPath";

    /// <summary>
    /// Writes a Proton Doc of the Drive as Markdown into a new local file (<see cref="DocumentExportRequest"/>), read
    /// and checked here; answers with a <see cref="DocumentExportInfo"/>. Refused for a Sheet, or anything else, and
    /// where something is at the path already.
    /// </summary>
    public const string ExportDocument = "exportDocument";
    /// Opens a public link someone else made, as a visitor would (<see cref="PublicLinkRequest"/>), and says what it gives:
    /// a <see cref="PublicLinkInfo"/>. Nothing is downloaded.
    /// </summary>
    public const string OpenPublicLink = "openPublicLink";

    /// <summary>
    /// Downloads what a public link gives (<see cref="PublicLinkDownloadRequest"/>) into a local folder: a file, or a folder
    /// with everything in it. Answers with the transfer's number.
    /// </summary>
    public const string DownloadPublicLink = "downloadPublicLink";
    /// Marks photos of Proton Photos as favourites, or not (<see cref="PhotosFavouriteRequest"/>). Photos are listed with
    /// <see cref="StartListing"/>, by the IDs <c>photos:timeline</c>, <c>photos:favourites</c>, <c>photos:albums</c> and an
    /// album's (<c>album:…</c>); a photo's is <c>photo:…</c>, and it is previewed and downloaded as a file of the Drive is.
    /// Answers with the IDs of those that could not be changed.
    /// </summary>
    public const string SetPhotosFavourite = "setPhotosFavourite";

    /// <summary>Makes a new album (<see cref="AlbumNameRequest"/>, no ID); answers with its ID.</summary>
    public const string CreateAlbum = "createAlbum";

    /// <summary>Renames an album (<see cref="AlbumNameRequest"/>).</summary>
    public const string RenameAlbum = "renameAlbum";

    /// <summary>Deletes an album (<see cref="RemoteIdRequest"/>); its photos stay in Photos.</summary>
    public const string DeleteAlbum = "deleteAlbum";

    /// <summary>Puts photos into an album (<see cref="AlbumPhotosRequest"/>); answers with the IDs of those that could not be.</summary>
    public const string AddToAlbum = "addToAlbum";

    /// <summary>Takes photos out of an album (<see cref="AlbumPhotosRequest"/>); they stay in Photos. Answers as <see cref="AddToAlbum"/>.</summary>
    public const string RemoveFromAlbum = "removeFromAlbum";

    /// <summary>
    /// Imports files from this computer into Proton Photos (<see cref="PhotosImportRequest"/>), skipping those already
    /// there; answers with the transfer's number.
    /// </summary>
    public const string ImportPhotos = "importPhotos";

    /// <summary>The sync folders, for a file manager's extension: an array of <see cref="SyncRootInfo"/>.</summary>
    public const string SyncRoots = "syncRoots";

    /// <summary>
    /// What each item in a folder is, for a file manager to mark it (<see cref="LocalPathRequest"/>, the folder): an
    /// <see cref="ItemStatesInfo"/>. Answered within a few seconds, with what is known by then.
    /// </summary>
    public const string ItemStates = "itemStates";

    /// <summary>
    /// Where an item in a sync folder is on the Drive (<see cref="LocalPathRequest"/>): a <see cref="DriveItemOfPathInfo"/>,
    /// for the Drive page to open at.
    /// </summary>
    public const string DriveItemOfPath = "driveItemOfPath";

    /// <summary>Tries the desktop keyring again, when it could not be used at the start (<see cref="AccountInfo.KeyringUnavailable"/>); answers at once.</summary>
    public const string RetryKeyring = "retryKeyring";

    /// <summary>
    /// Syncs on with this build although Proton changed something it cannot follow (<see cref="ServiceState.ProtonChange"/>),
    /// until DA Drive is updated. Only on the user's word.
    /// </summary>
    public const string SyncDespiteProtonChange = "syncDespiteProtonChange";

    /// <summary>
    /// When the keyring has no key for what DA Drive keeps on this computer (<see cref="AccountInfo.StoredSecretsLocked"/>):
    /// sets that aside and starts with a new key. Only on the user's word, given twice: the sign-in, the DA Drive code
    /// and the keys of encrypted folders kept here are then no longer used. Answers at once.
    /// </summary>
    public const string StartAfresh = "startAfresh";

    /// <summary>Has the held Drive items read again, in the background; answers at once.</summary>
    public const string RecheckHeldItems = "recheckHeldItems";

    /// <summary>
    /// Takes a held item as it is, on the user's word: a file's version put back on the web, or an item whose signatures
    /// do not check out (exactly as it is now): only for one the state says may be (<see cref="HeldDriveItemInfo.CanAccept"/>),
    /// by its ID (<see cref="RemoteIdRequest"/>). The item is read again in the background, and syncs as any change if
    /// nothing else holds it; answers at once.
    /// </summary>
    public const string AcceptHeldDriveItem = "acceptHeldDriveItem";

    /// <summary>Makes the DA Drive code on this computer; answers with it (<see cref="CodeAnswer"/>).</summary>
    public const string CreateCode = "createCode";

    /// <summary>Takes the DA Drive code made on another computer (<see cref="CodeRequest"/>).</summary>
    public const string EnterCode = "enterCode";

    /// <summary>Answers with the DA Drive code (<see cref="CodeAnswer"/>).</summary>
    public const string ShowCode = "showCode";

    /// <summary>Forgets the DA Drive code on this computer; refused while something here is locked with it.</summary>
    public const string ForgetCode = "forgetCode";

    /// <summary>Makes a new encrypted folder at the top of the Drive and syncs it (<see cref="NewEncryptedFolderRequest"/>); answers with the folder.</summary>
    public const string AddNewEncryptedFolder = "addNewEncryptedFolder";

    /// <summary>What archiving a folder would do (<see cref="ArchivePreviewRequest"/>); answers with an <see cref="ArchivePreview"/>. Changes nothing.</summary>
    public const string PreviewArchive = "previewArchive";

    /// <summary>Archives a local folder (<see cref="ArchiveRequest"/>): its Drive folder is made and it starts going up. Answers with the archive.</summary>
    public const string ArchiveFolder = "archiveFolder";

    /// <summary>Brings an archive up to date again (<see cref="ArchiveCodeRequest"/>, with its code if its key is not here).</summary>
    public const string UpdateArchive = "updateArchive";

    /// <summary>
    /// Stops an archive's update before it ends (<see cref="FolderIdRequest"/>): nothing runs for it until the next
    /// Update, and it keeps the date of its last update that ended.
    /// </summary>
    public const string StopArchiveUpdate = "stopArchiveUpdate";

    /// <summary>Opens an archive with a code of its own on this computer (<see cref="ArchiveCodeRequest"/>): until DA Drive stops, or kept.</summary>
    public const string UnlockArchive = "unlockArchive";

    /// <summary>Puts away the key of an archive unlocked for this session (<see cref="FolderIdRequest"/>).</summary>
    public const string LockArchive = "lockArchive";

    /// <summary>Keeps the key of an archive with its own code on this computer (<see cref="FolderIdRequest"/>); it must be here now.</summary>
    public const string KeepArchiveKey = "keepArchiveKey";

    /// <summary>Forgets the key of an archive with its own code on this computer (<see cref="FolderIdRequest"/>), at once or when its run ends.</summary>
    public const string ForgetArchiveKey = "forgetArchiveKey";

    /// <summary>Takes an archive off the list (<see cref="FolderIdRequest"/>): its copy on the Drive and the folder here stay as they are.</summary>
    public const string RemoveArchive = "removeArchive";

    /// <summary>What to keep of an archive with its own code besides the code (<see cref="FolderIdRequest"/>); answers with an <see cref="ArchiveSheet"/>.</summary>
    public const string ArchiveSheet = "archiveSheet";

    /// <summary>
    /// The archives on the Drive, made on any of the user's computers (<see cref="DriveArchiveInfo"/>): the folders in
    /// "Archives" at the top of the Drive, and the encrypted folders at the top that its pointers name.
    /// </summary>
    public const string ListDriveArchives = "listDriveArchives";

    /// <summary>
    /// Opens an encrypted folder at the top of the Drive that the DA Drive code does not open, with a code of its own (an
    /// archive's), for the Drive page until DA Drive stops (<see cref="UnlockDriveFolderRequest"/>).
    /// </summary>
    public const string UnlockDriveFolder = "unlockDriveFolder";

    /// <summary>Syncs an encrypted folder another computer made (<see cref="FolderRequest"/>); answers with the folder.</summary>
    public const string AddEncryptedFolder = "addEncryptedFolder";

    /// <summary>
    /// Looks at an encrypted folder on the Drive before it is added here, with the local folder it is to be synced with
    /// (<see cref="FolderRequest"/>): an <see cref="EncryptedFolderPreview"/>.
    /// </summary>
    public const string PreviewEncryptedFolder = "previewEncryptedFolder";

    /// <summary>Answers with the code and each encrypted folder's header, to keep somewhere safe (<see cref="RecoverySheet"/>).</summary>
    public const string ShowRecoverySheet = "showRecoverySheet";

    /// <summary>Turns change records on, as the first computer to keep them, with the code this computer has.</summary>
    public const string StartRecords = "startRecords";

    /// <summary>Joins the change records another computer keeps under the same code.</summary>
    public const string JoinRecords = "joinRecords";
    public const string StopRecords = "stopRecords";

    /// <summary>Accepts one held change, as it was shown (<see cref="HeldChangeRequest"/>).</summary>
    public const string AcceptHeldChange = "acceptHeldChange";

    /// <summary>Accepts the held changes that were shown, each as it was shown (<see cref="HeldChangesRequest"/>).</summary>
    public const string AcceptHeldChanges = "acceptHeldChanges";
    public const string ReadRecordsNow = "readRecordsNow";

    /// <summary>
    /// Syncs the folders that wait for the change records (<see cref="RecordsInfo.Waiting"/>) all the same: those whose
    /// starting point is being read, unchecked until it is; or, where records were on before and are not now, without
    /// them (they are then off here, as if turned off).
    /// </summary>
    public const string SyncWithoutRecordsCheck = "syncWithoutRecordsCheck";

    /// <summary>
    /// Works out what putting a sync folder back as it was at a moment would do (<see cref="RestoreRequest"/>), from the
    /// Drive history, or what a copy of it as it was would hold; the answer comes in <see cref="ServiceState.Restore"/>.
    /// Nothing is changed.
    /// </summary>
    public const string LookForRestore = "lookForRestore";

    // Distinct methods keep a copy request from becoming an in-place restore on an older daemon.
    public const string LookForCopy = "lookForCopy";
    public const string StartCopy = "startCopy";

    /// <summary>
    /// Works out what a copy of a folder of the Drive as it was at a moment would hold (<see cref="DriveCopyRequest"/>),
    /// from the versions and the trash Proton keeps: no Drive history and no sync folder is needed. The answer comes in
    /// <see cref="ServiceState.Restore"/> (<see cref="RestoreInfo.FromDrive"/>); the copy is made with
    /// <see cref="StartCopy"/>. Nothing on the Drive is changed by either. A method of its own: an older service
    /// refuses it, and does nothing.
    /// </summary>
    public const string LookForDriveCopy = "lookForDriveCopy";

    /// <summary>Does what <see cref="LookForRestore"/> found, for the folder it was for (<see cref="RestoreStartRequest"/>).</summary>
    public const string StartRestore = "startRestore";

    /// <summary>Stops looking, or putting back (what was done stays done).</summary>
    public const string StopRestore = "stopRestore";

    /// <summary>Takes away what is said of the last restore.</summary>
    public const string DismissRestore = "dismissRestore";

    /// <summary>
    /// Saves the full list of what the last restore or copy did not do as asked, or did otherwise, as a CSV file at a new
    /// path on this computer (<see cref="ReportSaveRequest"/>); answers once it is written.
    /// </summary>
    public const string SaveRestoreReport = "saveRestoreReport";

    /// <summary>How far back the Drive history goes: a moment (UTC), or null when it holds nothing.</summary>
    public const string HistoryBegins = "historyBegins";

    /// <summary>How long, and how many, old versions Proton keeps for the account; answers with a <see cref="VersionLimitsInfo"/>, or null.</summary>
    public const string VersionLimits = "versionLimits";

    /// <summary>An item's public link (<see cref="RemoteIdRequest"/>): a <see cref="DriveLinkInfo"/>, or null for none.</summary>
    public const string GetDriveLink = "getDriveLink";

    /// <summary>Makes a read-only public link to an item (<see cref="DriveLinkRequest"/>); answers with it.</summary>
    public const string CreateDriveLink = "createDriveLink";

    /// <summary>Changes a link's expiry or password (<see cref="DriveLinkRequest"/>); the address stays the same.</summary>
    public const string UpdateDriveLink = "updateDriveLink";

    /// <summary>Removes an item's public link (<see cref="RemoteIdRequest"/>).</summary>
    public const string RemoveDriveLink = "removeDriveLink";

    /// <summary>Stops sharing an item (<see cref="RemoteIdRequest"/>): its link and everyone invited.</summary>
    public const string StopSharing = "stopSharing";

    /// <summary>The question about a folder at the top of the Drive (<see cref="RemoteIdRequest"/>): a <see cref="TopFolderQuestionInfo"/>, or null for none.</summary>
    public const string TopFolderQuestion = "topFolderQuestion";

    /// <summary>The user's word on a folder at the top of the Drive (<see cref="TopFolderAnswer"/>).</summary>
    public const string AnswerTopFolder = "answerTopFolder";

    /// <summary>The items the user shares ("Shared by me"): a list of <see cref="DriveItemInfo"/>.</summary>
    public const string ListShared = "listShared";

    /// <summary>The IDs of the items the user shares, for marking them where they are listed: a list of strings.</summary>
    public const string ListSharedIds = "listSharedIds";

    /// <summary>Whom an item is shared with, and who is invited (<see cref="RemoteIdRequest"/>): a list of <see cref="DrivePersonInfo"/>.</summary>
    public const string ListPeople = "listPeople";

    /// <summary>Invites a Proton user to an item (<see cref="ShareWithRequest"/>); answers with a <see cref="DrivePersonInfo"/>.</summary>
    public const string ShareWith = "shareWith";

    /// <summary>Takes someone off an item (<see cref="PersonRequest"/>).</summary>
    public const string RemovePerson = "removePerson";

    /// <summary>Makes someone a viewer or an editor of an item (<see cref="RoleRequest"/>).</summary>
    public const string ChangeRole = "changeRole";

    /// <summary>Has Proton send an invitation's email once more (<see cref="PersonRequest"/>, pending).</summary>
    public const string ResendInvitation = "resendInvitation";

    /// <summary>Invitations to items others share with the user: a list of <see cref="InvitationInfo"/>.</summary>
    public const string ListInvitations = "listInvitations";

    /// <summary>Accepts an invitation as it was shown (<see cref="InvitationAnswer"/>).</summary>
    public const string AcceptInvitation = "acceptInvitation";

    /// <summary>
    /// The user's word that the keys now listed for another's address are that person's (<see cref="AddressRequest"/>):
    /// one of <see cref="ServiceState.ChangedKeys"/>.
    /// </summary>
    public const string TrustChangedKeys = "trustChangedKeys";

    /// <summary>
    /// The user's answer about someone Proton says is an editor of what they share, though DA Drive did not make them one
    /// (<see cref="EditorAnswer"/>): one of <see cref="ServiceState.EditorsToConfirm"/>.
    /// </summary>
    public const string AnswerAboutEditor = "answerAboutEditor";

    /// <summary>Declines an invitation (<see cref="RemoteIdRequest"/>, the invitation's ID).</summary>
    public const string DeclineInvitation = "declineInvitation";

    /// <summary>What others share with the user ("Shared with me"): a list of <see cref="DriveItemInfo"/>, whose IDs are "volume~item".</summary>
    public const string ListSharedWithMe = "listSharedWithMe";

    /// <summary>Leaves an item another shares with the user (<see cref="RemoteIdRequest"/>).</summary>
    public const string LeaveShared = "leaveShared";
    public const string UpdateSettings = "updateSettings";
    public const string ForgetEncryptedInside = "forgetEncryptedInside";
    public const string WipeDamageRecords = "wipeDamageRecords";
    public const string WipeJournal = "wipeJournal";
    public const string ListDrive = "listDrive";
    public const string DriveThumbnail = "driveThumbnail";
    public const string PrivatePhotos = "privatePhotos";
    public const string StartPrivateSave = "startPrivateSave";
    public const string PrivateSaveStatus = "privateSaveStatus";
    public const string ReadExif = "readExif";
    public const string ComparePhotos = "comparePhotos";
    public const string DrivePreview = "drivePreview";
    public const string VideoOpen = "videoOpen";
    public const string VideoRead = "videoRead";
    public const string VideoClose = "videoClose";
    public const string DriveRoot = "driveRoot";
    public const string CreateDriveFolder = "createDriveFolder";
    public const string RenameDriveItem = "renameDriveItem";
    public const string MoveDriveItem = "moveDriveItem";
    public const string TrashDriveItem = "trashDriveItem";

    /// <summary>Starts reading the Drive's trash; answers with the listing's number at once. Its items come as a folder's do (<see cref="ListingPage"/>).</summary>
    public const string StartTrashListing = "startTrashListing";

    /// <summary>Puts items in the Drive's trash back where they were (<see cref="RemoteIdsRequest"/>): a <see cref="TrashActionResult"/>.</summary>
    public const string RestoreFromTrash = "restoreFromTrash";

    /// <summary>
    /// Deletes items in the Drive's trash for good (<see cref="RemoteIdsRequest"/>): a <see cref="TrashActionResult"/>.
    /// It cannot be undone, and is only ever asked for by the user. Only items a listing of the trash showed are taken.
    /// </summary>
    public const string DeleteFromTrash = "deleteFromTrash";
    public const string UploadSharedVersion = "uploadSharedVersion";
    public const string Upload = "upload";

    /// <summary>
    /// Uploads a folder of this computer with everything below it into a folder of the Drive (<see cref="UploadRequest"/>),
    /// as one transfer; answers with the transfer's number. Nothing on the Drive is written over; where a folder of its
    /// name is there already, the transfer fails saying so, and <see cref="ResumeTransfer"/> then adds to that one.
    /// </summary>
    public const string UploadFolder = "uploadFolder";
    public const string Download = "download";

    /// <summary>
    /// Downloads a folder with everything below it into a local folder (<see cref="DownloadRequest"/>), as one
    /// transfer; answers with the transfer's number. The folder has its name there once all of it has arrived, and
    /// that name with ".part" behind it until then.
    /// </summary>
    public const string DownloadFolder = "downloadFolder";

    /// <summary>The folders from "My files" down to a folder (<see cref="RemoteIdRequest"/>): a <see cref="DrivePathInfo"/>.</summary>
    public const string DrivePath = "drivePath";

    /// <summary>
    /// For an item in an encrypted folder that DA Drive did not make (<see cref="DriveItemInfo.NotEncrypted"/>): it
    /// is read as Proton has it, put into the folder encrypted under its name, and the one that was not is moved to the
    /// Drive's trash. A folder is taken in with all that is in it. A transfer (<see cref="NotEncryptedRequest"/>).
    /// </summary>
    public const string EncryptIntoFolder = "encryptIntoFolder";

    /// <summary>Counts what taking such a folder in would take (<see cref="RemoteIdRequest"/>): a <see cref="NotEncryptedSurvey"/>.</summary>
    public const string SurveyNotEncrypted = "surveyNotEncrypted";

    /// <summary>Downloads such an item as Proton has it (<see cref="DownloadRequest"/>): a transfer.</summary>
    public const string DownloadNotEncrypted = "downloadNotEncrypted";

    /// <summary>Moves such an item out of the encrypted folder, to a folder that is not encrypted (<see cref="MoveRequest"/>).</summary>
    public const string MoveNotEncryptedOut = "moveNotEncryptedOut";

    /// <summary>Moves such an item to the Drive's trash (<see cref="RemoteIdRequest"/>).</summary>
    public const string TrashNotEncrypted = "trashNotEncrypted";

    /// <summary>What is done with an earlier copy of a sync folder found at its path (<see cref="EarlierCopyAnswer"/>).</summary>
    public const string AnswerEarlierCopy = "answerEarlierCopy";

    /// <summary>Stops a transfer from the Drive page, running or waiting (<see cref="TransferIdRequest"/>).</summary>
    public const string CancelTransfer = "cancelTransfer";

    public const string PauseTransfer = "pauseTransfer";

    /// <summary>Starts a folder download that did not all arrive, or a folder upload that did not all go up, again from where it got to (<see cref="TransferIdRequest"/>; returns the new transfer's ID).</summary>
    public const string ResumeTransfer = "resumeTransfer";

    /// <summary>Takes finished transfers, failed ones included, off the list.</summary>
    public const string ClearTransfers = "clearTransfers";
    public const string Quit = "quit";
    public const string RestoreDamagedFile = "restoreDamagedFile";
    public const string KeepDamagedFile = "keepDamagedFile";

    /// <summary>
    /// Checks every file in a sync folder for damage now (<see cref="FolderIdRequest"/>), as the monthly check does, at
    /// full speed: <see cref="FolderInfo.CheckingForDamage"/> while it runs. Answers at once.
    /// </summary>
    public const string CheckForDamageNow = "checkForDamageNow";

    /// <summary>
    /// Has a sync folder's engine list the folder on the Drive again and compare it with what it knows
    /// (<see cref="FolderIdRequest"/>): what the Drive's change feed never brought is synced.
    /// <see cref="FolderInfo.ComparingWithDrive"/> while it runs. Answers at once.
    /// </summary>
    public const string CompareWithDrive = "compareWithDrive";
    public const string StartDriveCheck = "startDriveCheck";
    public const string StopDriveCheck = "stopDriveCheck";

    /// <summary>
    /// Where the service's memory is (<see cref="MemoryRequest"/>, optional): a <see cref="MemoryReport"/>. With
    /// <see cref="MemoryRequest.Compact"/>, the heap is first compacted whole, large objects too, and the report says
    /// what that gave back. For finding out what the memory is, not for everyday use.
    /// </summary>
    public const string MemoryInfo = "memoryInfo";

    /// <summary>The timers waiting in the service, with their periods and what they call: what wakes it while idle. A list of lines.</summary>
    public const string TimersInfo = "timersInfo";

    /// <summary>
    /// How the mounts of folders with files on demand are doing (no parameters): a list of <see cref="MountReport"/>, one
    /// for each such folder. For finding out how they hold up under load, not for everyday use.
    /// </summary>
    public const string MountsInfo = "mountsInfo";
}

// Parameters of the methods that take any.

/// <param name="Compact">Compact the .NET heap whole first, large objects too.</param>
/// <param name="Trim">Then have the C library hand the memory it holds free back to the system (malloc_trim).</param>
public sealed record MemoryRequest(bool Compact = false, bool Trim = false);

/// <summary>How the mount of one folder with files on demand is doing, as the service sees it (<see cref="Methods.MountsInfo"/>).</summary>
/// <param name="State">How the mount stands: Starting, Mounted, Ejected, Failed or Stopped.</param>
/// <param name="ProcessId">The mount program's process; null while none runs (and so for the five after it).</param>
/// <param name="PrivateBytes">Its private resident memory with its child's (the one that announces changes to file managers).</param>
/// <param name="ProportionalBytes">The same counted proportionally: what it shares with other processes divided among them.</param>
/// <param name="Descriptors">The descriptors it holds: about one for each item the kernel knows through the mount.</param>
/// <param name="Threads">Its threads: one for each program waiting for a file, besides its own.</param>
/// <param name="OpensWaiting">Programs waiting now for a file to be fetched.</param>
/// <param name="OldestOpenSeconds">How long the one waiting longest has waited.</param>
/// <param name="OpensAnswered">Fetches answered since it was mounted (done, refused or failed).</param>
/// <param name="OpenMedianMs">How long the middle one of the last 1,024 answered took, from asked to answered.</param>
/// <param name="Open95Ms">The same, the 95th percentile.</param>
/// <param name="OpenLongestMs">The same, the longest.</param>
/// <param name="LineQueued">Answers and changes still to be written to the mount program.</param>
/// <param name="LineQueuedBytes">The bytes of the changes among them.</param>
/// <param name="LineOldestSeconds">How long the oldest of them has waited.</param>
/// <param name="LineWritingSeconds">How long the write to it under way has taken; null if it took all said to it.</param>
/// <param name="Refreshes">How many times more changes came than are held, and the mount was told everything may have changed.</param>
public sealed record MountReport(
    int FolderId,
    string State,
    int? ProcessId,
    long? PrivateBytes,
    long? ProportionalBytes,
    int? Descriptors,
    int? Threads,
    int OpensWaiting,
    double? OldestOpenSeconds,
    long OpensAnswered,
    double? OpenMedianMs,
    double? Open95Ms,
    double? OpenLongestMs,
    int LineQueued,
    int LineQueuedBytes,
    double? LineOldestSeconds,
    double? LineWritingSeconds,
    int Refreshes);

/// <summary>
/// The service's memory, in bytes: the process's private memory, and the .NET heap's size, the free gaps in it, what is
/// committed for it, and the large-object heap's share. Before and after a compaction when one was asked for.
/// </summary>
public sealed record MemoryReport(
    long PrivateBytes,
    long HeapBytes,
    long FragmentedBytes,
    long CommittedBytes,
    long LargeObjectBytes,
    long LargeObjectFragmentedBytes,
    long TotalAllocatedBytes,
    int Collections0,
    int Collections1,
    int Collections2,
    MemoryReport? BeforeCompacting = null);

/// <param name="OnDemand">
/// A folder with files on demand: <paramref name="LocalPath"/> is then the place it is to be shown, an empty folder or
/// none yet, and nothing is downloaded until a file is opened.
/// </param>
public sealed record FolderRequest(string LocalPath, string RemoteFolderId, string RemoteFolderName, string? RecoveryHeader = null, bool OnDemand = false, string? Exclusions = null);

/// <param name="KeepFetched">
/// For removing a folder with files on demand: what was downloaded into it stays, as ordinary files at the place it was
/// shown. Otherwise it goes (it is all on the Drive).
/// </param>
public sealed record FolderIdRequest(int FolderId, bool KeepFetched = true);

public sealed record CacheRequest(int FolderId, bool Trim = false);

public sealed record CacheUsageInfo(long LocalBytes, long KeptBytes, long OnlineBytes, long ManagedBytes,
    long TargetBytes, long FreedBytes, bool Partial);

public sealed record TransferIdRequest(int Id);

public sealed record PauseTransferRequest(int Id, bool Paused);

/// <param name="Name">The new Drive folder's name; it is made at the top of the Drive, and its own name is not encrypted.</param>
public sealed record NewEncryptedFolderRequest(string LocalPath, string Name);

/// <param name="Name">The archive's Drive folder's name: in "Archives" at the top of the Drive for a plain one, at the top for an encrypted one.</param>
public sealed record ArchivePreviewRequest(string LocalPath, string Name, ArchiveEncryption Encryption);

/// <param name="Problem">Why it cannot be archived so; null if it can.</param>
/// <param name="Items">How many files and folders are in the local folder, counted up to a limit.</param>
/// <param name="Capped">There are at least <paramref name="Items"/>; more were not counted.</param>
/// <param name="Where">Where on the Drive the archive goes, in words.</param>
/// <param name="AskAboutArchives">
/// For a plain archive: the ID of the folder "Archives" at the top of the Drive, which is there and of which this
/// computer does not know whether it is plain or one of the user's encrypted folders. The user is asked first
/// (<see cref="Methods.AnswerTopFolder"/>); a plain archive does not go into it before.
/// </param>
public sealed record ArchivePreview(string? Problem, int Items, bool Capped, string Where, string? AskAboutArchives = null, string? Omitted = null);

/// <param name="Code">For <see cref="ArchiveEncryption.OwnCode"/>: the archive's code, generated or a chosen passphrase. Never logged.</param>
/// <param name="Passphrase">The code is a chosen passphrase (at least 16 characters and 70 estimated bits), not a generated code.</param>
/// <param name="KeepKey">For <see cref="ArchiveEncryption.OwnCode"/>: its key is kept on this computer; if not, it is forgotten whenever a run ends.</param>
public sealed record ArchiveRequest(string LocalPath, string Name, ArchiveEncryption Encryption, string? Code = null, bool Passphrase = false, bool KeepKey = true)
{
    public override string ToString() => $"{nameof(ArchiveRequest)} {{ LocalPath = {LocalPath}, Name = {Name}, Encryption = {Encryption}, Code = (hidden), KeepKey = {KeepKey} }}";
}

/// <param name="Code">An archive's own code, where its key is not here: typed by the user. Never logged.</param>
/// <param name="Keep">For unlocking: its key is kept on this computer from now on, not only until DA Drive stops.</param>
public sealed record ArchiveCodeRequest(int FolderId, string? Code = null, bool Passphrase = false, bool Keep = false)
{
    public override string ToString() => $"{nameof(ArchiveCodeRequest)} {{ FolderId = {FolderId}, Code = (hidden), Keep = {Keep} }}";
}

/// <summary>An archive found on the Drive, made on this computer or another.</summary>
/// <param name="Id">Its Drive folder.</param>
/// <param name="Encryption">Plain, or encrypted: with its own code by what its pointer says (the pointer is the Drive's to show, so only a word for the user).</param>
/// <param name="Locked">Encrypted, and this computer does not have its key now: nothing in it can be read until it is opened with its code.</param>
/// <param name="FolderId">Its number on this computer's list of archives, if it is on it.</param>
public sealed record DriveArchiveInfo(string Id, string Name, ArchiveEncryption Encryption, bool Locked = false, int? FolderId = null);

public sealed record UnlockDriveFolderRequest(string Id, string Code, bool Passphrase = false)
{
    public override string ToString() => $"{nameof(UnlockDriveFolderRequest)} {{ Id = {Id}, Code = (hidden) }}";
}

/// <summary>
/// What to keep of an archive with its own code, besides the code: with the code, <c>dadrive decrypt</c> opens a
/// download of it even when the Drive has lost its header. Not secret by itself.
/// </summary>
/// <param name="Check">Four letters of its key (not of the code): the same on every computer that opens it.</param>
public sealed record ArchiveSheet(string Name, string Where, string Header, string? Check, bool OwnCode);

/// <summary>
/// The code, and for each encrypted folder set up on this computer its name and its header as text: what
/// <c>dadrive decrypt</c> needs to open a download of the folder, whatever becomes of the Drive's copy of the header. Never logged.
/// </summary>
public sealed record RecoverySheet(string Code, IReadOnlyList<RecoverySheetFolder> Folders, bool Passphrase = false)
{
    public override string ToString() => $"{nameof(RecoverySheet)} {{ Code = (hidden), Folders = {Folders.Count} }}";
}

/// <param name="Header">The folder's header, as text. Of no use without the code.</param>
/// <param name="Check">The folder's four check letters: the same on every computer that syncs it.</param>
public sealed record RecoverySheetFolder(string Name, string Header, string? Check = null);

/// <summary>What is learned of an encrypted folder on the Drive before it is added on this computer.</summary>
/// <param name="Check">
/// The folder's four check letters, from its header: the same as on the folder's card on every computer that syncs
/// it. Null when the folder cannot be opened here (then <paramref name="Problem"/> says why).
/// </param>
public sealed record EncryptedFolderPreview(string? Check, string? Problem);

/// <summary>The DA Drive code, as typed or pasted. Never logged.</summary>
/// <param name="NewPassphrase">A passphrase being chosen now (held to the minimum strength), not one chosen before.</param>
public sealed record CodeRequest(string Code, bool Passphrase = false, bool NewPassphrase = false)
{
    public override string ToString() => $"{nameof(CodeRequest)} {{ Code = (hidden) }}";
}

/// <summary>The DA Drive code, to show the user. Never logged.</summary>
public sealed record CodeAnswer(string Code)
{
    public override string ToString() => $"{nameof(CodeAnswer)} {{ Code = (hidden) }}";
}

/// <summary>A damaged file, as listed in <see cref="ServiceState.DamagedFiles"/>.</summary>
public sealed record FoundEncryptedRequest(int FolderId, string RemoteId);

public sealed record DamagedFileRequest(int FolderId, string Path);

public sealed record FolderPausedRequest(int FolderId, bool Paused);

public sealed record RemoteIdRequest(string Id);

/// <summary>A Proton Doc of the Drive to write as Markdown, and the new file to write it to (its full path).</summary>
public sealed record DocumentExportRequest(string Id, string LocalPath);

/// <summary>A Proton Doc written as Markdown, and what could not be checked of it.</summary>
/// <param name="Changes">How many changes the document was made from.</param>
/// <param name="Unchecked">Addresses whose changes are in it unchecked: DA Drive has no key of theirs it trusts.</param>
/// <param name="Anonymous">How many changes were made by someone without an account (through a public link): unsigned.</param>
/// <param name="Incomplete">Some changes build on others the document did not hold: what they wrote is not in it.</param>
public sealed record DocumentExportInfo(int Changes, IReadOnlyList<string> Unchecked, int Anonymous, bool Incomplete);
/// <summary>A public link someone else made: its whole address, and its owner's password if it has one. Never logged.</summary>
public sealed record PublicLinkRequest(string Url, string? Password)
{
    public override string ToString() => nameof(PublicLinkRequest);
}

/// <summary>What a public link gives.</summary>
/// <param name="NeedsPassword">It needs its owner's password besides its address, and none (or not the right one) was given: nothing else is said.</param>
/// <param name="Size">A file's size, as its uploader gave it; null for a folder, or where it did not say.</param>
public sealed record PublicLinkInfo(bool NeedsPassword, string? Name, bool IsFolder, long? Size);

/// <summary>What a public link gives, to download into a local folder under its own name.</summary>
public sealed record PublicLinkDownloadRequest(string Url, string? Password, string LocalFolder)
{
    public override string ToString() => nameof(PublicLinkDownloadRequest);
}
/// <summary>The IDs Proton Photos' lists, albums and photos have on the Drive page: no item of a Drive has them.</summary>
public static class PhotosIds
{
    public const string Timeline = "photos:timeline";
    public const string Favourites = "photos:favourites";
    public const string Albums = "photos:albums";
    public const string PhotoPrefix = "photo:";
    public const string AlbumPrefix = "album:";
}

public sealed record PhotosFavouriteRequest(IReadOnlyList<string> Ids, bool Favourite);

/// <param name="Id">The album's ID; null for a new one.</param>
public sealed record AlbumNameRequest(string? Id, string Name);

public sealed record AlbumPhotosRequest(string AlbumId, IReadOnlyList<string> PhotoIds);

/// <summary>Files and folders of this computer to import into Photos (a folder's photos and videos, below it too), and an album to put them in.</summary>
public sealed record PhotosImportRequest(IReadOnlyList<string> Paths, string? AlbumId);

/// <summary>A file or folder on this computer, by its full path.</summary>
public sealed record LocalPathRequest(string Path);

/// <summary>Some items on the Drive, by ID: at most a hundred in one request.</summary>
public sealed record RemoteIdsRequest(IReadOnlyList<string> Ids);

/// <param name="ForgetFolders">Also take the sync folders off this computer's list (their files stay): otherwise they are kept, and go on when the same account signs in again.</param>
public sealed record SignOutRequest(bool ForgetFolders);

/// <summary>A held change, as the app showed it (<see cref="HeldChangeInfo.Token"/>).</summary>
public sealed record HeldChangeRequest(string Id, string Token);

/// <summary>The held changes the app showed, to accept together.</summary>
public sealed record HeldChangesRequest(IReadOnlyList<HeldChangeRequest> Changes);

public sealed record ListingPageRequest(int ListingId, int From);

public sealed record ListingIdRequest(int ListingId);

/// <summary>Items of a Drive folder being read, in the order they came.</summary>
/// <param name="Done">Everything has been read (or the reading stopped, and <paramref name="Problem"/> says why).</param>
public sealed record ListingPage(IReadOnlyList<DriveItemInfo> Items, bool Done, string? Problem);

/// <summary>The user's "go ahead" for the mass removal they were shown: its direction, its sync folder, and how many items it held.</summary>
/// <param name="Shown">What stood for the removals shown (<see cref="HeldMassRemovalInfo.Shown"/>): if what is held has changed since, the answer is refused.</param>
public sealed record MassRemovalRequest(string Direction, int FolderId, int Items, string? Shown = null);

public sealed record CreateFolderRequest(string ParentId, string Name);

public sealed record RenameRequest(string Id, string NewName);

/// <param name="IsFolder">
/// Whether the item is a folder, as the Drive page has it: only a folder can be an encrypted folder, and only one is
/// asked about before it goes below another (null: not said, and asked about as one).
/// </param>
public sealed record MoveRequest(string Id, string NewParentId, bool? IsFolder = null);

public sealed record UploadSharedVersionRequest(string LocalPath, string FileId, DrivePlace? Place = null);

/// <param name="Place">Where on the Drive that is, for the activity list.</param>
public sealed record UploadRequest(string LocalPath, string ParentId, DrivePlace? Place = null);

/// <summary>A folder of the Drive as the Drive page shows it: what the activity list says of a transfer from or into it.</summary>
/// <param name="Shown">Its path in words ("Work/2019"); empty for the top of the Drive.</param>
/// <param name="Folders">
/// The IDs of the folders on the way down to it, itself included: a line about an archive whose code is not kept here is
/// not shown, as none of its sync is.
/// </param>
public sealed record DrivePlace(string Shown, IReadOnlyList<string> Folders);

/// <param name="Place">The folder of the Drive it is in, for the activity list.</param>
public sealed record DownloadRequest(string Id, string Name, string LocalFolder, DrivePlace? Place = null);

/// <summary>An item in an encrypted folder that DA Drive did not make, to encrypt into the folder.</summary>
/// <param name="Name">Its name as the user was shown it: taken in only if it still has that name.</param>
/// <param name="Shown">For a folder: what the user was shown it holds. Taken in only if it still holds exactly that.</param>
/// <param name="Place">The folder of the Drive it is in, for the activity list.</param>
public sealed record NotEncryptedRequest(string Id, string Name, NotEncryptedSurvey? Shown = null, DrivePlace? Place = null);

/// <summary>What a folder DA Drive did not make holds, counted on the Drive before the user is asked about taking it in.</summary>
/// <param name="TooMany">More than is taken in on one yes: it is not taken in.</param>
public sealed record NotEncryptedSurvey(int Files, int Folders, long Bytes, bool TooMany);

/// <summary>One of the versions the Drive keeps of a file.</summary>
/// <param name="CreatedUtc">When the Drive says it was made (the server's word).</param>
/// <param name="StoredBytes">Its size as stored on the Drive: a little more than the file's own.</param>
/// <param name="Current">Whether it is the file as it is now.</param>
public sealed record DriveVersionInfo(string Id, DateTime? CreatedUtc, long? StoredBytes, bool Current);

/// <summary>The versions the Drive keeps of a file, the newest first.</summary>
/// <param name="Complete">
/// False where Proton's list could not be taken whole: more came than are shown, an entry could not be read, or the
/// version the file has now is not in it. A version that is not listed may then be kept all the same.
/// </param>
public sealed record DriveVersionsInfo(IReadOnlyList<DriveVersionInfo> Versions, bool Complete);

/// <summary>An older version of a file to download beside the others, under a name of its own.</summary>
public sealed record VersionDownloadRequest(string Id, string VersionId, string Name, string LocalFolder, DrivePlace? Place = null);

/// <summary>An older version of a file to make its newest again.</summary>
/// <param name="Name">The file's name, for showing what is being restored.</param>
public sealed record VersionRestoreRequest(string Id, string VersionId, string Name, DrivePlace? Place = null);

/// <summary>What an item in a sync folder is, as a file manager marks it.</summary>
public enum ItemState
{
    /// <summary>Synced: the engine has it as it is here and on the Drive, with nothing about it (or below it) still to do.</summary>
    Synced,

    /// <summary>A change to it, or to something below it, is still to be synced, on one side or the other.</summary>
    Syncing,

    /// <summary>Held for the user's answer (a damaged file, a change from the Drive that is held), or in a folder below that has one.</summary>
    Held,

    /// <summary>Never synced, on purpose: a link, another disk, a temporary file's name, a folder that cannot be read.</summary>
    NotSynced,

    /// <summary>The engine fails to sync it, and tries again.</summary>
    Problem,
}

/// <param name="Why">Why, in words for the user, where the state needs it (not synced, a problem, held).</param>
/// <param name="Availability">
/// In a folder with files on demand, where a file's content is now: <c>away</c> (on the Drive only), <c>here</c>
/// (downloaded), <c>kept</c> (downloaded and kept on this computer). A file marked to be kept is <c>away</c> until it has
/// arrived. A folder marked to be kept says <c>kept</c>: what is in it is kept from then on, and each file says where it
/// is. Null elsewhere.
/// </param>
/// <param name="Keep">In a folder with files on demand, whether the item is marked "Keep on this computer".</param>
public sealed record ItemStateInfo(ItemState State, string? Why = null, string? Availability = null, bool Keep = false);

/// <summary>The items of one folder.</summary>
/// <param name="Folder">The folder, as asked.</param>
/// <param name="Items">
/// By name, the first 10,000 the disk gives. An item the service can say nothing certain of (the engine has not seen it
/// yet, its sync folder is starting or still being compared, the engine is reading it again) is left out: it gets no
/// mark, never "synced". In a paused sync folder every item is "not synced".
/// </param>
public sealed record ItemStatesInfo(string Folder, IReadOnlyDictionary<string, ItemStateInfo> Items);

/// <summary>A sync folder, for a file manager's extension.</summary>
/// <param name="State">
/// The folder as a whole: "not synced" while paused, a problem while missing or failed; null where nothing certain can
/// be said (starting, still compared).
/// </param>
/// <param name="OnDemand">A folder with files on demand: its items can be kept on this computer, or have their space freed.</param>
public sealed record SyncRootInfo(int Id, string LocalPath, string Name, bool Encrypted, ItemState? State, bool OnDemand = false);

/// <summary>The event that tells a file manager's extension what to ask again (<see cref="Protocol.ItemsEvent"/>).</summary>
/// <param name="Folders">Folders whose items may have changed state.</param>
/// <param name="Below">Folders below which anything may have: whatever was asked of them, or of any folder in them, is to be asked again.</param>
public sealed record ItemsChangedInfo(IReadOnlyList<string> Folders, IReadOnlyList<string> Below);

/// <summary>Where an item in a sync folder is on the Drive.</summary>
/// <param name="FolderId">The Drive folder to open: the one the item is in, or the folder itself for a sync folder.</param>
/// <param name="ItemId">The item to select in it; null where the folder itself was asked for.</param>
public sealed record DriveItemOfPathInfo(string FolderId, string? ItemId);

/// <summary>One verified video block. All reads name the same playback, even after a seek.</summary>
public sealed record PrivatePhotoRequest(string Action, string Password, string? Id = null, string? Album = null, string? Path = null);
public sealed record PrivateSaveRequest(Guid Session, bool Stop = false);
public sealed record PrivatePhoto(string Id, string Album, string Name, long Size);
public sealed record PrivatePhotoReply(PrivatePhoto[] Photos, byte[]? Preview = null, string? Exif = null);

public sealed record VideoBlock(Guid Session, long Size, string Format, long Offset, byte[] Bytes);
public sealed record VideoRead(Guid Session, long Position);
