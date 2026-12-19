// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.Interop;
using Microsoft.Extensions.Logging;

namespace DADrive.Core.Integrity;

public sealed record IntegrityCheckOptions
{
    /// <summary>How often every file is read again.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromDays(30);

    /// <summary>The most it reads per second, so that it never slows the computer down much.</summary>
    public long BytesPerSecond { get; init; } = 10L * 1024 * 1024;

    /// <summary>How long after a folder starts syncing the check begins.</summary>
    public TimeSpan StartDelay { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long it waits before looking again, when it has nothing to do or has to wait.</summary>
    public TimeSpan Recheck { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long after a file was last written it is looked at, if the write left its size and time as they were (a
    /// program that puts the old time back, as an encrypted container does by default): the engine sees no change in
    /// such a file, and the next full pass may be a month away.
    /// </summary>
    public TimeSpan WrittenSettle { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Whether the computer is on battery: the check then waits.</summary>
    public Func<bool> OnBattery { get; init; } = PowerSupply.OnBattery;
}

[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<IntegrityProblem>))]
public enum IntegrityProblem
{
    /// <summary>The content is not what was recorded, though the size and time are: it changed without being edited.</summary>
    ContentChanged,

    /// <summary>The disk could not read it.</summary>
    Unreadable,
}

/// <summary>
/// A file found damaged: its ID, where it is, what is wrong, and when that was found. <see cref="SavedOverBy"/>: the
/// ID of a file that has since taken its place (most editors save that way), which may carry the damage on.
/// </summary>
public sealed record IntegrityFinding(long FileId, string Path, IntegrityProblem Problem, DateTime FoundUtc, long? SavedOverBy = null);

/// <summary>
/// The background check of one sync folder for silent corruption: every file is read again now and then and
/// compared with what was recorded when it was last seen whole (<see cref="ContentRecords"/>).
/// </summary>
/// <remarks>
/// <para>
/// A file whose size and time are as recorded but whose content is not has changed without being edited: that is
/// reported, and nothing is uploaded. A file the disk cannot read is reported too. A file that was edited (its
/// size or time changed) is left to the sync engine; a file without a record gets one.
/// </para>
/// <para>
/// It never holds anything up: it runs on a task of its own, reads at a limited rate, waits while the folder is
/// syncing or the computer is on battery, and stops as soon as it is told to (within one read of at most a
/// megabyte). A pass that is stopped resumes where it was, without keeping any names: a record notes when its file
/// was last checked.
/// </para>
/// </remarks>
internal sealed class IntegrityCheck(
    string root,
    ContentRecords records,
    IntegrityCheckOptions options,
    Func<bool> folderBusy,
    Action<IntegrityFinding> found,
    ILogger logger,
    Func<IReadOnlySet<long>, IReadOnlySet<long>>? passEnded = null,
    long rootId = 0,
    ReadRate? rate = null) : IAsyncDisposable
{
    internal Func<string, bool, bool>? Exclude { get; init; }

    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(5);

    /// <summary>Below this many records, a pass that sees few of them still prunes the rest: a small folder can empty.</summary>
    private const int ManyRecords = 20;

    private readonly ReadRate _rate = rate ?? new ReadRate(options.BytesPerSecond);

    /// <summary>The last pass found most files gone, and kept their records; if the next one finds the same, it is real.</summary>
    private bool _lossWithheld;

    internal Func<TimeSpan>? Interval { get; init; }
    internal Func<ReadRate>? ScheduledRate { get; init; }
    private ReadRate? _passRate;

    private readonly CancellationTokenSource _stopping = new();
    private Task _running = Task.CompletedTask;

    /// <summary>Wakes the check from its waits: the user asked for a pass now.</summary>
    private readonly SemaphoreSlim _wake = new(0, 1);

    /// <summary>A pass the user asked for is due, or under way: it starts at once, reads at full speed, and does not wait for mains power.</summary>
    private volatile bool _asked;

    private volatile bool _inPass;
    private int _readThisPass;

    /// <summary>Whether a pass is under way: reading files, or waiting while the folder syncs.</summary>
    public bool Checking => _inPass;

    /// <summary>How many files the pass under way has read so far.</summary>
    public int ReadThisPass => Volatile.Read(ref _readThisPass);

    /// <summary>When the last whole pass ended; null if none has.</summary>
    public DateTime? LastFinishedUtc => records.LastPassFinishedUtc;

    /// <summary>Told when a pass starts, ends, or has read more files (at most every two seconds).</summary>
    public Action? Progressed { get; init; }

    private long _progressSaid;

    /// <summary>
    /// The user asked for every file to be checked now (Folders page): a pass starts at once, or the one under way goes on
    /// at full speed. Does not wait.
    /// </summary>
    public void CheckNow()
    {
        _asked = true;
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // Woken already.
        }
    }

    /// <summary>Waits for so long, or until the user asks for a pass.</summary>
    private async Task NapAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        if (_asked)
        {
            return;
        }

        await _wake.WaitAsync(delay, cancellationToken).ConfigureAwait(false);
    }

    private void SayProgress(bool now = false)
    {
        var at = Stopwatch.GetTimestamp();
        var last = Interlocked.Read(ref _progressSaid);
        if (!now && last != 0 && Stopwatch.GetElapsedTime(last, at) < TimeSpan.FromSeconds(2))
        {
            return;
        }

        Interlocked.Exchange(ref _progressSaid, at);
        Progressed?.Invoke();
    }

    // The folder must not say it is up to date while the startup walk is still proving that.
    private volatile bool _catchingUp;
    public bool CatchingUp => _catchingUp;

    public void Start()
    {
        _catchingUp = records.Count > 0;
        _running = Task.Run(() => RunAsync(_stopping.Token));
        _runningSoon = Task.Run(() => RunSoonAsync(_stopping.Token));
    }

    /// <summary>
    /// When the folder starts syncing (DA Drive started, the folder resumed): what was written while nothing watched it.
    /// A file whose size and time are as recorded, but whose change time (which every write moves, and no program can
    /// set) is later than when it was last recorded or checked, may have been edited by a program that put the old time
    /// back: sync never sees such an edit, and the next full pass may be a month away. Read each such file as we reach it.
    /// Queuing an entire tree for CheckSoon lost everything past its capacity. A change of state
    /// alone (a mark, a rename) moves the change time too: such a file is read once, and its record then says when.
    /// </summary>
    private void CatchUp(CancellationToken cancellationToken)
    {
        try
        {
            if (RootDevice() is not { } device)
            {
                return;
            }

            foreach (var (path, stat) in FilesToCheck(device, static () => { }))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!records.TryGet(stat.Id, out var record) || !Same(record, stat))
                {
                    continue;
                }

                try
                {
                    var seen = record.CheckedUtc > record.RecordedUtc ? record.CheckedUtc : record.RecordedUtc;
                    if (LinuxFs.TryChangeTimeAt(Libc.AT_FDCWD, path, out var changed)
                        && DateTime.UnixEpoch.AddTicks(changed.Seconds * TimeSpan.TicksPerSecond + changed.Nanoseconds / 100) > seen)
                    {
                        Check(path, cancellationToken);
                    }
                }
                catch (IOException ex)
                {
                    // One inaccessible entry must not prevent the rest of the walk.
                    logger.LogInformation("A file's change time could not be read: {ExceptionType}", ex.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped.
        }
        catch (Exception ex) when (ex is LinuxIoException or IOException)
        {
            // Gone, or not to be looked at: the next full pass says what there is to say.
            logger.LogInformation("Looking for files written while the folder was not watched stopped: {ExceptionType}", ex.GetType().Name);
        }
    }

    /// <summary>Excess live writes request a single walk once they have settled, without blocking the watcher.</summary>
    private long? _overflow;

    private const int SoonKept = 2000;

    private readonly Dictionary<string, long> _soon = new(StringComparer.Ordinal);
    private Task _runningSoon = Task.CompletedTask;

    /// <summary>
    /// A file in the folder was written to. If that left its size and time as recorded, its content is compared with
    /// the record once it has been left alone for a while; an ordinary edit (a new time or size) is not read at all.
    /// Does not wait.
    /// </summary>
    public void CheckSoon(string path)
    {
        if (Exclude?.Invoke(Path.GetRelativePath(root, path), false) == true) return;
        lock (_soon)
        {
            if (_soon.Count < SoonKept || _soon.ContainsKey(path))
            {
                _soon[path] = Stopwatch.GetTimestamp();
            }
            else
            {
                _overflow = Stopwatch.GetTimestamp();
            }
        }

        try
        {
            _soonWaiting.Release();
        }
        catch (SemaphoreFullException)
        {
            // Woken already.
        }
    }

    /// <summary>Wakes the looking at written files from its rest: one is waiting to be looked at.</summary>
    private readonly SemaphoreSlim _soonWaiting = new(0, 1);

    private async Task RunSoonAsync(CancellationToken cancellationToken)
    {
        var every = TimeSpan.FromMilliseconds(Math.Clamp(options.WrittenSettle.TotalMilliseconds / 4, 50, 5000));
        try
        {
            if (_catchingUp)
            {
                FinishWalk();
            }

            while (true)
            {
                // With nothing written waiting, it rests until something is: looking every few seconds for nothing woke
                // the service all day, in every folder.
                bool none;
                lock (_soon)
                {
                    none = _soon.Count == 0 && _overflow is null;
                }

                if (none)
                {
                    await _soonWaiting.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                await Task.Delay(every, cancellationToken).ConfigureAwait(false);
                List<string> due;
                lock (_soon)
                {
                    due = [.. _soon.Where(w => Stopwatch.GetElapsedTime(w.Value) >= options.WrittenSettle).Select(w => w.Key)];
                    foreach (var path in due)
                    {
                        _soon.Remove(path);
                    }

                    if (_overflow is { } at && Stopwatch.GetElapsedTime(at) >= options.WrittenSettle)
                    {
                        _overflow = null;
                        _catchingUp = true;
                    }
                }

                foreach (var path in due)
                {
                    try
                    {
                        NodeStat stat;
                        using (var file = LinuxFs.Open(Libc.AT_FDCWD, path, Libc.O_PATH | Libc.O_NOFOLLOW, "open"))
                        {
                            stat = LinuxFs.Describe(file);
                        }

                        // Only what the engine cannot see: a file whose size and time are still as recorded.
                        if (stat.Kind == NodeKind.File && records.TryGet(stat.Id, out var record) && Same(record, stat))
                        {
                            Check(path, cancellationToken);
                        }
                    }
                    catch (Exception ex) when (ex is LinuxIoException or IOException)
                    {
                        // Gone, or not to be looked at: the next full pass says what there is to say.
                    }
                }

                if (_catchingUp)
                {
                    SayProgress(now: true);
                    FinishWalk();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped.
        }

        void FinishWalk()
        {
            CatchUp(cancellationToken);
            _catchingUp = false;
            if (!cancellationToken.IsCancellationRequested) SayProgress(now: true);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_notReadLock)
        {
            _notReadTimer?.Dispose();
            _notReadTimer = null;
        }

        await _stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_running, _runningSoon).WaitAsync(StopLimit).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // A read stuck on the disk: it is let go of, and nothing it finds later is used.
            logger.LogWarning("The integrity check did not stop in time; it is left to finish on its own");
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await NapAsync(options.StartDelay, cancellationToken).ConfigureAwait(false);

            while (true)
            {
                var due = _asked
                    || records.PassStartedUtc is not null
                    || records.LastPassFinishedUtc is not { } last
                    || DateTime.UtcNow - last >= (Interval?.Invoke() ?? options.Interval);

                if (due)
                {
                    try
                    {
                        _passRate = ScheduledRate?.Invoke() ?? _rate;
                        if (!_asked)
                            logger.LogDebug("Scheduled damage check reading at {BytesPerSecond} bytes per second", _passRate.BytesPerSecond);
                        _inPass = true;
                        Volatile.Write(ref _readThisPass, 0);
                        SayProgress(now: true);
                        await RunPassAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Never the end of checking: the pass is tried again later, from where it was.
                        logger.LogWarning("An integrity check pass failed ({ExceptionType}); it is tried again later", ex.GetType().Name);
                        await NapAsync(options.Recheck, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        _inPass = false;
                        SayProgress(now: true);
                    }
                }
                else
                {
                    await NapAsync(options.Recheck, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped.
        }
    }

    private async Task RunPassAsync(CancellationToken cancellationToken)
    {
        // The folder must be the one synced, before and after: an unplugged disk leaves an empty folder in its place, and
        // a pass over that must not be taken as "every file is gone".
        if (RootDevice() is not { } device)
        {
            logger.LogInformation("The integrity check waits: the sync folder is not in its place");
            await Task.Delay(options.Recheck, cancellationToken).ConfigureAwait(false);

            return;
        }

        var passStarted = records.BeginPass();
        var seen = new HashSet<long>();
        var errors = 0;

        foreach (var (path, stat) in FilesToCheck(device, () => errors++))
        {
            cancellationToken.ThrowIfCancellationRequested();
            seen.Add(stat.Id);
            if (records.TryGet(stat.Id, out var known) && known.CheckedUtc >= passStarted && Same(known, stat))
            {
                Interlocked.Increment(ref _readThisPass);
                SayProgress();
                // Checked already in this pass (it was stopped and resumed).
                continue;
            }

            await WaitWhileBusyAsync(cancellationToken).ConfigureAwait(false);
            if (!Check(path, cancellationToken))
            {
                errors++;
            }

            Interlocked.Increment(ref _readThisPass);
            SayProgress();
        }

        // Asked for, and done: the next one is the monthly one again.
        _asked = false;

        if (_stopping.IsCancellationRequested)
        {
            return;
        }

        // Records of files not seen are dropped only after a pass that saw everything it looked at, in the folder that
        // was synced, and did not lose most of the files at once (a folder emptied by mistake, or not all there).
        var recorded = records.Count;
        var lossy = recorded >= ManyRecords && seen.Count < recorded / 2;
        var whole = errors == 0 && RootDevice() == device && (!lossy || _lossWithheld);
        _lossWithheld = errors == 0 && lossy && !whole;
        if (!whole)
        {
            logger.LogWarning(
                "An integrity check pass ended without dropping any record: {Errors} errors, {Seen} files seen of {Known} recorded",
                errors,
                seen.Count,
                recorded);
            records.EndPass(seen, prune: false);

            return;
        }

        // A file still held as damaged keeps its record though it is gone from its place (saved over): Restore needs it.
        var keep = passEnded?.Invoke(seen);
        records.EndPass(keep is { Count: > 0 } ? [.. seen, .. keep] : seen, checkedFiles: seen.Count);
    }

    /// <summary>The device the sync folder is on, if the folder in its place is the one synced; null if not.</summary>
    private ulong? RootDevice()
    {
        try
        {
            using var folder = LinuxFs.OpenDirectory(Libc.AT_FDCWD, root);
            var stat = LinuxFs.Describe(folder);

            return rootId == 0 || stat.Id == rootId ? stat.Device : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// The files sync carries, found as sync finds them: not through links, not into another file system or btrfs
    /// subvolume, not the desktop Trash at the top, not the engine's temporary files. An entry that cannot be looked at
    /// is counted as an error and passed over; the rest of the folder is still checked.
    /// </summary>
    private IEnumerable<(string Path, NodeStat Stat)> FilesToCheck(ulong device, Action error)
    {
        var folders = new Stack<string>([root]);
        while (folders.TryPop(out var folder))
        {
            List<(string Name, NodeStat Stat)> entries = [];
            try
            {
                using var open = LinuxFs.OpenDirectory(Libc.AT_FDCWD, folder);
                foreach (var name in LinuxFs.ReadNames(open))
                {
                    _stopping.Token.ThrowIfCancellationRequested();
                    try
                    {
                        if (LinuxFs.TryDescribeAt(open.Value, name, out var stat))
                        {
                            entries.Add((name, stat));
                        }
                    }
                    catch (IOException)
                    {
                        error();
                    }
                }
            }
            catch (IOException)
            {
                error();

                continue;
            }

            var isRoot = ReferenceEquals(folder, root);
            foreach (var (name, stat) in entries)
            {
                if (!SyncExclusions.IsSyncable(name, stat, device, isRoot) || NeverSynced.IsLeftOutByTheEngine(name, stat.Kind == NodeKind.Directory))
                {
                    continue;
                }

                var path = Path.Combine(folder, name);
                // Reading an excluded local file must never give it a record of being synced.
                if (Exclude?.Invoke(Path.GetRelativePath(root, path), stat.Kind == NodeKind.Directory) == true)
                {
                    continue;
                }

                if (stat.Kind == NodeKind.Directory)
                {
                    folders.Push(path);
                }
                else
                {
                    yield return (path, stat);
                }
            }
        }
    }

    /// <summary>
    /// Synced files whose record says they are as they were (their size and time) that could not be read to be checked
    /// (no permission), by file ID, with their path from the folder: nothing shows they hold what the record says, so the
    /// folder names them and is not up to date, and they are tried again now and then (see <see cref="NotReadRecheck"/>).
    /// Read once more, a difference is reported as damage, as ever. Unsaid, an edit with its size and time put back sat
    /// in such a file with the folder up to date until a restart after it could be read (review of 8daf93c).
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> _notRead = new();
    private readonly Lock _notReadLock = new();
    private Timer? _notReadTimer;
    private int _notReadRechecking;

    /// <summary>See <see cref="_notRead"/>: by their path from the folder.</summary>
    public IReadOnlyCollection<string> NotRead => [.. _notRead.Values];

    /// <summary>How often the files that could not be read are tried again.</summary>
    internal TimeSpan NotReadRecheck { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>A file could not be read: kept as one not read, if its record says it should hold what it held.</summary>
    private void NoteNotRead(string path)
    {
        try
        {
            using var handle = LinuxFs.OpenPath(Libc.AT_FDCWD, path);
            var stat = LinuxFs.Describe(handle);
            if (stat.Kind == NodeKind.Directory || !records.TryGet(stat.Id, out var record) || !Same(record, stat))
            {
                return;
            }

            var relative = Path.GetRelativePath(root, path);
            if (_notRead.TryGetValue(stat.Id, out var was) && was == relative)
            {
                return;
            }

            _notRead[stat.Id] = relative;
            lock (_notReadLock)
            {
                if (!_stopping.IsCancellationRequested)
                {
                    _notReadTimer ??= new Timer(_ => RecheckNotRead(), null, NotReadRecheck, NotReadRecheck);
                }
            }

            Progressed?.Invoke();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Gone meanwhile, or not to be looked at at all: nothing to keep.
        }
    }

    /// <summary>Tries each file that could not be read again, where it is now (found by its ID if it moved).</summary>
    private void RecheckNotRead()
    {
        if (Interlocked.Exchange(ref _notReadRechecking, 1) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var token = _stopping.Token;
                foreach (var (id, relative) in _notRead.ToArray())
                {
                    token.ThrowIfCancellationRequested();
                    var path = Path.Combine(root, relative);
                    if (IdAt(path) != id)
                    {
                        // Moved or renamed meanwhile (by the Drive, say): looked for by its ID.
                        string? found = null;
                        if (RootDevice() is { } device)
                        {
                            foreach (var (each, stat) in FilesToCheck(device, static () => { }))
                            {
                                if (stat.Id == id)
                                {
                                    found = each;
                                    break;
                                }
                            }
                        }

                        if (found is null)
                        {
                            _notRead.TryRemove(id, out _);
                            Progressed?.Invoke();
                            continue;
                        }

                        path = found;
                        _notRead[id] = Path.GetRelativePath(root, path);
                    }

                    Check(path, token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // Stopped, or the folder not to be looked at now: the next try says.
            }
            finally
            {
                Volatile.Write(ref _notReadRechecking, 0);
                lock (_notReadLock)
                {
                    if (_notRead.IsEmpty)
                    {
                        _notReadTimer?.Dispose();
                        _notReadTimer = null;
                    }
                }
            }
        });
    }

    private static long IdAt(string path)
    {
        try
        {
            using var handle = LinuxFs.OpenPath(Libc.AT_FDCWD, path);

            return LinuxFs.Describe(handle).Id;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Whether a file, by ID, is not to be opened now: one being put back from the Drive. The restore holds a lease on
    /// it, which any open breaks, and the restore then stops as if a program had opened the file: a damaged file is
    /// checked again and again (review of c844157, finding 1).
    /// </summary>
    public Func<long, bool>? LeftAlone { get; init; }

    /// <summary>
    /// Whether a file, by ID, is held as damaged: its record is what it held when last synced, and the Drive's copy is
    /// checked against it when the file is put back, so it is not made anew from what the file holds now, whatever was
    /// written into it since (a restore stopped part-way left it partly the Drive's copy, with a new time, and the next
    /// pass took that for an edit and recorded it: Restore was then refused, as if the Drive's copy were another version:
    /// review of 01a6a8d, finding 9).
    /// </summary>
    public Func<long, bool>? HeldAsDamaged { get; init; }

    /// <summary>Checks one file; false if it could not be looked at.</summary>
    private bool Check(string path, CancellationToken cancellationToken)
    {
        // Known by a handle that does not open the file's content (O_PATH), which a lease does not count.
        if (LeftAlone is { } leftAlone && leftAlone(IdAt(path)))
        {
            return true;
        }

        ContentReading reading;
        try
        {
            // Asked for by the user: as fast as the disk reads. Otherwise at the gentle rate, which keeps it unnoticed.
            reading = ContentReader.Read(path, _asked ? ReadRate.Unlimited : (_passRate ?? _rate), cancellationToken);
        }
        catch (IOException ex)
        {
            logger.LogInformation("A file could not be checked: {ExceptionType}", ex.GetType().Name);
            NoteNotRead(path);

            return false;
        }

        var stat = reading.Stat;
        if (_notRead.TryRemove(stat.Id, out _))
        {
            Progressed?.Invoke();
        }

        switch (reading.Outcome)
        {
            case ReadOutcome.NotAFile or ReadOutcome.Changed:
                return true;

            case ReadOutcome.Unreadable:
                Report(stat.Id, path, IntegrityProblem.Unreadable);

                return true;
        }

        var hashes = reading.Hashes!;
        var recorded = records.TryGet(stat.Id, out var record);
        if (recorded && !Same(record, stat) && HeldAsDamaged?.Invoke(stat.Id) == true)
        {
            return true;
        }

        if (!recorded || !Same(record, stat))
        {
            // No record yet, or an edit since the last one (which the engine uploads as usual): this is now the record.
            records.Baseline(stat.Id, stat.Size, stat.LastWriteTimeUtc, hashes);

            return true;
        }

        if (record.Sha256.AsSpan().SequenceEqual(hashes.Sha256))
        {
            records.Checked(stat.Id, record.Sha256, hashes.ObservedUtc);

            return true;
        }

        Report(stat.Id, path, IntegrityProblem.ContentChanged);

        return true;
    }

    private static bool Same(ContentRecord record, NodeStat stat) => record.Size == stat.Size && record.LastWriteTimeUtc == stat.LastWriteTimeUtc;

    private void Report(long fileId, string path, IntegrityProblem problem)
    {
        if (_stopping.IsCancellationRequested)
        {
            return;
        }

        logger.LogWarning("A file in a sync folder is damaged ({Problem})", problem);
        found(new IntegrityFinding(fileId, path, problem, DateTime.UtcNow));
    }

    private async Task WaitWhileBusyAsync(CancellationToken cancellationToken)
    {
        // Syncing comes first, always; on battery only when the user did not ask for it.
        while (folderBusy() || (!_asked && options.OnBattery()))
        {
            await Task.Delay(_asked ? TimeSpan.FromSeconds(2) : options.Recheck, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>Whether the computer is running on battery, from the kernel's power supply list.</summary>
internal static class PowerSupply
{
    private const string Root = "/sys/class/power_supply";

    public static bool OnBattery() => OnBattery(Root);

    /// <param name="root">Where the kernel lists the power supplies; another folder in tests.</param>
    internal static bool OnBattery(string root)
    {
        try
        {
            if (!Directory.Exists(root))
            {
                return false;
            }

            // A battery that is discharging: nothing else powers the computer. That holds however it is charged (a
            // laptop charged over USB-C has no "Mains" supply), and a desktop has no battery. The computer's own
            // battery, that is: a wireless mouse, keyboard, headset or game controller is listed here too, as a
            // battery that is discharging (it always is), told apart by its scope, "Device". Taken for the computer's
            // own, it kept the check from ever running on a desktop with a wireless mouse.
            return Directory.GetDirectories(root).Any(s => Read(s, "type") == "Battery" && Read(s, "status") == "Discharging" && Read(s, "scope") != "Device");
        }
        catch (IOException)
        {
            return false;
        }

        static string? Read(string supply, string name)
        {
            var path = Path.Combine(supply, name);

            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
    }
}
