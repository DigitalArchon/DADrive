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
        ulong rootFileSystemId = 0)
    {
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
        watcher = new DirectoryTreeWatcher(rootDirectory.Path, events => OnEvents(watcher!, events), _loggerFactory.CreateLogger<DirectoryTreeWatcher>(), rootDirectory.Id, _furtherNames, folder => _watchingObserver?.UnnamableSeen(folder), _staleTemporariesBefore, _rootFileSystemId);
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

    private static EventLogEntry<long> ToEntry(WatcherEvent e)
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
            Attributes = LinuxAttributes.Of(e.IsDirectory),
            LastWriteTimeUtc = e.LastWriteTimeUtc,
            Size = e.IsDirectory ? null : e.Size,
        };
    }

    private void OnEvents(DirectoryTreeWatcher watcher, IReadOnlyList<WatcherEvent> events)
    {
        var entries = new EventLogEntry<long>[events.Count];
        for (var i = 0; i < entries.Length; i++)
        {
            // Before the engine hears of it: this removal was seen as it happened.
            if (_removalWitness is not null && events[i] is { Change: WatcherChange.DeletedOrMovedFrom, IsDirectory: true, Id: not 0 })
            {
                _removalWitness.OnFolderRemoved(_rootPath, events[i].Id, events[i].ParentId, events[i].Name);
            }

            if (_watchingObserver is not null && events[i] is { Change: WatcherChange.Changed, IsDirectory: false, Path: { } written })
            {
                _watchingObserver.Written(Path.Combine(_rootPath, written));
            }

            entries[i] = ToEntry(events[i]);
        }

        LogEntriesReceived?.Invoke(this, new EventLogEntriesReceivedEventArgs<long>(entries));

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
