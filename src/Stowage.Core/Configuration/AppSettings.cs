// SPDX-License-Identifier: GPL-3.0-or-later

namespace Stowage.Core.Configuration;

/// <summary>What the user can change in Settings.</summary>
public sealed record AppSettings
{
    /// <summary>Whether the change journal records. Off unless the user turns it on: it keeps file names and their history.</summary>
    public bool JournalEnabled { get; init; }

    public int JournalRetentionDays { get; init; } = 90;

    /// <summary>The most files that may be removed in one direction within <see cref="MassRemovalWindowMinutes"/> without asking.</summary>
    public int MassRemovalThreshold { get; init; } = 100;

    public int MassRemovalWindowMinutes { get; init; } = 10;

    public int MassRemovalQuietMinutes { get; init; } = 5;

    /// <summary>Whether everything is logged in full, for troubleshooting. Off unless the user turns it on: it names files and the account.</summary>
    public bool DetailedLog { get; init; }

    public AppSettings Validated() => this with
    {
        JournalRetentionDays = Math.Clamp(JournalRetentionDays, 1, 3650),
        MassRemovalThreshold = Math.Clamp(MassRemovalThreshold, 1, 1_000_000),
        MassRemovalWindowMinutes = Math.Clamp(MassRemovalWindowMinutes, 1, 24 * 60),
        MassRemovalQuietMinutes = Math.Clamp(MassRemovalQuietMinutes, 1, 24 * 60),
    };
}

/// <summary>A local folder and the Drive folder it is synced with.</summary>
/// <param name="Id">A number of its own, never reused; it also names the folder's engine records.</param>
/// <param name="LocalFolderId">The file ID the local folder had when it was set up: "the folder that was set up".</param>
public sealed record SyncFolder(int Id, string LocalPath, long LocalFolderId, string RemoteFolderId, string RemoteFolderName, bool Paused = false);

/// <param name="AccountId">The account the folders are synced with; folders are never synced with another one.</param>
public sealed record SyncFolderList(int NextId, IReadOnlyList<SyncFolder> Folders, string? AccountId = null)
{
    public static SyncFolderList Empty { get; } = new(1, []);
}
