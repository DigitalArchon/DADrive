// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>
/// Whether a sync folder's changes are being noticed just now, shared by its watcher's feed and its file client.
/// </summary>
/// <remarks>
/// A folder removed on the Drive goes to the Trash here whole. What the engine was never told of would go with it
/// unseen: a file made while watching had failed (the system's limit on watched folders, most often), or one still held
/// back as new. The folder's own time sees only what is directly in it, and the walk for what sync leaves out
/// (<see cref="NeverSynced"/>) passes an ordinary file. So such a removal waits until changes are being noticed again
/// and nothing new is held back, and the engine, refused, tries again later (third review, S42).
/// </remarks>
internal sealed class WatchingState
{
    /// <summary>
    /// Whether the folder's own rules leave an item out, by its path from the sync folder's top (with <c>/</c> between its
    /// parts) and whether it is a folder; by its own place alone (whoever goes into a folder does not go into one left out).
    /// </summary>
    public Func<string, bool, bool>? Exclude { get; init; }

    /// <summary>Why a folder contains a file held for a decision, even if its metadata matches.</summary>
    public Func<string, string?>? FolderRemovalRefusal { get; init; }

    /// <summary>A pending damage decision also protects the file from incoming changes.</summary>
    public Func<long, string, string?>? FileHold { get; init; }

    /// <summary>Archive scans must leave even marked placeholders and unfinished downloads untouched.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>The words for a removal refused while watching does not run; DA Drive shows them as they are.</summary>
    public const string NotWatchingRefusal =
        "This folder was removed on the Drive while changes here were not being noticed; it stays until they are, so that nothing new in it goes along unseen";

    /// <summary>The words for a removal refused while a new file is still held back.</summary>
    public const string NewFileRefusal =
        "This folder was removed on the Drive while a new file here was still being written; it is removed once that file has been looked at";

    /// <summary>
    /// Files whose change from the Drive is held because a program had them open for writing (see <see cref="Writers"/>),
    /// by file ID: once one is closed, the engine is to try again at once, rather than after its own wait for a failed
    /// operation (a minute at first, up to half an hour).
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> _heldForWriters = new();

    /// <summary>The most files kept as held for writers; a file closed beyond it is tried again at the engine's own pace.</summary>
    private const int HeldForWritersKept = 10_000;

    /// <summary>Called when a file held for a program that writes it is closed: the folder has the engine try again now.</summary>
    public Action? WritersClosed { get; set; }

    /// <summary>A change from the Drive to the file <paramref name="id"/> waits for a program to close it.</summary>
    public void HeldForWriters(long id)
    {
        if (_heldForWriters.Count < HeldForWritersKept)
        {
            _heldForWriters.TryAdd(id, 0);
        }
    }

    /// <summary>A program that had the file <paramref name="id"/> open for writing closed it.</summary>
    public void ClosedAfterWriting(long id)
    {
        if (_heldForWriters.TryRemove(id, out _))
        {
            WritersClosed?.Invoke();
        }
    }

    private volatile Func<bool>? _holdsNewFiles;
    private volatile Func<string?, bool>? _alsoHolding;

    /// <summary>Changes are noticed from now on; <paramref name="holdsNewFiles"/> says whether a new file is still held back.</summary>
    public void Watching(Func<bool> holdsNewFiles) => _holdsNewFiles = holdsNewFiles;

    /// <summary>Changes are not noticed from now on (watching failed, or has not started yet, or has ended).</summary>
    public void NotWatching() => _holdsNewFiles = null;

    /// <summary>
    /// What a layer between the watcher and the engine holds of what the watcher passed on counts as held back too:
    /// <paramref name="holdsChangesIn"/> says whether any may be in a folder (by its full path). Once the watcher has
    /// passed a change on, its own count no longer has it (review of 2026-12-05).
    /// </summary>
    public void AlsoHeldBy(Func<string?, bool> holdsChangesIn) => _alsoHolding = holdsChangesIn;

    /// <summary>Why a folder (by its full path; any, if not given) may not be removed just now, in words for the user; null when it may.</summary>
    public string? WhyFoldersStay(string? folderPath = null) => _holdsNewFiles switch
    {
        null => NotWatchingRefusal,
        { } holds when holds() || _alsoHolding?.Invoke(folderPath) == true => NewFileRefusal,
        _ => folderPath is null ? null : FolderRemovalRefusal?.Invoke(folderPath),
    };
}
