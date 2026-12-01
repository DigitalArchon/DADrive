// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>Told when a sync folder stops being watched for changes, and when watching it starts again.</summary>
internal interface IWatchingObserver
{
    /// <param name="problem">Why, and what happens next, in words for the user.</param>
    void WatchingStopped(string problem);

    void WatchingResumed();
}
