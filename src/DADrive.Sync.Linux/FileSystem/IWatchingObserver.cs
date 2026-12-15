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

    /// <summary>A name came or went in a folder with exclusion rules. Paths are relative to the sync root.</summary>
    void NameChanged(string? oldPath, string? newPath, bool directory);

    /// <summary>
    /// The sync folder itself is no longer at its path (moved, renamed, removed, or its disk unplugged and an empty
    /// folder left there), and watching has ended. The engine is told of a removal it does nothing with, so this is
    /// what says it. Must not wait.
    /// </summary>
    void RootGone();

    /// <summary>
    /// A file's content, size or times changed, as the watcher saw it. The engine is told too, and takes it for an
    /// edit only if the size or time is new; this is for whoever looks at a write that left both as they were. Must not wait.
    /// </summary>
    /// <param name="path">The file's full path.</param>
    void Written(string path);
}
