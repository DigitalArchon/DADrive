// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Stowage.Sync.Linux.Interop;

namespace Stowage.Sync.Linux.FileSystem.Watcher;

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

    /// <summary>How often the root folder is checked to still be where it was.</summary>
    private static readonly TimeSpan RootCheckInterval = TimeSpan.FromSeconds(5);

    /// <summary>How long <see cref="Stop"/> waits for the watching thread before letting go of it.</summary>
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private readonly string _rootPath;
    private readonly Action<IReadOnlyList<WatcherEvent>> _onEvents;
    private readonly ILogger _logger;
    private readonly Dictionary<long, WatchedDirectory> _directories = [];
    private readonly Dictionary<long, RecentChange> _recentChanges = [];
    private readonly List<WatcherEvent> _batch = [];
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private SafeFd? _fanotify;
    private SafeFd? _wake;
    private WatchedDirectory? _root;
    private ulong _device;
    private Thread? _thread;
    private long _lastRootCheck;
    private volatile bool _stopping;

    public DirectoryTreeWatcher(string rootPath, Action<IReadOnlyList<WatcherEvent>> onEvents, ILogger logger)
    {
        _rootPath = rootPath;
        _onEvents = onEvents;
        _logger = logger;
    }

    /// <summary>
    /// Completes when the whole tree is being watched (right after the first <see cref="WatcherChange.Skipped"/>
    /// has been reported), or fails if watching could not be set up.
    /// </summary>
    public Task Ready => _ready.Task;

    /// <summary>Number of folders being watched. For diagnostics and tests.</summary>
    public int WatchedDirectoryCount => _directories.Count;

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
                var fileSystemType = LinuxFs.GetFileSystemType(rootFd, out _);
                if (!SupportedFileSystem.IsSupported(fileSystemType))
                {
                    throw new LinuxIoException(Libc.EOPNOTSUPP, "watch");
                }

                _device = stat.Device;
                _root = new WatchedDirectory(stat.Id, parentId: 0, name: string.Empty, rootFd);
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

        _thread = new Thread(Run) { IsBackground = true, Name = "stowage-watcher" };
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
            ScanTree(_root!);

            if (_stopping)
            {
                return;
            }

            Emit(new WatcherEvent(WatcherChange.Skipped));
            Flush();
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

                var timeout = _recentChanges.Count > 0 ? (int)(ChangeInterval.TotalMilliseconds / 2) : (int)RootCheckInterval.TotalMilliseconds;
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

                if (result > 0 && (fds[0].ReturnedEvents & Libc.POLLIN) != 0 && !ReadEvents(buffer))
                {
                    return;
                }

                FlushTrailingChanges();
                Flush();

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
                                // A name that is not valid UTF-8: the entry is treated as not being there.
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

        if (raw.TargetId == 0)
        {
            return true;
        }

        var isDirectory = (raw.Mask & Libc.FAN_ONDIR) != 0;

        if ((raw.Mask & Libc.FAN_RENAME) != 0)
        {
            var oldDirectory = Find(raw.OldLocation);
            var newDirectory = Find(raw.NewLocation);
            string? oldPath = null;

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
                    oldDirectory.Children.Remove(oldName);
                }
            }

            if (newDirectory is not null)
            {
                Arrive(
                    newDirectory,
                    raw.NewLocation.Name!,
                    raw.TargetId,
                    isDirectory,
                    oldDirectory is not null ? WatcherChange.Moved : WatcherChange.CreatedOrMovedTo,
                    oldPath,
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

        if (present)
        {
            var known = directory.Children.TryGetValue(name, out var child) && child.Id == raw.TargetId;

            if ((raw.Mask & Libc.FAN_CREATE) != 0 || !known)
            {
                Arrive(directory, name, raw.TargetId, isDirectory, WatcherChange.CreatedOrMovedTo, oldPath: null, stat);
            }
            else if (!isDirectory && (raw.Mask & ContentMask) != 0)
            {
                Change(directory, name, raw.TargetId, stat, final: (raw.Mask & (Libc.FAN_CLOSE_WRITE | Libc.FAN_ATTRIB)) != 0);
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
        // Whatever was at this name before is gone: the kernel does not report the file a rename replaces.
        if (directory.Children.TryGetValue(name, out var previous) && previous.Id != id)
        {
            directory.Children.Remove(name);
            if (previous.IsDirectory)
            {
                Forget(previous.Id);
            }

            Emit(new WatcherEvent(WatcherChange.DeletedOrMovedFrom, previous.Id, directory.Id, name, previous.IsDirectory, Path: RelativePath(directory, name)));
        }

        NodeStat stat;
        if (knownStat is not null)
        {
            stat = knownStat.Value;
        }
        else if (!TryDescribe(directory, name, out stat) || stat.Id != id || (stat.Kind == NodeKind.Directory) != isDirectory)
        {
            // Already gone or replaced again; a later event says what happened to it.
            return;
        }

        directory.Children[name] = new Child(id, isDirectory);
        _recentChanges.Remove(id);

        if (isDirectory)
        {
            var adopted = Adopt(directory, name, id);
            if (adopted is not null)
            {
                ScanTree(adopted);
            }
        }

        Emit(new WatcherEvent(change, id, directory.Id, name, isDirectory, stat.Size, stat.LastWriteTimeUtc, RelativePath(directory, name), oldPath));
    }

    /// <summary>What was at <paramref name="name"/> in <paramref name="directory"/> is no longer there.</summary>
    private void Depart(WatchedDirectory directory, string name, long id, bool isDirectory)
    {
        if (directory.Children.TryGetValue(name, out var child) && child.Id == id)
        {
            directory.Children.Remove(name);
        }

        _recentChanges.Remove(id);

        if (isDirectory)
        {
            Forget(id);
        }

        Emit(new WatcherEvent(WatcherChange.DeletedOrMovedFrom, id, directory.Id, name, isDirectory, Path: RelativePath(directory, name)));
    }

    private void Change(WatchedDirectory directory, string name, long id, NodeStat stat, bool final)
    {
        var now = Stopwatch.GetTimestamp();

        if (!final && _recentChanges.TryGetValue(id, out var recent) && Stopwatch.GetElapsedTime(recent.LastReported, now) < ChangeInterval)
        {
            // Still being written to: remember to report once more when it goes quiet.
            _recentChanges[id] = recent with { DirectoryId = directory.Id, Name = name, Pending = true };

            return;
        }

        _recentChanges[id] = new RecentChange(now, directory.Id, name, Pending: false);
        Emit(new WatcherEvent(WatcherChange.Changed, id, directory.Id, name, IsDirectory: false, stat.Size, stat.LastWriteTimeUtc, RelativePath(directory, name)));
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
                Emit(new WatcherEvent(WatcherChange.Changed, id, directory.Id, recent.Name, IsDirectory: false, stat.Size, stat.LastWriteTimeUtc, RelativePath(directory, recent.Name)));
            }
        }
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

            foreach (var name in names)
            {
                if (!TryDescribe(directory, name, out var stat))
                {
                    continue;
                }

                var isDirectory = stat.Kind == NodeKind.Directory;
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

        var directory = new WatchedDirectory(id, parent.Id, name, fd);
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
        _recentChanges.Clear();
        _root!.Children.Clear();
        _directories[_root.Id] = _root;

        ScanTree(_root);
        Emit(new WatcherEvent(WatcherChange.Skipped));
    }

    /// <summary>
    /// Checks that the path the watcher was given still leads to the folder it is watching. A folder that
    /// was deleted, renamed or moved, or whose parent was, is reported as gone, and watching ends.
    /// </summary>
    private bool CheckRootIsInPlace()
    {
        _lastRootCheck = Stopwatch.GetTimestamp();

        try
        {
            using var fd = LinuxFs.Open(Libc.AT_FDCWD, _rootPath, Libc.O_PATH | Libc.O_DIRECTORY, "open");
            if (LinuxFs.TryGetId(fd.Value, out var id, out _) && id == _root!.Id)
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
        Emit(new WatcherEvent(WatcherChange.DeletedOrMovedFrom, _root!.Id, IsDirectory: true));
        Flush();

        return false;
    }

    private bool TryDescribe(WatchedDirectory directory, string name, out NodeStat stat)
    {
        try
        {
            return LinuxFs.TryDescribeAt(directory.Fd.Value, name, out stat) && stat.Kind != NodeKind.Other && stat.Device == _device;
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

    private void Flush()
    {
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

    private struct RawEvent
    {
        public ulong Mask;
        public long TargetId;
        public Location Directory;
        public Location OldLocation;
        public Location NewLocation;
    }

    private sealed class WatchedDirectory
    {
        public WatchedDirectory(long id, long parentId, string name, SafeFd fd)
        {
            Id = id;
            ParentId = parentId;
            Name = name;
            Fd = fd;
        }

        public long Id { get; }

        public long ParentId { get; set; }

        public string Name { get; set; }

        public SafeFd Fd { get; }

        public Dictionary<string, Child> Children { get; } = new(StringComparer.Ordinal);
    }
}
