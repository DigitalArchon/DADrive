// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.Linux.FileSystem.Watcher;

internal enum WatcherChange
{
    /// <summary>A file or folder appeared: created here, or moved in from somewhere that is not watched.</summary>
    CreatedOrMovedTo,

    /// <summary>A file's content, size or times changed.</summary>
    Changed,

    /// <summary>A file or folder was renamed or moved inside the watched tree.</summary>
    Moved,

    /// <summary>A file or folder is no longer where it was: deleted, replaced, or moved out of the watched tree.</summary>
    DeletedOrMovedFrom,

    /// <summary>
    /// Changes may have been missed (watching just started, or the kernel dropped events).
    /// Whoever listens must look at the whole tree again.
    /// </summary>
    Skipped,

    /// <summary>Watching has failed and cannot continue.</summary>
    Failed,
}

/// <summary>One change in a watched folder tree.</summary>
/// <param name="Id">File ID of the changed file or folder; zero for <see cref="WatcherChange.Skipped"/> and <see cref="WatcherChange.Failed"/>.</param>
/// <param name="ParentId">File ID of the folder it is in now (for a deletion: the folder it was in).</param>
/// <param name="Name">Its name now (for a deletion: the name it had).</param>
/// <param name="Path">Its path relative to the watched root. For reading logs only; it can be out of date by the time it is used.</param>
/// <param name="OldPath">For <see cref="WatcherChange.Moved"/>, the relative path it had before.</param>
/// <param name="Placeholder">In the store of a folder with files on demand, how a file stands (see OnDemandView).</param>
/// <param name="Marks">There, its "keep" and "free up space" marks.</param>
/// <param name="Closed">For <see cref="WatcherChange.Changed"/>, whether a program that had the file open for writing closed it.</param>
internal readonly record struct WatcherEvent(
    WatcherChange Change,
    long Id = 0,
    long ParentId = 0,
    string? Name = null,
    bool IsDirectory = false,
    long Size = 0,
    DateTime LastWriteTimeUtc = default,
    string? Path = null,
    string? OldPath = null,
    Proton.Drive.Shared.IO.PlaceholderState Placeholder = Proton.Drive.Shared.IO.PlaceholderState.NoStates,
    FileAttributes Marks = 0,
    bool Closed = false);
