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
    private readonly ILocalFolderRemovalWitness? _removalWitness;
    private readonly FurtherNames? _furtherNames;
    private readonly Lock _lock = new();
    private DirectoryTreeWatcher? _watcher;
    private string _rootPath = string.Empty;

    /// <param name="furtherNames">Shared with the folder's file client, which leaves further names out of its listings.</param>
    public LinuxEventLogClient(ILoggerFactory loggerFactory, ILocalFolderRemovalWitness? removalWitness = null, FurtherNames? furtherNames = null)
    {
        _loggerFactory = loggerFactory;
        _removalWitness = removalWitness;
        _furtherNames = furtherNames;
    }

    public event EventHandler<EventLogEntriesReceivedEventArgs<long>>? LogEntriesReceived;

    public void Enable(IRootDirectory<long> rootDirectory)
    {
        lock (_lock)
        {
            _watcher?.Stop();
            _watcher = null;

            _rootPath = rootDirectory.Path;

            // The watcher is told which folder it should find at the path. If another folder is there (an empty
            // mount point, a replacement), it refuses, and with it the engine refuses to start syncing that folder.
            var watcher = new DirectoryTreeWatcher(rootDirectory.Path, OnEvents, _loggerFactory.CreateLogger<DirectoryTreeWatcher>(), rootDirectory.Id, _furtherNames);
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

            _watcher = watcher;
        }
    }

    public void Disable()
    {
        lock (_lock)
        {
            _watcher?.Stop();
            _watcher = null;
        }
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

    private void OnEvents(IReadOnlyList<WatcherEvent> events)
    {
        var entries = new EventLogEntry<long>[events.Count];
        for (var i = 0; i < entries.Length; i++)
        {
            // Before the engine hears of it: this removal was seen as it happened.
            if (_removalWitness is not null && events[i] is { Change: WatcherChange.DeletedOrMovedFrom, IsDirectory: true, Id: not 0 })
            {
                _removalWitness.OnFolderRemoved(_rootPath, events[i].Id);
            }

            entries[i] = ToEntry(events[i]);
        }

        LogEntriesReceived?.Invoke(this, new EventLogEntriesReceivedEventArgs<long>(entries));
    }
}
