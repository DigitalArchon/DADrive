// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.IO;
using DADrive.Sync.Linux.FileSystem.Client;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem.OnDemand;

/// <summary>
/// One folder with files on demand: its store (the folder the engine syncs, which the mount shows), and what its file
/// layer, its watcher and DA Drive's service share about it. A file's content is fetched here, by the engine, when a
/// program opens it through the mount (<see cref="FetchAsync"/>) or when it is to be kept on this computer.
/// </summary>
public sealed class OnDemandStore
{
    /// <summary>How long a fetch may go without a byte arriving before it is given up.</summary>
    public static readonly TimeSpan DefaultNoProgressLimit = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long a fetch waits for the engine to know the file it is asked for. A file is in the store a moment before
    /// the engine has finished taking it in (it makes the file, then writes down that it has): a program that opens it
    /// in that moment is not refused, the engine is asked again until it knows the file, or this long has passed.
    /// </summary>
    public static readonly TimeSpan DefaultNotReadyLimit = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<long, int> _held = new();
    private readonly Dictionary<long, Fetch> _fetches = [];
    private readonly Lock _lock = new();
    private readonly ILogger _logger;
    private IFileHydrationDemandHandler<long>? _handler;

    /// <param name="path">The store's full path.</param>
    public OnDemandStore(string path, ILogger logger, IContentWitness? contentWitness = null, TimeSpan? noProgressLimit = null, TimeSpan? notReadyLimit = null)
    {
        if (!Path.IsPathRooted(path) || Path.TrimEndingDirectorySeparator(path).Length < 2)
        {
            throw new ArgumentException("A store's path must be a full path below the file system root", nameof(path));
        }

        StorePath = Path.TrimEndingDirectorySeparator(path);
        _logger = logger;
        _contentWitness = contentWitness;
        NoProgressLimit = noProgressLimit ?? DefaultNoProgressLimit;
        NotReadyLimit = notReadyLimit ?? DefaultNotReadyLimit;
        _fileSystem = new Lazy<bool>(() => !IsBtrfs(StorePath));
    }

    private static bool IsBtrfs(string path)
    {
        try
        {
            using var fd = LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_PATH | Libc.O_DIRECTORY, "open");

            return SupportedFileSystem.Describe(LinuxFs.GetFileSystemType(fd, out _)) == "btrfs";
        }
        catch (LinuxIoException)
        {
            return false;
        }
    }

    /// <summary>The store's full path.</summary>
    public string StorePath { get; }

    private volatile IContentWitness? _contentWitness;

    /// <summary>
    /// Who is told of content that passed through a fetch, for the folder's record of what its files held. The store
    /// outlives a sync engine (it is kept while its folder is, across a pause, a sign-out and a sign-in), and each
    /// engine has a record of its own: set to the engine's when one starts, and to none when its record is closed.
    /// (It was fixed when the store was made: after the first pause, fetched files were told to a record that no
    /// longer saved anything. Review of 12 December.)
    /// </summary>
    public IContentWitness? ContentWitness
    {
        get => _contentWitness;
        set => _contentWitness = value;
    }

    internal Func<bool>? LimitDownloads { get; set; }

    // One inventory on first use (there may be receipts from a previous run).
    // Exchange before scanning so a concurrent download requests another pass.
    private int _cacheChanged = 1;
    internal void CacheChanged() => Volatile.Write(ref _cacheChanged, 1);
    internal bool TakeCacheChange() => Interlocked.Exchange(ref _cacheChanged, 0) != 0;

    /// <summary>Includes exclusions inherited from a parent after a rename.</summary>
    internal Func<string, bool, bool>? IsExcluded { get; init; }

    /// <summary>
    /// Whether an item at this path (below the store) is out of sync: by the user's rules (<see cref="IsExcluded"/>), or
    /// by a name Proton's engine leaves out (a temporary file's), which needs no rule. One there is never let go of as
    /// synced, however its state reads.
    /// </summary>
    internal bool LeavesOut(string path, bool isFolder) =>
        NeverSynced.IsUsersLeftOutAt(path, isFolder) || IsExcluded?.Invoke(path, isFolder) == true;

    /// <summary>
    /// Asked by the mount, on a worker within a limit, before a rename or link that takes an item out of sync, and before
    /// a folder is moved within sync (a rule may leave part of it out at its new place). Throws
    /// <see cref="UnauthorizedAccessException"/> to refuse, and an <see cref="IOException"/> or
    /// <see cref="OperationCanceledException"/> when it could not tell in time (refused too). Without it, an item is
    /// never let out of sync.
    /// </summary>
    internal Action<MoveCheck, CancellationToken>? CheckMove { get; init; }

    // ---- Files leaving sync --------------------------------------------------------------------------------------------

    private readonly ConcurrentDictionary<long, long> _leaving = new();
    private long _leavingSwept;

    /// <summary>
    /// How long a file found here before a rename that takes it out of sync is kept here: its content is not let go of
    /// meanwhile (<see cref="IsLeaving"/>). The rename follows the answer at once; this is a margin, not a wait.
    /// </summary>
    internal TimeSpan LeavingHold { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Whether a file's content is here, looked at under its state lock; if it is, it is kept here for
    /// <see cref="LeavingHold"/>. A file outside sync is one the engine no longer fetches: one whose content is on the
    /// Drive only (a placeholder, or a state that cannot be read) is refused, and one that is here must not be emptied
    /// between this answer and the rename. Everything that empties a file looks at <see cref="IsLeaving"/> under the
    /// same lock: either it emptied the file before this look, which then sees a placeholder, or it sees the hold.
    /// </summary>
    internal bool KeepForLeaving(SafeFd file, long id)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (StateLockOf(id))
        {
            if (!OnDemandState.TryRead(file.Value, out var state) || state.IsPlaceholder)
            {
                return false;
            }

            _leaving[id] = now;
        }

        // Each hold ends by itself; those never asked about again are dropped once in a while.
        var swept = Volatile.Read(ref _leavingSwept);
        if (System.Diagnostics.Stopwatch.GetElapsedTime(swept, now) >= LeavingHold && Interlocked.CompareExchange(ref _leavingSwept, now, swept) == swept)
        {
            foreach (var (held, since) in _leaving)
            {
                if (System.Diagnostics.Stopwatch.GetElapsedTime(since, now) >= LeavingHold)
                {
                    _leaving.TryRemove(new KeyValuePair<long, long>(held, since));
                }
            }
        }

        return true;
    }

    /// <summary>Whether a file is held here as it leaves sync (<see cref="KeepForLeaving"/>): asked under its state lock.</summary>
    internal bool IsLeaving(long id)
    {
        if (!_leaving.TryGetValue(id, out var since))
        {
            return false;
        }

        if (System.Diagnostics.Stopwatch.GetElapsedTime(since) < LeavingHold)
        {
            return true;
        }

        _leaving.TryRemove(new KeyValuePair<long, long>(id, since));

        return false;
    }

    internal TimeSpan NoProgressLimit { get; }

    internal TimeSpan NotReadyLimit { get; }

    /// <summary>
    /// Told of each item the file layer made, moved, removed or emptied in the store, behind the mount: the file ID of the
    /// folder it is (or was) in (0 when only the item itself changed), its name there, its own file ID, and whether it is
    /// gone from there. The mount is to drop what it knew of it.
    /// </summary>
    public event Action<long, string, long, bool>? Changed;

    internal void OnChanged(long parentId, string name, long id, bool gone) => Changed?.Invoke(parentId, name, id, gone);

    /// <summary>
    /// The inode number of an item by its file ID, as the mount knows items: on ext4 the ID holds the inode number in its
    /// low half and the inode's generation above it (see FileId); on btrfs the ID is the object ID, which is the inode number.
    /// </summary>
    public ulong InodeOf(long id) => _idHoldsGeneration ? (ulong)id & 0xFFFF_FFFF : (ulong)id;

    private bool _idHoldsGeneration => _fileSystem.Value;

    private readonly Lazy<bool> _fileSystem;

    /// <summary>Where the store is shown, while it is; null while it is not.</summary>
    public string? MountPath { get; set; }

    /// <summary>The place on the mount of an item of the store, by its store path; the store path while nothing is mounted.</summary>
    public string ShownPath(string path)
    {
        if (MountPath is not { } mount)
        {
            return path;
        }

        var relative = Path.GetRelativePath(StorePath, path);

        return relative == "." ? mount : relative.StartsWith("..", StringComparison.Ordinal) ? path : Path.Combine(mount, relative);
    }

    /// <summary>Whether the engine is running over the store, so that content can be fetched.</summary>
    public bool IsConnected => Volatile.Read(ref _handler) is not null;

    internal IFileHydrationDemandHandler<long>? Handler => Volatile.Read(ref _handler);

    internal void Connect(IFileHydrationDemandHandler<long> handler) => Volatile.Write(ref _handler, handler);

    internal void Disconnect()
    {
        Volatile.Write(ref _handler, null);
        Fetch[] running;
        lock (_lock)
        {
            running = [.. _fetches.Values];
        }

        foreach (var fetch in running)
        {
            fetch.Cancel();
        }
    }

    // ---- Files being written through the mount ----------------------------------------------------------------------

    /// <summary>
    /// How long a file is held from its upload, while a program has it open for writing, before the folder names it as
    /// not synced (waiting for the program to close it). It is held for as long as the program has it open: a file
    /// uploaded meanwhile could be uploaded half written, and called synced (review of 16 December, B2: it was let go
    /// after these two minutes, for a program that keeps a file open for good, as a log).
    /// </summary>
    public TimeSpan WritingNamedAfter { get; init; } = UsualWritingNamedAfter;

    /// <summary>See <see cref="WritingNamedAfter"/>.</summary>
    public static readonly TimeSpan UsualWritingNamedAfter = TimeSpan.FromMinutes(2);

    /// <summary>
    /// What the engine is told of a file whose space was to be freed and that does not hold the version the Drive has,
    /// though its size and time say it does (a program put them back after an edit): it stays here.
    /// </summary>
    public const string NotAsSyncedRefusal = "DA Drive cannot confirm that these contents are on Drive, so the file stays on this computer";

    /// <summary>What the engine is told of a file whose upload waits for the program that writes it.</summary>
    public const string StillWrittenRefusal = "It is still being written: it goes up once the program that writes it has closed it.";

    /// <summary>The clock for <see cref="WritingNamedAfter"/> (tests: their own); its timestamps never go back.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>
    /// Files open for writing through the mount, by inode: since when (a timestamp of <see cref="Time"/>), once an upload
    /// of it was held, where it is in the folder, and whether the user said to upload it while open (<see cref="UploadWhileOpen"/>).
    /// </summary>
    private readonly Dictionary<ulong, (long Since, string? Held, bool Allowed)> _writing = [];

    /// <summary>
    /// Told when a file whose upload was held while a program wrote it is no longer open for writing, or is to go up all
    /// the same (<see cref="UploadWhileOpen"/>): the upload is to be tried again now (the engine tries a refused one again
    /// only when asked). Not told of a file nothing was held for: its close is a change the watcher reports, and it goes
    /// up as any changed file does.
    /// </summary>
    public event Action? WritingEnded;

    /// <summary>Told when an upload is first held for a file being written: in <see cref="WritingNamedAfter"/>, it is named.</summary>
    public event Action? UploadHeld;

    /// <summary>The mount says a program opened a file for writing (or closed the last such), by its inode number.</summary>
    public void NoteWriting(ulong inode, bool open)
    {
        bool held;
        lock (_writing)
        {
            if (open)
            {
                _writing.TryAdd(inode, (Time.GetTimestamp(), null, false));

                return;
            }

            held = _writing.Remove(inode, out var was) && was.Held is not null;
        }

        if (held)
        {
            WritingEnded?.Invoke();
        }
    }

    /// <summary>The mount ended: what it said is open is not any more.</summary>
    public void ForgetWriting()
    {
        bool held;
        lock (_writing)
        {
            held = _writing.Values.Any(w => w.Held is not null);
            _writing.Clear();
        }

        if (held)
        {
            WritingEnded?.Invoke();
        }
    }

    /// <summary>Whether a program has a file open for writing through the mount.</summary>
    public bool IsBeingWritten(long id)
    {
        lock (_writing)
        {
            return _writing.ContainsKey(InodeOf(id));
        }
    }

    /// <summary>
    /// Whether an upload of a file is to wait, a program having it open for writing through the mount: for as long as
    /// it has (see <see cref="WritingNamedAfter"/>). Kept, with where the file is (<paramref name="path"/>, in the
    /// folder), so that its close has the upload tried again, and so that the folder can name it meanwhile.
    /// </summary>
    public bool HoldsUpload(long id, string path)
    {
        bool first;
        lock (_writing)
        {
            var inode = InodeOf(id);
            // Not one the user said to upload while open: it goes up as it is, whenever it changes, until it is closed.
            if (!_writing.TryGetValue(inode, out var writing) || writing.Allowed)
            {
                return false;
            }

            // The engine gives the path in full, in the store: where it is in the folder is what is said.
            first = writing.Held is null;
            _writing[inode] = writing with { Held = path.StartsWith(StorePath + "/", StringComparison.Ordinal) ? path[(StorePath.Length + 1)..] : path };
        }

        if (first)
        {
            UploadHeld?.Invoke();
        }

        return true;
    }

    /// <summary>
    /// The files whose upload has waited for a program that writes them for <see cref="WritingNamedAfter"/> or more,
    /// where they are in the folder, the longest first; at most <paramref name="most"/>.
    /// </summary>
    public IReadOnlyList<string> WaitingForWriters(int most = 100)
    {
        lock (_writing)
        {
            return [.. _writing.Values
                .Where(w => w.Held is not null && !w.Allowed && Time.GetElapsedTime(w.Since) >= WritingNamedAfter)
                .OrderBy(w => w.Since)
                .Select(w => w.Held!)
                .Take(most)];
        }
    }

    /// <summary>
    /// "Upload now", for the files whose upload waits for the program writing them and that the folder names
    /// (<see cref="WaitingForWriters"/>): each goes up as it is now, and again whenever it changes, until the program
    /// closes it. What the program has not written yet is not in it, and a file it is part way through writing (a
    /// database) may not open from the Drive: the user is told so before. The engine is asked to try them again now
    /// (<see cref="WritingEnded"/>). The live-readiness review of 16 December left this to the user, for a program
    /// that keeps a file open for good.
    /// </summary>
    /// <returns>How many files it was said of.</returns>
    public int UploadWhileOpen()
    {
        var allowed = 0;
        lock (_writing)
        {
            foreach (var (inode, writing) in _writing.ToList())
            {
                if (writing.Held is not null && !writing.Allowed && Time.GetElapsedTime(writing.Since) >= WritingNamedAfter)
                {
                    _writing[inode] = writing with { Allowed = true };
                    allowed++;
                }
            }
        }

        if (allowed > 0)
        {
            WritingEnded?.Invoke();
        }

        return allowed;
    }

    /// <summary>
    /// A program opens a file whose content is not here only to replace it (with O_TRUNC, or cuts it to nothing): it
    /// becomes an empty file of the user's, written now, which the engine takes for the edit it is. Nothing is
    /// downloaded. A file whose content is here, or is being fetched, is left as it is.
    /// </summary>
    public Task EmptyAsync(string relativePath, ulong inode, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(relativePath) || relativePath.StartsWith('/') || relativePath.Split('/').Any(part => !NameValidator.IsValid(part)))
        {
            throw new FileSystemClientException<long>("The path is not acceptable", FileSystemErrorCode.InvalidName, 0);
        }

        var path = Path.Combine(StorePath, relativePath);

        return Task.Run(() => Hydration.Empty(this, path, inode), cancellationToken);
    }

    internal bool IsFetching(long id)
    {
        lock (_lock)
        {
            return _fetches.ContainsKey(id);
        }
    }

    /// <summary>Whether a file's fetch is under way and everyone who waited for it has given it up.</summary>
    internal bool IsGivenUp(long id)
    {
        lock (_lock)
        {
            return _fetches.TryGetValue(id, out var fetch) && fetch.IsCancelled;
        }
    }

    // ---- One file's state, changed by one at a time -----------------------------------------------------------------

    private readonly Lock[] _stateLocks = [.. Enumerable.Range(0, 64).Select(_ => new Lock())];

    /// <summary>
    /// The lock under which a file's state is read and written, by its inode number (one of a fixed number of locks,
    /// shared by the files it falls to). Every state is written by DA Drive's service alone (the mount only reads it):
    /// the engine's file layer, a fetch, and the user's "Keep" and "Free up space". Each reads the state as it is now
    /// under this lock and changes only its own part of it. They read it earlier and wrote it back later: a fetch
    /// that ended put back the marks as they were when it began, and a mark written over a file being emptied said
    /// its content was here (review of 12 December).
    /// </summary>
    /// <remarks>
    /// Order: the file's own lock (flock: shared for a program's open in the mount, exclusive and never waited for by
    /// what empties a file) is taken before this one. Nothing is waited for under it but the file's own system calls.
    /// </remarks>
    internal Lock StateLock(ulong inode) => _stateLocks[(int)(inode % (ulong)_stateLocks.Length)];

    internal Lock StateLockOf(long id) => StateLock(InodeOf(id));

    /// <summary>
    /// For tests: called with a file's ID after a file whose content is to be let go of (its space freed, or a newer
    /// version arriving as a placeholder) was first looked at, and before its lock is taken.
    /// </summary>
    internal Action<long>? BeforeLettingGo { get; set; }

    /// <summary>For tests: called with a file's ID once its fetched content is checked, before its state says it is here.</summary>
    internal Action<long>? BeforeFetchEnds { get; set; }

    /// <summary>The most files remembered as not holding what was recorded; past it, all are forgotten and read again.</summary>
    private const int NotAsRecordedKeptAtMost = 10_000;

    /// <summary>
    /// Files read whole before their content was let go of and found not to hold what was recorded as synced, with
    /// their change time and their record then. The engine tries again at every pass of its upkeep (ten seconds):
    /// read whole every time, a large edited file was read without end. It is read again once it changed (its change
    /// time moves with any write) or its record did (confirmed against the Drive, say).
    /// </summary>
    private readonly ConcurrentDictionary<long, ((long Seconds, uint Nanoseconds) Changed, long? Recorded)> _notAsRecorded = new();

    internal bool KnownNotAsRecorded(long id, (long Seconds, uint Nanoseconds) changed, long? recorded) =>
        _notAsRecorded.TryGetValue(id, out var was) && was == (changed, recorded);

    internal void NotAsRecorded(long id, (long Seconds, uint Nanoseconds) changed, long? recorded)
    {
        if (_notAsRecorded.Count >= NotAsRecordedKeptAtMost)
        {
            _notAsRecorded.Clear();
        }

        _notAsRecorded[id] = (changed, recorded);
    }

    internal void AsRecorded(long id) => _notAsRecorded.TryRemove(id, out _);

    // ---- What the watcher does not pass on --------------------------------------------------------------------------

    /// <summary>
    /// While the file layer changes a file itself (fetching it, emptying it, giving it the Drive's newer size and time),
    /// the watcher's reports of it are not passed on: in between, the file has neither its old size and time nor its new
    /// ones, and the engine would take that for an edit. The file layer causes one report when it is done.
    /// </summary>
    internal IDisposable Hold(long id)
    {
        _held.AddOrUpdate(id, 1, (_, n) => n + 1);

        return new Release(this, id);
    }

    internal bool IsHeld(long id) => _held.ContainsKey(id);

    private sealed class Release(OnDemandStore store, long id) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                store._held.AddOrUpdate(id, 0, (_, n) => n - 1);
                store._held.TryRemove(new KeyValuePair<long, int>(id, 0));
            }
        }
    }

    // ---- Fetching ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Fetches the content of a file of the store, by its path below the store and its inode number (what the mount knows
    /// it by), and returns once it is here and checked whole. Several callers for one file share one fetch, which is given
    /// up only when all of them have given up. A file whose content is here already returns at once.
    /// </summary>
    /// <param name="progress">Told the bytes that have arrived, as they arrive.</param>
    /// <exception cref="FileSystemClientException{TId}">The content could not be fetched; the code says why.</exception>
    public Task FetchAsync(string relativePath, ulong inode, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(relativePath) || relativePath.StartsWith('/') || relativePath.Split('/').Any(part => !NameValidator.IsValid(part)))
        {
            throw new FileSystemClientException<long>("The path is not acceptable", FileSystemErrorCode.InvalidName, 0);
        }

        var path = Path.Combine(StorePath, relativePath);
        var id = Hydration.IdOf(StorePath, path, expectedInode: inode, expectedId: null);

        return JoinAsync(id, path, progress, cancellationToken);
    }

    private async Task JoinAsync(long id, string path, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        Fetch fetch;
        object waiter;
        lock (_lock)
        {
            var begins = !_fetches.TryGetValue(id, out fetch!);
            if (begins)
            {
                fetch = new Fetch(this, id, path);
                _fetches[id] = fetch;
            }

            // Whoever begins a fetch waits for it before it starts: started first, a small file could arrive whole
            // before its caller was among those told how much had arrived (seen once, on a loaded machine: a file of
            // eleven bytes was fetched and its caller told of none of them).
            waiter = fetch.Join(progress);
            if (begins)
            {
                fetch.Start();
            }
        }

        try
        {
            await fetch.Done.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            fetch.Leave(waiter);
            throw;
        }
        finally
        {
            fetch.Forget(waiter);
        }
    }

    /// <summary>The engine's own wish to fetch a file (it is to be kept here): as a program's, with no one to tell.</summary>
    internal Task FetchForEngineAsync(string path, long id, CancellationToken cancellationToken)
    {
        var relative = Path.GetRelativePath(StorePath, path);
        if (relative == "." || relative.StartsWith("../", StringComparison.Ordinal) || relative.Split('/').Any(part => !NameValidator.IsValid(part)))
        {
            throw new FileSystemClientException<long>("The path is not inside the folder", FileSystemErrorCode.InvalidName, id);
        }

        _ = Hydration.IdOf(StorePath, path, expectedInode: null, expectedId: id);

        return JoinAsync(id, path, progress: null, cancellationToken);
    }

    private void Finished(Fetch fetch)
    {
        lock (_lock)
        {
            if (_fetches.TryGetValue(fetch.Id, out var current) && current == fetch)
            {
                _fetches.Remove(fetch.Id);
            }
        }
    }

    /// <summary>One file being fetched, and who waits for it.</summary>
    private sealed class Fetch(OnDemandStore store, long id, string path)
    {
        private readonly CancellationTokenSource _cancel = new();
        private readonly List<Waiter> _waiting = [];
        private long _arrived;

        public long Id => id;

        public Task Done { get; private set; } = Task.CompletedTask;

        public void Start() => Done = Task.Run(RunAsync);

        private sealed class Waiter(IProgress<long>? progress)
        {
            public IProgress<long>? Progress => progress;
        }

        public object Join(IProgress<long>? progress)
        {
            var waiter = new Waiter(progress);
            lock (_waiting)
            {
                _waiting.Add(waiter);
            }

            return waiter;
        }

        /// <summary>A caller no longer waits: when none does, the fetch is given up.</summary>
        public void Leave(object waiter)
        {
            bool none;
            lock (_waiting)
            {
                _waiting.Remove((Waiter)waiter);
                none = _waiting.Count == 0;
            }

            if (none)
            {
                Cancel();
            }
        }

        public void Forget(object waiter)
        {
            lock (_waiting)
            {
                _waiting.Remove((Waiter)waiter);
            }
        }

        public bool IsCancelled
        {
            get
            {
                try
                {
                    return _cancel.IsCancellationRequested;
                }
                catch (ObjectDisposedException)
                {
                    return true;
                }
            }
        }

        public void Cancel()
        {
            try
            {
                _cancel.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void Arrived(long bytes)
        {
            Interlocked.Exchange(ref _arrived, bytes);
            Waiter[] waiting;
            lock (_waiting)
            {
                waiting = [.. _waiting];
            }

            foreach (var waiter in waiting)
            {
                waiter.Progress?.Report(bytes);
            }
        }

        private async Task RunAsync()
        {
            try
            {
                await new Hydration(store, id, path, Arrived, store._logger).RunAsync(_cancel.Token).ConfigureAwait(false);
            }
            finally
            {
                store.Finished(this);
                _cancel.Dispose();
            }
        }
    }

    /// <summary>
    /// Tells how much room a fetch of <paramref name="size"/> bytes would leave on the store's disk: an exception if it
    /// would leave less than every download leaves (<see cref="DiskReserve"/>).
    /// </summary>
    internal static void ThrowIfNoRoom(SafeFd file, long size, long id)
    {
        if (DiskReserve.Spare(file) is { } spare && spare < size)
        {
            throw new FileSystemClientException<long>(DiskReserve.NoRoomText, FileSystemErrorCode.FreeSpaceExceeded, id);
        }
    }

    internal static void Check(int result, string operation, long id)
    {
        if (result != 0)
        {
            throw Errors.Map(new LinuxIoException(Marshal.GetLastPInvokeError(), operation), id);
        }
    }
}
