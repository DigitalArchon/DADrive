// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>Told when a sync folder stops being watched for changes, and when watching it starts again.</summary>
internal interface IWatchingObserver
{
    /// <param name="problem">Why, and what happens next, in words for the user.</param>
    void WatchingStopped(string problem);

    void WatchingResumed();

    /// <summary>
    /// Something with a name that is not valid UTF-8 came, went or changed in a folder. The engine is not told of it
    /// (its names cannot hold such a name), so this is what says that it is there and not synced. Must not wait.
    /// </summary>
    /// <param name="folderPath">The folder's full path.</param>
    void UnnamableSeen(string folderPath);

    /// <summary>
    /// The sync folder itself is no longer at its path (moved, renamed, removed, or its disk unplugged and an empty
    /// folder left there), and watching has ended. The engine is told of a removal it does nothing with, so this is
    /// what says it. Must not wait.
    /// </summary>
    void RootGone();
}
