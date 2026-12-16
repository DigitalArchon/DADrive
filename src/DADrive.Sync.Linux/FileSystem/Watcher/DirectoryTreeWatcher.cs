// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem.Watcher;

/// <summary>
/// Watches one folder tree and reports every change with the file ID of what changed and of the
/// folder it is in, which is what the sync engine works from.
/// </summary>
/// <remarks>
/// <para>
/// Built on fanotify in its "report file IDs" mode, which works without privileges and, unlike
/// inotify, says which file an event is about even when the file is already gone. It watches one
/// folder at a time, so every folder in the tree is marked, and a folder that appears is marked and
/// read as soon as its creation is seen.
/// </para>
/// <para>
/// The watcher keeps its own picture of the tree: for each folder an open handle and the names in it
/// with their IDs. The handle makes every look at an entry independent of renames further up. The
/// names are needed for one thing the kernel does not report: when a file is renamed over another,
/// only the rename is reported, and the picture tells which file was lost.
/// </para>
/// <para>
/// It never reports something it has not checked. A "created" or "changed" event is only passed on
/// if the entry is still there with the same ID; if not, a later event describes what happened. When
/// the kernel drops events the whole tree is read again and <see cref="WatcherChange.Skipped"/> tells
/// the listener to do the same.
/// </para>
/// <para>
/// A newly created file is held back until it has been left alone for a moment, or renamed. Programs
/// that save by writing a temporary file and renaming it over the original then show up as one step,
/// "the original was replaced by a new file of the same name", which the engine recognises as an edit
/// and stores as a new version. Reported straight away, the temporary file would be synced as a file
/// of its own and the original's version history would end.
/// </para>
/// <para>
/// When the contents of a folder change, so does the folder's own modification time. The kernel does
/// not report that, but the engine compares it, so a change of the folder is reported after any batch
/// of changes in it.
/// </para>
/// <para>
/// Not watched, here and in the file client alike: symbolic links, special files, names that are not
/// valid UTF-8, and anything on another file system or btrfs subvolume than the root.
/// </para>
/// </remarks>
internal sealed unsafe class DirectoryTreeWatcher : IDisposable
{
    private const ulong DirectoryMask =
        Libc.FAN_CREATE | Libc.FAN_DELETE | Libc.FAN_RENAME | Libc.FAN_MODIFY | Libc.FAN_CLOSE_WRITE | Libc.FAN_ATTRIB |
        Libc.FAN_ONDIR | Libc.FAN_EVENT_ON_CHILD;

    private const ulong RootOnlyMask = Libc.FAN_MOVE_SELF | Libc.FAN_DELETE_SELF;
    private const ulong ContentMask = Libc.FAN_MODIFY | Libc.FAN_CLOSE_WRITE | Libc.FAN_ATTRIB;

    private const int ReadBufferSize = 256 * 1024;
    private const int EventFdCloseOnExec = Libc.O_CLOEXEC;
    private const int EventFdNonBlocking = Libc.O_NONBLOCK;

    /// <summary>While a file keeps being written to, one "changed" per this interval is reported, plus one at the end.</summary>
    private static readonly TimeSpan ChangeInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>A newly created file is reported once nothing has happened to it for this long.</summary>
    private static readonly TimeSpan NewFileQuietTime = TimeSpan.FromMilliseconds(400);

    /// <summary>A newly created file that never goes quiet is reported after this long anyway.</summary>
    private static readonly TimeSpan NewFileMaxHoldTime = TimeSpan.FromSeconds(30);

    /// <summary>How often the root folder is checked to still be where it was.</summary>
    private static readonly TimeSpan RootCheckInterval = TimeSpan.FromSeconds(5);

    /// <summary>How long <see cref="Stop"/> waits for the watching thread before letting go of it.</summary>
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private readonly string _rootPath;

    /// <summary>Whether the tree is the store of a folder with files on demand: items are then seen as the engine sees them there.</summary>
    private readonly bool _onDemand;
    private readonly bool _readOnly;
    private readonly Action<string>? _onUnnamable;
    private readonly DateTime? _staleTemporariesBefore;
    private readonly long _expectedRootId;
    private readonly ulong _expectedFileSystemId;

    /// <summary>The file system the watched folder is on (its f_fsid), as it was when watching began.</summary>
    private ulong _rootFileSystemId;
    private readonly Action<IReadOnlyList<WatcherEvent>> _onEvents;
    private readonly ILogger _logger;
    private readonly Dictionary<long, WatchedDirectory> _directories = [];

    /// <summary>
    /// Every name each file is known under (not its further names), kept by the folders' child tables: finding a file's
    /// other name then costs a look-up, not a walk over every watched folder, which for a tree of many hard-linked files
    /// grew with the square of its size.
    /// </summary>
    private readonly Dictionary<long, List<(WatchedDirectory Directory, string Name)>> _fileNames = [];

    /// <summary>The whole folder is being read (at start, or again after events were lost).</summary>
    private bool _wholeTreeScan;
    private readonly Dictionary<long, RecentChange> _recentChanges = [];
    private readonly Dictionary<long, NewFile> _newFiles = [];

    /// <summary>
    /// Files just renamed to their own name with "~" behind it, as vim does with a file it saves (it renames it so, writes
    /// the file anew under its name, and removes the one with "~"): not reported yet. See <see cref="BackupSave"/>.
    /// </summary>
    private readonly Dictionary<long, BackupSave> _backupSaves = [];

    /// <summary>How long a rename to a backup name waits for the save it may be part of.</summary>
    private static readonly TimeSpan BackupSaveWindow = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Further names of files already known under a name of their own (hard links): never reported, as Proton's engine
    /// would take a second name for a move. A change made through one is reported under the file's own name, and if the
    /// own name goes, the file is reported as moved to the further one. Shared with the folder's file client.
    /// </summary>
    private readonly FurtherNames _furtherNames;
    private readonly HashSet<long> _touchedDirectories = [];

    /// <summary>
    /// The folders in which something that takes no part in sync came, went or changed since the last flush: a name
    /// that is not valid UTF-8, or a folder that is another file system or may not be read.
    /// </summary>
    private readonly HashSet<long> _unnamableIn = [];
    private readonly List<WatcherEvent> _batch = [];
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private SafeFd? _fanotify;
    private SafeFd? _wake;
    private WatchedDirectory? _root;
    private ulong _device;
    private Thread? _thread;
    private long _lastRootCheck;
    private volatile bool _stopping;

    /// <param name="expectedRootId">
    /// The file ID the folder at <paramref name="rootPath"/> must have, or zero to accept whatever folder is there.
    /// With an ID given, <see cref="Start"/> fails with ESTALE if the path leads to another folder.
    /// </param>
    /// <param name="furtherNames">Where the further names of files with several are kept, for the file client too.</param>
    /// <param name="expectedFileSystemId">
    /// The file system the folder must be on (its f_fsid), or zero to accept whichever. The top of every disk has the same
    /// file ID (2 on ext4, 256 for every btrfs subvolume), so another disk mounted at the path, or a btrfs snapshot put
    /// in the folder's place, is told only by this. With one given, <see cref="Start"/> fails with ESTALE on another.
    /// </param>
    /// <param name="onUnnamable">
    /// Told the full path of a folder in which something with a name that is not valid UTF-8 came, went or changed.
    /// Called on the watcher's own thread: it must not wait.
    /// </param>
    /// <param name="staleTemporariesBefore">
    /// When this run of the folder's sync began: an unfinished download last written before it was left by an earlier
    /// run, and is removed where the folder's reading comes across it (see <see cref="StaleTemporaries"/>). Null: none is.
    /// </param>
    /// <summary>
    /// For tests: called with a folder's path when it has appeared and been looked at, before it is watched, so that a
    /// test can change it at that moment.
    /// </summary>
    internal Action<string>? BeforeTakingUpFolder { get; set; }

    /// <summary>
    /// For tests: called on the watcher's thread when events are waiting, before they are read, so that a test can have
    /// several changes read together, as a busy computer reads them.
    /// </summary>
    internal Action? BeforeReadingEvents { get; set; }

    public DirectoryTreeWatcher(
        string rootPath,
        Action<IReadOnlyList<WatcherEvent>> onEvents,
        ILogger logger,
        long expectedRootId = 0,
        FurtherNames? furtherNames = null,
        Action<string>? onUnnamable = null,
        DateTime? staleTemporariesBefore = null,
        ulong expectedFileSystemId = 0,
        bool onDemand = false,
        bool readOnly = false)
    {
        _onDemand = onDemand;
        _readOnly = readOnly;
        _expectedFileSystemId = expectedFileSystemId;
        _onUnnamable = onUnnamable;
        _staleTemporariesBefore = staleTemporariesBefore;
        _rootPath = rootPath;
        _onEvents = onEvents;
        _logger = logger;
        _expectedRootId = expectedRootId;
        _furtherNames = furtherNames ?? new FurtherNames();
        _furtherNames.ExpectScan();
    }

    /// <summary>
    /// Completes when the whole tree is being watched (right after the first <see cref="WatcherChange.Skipped"/>
    /// has been reported), or fails if watching could not be set up.
    /// </summary>
    public Task Ready => _ready.Task;

    /// <summary>Number of folders being watched. For diagnostics and tests.</summary>
    public int WatchedDirectoryCount => _directories.Count;

    /// <summary>
    /// Whether a newly created file is held back just now (see the remarks). Goes up as soon as one is held, and down
    /// only once the batch that reports it has been handed on. Asked from any thread.
    /// </summary>
    public bool HoldsNewFiles => Volatile.Read(ref _newFilesHeld) > 0;

    private int _newFilesHeld;

    /// <summary>
    /// Why watching failed (see <see cref="WatcherChange.Failed"/>): the error number, or 0 for another cause. Set
    /// before the failure is reported.
    /// </summary>
    public int FailureErrno { get; private set; }

    /// <summary>Watching failed after it had started; set before the failure is reported.</summary>
    public bool HasFailed
    {
        get => Volatile.Read(ref _hasFailed);
        private set => Volatile.Write(ref _hasFailed, value);
    }

    private bool _hasFailed;

    /// <summary>Watching ended because the folder is no longer at its path; set before the events that say so are handed on.</summary>
    public bool RootIsGone { get; private set; }

    /// <summary>For tests: an error number to fail with once the tree has been read, by root path; null for none.</summary>
    internal static Func<string, int?>? FailAfterScan { get; set; }

    /// <summary>
    /// For tests, by root path: run on the watcher's thread once its first look over the tree is done, before the engine
    /// is told of it: the moment until which the engine's records are those of its last run can be held open.
    /// </summary>
    internal static System.Collections.Concurrent.ConcurrentDictionary<string, Action> HoldAfterScan { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Starts watching. Returns as soon as the root folder is being watched; the rest of the tree is
    /// read in the background, and <see cref="WatcherChange.Skipped"/> is reported once all of it is covered.
    /// </summary>
    /// <exception cref="LinuxIoException">The root cannot be watched: missing, unsupported file system, or a system limit.</exception>
    public void Start()
    {
        if (_thread is not null)
        {
            throw new InvalidOperationException("The watcher has already been started.");
        }

        Libc.EnsureSupportedPlatform();

        try
        {
            var fanotifyFd = Libc.FanotifyInit(
                Libc.FAN_CLOEXEC | Libc.FAN_NONBLOCK | Libc.FAN_REPORT_FID | Libc.FAN_REPORT_DIR_FID | Libc.FAN_REPORT_NAME | Libc.FAN_REPORT_TARGET_FID,
                Libc.O_RDONLY | Libc.O_CLOEXEC);

            if (fanotifyFd < 0)
            {
                throw new LinuxIoException(Marshal.GetLastPInvokeError(), "fanotify_init");
            }

            _fanotify = new SafeFd(fanotifyFd);

            var wakeFd = Libc.EventFd(0, EventFdCloseOnExec | EventFdNonBlocking);
            if (wakeFd < 0)
            {
                throw new LinuxIoException(Marshal.GetLastPInvokeError(), "eventfd");
            }

            _wake = new SafeFd(wakeFd);

            // The root is the one place where a symbolic link is followed: it is the folder the user chose.
            var rootFd = LinuxFs.Open(Libc.AT_FDCWD, _rootPath, Libc.O_PATH | Libc.O_DIRECTORY, "open");
            try
            {
                var stat = LinuxFs.Describe(rootFd);
                var fileSystemId = LinuxFs.GetFileSystemId(rootFd);
                if ((_expectedRootId != 0 && stat.Id != _expectedRootId) || (_expectedFileSystemId != 0 && fileSystemId != _expectedFileSystemId))
                {
                    throw new LinuxIoException(Libc.ESTALE, "watch");
                }

                _rootFileSystemId = fileSystemId;

                var fileSystemType = LinuxFs.GetFileSystemType(rootFd, out _);
                if (!SupportedFileSystem.IsSupported(fileSystemType))
                {
                    throw new LinuxIoException(Libc.EOPNOTSUPP, "watch");
                }

                _device = stat.Device;
                _root = new WatchedDirectory(stat.Id, parentId: 0, name: string.Empty, rootFd, _fileNames);
            }
            catch
            {
                rootFd.Dispose();
                throw;
            }

            _directories[_root.Id] = _root;
            Mark(_root, DirectoryMask | RootOnlyMask);
        }
        catch
        {
            CloseEverything();
            throw;
        }

        _thread = new Thread(Run) { IsBackground = true, Name = "dadrive-watcher" };
        _thread.Start();
    }

    /// <summary>
    /// Stops watching. No event is reported after this returns. Returns within a few seconds even if the
    /// watching thread is stuck in a system call; such a thread is let go of and whatever it does later is ignored.
    /// </summary>
    public void Stop()
    {
        var thread = _thread;
        if (thread is null || _stopping)
        {
            return;
        }

        _stopping = true;
        _ready.TrySetCanceled();
        _furtherNames.ScanFinished();

        var wake = _wake;
        if (wake is not null)
        {
            ulong one = 1;
            _ = Libc.Write(wake.Value, (byte*)&one, sizeof(ulong));
        }

        if (thread == Thread.CurrentThread)
        {
            // Stopped from inside an event callback: the thread sees the flag and ends on its own.
            return;
        }

        if (thread.Join(StopTimeout))
        {
            CloseEverything();
        }
        else
        {
            // Its descriptors stay open: closing them under a thread that may still use them could make it
            // act on an unrelated file that got the same number.
            _logger.LogWarning("The folder watcher did not stop in time and was abandoned");
        }
    }

    public void Dispose()
    {
        Stop();
    }

    private static bool IsFatal(int errno)
    {
        // Out of descriptors, memory or fanotify marks: the tree cannot be covered, so watching fails as a whole.
        return errno is Libc.EMFILE or Libc.ENFILE or Libc.ENOMEM or Libc.ENOSPC;
    }

    private void Run()
    {
        try
        {
            ScanWholeTree();
            if (HoldAfterScan.TryGetValue(_rootPath, out var hold))
            {
                hold();
            }

            if (_stopping)
            {
                _furtherNames.ScanFinished();

                return;
            }

            if (FailAfterScan?.Invoke(_rootPath) is { } injected)
            {
                throw new LinuxIoException(injected, "fanotify_mark");
            }

            Emit(new WatcherEvent(WatcherChange.Skipped));
            Flush();

            // Only once the engine has been told to read the folder again: whoever waits for the scan (an item's
            // state, for one) finds the engine's records known to be of an earlier run from then on, never in between.
            _furtherNames.ScanFinished();
            _ready.TrySetResult();

            Loop();
        }
        catch (Exception ex)
        {
            if (_stopping)
            {
                return;
            }

            _logger.LogError("The folder watcher failed: {ExceptionType} {ErrorCode}", ex.GetType().Name, (ex as LinuxIoException)?.Errno);
            FailureErrno = (ex as LinuxIoException)?.Errno ?? 0;
            HasFailed = true;
            _furtherNames.ScanFinished();
            _ready.TrySetException(ex);
            _batch.Clear();
            Emit(new WatcherEvent(WatcherChange.Failed));
            Flush();
        }
    }

    private void Loop()
    {
        var buffer = (byte*)NativeMemory.Alloc(ReadBufferSize);
        try
        {
            var fds = stackalloc Libc.PollFd[2];
            _lastRootCheck = Stopwatch.GetTimestamp();

            while (!_stopping)
            {
                fds[0] = new Libc.PollFd { Fd = _fanotify!.Value, Events = Libc.POLLIN };
                fds[1] = new Libc.PollFd { Fd = _wake!.Value, Events = Libc.POLLIN };

                var timeout = _newFiles.Count > 0 || _backupSaves.Count > 0 ? (int)(NewFileQuietTime.TotalMilliseconds / 4)
                    : _recentChanges.Count > 0 ? (int)(ChangeInterval.TotalMilliseconds / 2)
                    : (int)RootCheckInterval.TotalMilliseconds;
                var result = Libc.Poll(fds, 2, timeout);
                if (result < 0)
                {
                    var errno = Marshal.GetLastPInvokeError();
                    if (errno == Libc.EINTR)
                    {
                        continue;
                    }

                    throw new LinuxIoException(errno, "poll");
                }

                if (_stopping)
                {
                    return;
                }

                if (result > 0 && (fds[0].ReturnedEvents & Libc.POLLIN) != 0)
                {
                    BeforeReadingEvents?.Invoke();
                    if (!ReadEvents(buffer))
                    {
                        return;
                    }
                }

                ReportSettledNewFiles();
                ReportSettledBackupSaves();
                FlushTrailingChanges();
                Flush();
                Volatile.Write(ref _newFilesHeld, _newFiles.Count + _backupSaves.Count);

                if (Stopwatch.GetElapsedTime(_lastRootCheck) >= RootCheckInterval && !CheckRootIsInPlace())
                {
                    return;
                }
            }
        }
        finally
        {
            NativeMemory.Free(buffer);
        }
    }

    /// <returns>False when watching has ended (the root is gone).</returns>
    private bool ReadEvents(byte* buffer)
    {
        while (!_stopping)
        {
            var length = (int)Libc.Read(_fanotify!.Value, buffer, ReadBufferSize);
            if (length < 0)
            {
                var errno = Marshal.GetLastPInvokeError();
                if (errno == Libc.EAGAIN)
                {
                    return true;
                }

                if (errno == Libc.EINTR)
                {
                    continue;
                }

                throw new LinuxIoException(errno, "read");
            }

            if (length == 0)
            {
                return true;
            }

            const int metadataSize = 24;
            var offset = 0;
            while (offset + metadataSize <= length)
            {
                var metadata = buffer + offset;
                var eventLength = (int)*(uint*)metadata;
                if (eventLength < metadataSize || offset + eventLength > length)
                {
                    break;
                }

                if (metadata[4] != Libc.FANOTIFY_METADATA_VERSION)
                {
                    throw new LinuxIoException(Libc.EINVAL, "fanotify version");
                }

                var eventFd = *(int*)(metadata + 16);
                if (eventFd >= 0)
                {
                    Libc.Close(eventFd);
                }

                var raw = ParseEvent(metadata, eventLength);
                if (!Process(raw))
                {
                    return false;
                }

                offset += eventLength;
            }

            Flush();
        }

        return true;
    }

    private static RawEvent ParseEvent(byte* metadata, int eventLength)
    {
        const int infoHeaderSize = 4;
        const int handleOffset = 12; // after the info header and the 8-byte file system ID
        const int handleHeaderSize = 8;

        var raw = new RawEvent { Mask = *(ulong*)(metadata + 8) };
        var position = (int)*(ushort*)(metadata + 6);

        while (position + infoHeaderSize <= eventLength)
        {
            var info = metadata + position;
            var infoType = info[0];
            var infoLength = (int)*(ushort*)(info + 2);
            if (infoLength < infoHeaderSize || position + infoLength > eventLength)
            {
                break;
            }

            if (infoType is Libc.FAN_EVENT_INFO_TYPE_FID or Libc.FAN_EVENT_INFO_TYPE_DFID or Libc.FAN_EVENT_INFO_TYPE_DFID_NAME
                    or Libc.FAN_EVENT_INFO_TYPE_OLD_DFID_NAME or Libc.FAN_EVENT_INFO_TYPE_NEW_DFID_NAME
                && infoLength >= handleOffset + handleHeaderSize)
            {
                var handleBytes = (int)*(uint*)(info + handleOffset);
                var handleType = *(int*)(info + handleOffset + 4);
                var handleEnd = handleOffset + handleHeaderSize + handleBytes;

                if (handleEnd <= infoLength && FileId.TryFromHandle(handleType, new ReadOnlySpan<byte>(info + handleOffset + handleHeaderSize, handleBytes), out var id))
                {
                    string? name = null;
                    if (infoType is not (Libc.FAN_EVENT_INFO_TYPE_FID or Libc.FAN_EVENT_INFO_TYPE_DFID))
                    {
                        var nameBytes = new ReadOnlySpan<byte>(info + handleEnd, infoLength - handleEnd);
                        var terminator = nameBytes.IndexOf((byte)0);
                        if (terminator > 0)
                        {
                            try
                            {
                                name = LinuxFs.DecodeName(nameBytes[..terminator]);
                            }
                            catch (ArgumentException)
                            {
                                // A name that is not valid UTF-8: the entry is treated as not being there, and the
                                // folder it is in is told of, so that the user can be.
                                if (raw.UnnamableIn == 0)
                                {
                                    raw.UnnamableIn = id;
                                }
                                else
                                {
                                    raw.UnnamableInOther = id;
                                }
                            }
                        }
                    }

                    switch (infoType)
                    {
                        case Libc.FAN_EVENT_INFO_TYPE_FID:
                            raw.TargetId = id;
                            break;
                        case Libc.FAN_EVENT_INFO_TYPE_DFID_NAME:
                            raw.Directory = new Location(id, name);
                            break;
                        case Libc.FAN_EVENT_INFO_TYPE_OLD_DFID_NAME:
                            raw.OldLocation = new Location(id, name);
                            break;
                        case Libc.FAN_EVENT_INFO_TYPE_NEW_DFID_NAME:
                            raw.NewLocation = new Location(id, name);
                            break;
                    }
                }
            }

            position += infoLength;
        }

        return raw;
    }

    /// <returns>False when watching has ended (the root is gone).</returns>
    private bool Process(RawEvent raw)
    {
        if ((raw.Mask & Libc.FAN_Q_OVERFLOW) != 0)
        {
            _logger.LogWarning("The kernel dropped file change events; reading the folder tree again");
            Resync();

            return true;
        }

        if ((raw.Mask & RootOnlyMask) != 0)
        {
            // Only the root is marked for these: it was renamed, moved or deleted.
            return CheckRootIsInPlace();
        }

        if (raw.UnnamableIn != 0)
        {
            _unnamableIn.Add(raw.UnnamableIn);
            if (raw.UnnamableInOther != 0)
            {
                _unnamableIn.Add(raw.UnnamableInOther);
            }
        }

        if (raw.TargetId == 0)
        {
            return true;
        }

        var isDirectory = (raw.Mask & Libc.FAN_ONDIR) != 0;

        if ((raw.Mask & Libc.FAN_RENAME) != 0)
        {
            // A file renamed to its backup name, and renamed again: it was not a save; what it was is reported first.
            ReportBackupSave(raw.TargetId);

            var oldDirectory = Find(raw.OldLocation);
            var newDirectory = Find(raw.NewLocation);
            if (!isDirectory)
            {
                // A download given its final name, say: what its folder leaves out as a temporary file has changed.
                if (oldDirectory is not null && SkippedEntries.IsUsersTemporary(raw.OldLocation.Name!, isFolder: false))
                {
                    _unnamableIn.Add(oldDirectory.Id);
                }

                if (newDirectory is not null && SkippedEntries.IsUsersTemporary(raw.NewLocation.Name!, isFolder: false))
                {
                    _unnamableIn.Add(newDirectory.Id);
                }
            }

            string? oldPath = null;
            var knownAtOldPlace = false;

            if (oldDirectory is not null && IsFurtherName(oldDirectory, raw.OldLocation.Name!, raw.TargetId))
            {
                _furtherNames.Remove(oldDirectory.Id, raw.OldLocation.Name!);
                if (newDirectory is not null)
                {
                    Displace(newDirectory, raw.NewLocation.Name!, raw.TargetId);
                    _furtherNames.Add(newDirectory.Id, raw.NewLocation.Name!, raw.TargetId);
                }

                return true;
            }

            if (oldDirectory is not null)
            {
                var oldName = raw.OldLocation.Name!;
                oldPath = RelativePath(oldDirectory, oldName);

                if (newDirectory is null)
                {
                    Depart(oldDirectory, oldName, raw.TargetId, isDirectory);
                }
                else if (oldDirectory.Children.TryGetValue(oldName, out var child) && child.Id == raw.TargetId)
                {
                    knownAtOldPlace = true;
                    oldDirectory.Children.Remove(oldName);
                    _touchedDirectories.Add(oldDirectory.Id);
                }
            }

            if (newDirectory is not null)
            {
                // Something that was never reported has nowhere to have moved from: it appears under its new name.
                // That is a new file still being held back, or one renamed so soon after its creation that it
                // was already gone from its first name when the watcher came to look at it.
                var heldBack = _newFiles.Remove(raw.TargetId);
                var moved = knownAtOldPlace && !heldBack;

                // The file may be gone from its backup name already: vim removes it within a millisecond or two, and a busy
                // computer reads the rename only after that. The event names the file, so it is still known for the one.
                if (moved && !isDirectory && newDirectory == oldDirectory && IsBackupName(raw.NewLocation.Name!, raw.OldLocation.Name!)
                    && (!TryDescribe(newDirectory, raw.NewLocation.Name!, out var backup) || (backup.Id == raw.TargetId && backup.Kind == NodeKind.File)))
                {
                    // Not reported yet: it may be an editor saving the file (see BackupSave).
                    Displace(newDirectory, raw.NewLocation.Name!, raw.TargetId);
                    newDirectory.Children[raw.NewLocation.Name!] = new Child(raw.TargetId, IsDirectory: false);
                    _backupSaves[raw.TargetId] = new BackupSave(newDirectory.Id, raw.OldLocation.Name!, raw.NewLocation.Name!, Stopwatch.GetTimestamp(), Removed: false);
                    _touchedDirectories.Add(newDirectory.Id);

                    return true;
                }

                Arrive(
                    newDirectory,
                    raw.NewLocation.Name!,
                    raw.TargetId,
                    isDirectory,
                    moved ? WatcherChange.Moved : WatcherChange.CreatedOrMovedTo,
                    moved ? oldPath : null,
                    knownStat: null);
            }

            return true;
        }

        var directory = Find(raw.Directory);
        if (directory is null)
        {
            return true;
        }

        var name = raw.Directory.Name!;
        var present = TryDescribe(directory, name, out var stat) && stat.Id == raw.TargetId && (stat.Kind == NodeKind.Directory) == isDirectory;
        if ((!present && !directory.Children.TryGetValue(name, out _)) || (!isDirectory && SkippedEntries.IsUsersTemporary(name, isFolder: false)))
        {
            // Something that takes no part in sync came or went: a folder that is another file system (a btrfs
            // subvolume made or removed here) or may not be read, a link or special file, a file with a temporary
            // file's name. What the folder leaves out has changed, and is counted again.
            _unnamableIn.Add(directory.Id);
        }

        if (present)
        {
            // Written to under its backup name: not a save; reported as the rename it was first. (The rename itself changes
            // its attributes, which is no reason.)
            if (_backupSaves.ContainsKey(raw.TargetId) && (raw.Mask & ContentMask & ~Libc.FAN_ATTRIB) != 0)
            {
                ReportBackupSave(raw.TargetId);
            }

            var known = directory.Children.TryGetValue(name, out var child) && child.Id == raw.TargetId;

            if (!isDirectory && IsFurtherName(directory, name, raw.TargetId))
            {
                // A change made through a further name is reported under the file's own.
                if ((raw.Mask & ContentMask) != 0 && OwnNameOf(raw.TargetId, directory, name) is { } own)
                {
                    Change(own.Directory, own.Name, raw.TargetId, stat, final: (raw.Mask & (Libc.FAN_CLOSE_WRITE | Libc.FAN_ATTRIB)) != 0, closed: (raw.Mask & Libc.FAN_CLOSE_WRITE) != 0);
                }
            }
            else if (_newFiles.TryGetValue(raw.TargetId, out var newFile))
            {
                // Still being held back: note that it is still being worked on, under the name it was last given. A save
                // may give it a second name and then take away the first (as git does), so a new name is noted too.
                if (!known && (raw.Mask & Libc.FAN_CREATE) != 0)
                {
                    directory.Children[name] = new Child(raw.TargetId, IsDirectory: false);
                }

                _newFiles[raw.TargetId] = newFile with { DirectoryId = directory.Id, Name = name, LastActivity = Stopwatch.GetTimestamp() };
            }
            else if (!isDirectory && !known && stat.LinkCount > 1 && OwnNameOf(raw.TargetId, directory, name) is { } ownName)
            {
                // Another name for a file already known (a hard link): not a new file, and not a move.
                _furtherNames.Add(directory.Id, name, raw.TargetId);
                _furtherNames.SetOwn(raw.TargetId, ownName.Directory.Id, ownName.Name);
            }
            else if (!isDirectory && !known && (raw.Mask & Libc.FAN_CREATE) != 0)
            {
                HoldNewFile(directory, name, raw.TargetId);
            }
            else if ((raw.Mask & Libc.FAN_CREATE) != 0 || !known)
            {
                Arrive(directory, name, raw.TargetId, isDirectory, WatcherChange.CreatedOrMovedTo, oldPath: null, stat);
            }
            else if (!isDirectory && (raw.Mask & ContentMask) != 0)
            {
                Change(directory, name, raw.TargetId, stat, final: (raw.Mask & (Libc.FAN_CLOSE_WRITE | Libc.FAN_ATTRIB)) != 0, closed: (raw.Mask & Libc.FAN_CLOSE_WRITE) != 0);
            }
            else if (isDirectory && (raw.Mask & Libc.FAN_ATTRIB) != 0)
            {
                _touchedDirectories.Add(raw.TargetId);
            }
        }
        else if ((raw.Mask & Libc.FAN_DELETE) != 0)
        {
            Depart(directory, name, raw.TargetId, isDirectory);
        }

        // Otherwise the entry is already gone or replaced again, and a later event says what happened to it.
        return true;
    }

    private WatchedDirectory? Find(Location location)
    {
        return location.Name is not null && location.Name != "." ? _directories.GetValueOrDefault(location.DirectoryId) : null;
    }

    /// <summary>Something is now at <paramref name="name"/> in <paramref name="directory"/>.</summary>
    private void Arrive(WatchedDirectory directory, string name, long id, bool isDirectory, WatcherChange change, string? oldPath, NodeStat? knownStat)
    {
        Displace(directory, name, id);

        NodeStat stat;
        if (knownStat is not null)
        {
            stat = knownStat.Value;
        }
        else if (!TryDescribe(directory, name, out stat))
        {
            // Already gone; a later event says what happened to it.
            return;
        }
        else if (stat.Id != id || (stat.Kind == NodeKind.Directory) != isDirectory)
        {
            // Replaced again. A later event says what took its place, but none may say what became of this one: the
            // kernel does not report the file a rename replaces, and this one never came into the picture, from which
            // that is told otherwise (see Displace). So it is said here that it is no longer under this name. Most such
            // files were never reported and the listener knows nothing of them; but one the listener put here itself (a
            // download given its name) it does know, and it went on taking the file for there: what was saved in its
            // place the moment it landed was never uploaded, and the folder said it was up to date (found on a loaded
            // test machine, 15 December 2026). Should it have been renamed away first, its new name is reported next,
            // and the two make a move, as for any item that leaves one place and is found in another.
            if (!isDirectory && stat.Id != id && FurtherNameOf(id) is null)
            {
                Emit(new WatcherEvent(WatcherChange.DeletedOrMovedFrom, id, directory.Id, name, IsDirectory: false, Path: RelativePath(directory, name)));
            }

            return;
        }

        directory.Children[name] = new Child(id, isDirectory);
        _recentChanges.Remove(id);
        _touchedDirectories.Add(directory.Id);

        if (!isDirectory && (_furtherNames.OwnOf(id) is not null || _furtherNames.Of(id).Count > 0))
        {
            // Synced under this name now (renamed, or a further name took over): kept so after a restart too.
            _furtherNames.SetOwn(id, directory.Id, name);
        }

        if (isDirectory)
        {
            BeforeTakingUpFolder?.Invoke(RelativePath(directory, name));
            var adopted = Adopt(directory, name, id);
            if (adopted is not null)
            {
                ScanTree(adopted);
                if (change == WatcherChange.CreatedOrMovedTo)
                {
                    HoldFilesJustWritten(adopted);
                }

                // Its time as it is once it is watched: what was made in it before that (a folder made with what is in
                // it, as by "mkdir -p") is found by the scan, but changed the folder's time unreported. The engine kept
                // the time from before, and its removal of the folder later failed on it, to be tried again only a
                // minute or more later (found by ChangeRecordsAcrossFoldersSyncTests, 2026-12-05).
                if (TryDescribe(directory, name, out var watched) && watched.Id == id)
                {
                    stat = watched;
                }
            }
        }

        Emit(new WatcherEvent(change, id, directory.Id, name, isDirectory, stat.Size, stat.LastWriteTimeUtc, RelativePath(directory, name), oldPath, Placeholder: stat.Placeholder, Marks: stat.Marks));
    }

    /// <summary>What was at <paramref name="name"/> in <paramref name="directory"/> is no longer there.</summary>
    private void Depart(WatchedDirectory directory, string name, long id, bool isDirectory)
    {
        if (!isDirectory && _backupSaves.TryGetValue(id, out var backup) && backup.DirectoryId == directory.Id && backup.BackupName == name)
        {
            // The file renamed to its backup name is removed: an editor's save, reported with the new file (see BackupSave).
            if (directory.Children.TryGetValue(name, out var renamed) && renamed.Id == id)
            {
                directory.Children.Remove(name);
            }

            _backupSaves[id] = backup with { Removed = true };

            return;
        }

        if (!isDirectory && IsFurtherName(directory, name, id))
        {
            // A further name went; the file is still there under its own.
            _furtherNames.Remove(directory.Id, name);

            return;
        }

        if (directory.Children.TryGetValue(name, out var child) && child.Id == id)
        {
            directory.Children.Remove(name);
        }

        _recentChanges.Remove(id);
        _touchedDirectories.Add(directory.Id);

        if (_newFiles.TryGetValue(id, out var held))
        {
            if (held.DirectoryId == directory.Id && held.Name == name)
            {
                // The name it was held under went. Saved by "link, then unlink", it is still there under another.
                if (OwnNameOf(id, directory, name) is { } other)
                {
                    _newFiles[id] = held with { DirectoryId = other.Directory.Id, Name = other.Name };
                }
                else
                {
                    // It came and went without ever being reported.
                    _newFiles.Remove(id);
                }
            }

            // Nothing about it was reported yet, under any name.
            return;
        }

        if (!isDirectory && FurtherNameOf(id) is { } further)
        {
            // Its own name went but the file lives on under a further one: for the engine, it moved there.
            _furtherNames.Remove(further.Directory.Id, further.Name);
            Arrive(further.Directory, further.Name, id, isDirectory: false, WatcherChange.Moved, RelativePath(directory, name), knownStat: null);

            return;
        }

        if (isDirectory && TrackedAt(id, directory, name) is { } now)
        {
            // Moved within the tree, and already found at its new place: a move from where it was, not a departure. A
            // departure was taken for a removal seen here, and for a day the Drive folder's removal skipped its hold.
            var time = TryDescribe(now.Parent, now.Name, out var stat) && stat.Id == id ? stat.LastWriteTimeUtc : default;
            Emit(new WatcherEvent(WatcherChange.Moved, id, now.Parent.Id, now.Name, IsDirectory: true, LastWriteTimeUtc: time, Path: RelativePath(now.Parent, now.Name), OldPath: RelativePath(directory, name)));

            return;
        }

        if (isDirectory)
        {
            KeepFilesWithNamesOutside(id);
            Forget(id);
        }

        Emit(new WatcherEvent(WatcherChange.DeletedOrMovedFrom, id, directory.Id, name, isDirectory, Path: RelativePath(directory, name)));
    }

    /// <summary>
    /// Where a folder that left one place is tracked by now, if elsewhere: a reading of that other folder came across it
    /// there before the event of its move was read. It has moved within the tree, and goes on being watched.
    /// </summary>
    /// <remarks>
    /// The kernel tells where a renamed item went only if the folder it went into was being watched when it moved. A
    /// folder moved into one made a moment before ("mkdir new &amp;&amp; mv old new/", a file manager's "new folder with
    /// selection"), or into one a first reading had not reached yet, is reported as having left and no more. By then
    /// the reading of the new folder has found it and taken it over; forgetting it at this point took its marks away,
    /// and nothing that happened in it was reported again until a restart: what was written there was not synced.
    /// </remarks>
    private (WatchedDirectory Parent, string Name)? TrackedAt(long id, WatchedDirectory leftFrom, string leftName) =>
        _directories.TryGetValue(id, out var tracked)
        && (tracked.ParentId != leftFrom.Id || !string.Equals(tracked.Name, leftName, StringComparison.Ordinal))
        && _directories.TryGetValue(tracked.ParentId, out var parent)
        && parent.Children.TryGetValue(tracked.Name, out var there)
        && there.Id == id
            ? (parent, tracked.Name)
            : null;

    private void ForgetFurtherNamesIn(long directoryId) => _furtherNames.RemoveIn(directoryId);

    private bool IsFurtherName(WatchedDirectory directory, string name, long id) => _furtherNames.Contains(directory.Id, name, id);

    /// <summary>
    /// Another name the file <paramref name="id"/> is known under (not a further name), other than the one given, that
    /// is still there; null if none. Looks through everything watched, so it is asked only for files with more than one
    /// name, or one held back whose name went.
    /// </summary>
    private (WatchedDirectory Directory, string Name)? OwnNameOf(long id, WatchedDirectory exceptDirectory, string exceptName)
    {
        if (!_fileNames.TryGetValue(id, out var names))
        {
            return null;
        }

        foreach (var (directory, name) in names)
        {
            if (!(directory == exceptDirectory && name == exceptName)
                && _directories.TryGetValue(directory.Id, out var watched) && watched == directory
                && TryDescribe(directory, name, out var stat) && stat.Id == id)
            {
                return (directory, name);
            }
        }

        return null;
    }

    /// <summary>A further name of the file <paramref name="id"/> that is still there; null if none.</summary>
    private (WatchedDirectory Directory, string Name)? FurtherNameOf(long id)
    {
        foreach (var (directoryId, name) in _furtherNames.Of(id))
        {
            if (_directories.TryGetValue(directoryId, out var directory) && TryDescribe(directory, name, out var stat) && stat.Id == id)
            {
                return (directory, name);
            }
        }

        return null;
    }

    /// <summary>
    /// Whatever was at <paramref name="name"/> before <paramref name="id"/> took it is gone. The kernel does
    /// not report the file a rename replaces, so this is where it gets reported.
    /// </summary>
    private void Displace(WatchedDirectory directory, string name, long id)
    {
        if (!directory.Children.TryGetValue(name, out var previous) || previous.Id == id)
        {
            return;
        }

        directory.Children.Remove(name);
        _recentChanges.Remove(previous.Id);

        if (_newFiles.Remove(previous.Id))
        {
            return;
        }

        if (!previous.IsDirectory && FurtherNameOf(previous.Id) is { } further)
        {
            // Replaced here, but the file lives on under a further name: for the engine, it moved there.
            _furtherNames.Remove(further.Directory.Id, further.Name);
            Arrive(further.Directory, further.Name, previous.Id, isDirectory: false, WatcherChange.Moved, RelativePath(directory, name), knownStat: null);

            return;
        }

        if (previous.IsDirectory)
        {
            KeepFilesWithNamesOutside(previous.Id);
            Forget(previous.Id);
        }

        Emit(new WatcherEvent(WatcherChange.DeletedOrMovedFrom, previous.Id, directory.Id, name, previous.IsDirectory, Path: RelativePath(directory, name)));
    }

    /// <summary>
    /// A folder is leaving whole (removed, moved out, or replaced). A file in it that has a further name outside it lives
    /// on there: for the engine, it moved there, before the folder goes.
    /// </summary>
    private void KeepFilesWithNamesOutside(long directoryId)
    {
        var inside = new HashSet<long>();
        var pending = new Stack<long>([directoryId]);
        var files = new List<(WatchedDirectory Directory, string Name, long Id)>();
        while (pending.TryPop(out var id))
        {
            if (!inside.Add(id) || !_directories.TryGetValue(id, out var directory))
            {
                continue;
            }

            foreach (var (name, child) in directory.Children)
            {
                if (child.IsDirectory)
                {
                    pending.Push(child.Id);
                }
                else
                {
                    files.Add((directory, name, child.Id));
                }
            }
        }

        foreach (var (directory, name, id) in files)
        {
            foreach (var (furtherDirectoryId, furtherName) in _furtherNames.Of(id))
            {
                if (!inside.Contains(furtherDirectoryId) && _directories.TryGetValue(furtherDirectoryId, out var furtherDirectory)
                    && TryDescribe(furtherDirectory, furtherName, out var stat) && stat.Id == id)
                {
                    _furtherNames.Remove(furtherDirectoryId, furtherName);
                    directory.Children.Remove(name);
                    Arrive(furtherDirectory, furtherName, id, isDirectory: false, WatcherChange.Moved, RelativePath(directory, name), knownStat: stat);

                    break;
                }
            }
        }
    }

    /// <summary>
    /// The files in a folder that has just appeared, and below it, written a moment ago: held back as new, as one made in
    /// a folder already watched is, and told of once, as they are once left alone. Found by reading the new folder and
    /// told of only as they were written on after, such a file came to the engine half written, as a change, and the time
    /// the copy gave it a moment later as another: the engine took it for a file of its own, and kept it twice beside the
    /// Drive's file of its name (live, 2026-12-05).
    /// </summary>
    /// <remarks>
    /// "A moment ago" is by the time each file's status last changed (which no program sets back), against the new
    /// folder's: a folder moved in whole was given its time by the move, after every file in it, and its files are left to
    /// the engine's reading of the folder, as before; a file a copy is writing changed after the folder last did.
    /// </remarks>
    private void HoldFilesJustWritten(WatchedDirectory top)
    {
        var now = DateTime.UtcNow;
        DateTime arrived;
        try
        {
            if (LinuxFs.StatusChangedUtc(top.Fd) is not { } changed)
            {
                return;
            }

            arrived = changed;
        }
        catch (LinuxIoException ex) when (!IsFatal(ex.Errno))
        {
            return;
        }

        var pending = new Stack<WatchedDirectory>([top]);
        while (pending.TryPop(out var directory))
        {
            foreach (var (name, child) in directory.Children.ToList())
            {
                if (child.IsDirectory)
                {
                    if (_directories.TryGetValue(child.Id, out var inner))
                    {
                        pending.Push(inner);
                    }

                    continue;
                }

                if (_newFiles.ContainsKey(child.Id) || IsFurtherName(directory, name, child.Id))
                {
                    continue;
                }

                try
                {
                    using var file = LinuxFs.OpenPath(directory.Fd.Value, name);
                    if (LinuxFs.StatusChangedUtc(file) is { } changed && changed >= arrived && now - changed < NewFileMaxHoldTime)
                    {
                        HoldNewFile(directory, name, child.Id);
                    }
                }
                catch (LinuxIoException ex) when (!IsFatal(ex.Errno))
                {
                    // Gone again: a later event says so.
                }
            }
        }
    }

    /// <summary>Takes note of a newly created file without reporting it yet.</summary>
    private void HoldNewFile(WatchedDirectory directory, string name, long id)
    {
        Displace(directory, name, id);

        var now = Stopwatch.GetTimestamp();
        directory.Children[name] = new Child(id, IsDirectory: false);
        _newFiles[id] = new NewFile(directory.Id, name, FirstSeen: now, LastActivity: now);
        Volatile.Write(ref _newFilesHeld, _newFiles.Count + _backupSaves.Count);
        _touchedDirectories.Add(directory.Id);
    }

    private void ReportSettledNewFiles()
    {
        if (_newFiles.Count == 0)
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        List<long>? settled = null;

        foreach (var (id, newFile) in _newFiles)
        {
            if (Stopwatch.GetElapsedTime(newFile.LastActivity, now) >= NewFileQuietTime || Stopwatch.GetElapsedTime(newFile.FirstSeen, now) >= NewFileMaxHoldTime)
            {
                (settled ??= []).Add(id);
            }
        }

        if (settled is null)
        {
            return;
        }

        foreach (var id in settled)
        {
            _newFiles.Remove(id, out var newFile);

            if (_directories.TryGetValue(newFile.DirectoryId, out var directory)
                && TryDescribe(directory, newFile.Name, out var stat)
                && stat.Id == id
                && stat.Kind == NodeKind.File)
            {
                // Given more names while it was held back: it is reported under one, and the others are further names,
                // so that taking one away later is not taken for removing the file.
                foreach (var (other, otherName) in _fileNames.GetValueOrDefault(id)?.ToList() ?? [])
                {
                    if (!(other == directory && otherName == newFile.Name))
                    {
                        other.Children.Remove(otherName);
                        _furtherNames.Add(other.Id, otherName, id);
                        _furtherNames.SetOwn(id, directory.Id, newFile.Name);
                    }
                }

                // A file renamed to its backup name for this one's sake is reported first: the engine then takes this file
                // for the old one, edited, when that was removed (see BackupSave).
                foreach (var (backupId, _) in _backupSaves.Where(b => b.Value.DirectoryId == directory.Id && b.Value.Name == newFile.Name).ToList())
                {
                    ReportBackupSave(backupId);
                }

                Emit(new WatcherEvent(WatcherChange.CreatedOrMovedTo, id, directory.Id, newFile.Name, IsDirectory: false, stat.Size, stat.LastWriteTimeUtc, RelativePath(directory, newFile.Name), Placeholder: stat.Placeholder, Marks: stat.Marks));
            }
        }
    }

    /// <summary>
    /// A file renamed to its own name with "~" behind it, not reported yet. vim saves a file so by default: it renames
    /// it to "name~", writes a new file under its name, and removes "name~". Reported as it happened, that is a rename
    /// to "name~", a new file and a removal: on the Drive each save began a new file with no history, its old versions
    /// went to the trash as a file of their own, and every other computer got a copy in its Trash (sync-failure review
    /// of 6 December, item 24). Held a moment, it is reported as what the save did: the file went from its name (when
    /// "name~" was removed), and a new one came there, which Proton's engine takes for the old file edited, as it does
    /// for a save through a temporary name. Kept (as emacs keeps its first backup of a session), or renamed so by hand
    /// with no new file after it, it is reported as the rename it was.
    /// </summary>
    private sealed record BackupSave(long DirectoryId, string Name, string BackupName, long Since, bool Removed);

    /// <summary>Whether <paramref name="backup"/> is <paramref name="name"/> with "~" behind it.</summary>
    internal static bool IsBackupName(string backup, string name) =>
        backup.Length == name.Length + 1 && backup[^1] == '~' && backup.StartsWith(name, StringComparison.Ordinal);

    /// <summary>Reports a held rename to a backup name: as the file gone from its name, if removed since; else as the rename.</summary>
    private void ReportBackupSave(long id)
    {
        if (!_backupSaves.Remove(id, out var backup) || !_directories.TryGetValue(backup.DirectoryId, out var directory))
        {
            return;
        }

        Volatile.Write(ref _newFilesHeld, _newFiles.Count + _backupSaves.Count);
        if (!backup.Removed && TryDescribe(directory, backup.BackupName, out var stat) && stat.Id == id)
        {
            Emit(new WatcherEvent(WatcherChange.Moved, id, directory.Id, backup.BackupName, IsDirectory: false, stat.Size, stat.LastWriteTimeUtc, RelativePath(directory, backup.BackupName), RelativePath(directory, backup.Name), Placeholder: stat.Placeholder, Marks: stat.Marks));

            return;
        }

        if (directory.Children.TryGetValue(backup.BackupName, out var left) && left.Id == id)
        {
            directory.Children.Remove(backup.BackupName);
        }

        Emit(new WatcherEvent(WatcherChange.DeletedOrMovedFrom, id, directory.Id, backup.Name, IsDirectory: false, Path: RelativePath(directory, backup.Name)));
    }

    /// <summary>Reports the held renames to backup names whose save did not come (or whose new file is not held either).</summary>
    private void ReportSettledBackupSaves()
    {
        if (_backupSaves.Count == 0)
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        foreach (var (id, backup) in _backupSaves.ToList())
        {
            // Its new file is still held back: reported with it.
            var waitedFor = _newFiles.Values.Any(f => f.DirectoryId == backup.DirectoryId && f.Name == backup.Name);
            if (!waitedFor && Stopwatch.GetElapsedTime(backup.Since, now) >= BackupSaveWindow)
            {
                ReportBackupSave(id);
            }
        }
    }

    /// <summary>Reports the folders whose contents changed since the last batch, with their new modification time.</summary>
    private void ReportTouchedDirectories()
    {
        foreach (var id in _touchedDirectories)
        {
            if (id == _root!.Id || !_directories.TryGetValue(id, out var directory) || !_directories.TryGetValue(directory.ParentId, out var parent))
            {
                continue;
            }

            try
            {
                var stat = LinuxFs.Describe(directory.Fd);
                Emit(new WatcherEvent(WatcherChange.Changed, id, parent.Id, directory.Name, IsDirectory: true, LastWriteTimeUtc: stat.LastWriteTimeUtc, Path: RelativePath(parent, directory.Name)));
            }
            catch (LinuxIoException ex) when (!IsFatal(ex.Errno))
            {
            }
        }

        _touchedDirectories.Clear();
    }

    private void Change(WatchedDirectory directory, string name, long id, NodeStat stat, bool final, bool closed)
    {
        var now = Stopwatch.GetTimestamp();

        if (!final && _recentChanges.TryGetValue(id, out var recent) && Stopwatch.GetElapsedTime(recent.LastReported, now) < ChangeInterval)
        {
            // Still being written to: remember to report once more when it goes quiet.
            _recentChanges[id] = recent with { DirectoryId = directory.Id, Name = name, Pending = true };

            return;
        }

        _recentChanges[id] = new RecentChange(now, directory.Id, name, Pending: false);
        Emit(new WatcherEvent(WatcherChange.Changed, id, directory.Id, name, IsDirectory: false, stat.Size, stat.LastWriteTimeUtc, RelativePath(directory, name), Placeholder: stat.Placeholder, Marks: stat.Marks, Closed: closed));
    }

    private void FlushTrailingChanges()
    {
        if (_recentChanges.Count == 0)
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        List<long>? due = null;

        foreach (var (id, recent) in _recentChanges)
        {
            if (Stopwatch.GetElapsedTime(recent.LastReported, now) >= ChangeInterval)
            {
                (due ??= []).Add(id);
            }
        }

        if (due is null)
        {
            return;
        }

        foreach (var id in due)
        {
            _recentChanges.Remove(id, out var recent);

            if (recent.Pending
                && _directories.TryGetValue(recent.DirectoryId, out var directory)
                && TryDescribe(directory, recent.Name, out var stat)
                && stat.Id == id
                && stat.Kind == NodeKind.File)
            {
                _recentChanges[id] = new RecentChange(now, directory.Id, recent.Name, Pending: false);
                Emit(new WatcherEvent(WatcherChange.Changed, id, directory.Id, recent.Name, IsDirectory: false, stat.Size, stat.LastWriteTimeUtc, RelativePath(directory, recent.Name), Placeholder: stat.Placeholder, Marks: stat.Marks));
            }
        }
    }

    /// <summary>
    /// Reads the whole folder. A file with several names gets back the one it was synced under before, whichever the
    /// read came to first; then the name each such file is synced under is recorded, and saved.
    /// </summary>
    private void ScanWholeTree()
    {
        _wholeTreeScan = true;
        try
        {
            ScanTree(_root!);
        }
        finally
        {
            _wholeTreeScan = false;
        }

        var own = new Dictionary<long, (long DirectoryId, string Name)>();
        foreach (var id in _furtherNames.FilesWithFurtherNames())
        {
            if (_fileNames.TryGetValue(id, out var names) && names.Count > 0)
            {
                own[id] = (names[0].Directory.Id, names[0].Name);
            }
        }

        _furtherNames.KeepOwnOnly(own);
        _furtherNames.SaveOwnIfChanged();
    }

    /// <summary>
    /// Marks <paramref name="start"/> and every folder below it, and records what is in them. Each folder is
    /// marked before it is read, so nothing that happens in it afterwards is missed.
    /// </summary>
    private void ScanTree(WatchedDirectory start)
    {
        var pending = new Stack<WatchedDirectory>();
        pending.Push(start);

        while (pending.TryPop(out var directory))
        {
            if (_stopping)
            {
                return;
            }

            if (directory != _root && !TryMark(directory))
            {
                continue;
            }

            List<string> names;
            try
            {
                names = LinuxFs.ReadNames(directory.Fd);
            }
            catch (LinuxIoException ex) when (!IsFatal(ex.Errno))
            {
                // Typically no permission to list it, or it was removed meanwhile.
                _logger.LogDebug("A folder could not be read and is not watched: error {ErrorCode}", ex.Errno);
                continue;
            }

            directory.Children.Clear();
            ForgetFurtherNamesIn(directory.Id);

            foreach (var name in names)
            {
                if (!_readOnly && _staleTemporariesBefore is { } before && StaleTemporaries.TryRemove(directory.Fd, name, before))
                {
                    _logger.LogInformation("An unfinished download left by an earlier run was removed");

                    continue;
                }

                if (!TryDescribe(directory, name, out var stat))
                {
                    continue;
                }

                var isDirectory = stat.Kind == NodeKind.Directory;
                if (!isDirectory && stat.LinkCount > 1 && OwnNameOf(stat.Id, directory, name) is { } own)
                {
                    if (_wholeTreeScan && _furtherNames.OwnOf(stat.Id) == (directory.Id, name))
                    {
                        // The name it was synced under: it stays the file's own, and the one come to first is a further
                        // name. Otherwise the engine would take the file to have moved.
                        own.Directory.Children.Remove(own.Name);
                        _furtherNames.Add(own.Directory.Id, own.Name, stat.Id);
                    }
                    else
                    {
                        _furtherNames.Add(directory.Id, name, stat.Id);
                        if (!_wholeTreeScan)
                        {
                            // A folder that came in while watching: recorded now (a whole read records them at its end).
                            _furtherNames.SetOwn(stat.Id, own.Directory.Id, own.Name);
                        }

                        continue;
                    }
                }

                directory.Children[name] = new Child(stat.Id, isDirectory);

                if (isDirectory)
                {
                    var adopted = Adopt(directory, name, stat.Id);
                    if (adopted is not null)
                    {
                        pending.Push(adopted);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Starts tracking the folder <paramref name="name"/> in <paramref name="parent"/>. Returns it if it is new
    /// and still has to be marked and read; null if it was already tracked (it has only moved) or could not be opened.
    /// </summary>
    private WatchedDirectory? Adopt(WatchedDirectory parent, string name, long id)
    {
        if (_directories.TryGetValue(id, out var existing))
        {
            existing.ParentId = parent.Id;
            existing.Name = name;

            return null;
        }

        SafeFd fd;
        try
        {
            fd = LinuxFs.Open(parent.Fd.Value, name, Libc.O_PATH | Libc.O_DIRECTORY | Libc.O_NOFOLLOW, "open");
        }
        catch (LinuxIoException ex) when (!IsFatal(ex.Errno))
        {
            return null;
        }

        if (!LinuxFs.TryGetId(fd.Value, out var actualId, out _) || actualId != id)
        {
            // Replaced between the look and the open; the events about that follow.
            fd.Dispose();

            return null;
        }

        var directory = new WatchedDirectory(id, parent.Id, name, fd, _fileNames);
        _directories[id] = directory;

        return directory;
    }

    /// <summary>Stops tracking a folder and everything below it.</summary>
    private void Forget(long directoryId)
    {
        var pending = new Stack<long>();
        pending.Push(directoryId);

        while (pending.TryPop(out var id))
        {
            if (id == _root!.Id || !_directories.Remove(id, out var directory))
            {
                continue;
            }

            foreach (var child in directory.Children.Values)
            {
                if (child.IsDirectory)
                {
                    pending.Push(child.Id);
                }
            }

            directory.Children.Clear();
            ForgetFurtherNamesIn(id);

            // It may live on outside the tree (moved out): stop its events and give the mark back.
            _ = Libc.FanotifyMark(_fanotify!.Value, Libc.FAN_MARK_REMOVE, DirectoryMask, directory.Fd.Value, ".");
            directory.Fd.Dispose();
        }
    }

    private void Resync()
    {
        foreach (var directory in _directories.Values)
        {
            if (directory != _root)
            {
                directory.Fd.Dispose();
            }
        }

        _directories.Clear();
        _fileNames.Clear();
        _recentChanges.Clear();
        _newFiles.Clear();
        _furtherNames.ScanStarting();
        _touchedDirectories.Clear();
        _root!.Children.Clear();
        _directories[_root.Id] = _root;

        ScanWholeTree();
        Emit(new WatcherEvent(WatcherChange.Skipped));
        Flush();

        // As at the start: finished only once the engine has been told to read the folder again.
        _furtherNames.ScanFinished();
    }

    /// <summary>
    /// Checks that the path the watcher was given still leads to the folder it is watching, by its file ID and the file
    /// system it is on. A folder that was deleted, renamed or moved, or whose parent was, is reported as gone, and
    /// watching ends; so is one that another disk, or a btrfs snapshot rolled back to, has taken the place of (the top
    /// of each has the same file ID: sync-failure review of 6 December, item 7).
    /// </summary>
    private bool CheckRootIsInPlace()
    {
        _lastRootCheck = Stopwatch.GetTimestamp();

        try
        {
            using var fd = LinuxFs.Open(Libc.AT_FDCWD, _rootPath, Libc.O_PATH | Libc.O_DIRECTORY, "open");
            if (LinuxFs.TryGetId(fd.Value, out var id, out _) && id == _root!.Id && LinuxFs.GetFileSystemId(fd) == _rootFileSystemId)
            {
                return true;
            }
        }
        catch (LinuxIoException ex) when (ex.Errno is not (Libc.ENOENT or Libc.ENOTDIR or Libc.ELOOP))
        {
            // Not an answer either way (out of descriptors, I/O error): ask again next time.
            return true;
        }
        catch (LinuxIoException)
        {
        }

        _logger.LogWarning("The watched folder is no longer at its path");
        RootIsGone = true;
        Emit(new WatcherEvent(WatcherChange.DeletedOrMovedFrom, _root!.Id, IsDirectory: true));
        Flush();

        return false;
    }

    private bool TryDescribe(WatchedDirectory directory, string name, out NodeStat stat)
    {
        try
        {
            return SyncExclusions.TryDescribeSyncable(directory.Fd.Value, name, _device, inSyncRoot: directory == _root, out stat, out _, onDemand: _onDemand, restoreTime: !_readOnly);
        }
        catch (LinuxIoException ex) when (!IsFatal(ex.Errno))
        {
            stat = default;

            return false;
        }
    }

    private bool TryMark(WatchedDirectory directory)
    {
        try
        {
            Mark(directory, DirectoryMask);

            return true;
        }
        catch (LinuxIoException ex) when (!IsFatal(ex.Errno))
        {
            _logger.LogDebug("A folder could not be watched: error {ErrorCode}", ex.Errno);

            return false;
        }
    }

    private void Mark(WatchedDirectory directory, ulong mask)
    {
        if (Libc.FanotifyMark(_fanotify!.Value, Libc.FAN_MARK_ADD | Libc.FAN_MARK_ONLYDIR | Libc.FAN_MARK_DONT_FOLLOW, mask, directory.Fd.Value, ".") != 0)
        {
            throw new LinuxIoException(Marshal.GetLastPInvokeError(), "fanotify_mark");
        }
    }

    private string RelativePath(WatchedDirectory directory, string name)
    {
        const int maxDepth = 4096;
        var parts = new List<string> { name };
        var current = directory;

        for (var depth = 0; current != _root && depth < maxDepth; depth++)
        {
            parts.Add(current.Name);
            if (!_directories.TryGetValue(current.ParentId, out var parent))
            {
                break;
            }

            current = parent;
        }

        parts.Reverse();

        return string.Join('/', parts);
    }

    private void Emit(WatcherEvent watcherEvent)
    {
        _batch.Add(watcherEvent);
    }

    /// <summary>
    /// Tells of the folders in which a name that is not valid UTF-8 was seen. Such an entry is no event for the engine
    /// (its names cannot hold it), so without this nothing would say that it is there and not synced.
    /// </summary>
    private void ReportUnnamable()
    {
        foreach (var id in _unnamableIn)
        {
            if (_onUnnamable is null || _stopping || !_directories.TryGetValue(id, out var directory))
            {
                continue;
            }

            var path = directory == _root ? _rootPath : Path.Combine(_rootPath, RelativePath(directory, string.Empty).TrimEnd('/'));
            try
            {
                _onUnnamable(path);
            }
            catch (Exception ex)
            {
                _logger.LogError("A listener of the folder watcher failed: {ExceptionType}", ex.GetType().Name);
            }
        }

        _unnamableIn.Clear();
    }

    private void Flush()
    {
        if (_touchedDirectories.Count > 0)
        {
            ReportTouchedDirectories();
        }

        _furtherNames.SaveOwnIfChanged();

        if (_unnamableIn.Count > 0)
        {
            ReportUnnamable();
        }

        if (_batch.Count == 0)
        {
            return;
        }

        var events = _batch.ToArray();
        _batch.Clear();

        if (_stopping)
        {
            return;
        }

        try
        {
            _onEvents(events);
        }
        catch (Exception ex)
        {
            _logger.LogError("A listener of the folder watcher failed: {ExceptionType}", ex.GetType().Name);
        }
    }

    private void CloseEverything()
    {
        foreach (var directory in _directories.Values)
        {
            directory.Fd.Dispose();
        }

        _directories.Clear();
        _root?.Fd.Dispose();
        _fanotify?.Dispose();
        _wake?.Dispose();
    }

    private readonly record struct Child(long Id, bool IsDirectory);

    private readonly record struct Location(long DirectoryId, string? Name);

    private readonly record struct RecentChange(long LastReported, long DirectoryId, string Name, bool Pending);

    private readonly record struct NewFile(long DirectoryId, string Name, long FirstSeen, long LastActivity);

    private struct RawEvent
    {
        public ulong Mask;
        public long TargetId;
        public Location Directory;
        public Location OldLocation;
        public Location NewLocation;

        /// <summary>The folders in which this event names something by a name that is not valid UTF-8 (0: none).</summary>
        public long UnnamableIn;
        public long UnnamableInOther;
    }

    private sealed class WatchedDirectory
    {
        public WatchedDirectory(long id, long parentId, string name, SafeFd fd, Dictionary<long, List<(WatchedDirectory Directory, string Name)>> fileNames)
        {
            Id = id;
            ParentId = parentId;
            Name = name;
            Fd = fd;
            Children = new ChildTable(this, fileNames);
        }

        public long Id { get; }

        public long ParentId { get; set; }

        public string Name { get; set; }

        public SafeFd Fd { get; }

        public ChildTable Children { get; }
    }

    /// <summary>A folder's entries by name, keeping the watcher's index of each file's names up to date.</summary>
    private sealed class ChildTable(WatchedDirectory owner, Dictionary<long, List<(WatchedDirectory Directory, string Name)>> fileNames) : IEnumerable<KeyValuePair<string, Child>>
    {
        private readonly Dictionary<string, Child> _children = new(StringComparer.Ordinal);

        public IEnumerable<Child> Values => _children.Values;

        public Child this[string name]
        {
            set
            {
                Remove(name);
                _children[name] = value;
                if (!value.IsDirectory)
                {
                    if (!fileNames.TryGetValue(value.Id, out var names))
                    {
                        names = [];
                        fileNames[value.Id] = names;
                    }

                    names.Add((owner, name));
                }
            }
        }

        public bool TryGetValue(string name, out Child child) => _children.TryGetValue(name, out child);

        public bool Remove(string name)
        {
            if (!_children.Remove(name, out var child))
            {
                return false;
            }

            if (!child.IsDirectory && fileNames.TryGetValue(child.Id, out var names))
            {
                names.Remove((owner, name));
                if (names.Count == 0)
                {
                    fileNames.Remove(child.Id);
                }
            }

            return true;
        }

        public void Clear()
        {
            foreach (var name in _children.Keys.ToList())
            {
                Remove(name);
            }
        }

        public IEnumerator<KeyValuePair<string, Child>> GetEnumerator() => _children.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
