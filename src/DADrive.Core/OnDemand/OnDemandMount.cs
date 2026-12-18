// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using DADrive.Ipc;
using DADrive.Sync.Linux.FileSystem.OnDemand;

namespace DADrive.Core.OnDemand;

/// <summary>What a program that opened a file on the mount is, as the mount saw it.</summary>
/// <param name="Path">The file, below the folder.</param>
/// <param name="ProcessId">The program's process (a thread of it).</param>
/// <param name="Program">Its name, as the kernel has it (at most 15 characters).</param>
public sealed record MountOpen(string Path, int ProcessId, string Program);

/// <summary>
/// The mount of one folder with files on demand: dadrive-mount, started on the folder's store at the place the user
/// chose, and the service's side of its line (its standard input and output). A program that opens a file whose content
/// is not here waits while the store fetches it (<see cref="OnDemandStore.FetchAsync"/>). A read-only video can
/// instead receive verified ranges. The helper is told of changes to the store so it can invalidate stale entries.
/// </summary>
/// <remarks>
/// <para>
/// While nothing is mounted, the place is an empty folder nothing can be written into (it is made read-only), so that a
/// program never saves beside the drive believing it saved into it. A mount left by a helper that ended (a crash, a
/// killed service) is cleared before the next. Every wait has a limit: the helper must say it has mounted within
/// <see cref="StartLimit"/>, and must end within <see cref="StopLimit"/> once told to; past that it is killed, and the
/// mount let go of lazily (a program still in it keeps it until it leaves; nothing new reaches it).
/// </para>
/// </remarks>
public sealed class OnDemandMount : IAsyncDisposable
{
    public static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(10);

    /// <summary>How often a fetch under way tells the mount it goes on (the mount gives up after a minute without word).</summary>
    private static readonly TimeSpan ProgressEvery = TimeSpan.FromSeconds(5);

    /// <summary>The longest line taken from the helper: a fetch request is a path and a few numbers.</summary>
    private const int MostLine = 64 * 1024;

    private readonly OnDemandStore _store;
    private readonly string _mountPath;
    private readonly string _helperPath;
    private readonly ILogger _logger;
    internal OpenMountedVideo? OpenVideo { get; init; }

    /// <summary>How long a video's open waits for its first part before it is given up as too slow to play from the Drive.</summary>
    internal TimeSpan StreamLimit { get; init; } = MountedVideo.Limit;

    /// <summary>Why a video whose part did not come in time could not be played, in words for the user (<see cref="MountedVideo.TooSlow"/>).</summary>
    internal Func<string>? TooSlow { get; init; }

    private string WhyTooSlow() => TooSlow?.Invoke() ?? MountedVideo.TooSlow(StreamLimit, 0);
    private readonly ConcurrentDictionary<long, MountedVideo> _videos = new();
    private int _videosClosed;
    private readonly ConcurrentDictionary<long, CancellationTokenSource> _fetches = new();

    /// <summary>When each fetch under way was asked for (<see cref="Stopwatch.GetTimestamp"/>).</summary>
    private readonly ConcurrentDictionary<long, long> _asked = new();

    /// <summary>How long the last <see cref="OpensTimed"/> fetches answered took, in <see cref="Stopwatch"/> ticks, round.</summary>
    private readonly long[] _openTimes = new long[OpensTimed];
    private readonly Lock _timesGate = new();
    private long _answered;

    /// <summary>How many of the last fetches answered <see cref="Report"/> takes its times from.</summary>
    private const int OpensTimed = 1024;
    private readonly TaskCompletionSource _mounted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Process? _process;
    private MountLine? _line;
    private int _stopping;

    /// <param name="helperPath">dadrive-mount; next to the service's own program when not given.</param>
    public OnDemandMount(OnDemandStore store, string mountPath, ILogger logger, string? helperPath = null)
    {
        if (!Path.IsPathRooted(mountPath))
        {
            throw new ArgumentException("A mount's place must be a full path", nameof(mountPath));
        }

        _store = store;
        _mountPath = Path.TrimEndingDirectorySeparator(mountPath);
        _logger = logger;
        _helperPath = helperPath ?? Path.Combine(AppContext.BaseDirectory, "dadrive-mount");
    }

    /// <summary>
    /// Says whether a program may have a file fetched by opening it, and if not why: a refusal is given to the program as
    /// "permission denied", and nothing is downloaded. It may take its time (the brake waits for the user's answer): the
    /// mount is told meanwhile that the open goes on. Everything is allowed when not set.
    /// </summary>
    public Func<MountOpen, CancellationToken, Task<string?>>? Refuse { get; init; }

    /// <summary>How long the helper may take nothing said to it before it is ended; <see cref="MountLine.NoProgressLimit"/> when not set.</summary>
    internal TimeSpan? NoProgressLimit { get; init; }

    /// <summary>How many times the changes held for the helper were dropped for one word that everything may have changed.</summary>
    internal int Refreshes => _line?.Refreshes ?? 0;

    /// <summary>Told of each file fetched for a program, and of each refused: the open, and the refusal (null when fetched).</summary>
    public event Action<MountOpen, string?>? Opened;

    /// <summary>Told of each file that could not be fetched for a program (not of one it gave up): the open, and why, in words for the user.</summary>
    public event Action<MountOpen, string>? Failed;

    /// <summary>Why a fetch failed, in words for the user.</summary>
    internal static string WhyFailed(FileSystemErrorCode code) => code switch
    {
        FileSystemErrorCode.Offline => "its folder is paused, or not syncing just now.",
        FileSystemErrorCode.FreeSpaceExceeded => "there is not enough room for it on this computer's disk (a download always leaves 512 MB free).",
        FileSystemErrorCode.TimedOut => "nothing of it arrived for a minute: is the connection to Proton down?",
        FileSystemErrorCode.IntegrityFailure => "it did not pass DA Drive's checks, and nothing of it was given to the program.",
        FileSystemErrorCode.PathNotFound or FileSystemErrorCode.ObjectNotFound => "it is no longer on your Drive.",
        _ => "it could not be downloaded.",
    };

    /// <summary>Completes when the helper has ended, for whatever reason: its exit code, or null if it was let go of.</summary>
    public Task Ended => _ended.Task;

    /// <summary>Whether the helper ended without being told to.</summary>
    public bool EndedByItself { get; private set; }

    /// <summary>
    /// Whether the mount was ended from outside (ejected in a file manager, or <c>fusermount3 -u</c>): the user's doing,
    /// and so never undone by mounting it again unasked.
    /// </summary>
    public bool Ejected { get; private set; }

    /// <summary>The helper's exit code when the mount was ended from outside.</summary>
    private const int EjectedExitCode = 10;

    /// <summary>
    /// Mounts the store at the place: clears a mount left there before, starts the helper, and waits for it to say it is
    /// mounted. Throws, with why in words, if it cannot.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_helperPath))
        {
            throw new MountException("DA Drive's mount program is missing from this installation.");
        }

        if (MountTable.FindFuse3() is null)
        {
            throw new MountException("fusermount3 is not installed: install your distribution's fuse3 package to use folders with files on demand.");
        }

        await MountTable.ClearLeftOverAsync(_mountPath, _logger, cancellationToken).ConfigureAwait(false);
        MountPoint.Prepare(_mountPath);

        var start = new ProcessStartInfo(_helperPath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
        };
        start.ArgumentList.Add(_store.StorePath);
        start.ArgumentList.Add(_mountPath);
        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
        start.Environment["LANG"] = "C.UTF-8";
        // With rules, every rename and link is asked about (the mount does not know them); without, only one to a name
        // that is not valid text, which sync leaves out whatever the rules.
        start.Environment["DADRIVE_CHECK_MOVES"] = _store.IsExcluded is null ? "names" : "rules";

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new MountException("DA Drive's mount program could not be started.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            MountPoint.Protect(_mountPath);
            throw new MountException($"DA Drive's mount program could not be started (error {ex.NativeErrorCode}).");
        }

        _process = process;

        // Written as bytes, by the line's one writer: nothing else writes to the helper.
        _line = new MountLine(process.StandardInput.BaseStream, () => OnLineStalled(process), NoProgressLimit);
        _store.Changed += OnStoreChanged;
        _ = Task.Run(() => ReadAsync(process));
        _ = Task.Run(() => LogErrorsAsync(process));
        _ = Task.Run(() => WatchAsync(process));

        try
        {
            await Task.WhenAny(_mounted.Task, _ended.Task).WaitAsync(StartLimit, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            await StopAsync().ConfigureAwait(false);
            if (ex is OperationCanceledException)
            {
                throw;
            }

            throw new MountException("The folder could not be mounted in time.");
        }

        if (!_mounted.Task.IsCompleted)
        {
            await StopAsync().ConfigureAwait(false);
            throw new MountException("The folder could not be mounted: " + (_lastError ?? "the mount program ended."));
        }

        _store.MountPath = _mountPath;
        _logger.LogInformation("A folder with files on demand is mounted");
    }

    /// <summary>Unmounts and ends the helper, within <see cref="StopLimit"/>; then the place is made read-only again.</summary>
    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopping, 1) == 1)
        {
            await _ended.Task.WaitAsync(StopLimit + StopLimit).ConfigureAwait(false);

            return;
        }

        _store.Changed -= OnStoreChanged;
        _store.MountPath = null;
        CloseVideos();
        foreach (var fetch in _fetches.Values)
        {
            Cancel(fetch);
        }

        if (_process is { } process)
        {
            _line?.Quit();
            try
            {
                await process.WaitForExitAsync().WaitAsync(StopLimit).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("DA Drive's mount program did not end when told to; it is ended");
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }
            }
        }

        _store.ForgetWriting();

        // Whatever the helper did or did not do on its way out: nothing of the mount is left to hang anyone.
        await MountTable.ClearLeftOverAsync(_mountPath, _logger, CancellationToken.None).ConfigureAwait(false);
        MountPoint.Protect(_mountPath);
        _ended.TrySetResult();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _process?.Dispose();
    }

    private string? _lastError;

    private async Task LogErrorsAsync(Process process)
    {
        try
        {
            while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                // The helper's own words name no file, but fusermount3, which it runs, writes to the same place and
                // names the mount's (manual check of 18 December): such a line only where names may be.
                _lastError = line.Length > 300 ? line[..300] : line;
                if (_lastError.Contains('/', StringComparison.Ordinal))
                {
                    _logger.LogInformation("Mount: a line that names a place, left out of the normal log");
                    _logger.LogDebug("Mount: {Line}", _lastError);
                }
                else
                {
                    _logger.LogInformation("Mount: {Line}", _lastError);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private async Task WatchAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
        }

        if (Volatile.Read(ref _stopping) == 0)
        {
            EndedByItself = true;
            _store.ForgetWriting();
            Ejected = SafeExitCode(process) == EjectedExitCode;
            if (Ejected)
            {
                _logger.LogInformation("A folder with files on demand was unmounted from outside DA Drive");
            }
            else
            {
                _logger.LogWarning("DA Drive's mount program ended by itself (exit code {ExitCode})", SafeExitCode(process));
            }
            _store.Changed -= OnStoreChanged;
            _store.MountPath = null;
            CloseVideos();
            foreach (var fetch in _fetches.Values)
            {
                Cancel(fetch);
            }

            await MountTable.ClearLeftOverAsync(_mountPath, _logger, CancellationToken.None).ConfigureAwait(false);
            MountPoint.Protect(_mountPath);
        }

        _ended.TrySetResult();
    }

    private static int? SafeExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private async Task ReadAsync(Process process)
    {
        try
        {
            var reader = process.StandardOutput;
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length > MostLine)
                {
                    _logger.LogWarning("A line from the mount program was too long; it is ended");
                    break;
                }

                Take(line);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private void Take(string line)
    {
        JsonObject? message;
        try
        {
            message = JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            message = null;
        }

        if (message is null)
        {
            _logger.LogWarning("A line from the mount program was not understood");

            return;
        }

        if (message["mounted"] is not null)
        {
            _mounted.TrySetResult();
        }
        else if (message["givenUp"]?.GetValueKind() == JsonValueKind.Number && message["givenUp"]!.GetValue<long>() is var given)
        {
            if (_fetches.TryRemove(given, out var fetch))
            {
                Cancel(fetch);
            }
            CloseVideo(given);
        }
        else if (message["read"]?.GetValueKind() == JsonValueKind.Number)
        {
            var id = message["read"]!.GetValue<long>();
            if (message["video"] is JsonValue handleNode && handleNode.TryGetValue<long>(out var handle)
                && message["offset"] is JsonValue offsetNode && offsetNode.TryGetValue<long>(out var offset)
                && message["size"] is JsonValue sizeNode && sizeNode.TryGetValue<int>(out var size))
            {
                _ = Task.Run(() => ReadVideoAsync(id, handle, offset, size));
            }
            else
            {
                _line?.Answer(id, Errno.Invalid);
            }
        }
        else if (message["writing"]?.GetValueKind() == JsonValueKind.Number)
        {
            _store.NoteWriting(message["writing"]!.GetValue<ulong>(), message["open"]?.GetValueKind() == JsonValueKind.True);
        }
        else if (message["moveCheck"]?.GetValueKind() == JsonValueKind.Number)
        {
            // An item leaves sync by a rename or link to a name the rules leave out, to a name Proton's engine leaves out
            // (a temporary file's, as "x.tmp": live-readiness review of 16 December, finding 2), or to one that is not
            // valid text (to: none), which sync never holds. Only what is here may: a placeholder outside sync could no
            // longer be fetched, and its content would be in the Drive's trash only. So is a folder moved within sync,
            // where a rule about a path may leave part of it out. Everything else goes ahead at once.
            var id = message["moveCheck"]!.GetValue<long>();
            var result = Errno.Invalid;
            string? to = null;
            if (message["from"] is JsonValue source && source.TryGetValue<string>(out var from)
                && message.TryGetPropertyValue("to", out var target) && (target is null || target is JsonValue place && place.TryGetValue(out to))
                && message["directory"] is JsonValue kind && kind.TryGetValue<bool>(out var directory))
            {
                var link = message["link"]?.GetValueKind() == JsonValueKind.True;
                var excluded = _store.IsExcluded;
                var included = !DADrive.Sync.Linux.FileSystem.NeverSynced.IsLeftOutByTheEngineAt(from, directory) && (excluded is null || !excluded(from, directory));
                var leaving = included && (to is null || DADrive.Sync.Linux.FileSystem.NeverSynced.IsLeftOutByTheEngineAt(to, directory) || excluded?.Invoke(to, directory) == true);
                if (!included || (!leaving && !directory))
                {
                    result = 0;
                }
                else if (_store.CheckMove is { } check)
                {
                    // The pipe reader must remain available for other programs and cancellations.
                    var reply = _line;
                    _ = Task.Run(() => CheckMove(reply, id, check, new MoveCheck(from, to, directory, link, leaving)));
                    return;
                }
                else
                {
                    result = leaving ? Errno.Denied : 0;
                }
            }
            _line?.Answer(id, result);
        }
        else if (message["empty"]?.GetValueKind() == JsonValueKind.Number)
        {
            var id = message["empty"]!.GetValue<long>();
            var path = message["path"]?.GetValue<string>();
            var inode = message["inode"]?.GetValueKind() == JsonValueKind.Number ? message["inode"]!.GetValue<ulong>() : 0;
            _ = EmptyAsync(id, path, inode);
        }
        else if (message["fetch"]?.GetValueKind() == JsonValueKind.Number)
        {
            var id = message["fetch"]!.GetValue<long>();
            var path = message["path"]?.GetValue<string>();
            var inode = message["inode"]?.GetValueKind() == JsonValueKind.Number ? message["inode"]!.GetValue<ulong>() : 0;
            var pid = message["pid"]?.GetValueKind() == JsonValueKind.Number ? message["pid"]!.GetValue<int>() : 0;
            var program = message["program"]?.GetValue<string>() ?? string.Empty;
            if (path is null || inode == 0)
            {
                _line?.Answer(id, Errno.Invalid);

                return;
            }

            var cancel = new CancellationTokenSource();
            if (!_fetches.TryAdd(id, cancel))
            {
                cancel.Dispose();

                return;
            }

            _asked[id] = Stopwatch.GetTimestamp();

            var canStream = message["video"]?.GetValueKind() == JsonValueKind.True;
            _ = FetchAsync(id, new MountOpen(path, pid, program), inode, canStream, cancel);
        }
    }

    internal bool ReleaseIdleBlocks(TimeSpan idle)
    {
        var released = false;
        foreach (var video in _videos) released |= video.Value.ReleaseIdleBlocks(idle);
        return released;
    }

    private void CloseVideo(long handle)
    {
        if (_videos.TryRemove(handle, out var video)) video.Dispose();
    }

    private void CloseVideos()
    {
        Volatile.Write(ref _videosClosed, 1);
        foreach (var handle in _videos.Keys) CloseVideo(handle);
    }

    private static void CheckMove(MountLine? reply, long id, Action<MoveCheck, CancellationToken> check, MoveCheck move)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            check(move, limit.Token);
            limit.Token.ThrowIfCancellationRequested();
            reply?.Answer(id, 0);
        }
        catch (UnauthorizedAccessException) { reply?.Answer(id, Errno.Denied); }
        catch (Exception)
        {
            // Not told in time, or failed: refused, at once rather than at the helper's own limit.
            reply?.Answer(id, Errno.IO);
        }
    }

    private async Task ReadVideoAsync(long id, long handle, long offset, int size)
    {
        using var cancel = new CancellationTokenSource();
        if (!_fetches.TryAdd(id, cancel)) return;
        try
        {
            if (_videos.TryGetValue(handle, out var video))
            {
                var bytes = await video.ReadAsync(offset, size, cancel.Token).ConfigureAwait(false);
                cancel.Token.ThrowIfCancellationRequested();
                if (_videos.ContainsKey(handle))
                {
                    _line?.Answer(id, 0, data: bytes);
                    return;
                }
            }
            _line?.Answer(id, Errno.IO);
        }
        catch (Exception ex)
        {
            _line?.Answer(id, Errno.IO);
            if (_videos.TryRemove(handle, out var failed))
            {
                failed.Dispose();
                _logger.LogWarning("A file on the mount could not be read: {ExceptionType}", ex.GetType().Name);
                Failed?.Invoke(failed.Open, ex is TimeoutException ? WhyTooSlow() : "DA Drive could not read and verify the requested part of the file.");
            }
        }
        finally
        {
            _fetches.TryRemove(id, out _);
        }
    }

    private async Task FetchAsync(long id, MountOpen open, ulong inode, bool canStream, CancellationTokenSource cancel)
    {
        // "Done" is said only of a fetch that ended well: whatever else happens, the program is told an error.
        var answer = Errno.IO;
        long videoSize = 0;
        try
        {
            // Word goes on while the open waits, for the user's answer as for the engine and the bytes.
            using var heartbeat = new Timer(_ => _line?.Progress(id), null, ProgressEvery, ProgressEvery);
            if (Refuse is { } refuse && await refuse(open, cancel.Token).ConfigureAwait(false) is { } refusal)
            {
                answer = Errno.Denied;
                Opened?.Invoke(open, refusal);

                return;
            }

            if (canStream && OpenVideo is { } start)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
                limit.CancelAfter(StreamLimit);
                var token = limit.Token;
                var opening = Task.Run(() => start(open, inode, token), token);
                MountedVideo? video;
                try
                {
                    video = await opening.WaitAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // A late answer must never take a slot or reach a program that already gave up.
                    _ = opening.ContinueWith(static task =>
                    {
                        if (task.IsCompletedSuccessfully) task.Result?.Dispose();
                        else _ = task.Exception;
                    }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                    if (cancel.IsCancellationRequested)
                    {
                        throw;
                    }

                    // The first part did not come in time: the program is given an error, and the user is told what the
                    // matter is. It said "could not be downloaded" and no more (review of 15 December).
                    _logger.LogWarning("A video opened on a mount did not start within its limit");
                    Failed?.Invoke(open, WhyTooSlow());

                    return;
                }
                if (video is not null)
                {
                    if (!_videos.TryAdd(id, video))
                    {
                        video.Dispose();
                        return;
                    }
                    if (limit.IsCancellationRequested || Volatile.Read(ref _videosClosed) != 0)
                    {
                        CloseVideo(id);
                        return;
                    }
                    videoSize = video.Size;
                    answer = 0;
                    Opened?.Invoke(open, null);
                    return;
                }
            }

            var lastWord = Stopwatch.GetTimestamp();
            var progress = new Progress(() =>
            {
                if (Stopwatch.GetElapsedTime(Interlocked.Read(ref lastWord)) >= ProgressEvery)
                {
                    Interlocked.Exchange(ref lastWord, Stopwatch.GetTimestamp());
                    _line?.Progress(id);
                }
            });

            await _store.FetchAsync(open.Path, inode, progress, cancel.Token).ConfigureAwait(false);
            answer = 0;
            Opened?.Invoke(open, null);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            answer = Errno.Interrupted;
        }
        catch (FileSystemClientException ex)
        {
            answer = Errno.Of(ex.ErrorCode);
            _logger.LogWarning("A file opened on a mount could not be fetched: {ErrorCode}", ex.ErrorCode);
            Failed?.Invoke(open, WhyFailed(ex.ErrorCode));
        }
        catch (Exception ex)
        {
            // Whatever it was (the engine's own exceptions among them): the open fails, and says so. (Not when the file
            // was fetched and only telling of it failed.)
            _logger.LogWarning("A file opened on a mount could not be fetched: {ExceptionType}", ex.GetType().Name);
            if (answer != 0)
            {
                Failed?.Invoke(open, WhyFailed(ex is Proton.Drive.Sdk.Nodes.Download.DataIntegrityException
                    ? FileSystemErrorCode.IntegrityFailure : FileSystemErrorCode.Unknown));
            }
        }
        finally
        {
            _fetches.TryRemove(id, out _);
            cancel.Dispose();

            // Counted before it is answered: a program that has its file is in the report.
            if (_asked.TryRemove(id, out var asked))
            {
                var took = Stopwatch.GetTimestamp() - asked;
                lock (_timesGate)
                {
                    _openTimes[_answered % OpensTimed] = took;
                    _answered++;
                }
            }

            _line?.Answer(id, answer, videoSize);
        }
    }

    /// <summary>
    /// How the mount is doing, for finding out how it holds up under load (the service's <c>mountsInfo</c>): its
    /// program's memory, descriptors and threads (the child that announces changes counted in), the opens waiting for
    /// their files and how long the oldest has, how long the last answered took, and what is still to be said to it.
    /// </summary>
    internal MountReport Report(int folderId, string state)
    {
        var now = Stopwatch.GetTimestamp();
        var waiting = _asked.Values.ToArray();
        long answered;
        long[] times;
        lock (_timesGate)
        {
            answered = _answered;
            times = _openTimes.AsSpan(0, (int)Math.Min(answered, OpensTimed)).ToArray();
        }

        Array.Sort(times);
        double? Percentile(double p) => times.Length == 0 ? null : Math.Round(Stopwatch.GetElapsedTime(0, times[(int)Math.Ceiling(p * times.Length) - 1]).TotalMilliseconds, 2);
        var line = _line?.Report();
        var program = ProgramUse(_process);

        return new MountReport(
            folderId,
            state,
            program?.ProcessId,
            program?.PrivateBytes,
            program?.ProportionalBytes,
            program?.Descriptors,
            program?.Threads,
            waiting.Length,
            waiting.Length == 0 ? null : Math.Round(Stopwatch.GetElapsedTime(waiting.Min(), now).TotalSeconds, 3),
            answered,
            Percentile(0.5),
            Percentile(0.95),
            Percentile(1),
            line?.Queued ?? 0,
            line?.QueuedChangeBytes ?? 0,
            line?.Oldest is { } oldest ? Math.Round(oldest.TotalSeconds, 3) : null,
            line?.Writing is { } writing ? Math.Round(writing.TotalSeconds, 3) : null,
            line?.Refreshes ?? 0);
    }

    private sealed record ProgramUseInfo(int ProcessId, long PrivateBytes, long? ProportionalBytes, int Descriptors, int Threads);

    /// <summary>
    /// The mount program's memory (private, and proportional, which shares what it shares with others among them) with
    /// its children's, its descriptors and its threads, from /proc; null if it is not running.
    /// </summary>
    private static ProgramUseInfo? ProgramUse(Process? process)
    {
        int pid;
        try
        {
            if (process is null || process.HasExited)
            {
                return null;
            }

            pid = process.Id;
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        try
        {
            var (privateBytes, threads) = Status(pid);
            var proportional = Proportional(pid);
            int descriptors;
            try
            {
                descriptors = Directory.EnumerateFileSystemEntries($"/proc/{pid}/fd").Count();
            }
            catch (UnauthorizedAccessException)
            {
                descriptors = 0;
            }

            foreach (var child in Children(pid))
            {
                var (childPrivate, _) = Status(child);
                privateBytes += childPrivate;
                proportional += Proportional(child);
            }

            return new ProgramUseInfo(pid, privateBytes, proportional, descriptors, threads);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ended meanwhile.
            return null;
        }

        static (long PrivateBytes, int Threads) Status(int pid)
        {
            long privateBytes = 0;
            var threads = 0;
            foreach (var line in File.ReadLines($"/proc/{pid}/status"))
            {
                if (line.StartsWith("RssAnon:", StringComparison.Ordinal))
                {
                    privateBytes = Kibibytes(line) * 1024;
                }
                else if (line.StartsWith("Threads:", StringComparison.Ordinal) && int.TryParse(line.AsSpan(8).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var count))
                {
                    threads = count;
                }
            }

            return (privateBytes, threads);
        }

        static long? Proportional(int pid)
        {
            try
            {
                foreach (var line in File.ReadLines($"/proc/{pid}/smaps_rollup"))
                {
                    if (line.StartsWith("Pss:", StringComparison.Ordinal))
                    {
                        return Kibibytes(line) * 1024;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            return null;
        }

        static IEnumerable<int> Children(int pid)
        {
            string text;
            try
            {
                text = File.ReadAllText($"/proc/{pid}/task/{pid}/children");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return [];
            }

            return text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t => int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var child) ? child : 0).Where(c => c > 0);
        }

        static long Kibibytes(string line)
        {
            var value = line.AsSpan(line.IndexOf(':') + 1).Trim();
            if (value.EndsWith("kB", StringComparison.Ordinal))
            {
                value = value[..^2].Trim();
            }

            return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var kib) ? kib : 0;
        }
    }

    private async Task EmptyAsync(long id, string? path, ulong inode)
    {
        var answer = Errno.IO;
        try
        {
            if (path is null || inode == 0)
            {
                answer = Errno.Invalid;
            }
            else
            {
                await _store.EmptyAsync(path, inode, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                answer = 0;
            }
        }
        catch (FileSystemClientException ex)
        {
            answer = Errno.Of(ex.ErrorCode);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("A file opened on a mount to be replaced could not be made empty: {ExceptionType}", ex.GetType().Name);
        }

        _line?.Answer(id, answer);
    }

    private sealed class Progress(Action report) : IProgress<long>
    {
        public void Report(long value) => report();
    }

    private void OnStoreChanged(long parentId, string name, long id, bool gone)
    {
        // The mount knows items by their inode numbers: the low half of a file ID on ext4 (see FileId), all of it on btrfs.
        _line?.Changed(InodeOf(parentId), name, InodeOf(id), gone);
    }

    private ulong InodeOf(long id) => id == 0 ? 0 : _store.InodeOf(id);

    /// <summary>
    /// The helper took nothing said to it within <see cref="MountLine.NoProgressLimit"/>: it no longer reads, so no
    /// program waiting on it would be answered, and part of a line may be in its pipe. It is ended; whoever keeps the
    /// mount sees it end by itself, and mounts again.
    /// </summary>
    private void OnLineStalled(Process process)
    {
        if (Volatile.Read(ref _stopping) == 0)
        {
            _logger.LogWarning("DA Drive's mount program took nothing said to it for {Seconds} seconds; it is ended", (NoProgressLimit ?? MountLine.NoProgressLimit).TotalSeconds);
        }

        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
        }
    }

    private static void Cancel(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>What a program is told when its file is not fetched: the numbers of Linux's errors.</summary>
    private static class Errno
    {
        public const int IO = 5;
        public const int Interrupted = 4;
        public const int Denied = 13;
        public const int Invalid = 22;
        private const int NotFound = 2;
        private const int TryAgain = 11;
        private const int NoSpace = 28;
        private const int TimedOut = 110;

        public static int Of(FileSystemErrorCode code) => code switch
        {
            FileSystemErrorCode.FreeSpaceExceeded => NoSpace,
            FileSystemErrorCode.PathNotFound or FileSystemErrorCode.ObjectNotFound or FileSystemErrorCode.DirectoryNotFound => NotFound,
            FileSystemErrorCode.IdentityMismatch or FileSystemErrorCode.MetadataMismatch or FileSystemErrorCode.SharingViolation => TryAgain,
            FileSystemErrorCode.TimedOut => TimedOut,
            FileSystemErrorCode.Cancelled => Interrupted,
            FileSystemErrorCode.UnauthorizedAccess => Denied,
            _ => IO,
        };
    }
}

/// <summary>Why a folder with files on demand could not be mounted, in words for the user.</summary>
public sealed class MountException(string message) : Exception(message);
