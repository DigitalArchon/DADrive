// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Safety;

namespace DADrive.Core.Configuration;

/// <summary>What the user can change in Settings.</summary>
public sealed record AppSettings
{
    /// <summary>Whether the change journal records. Off unless the user turns it on: it keeps file names and their history.</summary>
    public bool JournalEnabled { get; init; }

    public int JournalRetentionDays { get; init; } = 90;

    /// <summary>The most files that may be removed or replaced in one direction and sync folder within <see cref="MassRemovalWindowMinutes"/> without asking.</summary>
    public int MassRemovalThreshold { get; init; } = 100;

    public int MassRemovalWindowMinutes { get; init; } = 10;


    /// <summary>Whether everything is logged in full, for troubleshooting. Off unless the user turns it on: it names files and the account.</summary>
    public bool DetailedLog { get; init; }

    public int UploadKiB { get; init; }
    public int DownloadKiB { get; init; }
    public bool SealedCache { get; init; }

    public int CacheGiB { get; init; }

    public int DamageCheckDays { get; init; } = 30;
    public bool FasterDamageCheck { get; init; }

    /// <summary>
    /// Whether someone Proton says is an editor of what the user shares counts as one only where DA Drive made them one,
    /// or the user says so. Off unless the user turns it on: nothing signed says who is an editor.
    /// </summary>
    public bool CheckEditorRoles { get; init; }

    /// <summary>Whether the app says on the desktop when something is shared with the user. On unless the user turns it off.</summary>
    public bool InvitationNotices { get; init; } = true;

    /// <summary>
    /// Programs that may open many files of folders with files on demand without being held (the user said so): each by
    /// its program file, in full, or (as answers were kept before 16 December 2026) by its name.
    /// </summary>
    public IReadOnlyList<string> AllowedPrograms { get; init; } = [];

    /// <summary>Programs whose opens of files not here are refused (the user said so): nothing is downloaded for them. As <see cref="AllowedPrograms"/>.</summary>
    public IReadOnlyList<string> BlockedPrograms { get; init; } = [];

    public AppSettings Validated() => this with
    {
        UploadKiB = Math.Clamp(UploadKiB, 0, 1048576),
        DownloadKiB = Math.Clamp(DownloadKiB, 0, 1048576),
        CacheGiB = Math.Clamp(CacheGiB, 0, 65536),
        DamageCheckDays = Math.Clamp(DamageCheckDays, 1, 365),
        JournalRetentionDays = Math.Clamp(JournalRetentionDays, 1, 3650),
        MassRemovalThreshold = Math.Clamp(MassRemovalThreshold, 1, 1_000_000),
        MassRemovalWindowMinutes = Math.Clamp(MassRemovalWindowMinutes, 1, 24 * 60),
        AllowedPrograms = ProgramNames(AllowedPrograms),
        BlockedPrograms = ProgramNames(BlockedPrograms),
    };

    /// <summary>The most programs either list keeps.</summary>
    public const int MostPrograms = 100;

    /// <summary>
    /// A list of programs as kept, once each: program files (a full path, of at most 4096 bytes) and names the system
    /// could give (1 to 15 bytes, without a slash); neither with control characters.
    /// </summary>
    public static IReadOnlyList<string> ProgramNames(IReadOnlyList<string>? names) =>
        [.. (names ?? []).Where(n => n is { Length: > 0 } && !n.Any(char.IsControl)
                && (n.StartsWith('/') ? System.Text.Encoding.UTF8.GetByteCount(n) <= 4096 : System.Text.Encoding.UTF8.GetByteCount(n) <= 15 && !n.Contains('/')))
            .Distinct(StringComparer.Ordinal).Take(MostPrograms)];
}

/// <summary>A local folder and the Drive folder it is synced with.</summary>
/// <param name="Id">A number of its own, never reused; it also names the folder's engine records.</param>
/// <param name="LocalFolderId">The file ID the local folder had when it was set up: with <paramref name="LocalFileSystemId"/>, "the folder that was set up".</param>
/// <param name="LocalFileSystemId">The file system (or btrfs subvolume) it was on; 0 for a folder set up before this was recorded.</param>
/// <param name="Encrypted">
/// The Drive folder is an encrypted folder: names and content go to the Drive encrypted with the folder's key, which is
/// in the vault. Once set, the folder is never synced as a plain one, whatever the Drive shows.
/// </param>
/// <param name="EncryptedFolderId">
/// For an encrypted folder: the folder's own ID from its header (not secret), as it was when the folder was set up
/// on this computer. A header says nothing of which Drive folder it belongs in; this does, for this computer: a key
/// that has to be had again from the Drive is taken only from a header with this ID.
/// </param>
/// <param name="PausedSinceUtc">When the folder was paused; null when it is not, or was paused before this was written down.</param>
/// <param name="MountPath">
/// For a folder with files on demand, the place the user chose, where it is shown (mounted); its local path is then its
/// store, DA Drive's own folder. Null for a folder with real files. Such a folder is kept in a list of its own
/// (<see cref="DADrivePaths.OnDemandFoldersFile"/>).
/// </param>
/// <param name="Removing">
/// For a folder with files on demand whose removal has begun: "keep" or "discard", what was asked to be done with what
/// was downloaded. Written down before anything of its store is moved or deleted, and gone with the folder when the
/// removal has ended. Until then the folder is never synced: a store taken apart halfway would be read as files the
/// user deleted, and they would be deleted on the Drive. A removal that was cut off (the disk failed, DA Drive was
/// ended) is taken up again when DA Drive starts, or when the user removes the folder again.
/// </param>
/// <param name="Archive">
/// An archive (the Archive page), not a sync folder: the local folder is copied to the Drive by syncing it until it is
/// up to date, and then it is stopped (<see cref="Paused"/>), with its engine's records kept, until the user brings it
/// up to date again. Nothing on this computer is ever changed by it. Null for a sync folder.
/// </param>
public sealed record SyncFolder(int Id, string LocalPath, long LocalFolderId, string RemoteFolderId, string RemoteFolderName, bool Paused = false, ulong LocalFileSystemId = 0, bool Encrypted = false, string? EncryptedFolderId = null, DateTime? PausedSinceUtc = null, string? MountPath = null, string? Removing = null, SyncArchive? Archive = null, string? Exclusions = null, string? ComputerShare = null, string? ComputerRoot = null)
{
    public const string RemovingKeeping = "keep";

    public const string RemovingDiscarding = "discard";

    public SyncRootIdentity Root => new(LocalPath, LocalFolderId, LocalFileSystemId);

    /// <summary>Whether it is a folder with files on demand.</summary>
    public bool OnDemand => MountPath is not null;

    /// <summary>Where the user sees it: the place it is mounted, for a folder with files on demand.</summary>
    public string ShownPath => MountPath ?? LocalPath;

    /// <summary>
    /// Whether no earlier version of DA Drive may see it: it has rules of what to leave out, or is a folder of a Proton
    /// Computer, neither of which an earlier version knows of. That version would sync it as it knows, uploading what the
    /// rules leave out. Kept in a list of its own (<see cref="DADrivePaths.LaterFoldersFile"/>).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HiddenFromEarlier => Exclusions is not null || ComputerShare is not null;
}

/// <summary>What is kept of an archive beside its folder (see <see cref="SyncFolder.Archive"/>).</summary>
/// <param name="CreatedUtc">When it was made.</param>
/// <param name="DoneUtc">When all of it was last on the Drive (its first run, or its last update, ended); null until then.</param>
/// <param name="OwnCode">
/// Encrypted with a code of its own, not the DA Drive code: its header opens only with that code, and nothing of the DA
/// Drive code's (the recovery sheet, a code pasted here) is checked against it.
/// </param>
/// <param name="ForgetKey">
/// For one with its own code: its key is not kept on this computer once a run has ended. It is had again from its
/// header with its code (typed by the user) for an update, or to open it on the Drive page.
/// </param>
/// <param name="Header">For an encrypted archive, its wrapped header, to open it with the code even if the Drive's copy is gone.</param>
/// <param name="Listed">
/// For an encrypted one: its pointer is in "Archives" at the top of the Drive, by which any computer of the user's finds
/// it among the encrypted folders there (see <c>DADriveService.Archive.cs</c>). Written again when a run ends until it is.
/// </param>
/// <param name="Omitted">Counts of excluded items from the last completed run, without paths.</param>
/// <param name="LegacyRecords">An early preview version could have recorded plaintext names for this archive.</param>
public sealed record SyncArchive(DateTime CreatedUtc, DateTime? DoneUtc = null, bool OwnCode = false, bool ForgetKey = false, string? Header = null, bool Listed = false, string? Omitted = null, bool LegacyRecords = false);

/// <summary>The folders with files on demand, in their own file (see <see cref="SyncFolder.MountPath"/>).</summary>
/// <param name="AccountId">
/// The account the folders are synced with, as <see cref="SyncFolderList.AccountId"/> says for the main list. Said here
/// too, so that this list says whose its folders are by itself: the two lists are two files, written one after the
/// other, and the main one may be missing, damaged or a write behind. Folders are started only for the account this
/// says; a list that disagrees with the main one, or names no account where the main one names none either, is set
/// aside and nothing in it is synced.
/// </param>
/// <param name="AccountName">That account's address, as <see cref="SyncFolderList.AccountName"/>.</param>
public sealed record OnDemandFolderList(IReadOnlyList<SyncFolder> Folders, string? AccountId = null, string? AccountName = null)
{
    public static OnDemandFolderList Empty { get; } = new([]);
}

/// <param name="NextId">The number the next sync folder gets. It only goes up, signing out included, so that no folder ever gets the number of another's records.</param>
/// <param name="AccountId">The account the folders are synced with; folders are never synced with another one.</param>
/// <param name="AccountName">That account's address, as it was when it last signed in here: to say whose the folders are when another account signs in.</param>
/// <param name="SignedOutSinceUtc">When the account was signed out with these folders kept; null while signed in.</param>
/// <param name="RecordsWereOn">
/// Change records were on for these folders when the account signed out (which forgets them and their code): the
/// folders are not synced again until the records are joined again, or the user says to sync without them. Signing out
/// takes nothing the user chose away by itself.
/// </param>
public sealed record SyncFolderList(int NextId, IReadOnlyList<SyncFolder> Folders, string? AccountId = null, string? AccountName = null, DateTime? SignedOutSinceUtc = null, bool RecordsWereOn = false)
{
    public static SyncFolderList Empty { get; } = new(1, []);
}
