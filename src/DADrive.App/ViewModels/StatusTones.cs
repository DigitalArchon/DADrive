// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.App.ViewModels;

/// <summary>How a status stands, for its colour (<see cref="Tone"/>): the same everywhere it shows.</summary>
internal static class StatusTones
{
    public static string Of(OverallStatus status) => status switch
    {
        OverallStatus.UpToDate => Tone.Good,
        OverallStatus.Syncing or OverallStatus.Starting => Tone.Busy,
        OverallStatus.Paused or OverallStatus.NotSyncing => Tone.Idle,
        OverallStatus.NeedsAttention or OverallStatus.Offline => Tone.Warn,
        _ => Tone.Bad,
    };

    public static string Of(FolderStatus status) => status switch
    {
        FolderStatus.UpToDate => Tone.Good,
        FolderStatus.Syncing or FolderStatus.Starting => Tone.Busy,
        FolderStatus.Paused or FolderStatus.Stopped => Tone.Idle,
        FolderStatus.Failed => Tone.Bad,
        _ => Tone.Warn,
    };

    public static string Of(ActivityInfo activity) => (activity.Direction, activity.Status) switch
    {
        (_, ActivityStatus.Failed) => Tone.Bad,
        (_, ActivityStatus.InProgress or ActivityStatus.Waiting) => Tone.Busy,
        (_, ActivityStatus.Skipped or ActivityStatus.Cancelled) => Tone.Idle,
        (TransferDirection.RemoveFromDrive or TransferDirection.RemoveHere, _) => Tone.Idle,
        _ => Tone.Good,
    };
}
