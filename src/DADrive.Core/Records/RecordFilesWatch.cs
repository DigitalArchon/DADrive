// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Repository;

namespace DADrive.Core.Records;

/// <summary>
/// Notices, in the Drive's change feed as Proton gives it, that another computer has written a record file. It changes
/// nothing in the feed.
/// </summary>
/// <remarks>
/// <see cref="RecordsGate"/> notices the same where the feed reaches it whole. For an encrypted sync folder it does
/// not: the folder's own encryption is below the gate, and passes on only what has a name of that folder's, which a
/// record file has not. A computer with none but encrypted sync folders then never learned from the feed that records
/// had been written: a change another computer made was passed on only if that computer's record was on the Drive by
/// the one reading that follows a hold, and otherwise at the next regular reading, minutes later, shown as held
/// meanwhile. This sits right on the Drive's feed, below the encryption.
/// </remarks>
/// <param name="recordsFolderId">The Drive folder of record files now, or null while change records are off or it is not known.</param>
/// <param name="written">Told when the feed shows a change in that folder. Called where the feed is read: it must not wait.</param>
internal sealed class RecordFilesWatch(Func<string?> recordsFolderId, Action written)
{
    public IRemoteEventLogClientFactory Wrap(IRemoteEventLogClientFactory inner) => new WatchedEvents(inner, this);

    private void Look(IReadOnlyCollection<EventLogEntry<string>> entries)
    {
        if (recordsFolderId() is not { Length: > 0 } folder)
        {
            return;
        }

        foreach (var entry in entries)
        {
            if (entry.ParentId == folder)
            {
                written();

                return;
            }
        }
    }

    private sealed class WatchedEvents(IRemoteEventLogClientFactory inner, RecordFilesWatch watch) : IRemoteEventLogClientFactory
    {
        public IEventLogClient<string> CreateClientForShare(string shareId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) =>
            new WatchedEventLog(inner.CreateClientForShare(shareId, anchorIdRepository, pollInterval), watch);

        public IEventLogClient<string> CreateClientForVolume(string volumeId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) =>
            new WatchedEventLog(inner.CreateClientForVolume(volumeId, anchorIdRepository, pollInterval), watch);
    }

    private sealed class WatchedEventLog : IEventLogClient<string>, IDisposable
    {
        private readonly IEventLogClient<string> _inner;
        private readonly RecordFilesWatch _watch;

        public WatchedEventLog(IEventLogClient<string> inner, RecordFilesWatch watch)
        {
            _inner = inner;
            _watch = watch;
            _inner.LogEntriesReceived += OnEntries;
        }

        public event EventHandler<EventLogEntriesReceivedEventArgs<string>>? LogEntriesReceived;

        public void Enable() => _inner.Enable();

        public void Disable() => _inner.Disable();

        public Task GetEventsAsync() => _inner.GetEventsAsync();

        public void Dispose()
        {
            _inner.LogEntriesReceived -= OnEntries;
            (_inner as IDisposable)?.Dispose();
        }

        private void OnEntries(object? sender, EventLogEntriesReceivedEventArgs<string> args)
        {
            try
            {
                _watch.Look(args.Entries);
            }
            catch (Exception)
            {
                // The feed goes on to the engine whatever happens here: the records are read again in any case.
            }

            LogEntriesReceived?.Invoke(this, args);
        }
    }
}
