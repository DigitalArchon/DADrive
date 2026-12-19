// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Repository;

namespace DADrive.Core.Sync;

/// <summary>
/// Says when the Drive's change feed has been read: a batch the feed answered without an error (Proton's client gives
/// one for every look that worked, an empty one too). Until then nothing is known of what changed on the Drive since
/// the folder last synced, and the folder is not "up to date": a first look that failed was taken for "nothing changed",
/// and an archive's update ended at its first idle with a removal made on the Drive unseen (review of 01a6a8d,
/// finding 12). Passes everything on as it came.
/// </summary>
internal sealed class FeedReadWatch(IRemoteEventLogClientFactory inner, Action read) : IRemoteEventLogClientFactory
{
    public IEventLogClient<string> CreateClientForShare(string shareId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) =>
        new Client(inner.CreateClientForShare(shareId, anchorIdRepository, pollInterval), read);

    public IEventLogClient<string> CreateClientForVolume(string volumeId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) =>
        new Client(inner.CreateClientForVolume(volumeId, anchorIdRepository, pollInterval), read);

    private sealed class Client : IEventLogClient<string>, IDisposable
    {
        private readonly IEventLogClient<string> _inner;
        private readonly Action _read;

        public Client(IEventLogClient<string> inner, Action read)
        {
            _inner = inner;
            _read = read;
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
            if (!args.Entries.Any(entry => entry.ChangeType == EventLogChangeType.Error))
            {
                _read();
            }

            LogEntriesReceived?.Invoke(this, args);
        }
    }
}
