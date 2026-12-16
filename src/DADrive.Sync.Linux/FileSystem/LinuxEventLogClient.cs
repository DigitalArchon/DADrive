// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using DADrive.Sync.Linux.FileSystem.Watcher;
using DADrive.Sync.Safety;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>
/// Feeds the engine the changes in one sync folder, in the form it expects from a local "event log".
/// </summary>
internal sealed class LinuxEventLogClient : IRootableEventLogClient<long>
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly ILocalFolderRemovalWitness? _removalWitness;
    private readonly FurtherNames? _furtherNames;
    private readonly IWatchingObserver? _watchingObserver;
    private readonly DateTime? _staleTemporariesBefore;
    private readonly ulong _rootFileSystemId;
    private readonly WatchingState? _watchingState;

    /// <summary>The folder with files on demand whose store this watches; null for any other sync folder.</summary>
    private readonly OnDemand.OnDemandStore? _onDemand;
    private readonly Lock _lock = new();
    private DirectoryTreeWatcher? _watcher;
    private IRootDirectory<long>? _rootDirectory;
    private CancellationTokenSource _enabled = new();
    private int _failures;
    private bool _rootGoneSaid;
    private string _rootPath = string.Empty;

    /// <param name="furtherNames">Shared with the folder's file client, which leaves further names out of its listings.</param>
    /// <param name="watchingObserver">Told when watching stops and when it starts again.</param>
    /// <param name="watchingState">Shared with the folder's file client: whether changes are noticed just now.</param>
    public LinuxEventLogClient(
        ILoggerFactory loggerFactory,
        ILocalFolderRemovalWitness? removalWitness = null,
        FurtherNames? furtherNames = null,
        IWatchingObserver? watchingObserver = null,
        DateTime? staleTemporariesBefore = null,
        WatchingState? watchingState = null,
        ulong rootFileSystemId = 0,
        OnDemand.OnDemandStore? onDemand = null)
    {
        _onDemand = onDemand;
        _rootFileSystemId = rootFileSystemId;
        _staleTemporariesBefore = staleTemporariesBefore;
        _watchingState = watchingState;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<LinuxEventLogClient>();
        _removalWitness = removalWitness;
        _furtherNames = furtherNames;
        _watchingObserver = watchingObserver;
    }

    public event EventHandler<EventLogEntriesReceivedEventArgs<long>>? LogEntriesReceived;

    /// <summary>
    /// How long after watching failed it is tried again, one after the other; the last is kept to. Shorter in tests.
    /// </summary>
    internal static TimeSpan[] RetryDelays { get; set; } =
        [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(15)];

    public void Enable(IRootDirectory<long> rootDirectory)
    {
        lock (_lock)
        {
            StopUnderLock();

            _enabled = new CancellationTokenSource();
            _rootDirectory = rootDirectory;
            _rootPath = rootDirectory.Path;
            _failures = 0;
            _rootGoneSaid = false;
            _watcher = StartWatcher(rootDirectory);
            NoteWhenReady(_watcher);
        }
    }

    /// <summary>Once the watcher has looked over the whole folder, changes are noticed: if it is still the one in use.</summary>
    private void NoteWhenReady(DirectoryTreeWatcher watcher)
    {
        if (_watchingState is null)
        {
            return;
        }

        _ = watcher.Ready.ContinueWith(
            ready =>
            {
                lock (_lock)
                {
                    // A failure is marked on the watcher before it is reported, and its report takes this lock: either this sees
                    // it, or the report comes after and says "not watching" again.
                    if (ready.IsCompletedSuccessfully && _watcher == watcher && !watcher.HasFailed && !watcher.RootIsGone)
                    {
                        _watchingState.Watching(() => watcher.HoldsNewFiles);
                    }
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public void Disable()
    {
        lock (_lock)
        {
            StopUnderLock();
            _rootDirectory = null;
        }
    }

    private void StopUnderLock()
    {
        _watchingState?.NotWatching();
        _enabled.Cancel();
        _watcher?.Stop();
        _watcher = null;
    }

    /// <summary>
    /// The watcher is told which folder it should find at the path. If another folder is there (an empty mount point, a
    /// replacement), it refuses, and with it the engine refuses to start syncing that folder.
    /// </summary>
    private DirectoryTreeWatcher StartWatcher(IRootDirectory<long> rootDirectory)
    {
        DirectoryTreeWatcher? watcher = null;
        watcher = new DirectoryTreeWatcher(rootDirectory.Path, events => OnEvents(watcher!, events), _loggerFactory.CreateLogger<DirectoryTreeWatcher>(), rootDirectory.Id, _furtherNames, folder => _watchingObserver?.UnnamableSeen(folder), _staleTemporariesBefore, _rootFileSystemId, onDemand: _onDemand is not null, readOnly: _watchingState?.ReadOnly == true);
        try
        {
            watcher.Start();
        }
        catch (LinuxIoException ex)
        {
            var code = ex.Errno switch
            {
                Libc.ENOENT or Libc.ENOTDIR => FileSystemErrorCode.DirectoryNotFound,
                Libc.ESTALE => FileSystemErrorCode.IdentityMismatch,
                _ => FileSystemErrorCode.Unknown,
            };

            throw new FileSystemClientException<long>("The folder cannot be watched for changes", code, objectId: 0, innerException: ex);
        }

        return watcher;
    }

    /// <summary>
    /// Watching failed after it had started (a system limit, most often the one on watched folders): the engine has
    /// been told, the user is, and it is tried again after a while, for as long as the folder is synced.
    /// </summary>
    private void OnWatchingFailed(DirectoryTreeWatcher failed)
    {
        TimeSpan delay;
        CancellationToken enabled;
        lock (_lock)
        {
            if (_watcher != failed)
            {
                return;
            }

            _watchingState?.NotWatching();
            delay = RetryDelays[Math.Min(_failures, RetryDelays.Length - 1)];
            _failures++;
            enabled = _enabled.Token;
        }

        var problem = failed.FailureErrno == Libc.ENOSPC
            ? "Changes in this folder are not being noticed: the system's limit on watched folders is reached. DA Drive tries again; the limit can be raised with the setting fs.fanotify.max_user_marks."
            : "Changes in this folder are not being noticed: watching it failed. DA Drive tries again.";
        _watchingObserver?.WatchingStopped(problem);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, enabled).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            DirectoryTreeWatcher? restarted = null;
            lock (_lock)
            {
                if (enabled.IsCancellationRequested || _watcher != failed || _rootDirectory is not { } root)
                {
                    return;
                }

                failed.Stop();
                try
                {
                    restarted = StartWatcher(root);
                    _watcher = restarted;
                }
                catch (FileSystemClientException<long>)
                {
                    _logger.LogWarning("Watching the folder could not start again; it is tried again later");
                }
            }

            if (restarted is null)
            {
                OnWatchingFailed(failed);

                return;
            }

            // Its first look over the whole folder tells the engine to read it again, so nothing changed meanwhile is missed.
            try
            {
                await restarted.Ready.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Failed again: reported as the failure it is.
                return;
            }

            lock (_lock)
            {
                if (_watcher == restarted)
                {
                    _failures = 0;
                    if (!restarted.HasFailed && !restarted.RootIsGone)
                    {
                        var watching = restarted;
                        _watchingState?.Watching(() => watching.HoldsNewFiles);
                    }
                }
            }

            _logger.LogInformation("Watching the folder started again");
            _watchingObserver?.WatchingResumed();
        });
    }

    private EventLogEntry<long> ToEntry(WatcherEvent e)
    {
        var changeType = e.Change switch
        {
            WatcherChange.CreatedOrMovedTo => EventLogChangeType.CreatedOrMovedTo,
            WatcherChange.Changed => EventLogChangeType.Changed,
            WatcherChange.Moved => EventLogChangeType.Moved,
            WatcherChange.DeletedOrMovedFrom => EventLogChangeType.DeletedOrMovedFrom,
            WatcherChange.Skipped => EventLogChangeType.Skipped,
            WatcherChange.Failed => EventLogChangeType.Error,
            _ => throw new InvalidOperationException(),
        };

        if (changeType is EventLogChangeType.Skipped or EventLogChangeType.Error)
        {
            return new EventLogEntry<long>(changeType);
        }

        return new EventLogEntry<long>(changeType)
        {
            Name = e.Name,
            Path = e.Path,
            OldPath = e.OldPath,
            Id = e.Id,
            ParentId = e.ParentId,
            Attributes = LinuxAttributes.Of(e.IsDirectory) | e.Marks,
            LastWriteTimeUtc = e.LastWriteTimeUtc,
            Size = e.IsDirectory ? null : e.Size,
            PlaceholderState = _onDemand is null ? Proton.Drive.Shared.IO.PlaceholderState.NoStates
                : e.IsDirectory ? Proton.Drive.Shared.IO.PlaceholderState.Placeholder | Proton.Drive.Shared.IO.PlaceholderState.InSync
                : e.Placeholder,
        };
    }

    /// <summary>
    /// In the store of a folder with files on demand: a report of a file the file layer is changing itself just now is not
    /// passed on (it would show the file half way: see <see cref="OnDemand.OnDemandStore.Hold"/>), and every other report
    /// of a file is brought up to date as it is passed on. The watcher looked at the file when it saw the change; the file
    /// layer may have finished with it since, and a look taken half way through must not reach the engine after it.
    /// Null for a report not passed on.
    /// </summary>
    private WatcherEvent? AsItIsNow(WatcherEvent e)
    {
        if (_onDemand is null || e.IsDirectory || e.Id == 0 || e.Change is not (WatcherChange.Changed or WatcherChange.CreatedOrMovedTo or WatcherChange.Moved))
        {
            return e;
        }

        if (_onDemand.IsHeld(e.Id))
        {
            return e.Change == WatcherChange.Moved ? e : null;
        }

        if (e.Path is not { Length: > 0 } relative || Path.GetFileName(relative) is not { Length: > 0 } name)
        {
            return e;
        }

        var parentPath = Path.GetDirectoryName(Path.Combine(_rootPath, relative))!;
        var fd = Libc.OpenAt(Libc.AT_FDCWD, parentPath, Libc.O_PATH | Libc.O_DIRECTORY | Libc.O_NOFOLLOW | Libc.O_CLOEXEC, 0);
        if (fd < 0)
        {
            return e;
        }

        using var parent = new SafeFd(fd);
        try
        {
            var device = LinuxFs.Describe(parent).Device;
            if (SyncExclusions.TryDescribeSyncable(parent.Value, name, device, inSyncRoot: false, out var now, out _, onDemand: true) && now.Id == e.Id && now.Kind == NodeKind.File)
            {
                // Looked at again: if the file layer took it up meanwhile, this report is not passed on either.
                return _onDemand.IsHeld(e.Id) ? null : e with { Size = now.Size, LastWriteTimeUtc = now.LastWriteTimeUtc, Placeholder = now.Placeholder, Marks = now.Marks };
            }
        }
        catch (LinuxIoException)
        {
        }

        return e;
    }

    private void OnEvents(DirectoryTreeWatcher watcher, IReadOnlyList<WatcherEvent> events)
    {
        var entries = new EventLogEntry<long>[events.Count];
        for (var i = 0; i < entries.Length; i++)
        {
            if (_watchingState?.Exclude is not null &&
                events[i] is { Change: WatcherChange.CreatedOrMovedTo or WatcherChange.DeletedOrMovedFrom or WatcherChange.Moved } change)
            {
                var gone = change.Change == WatcherChange.DeletedOrMovedFrom;
                _watchingObserver?.NameChanged(gone ? change.Path : change.OldPath, gone ? null : change.Path, change.IsDirectory);
            }

            // Before the engine hears of it: this removal was seen as it happened.
            if (_removalWitness is not null && events[i] is { Change: WatcherChange.DeletedOrMovedFrom, IsDirectory: true, Id: not 0 })
            {
                _removalWitness.OnFolderRemoved(_rootPath, events[i].Id, events[i].ParentId, events[i].Name);
            }

            if (_watchingObserver is not null && events[i] is { Change: WatcherChange.Changed, IsDirectory: false, Path: { } written })
            {
                _watchingObserver.Written(Path.Combine(_rootPath, written));
            }

            entries[i] = AsItIsNow(events[i]) is { } passed ? ToEntry(passed) : null!;
        }

        if (entries.Any(entry => entry is null))
        {
            entries = [.. entries.Where(entry => entry is not null)];
        }

        LogEntriesReceived?.Invoke(this, new EventLogEntriesReceivedEventArgs<long>(entries));

        // A file whose change from the Drive waited for a program writing it: closed now, after the engine has heard of
        // what the program saved, so that it is tried again together with that (see Writers).
        foreach (var closed in events)
        {
            if (closed is { Change: WatcherChange.Changed, IsDirectory: false, Closed: true, Id: not 0 })
            {
                _watchingState?.ClosedAfterWriting(closed.Id);
            }
        }

        if (events.Any(e => e.Change == WatcherChange.Failed))
        {
            OnWatchingFailed(watcher);
        }

        if (watcher.RootIsGone)
        {
            bool current;
            lock (_lock)
            {
                current = _watcher == watcher && !_rootGoneSaid;
                _rootGoneSaid |= current;
                if (_watcher == watcher)
                {
                    _watchingState?.NotWatching();
                }
            }

            if (current)
            {
                _watchingObserver?.RootGone();
            }
        }
    }
}
