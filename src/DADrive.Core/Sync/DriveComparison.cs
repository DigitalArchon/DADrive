// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Repository;

namespace DADrive.Core.Sync;

/// <summary>
/// Has a sync folder's engine list the folder on the Drive again, all of it, and compare what it finds with what it
/// knows, as Proton's engine does by itself after a gap in the Drive's change feed: an entry saying that entries were
/// skipped is put in the feed, and the engine marks the folder to be listed again, finds what differs (an item it does
/// not know, another version, another name or place, an item gone) and syncs it as any change it is told of. What it
/// lists goes through the change records' gate as any listing of the engine's does.
/// </summary>
/// <remarks>
/// For a change the engine was never shown: the Drive's change feed is all it goes by after the first listing, and a
/// change that never reached it through the feed (the change records took an accepted change for passed on when DA
/// Drive itself only listed the folder, 14 December 2026) was never synced, while the folder said it was up to date.
/// The Drive has no fingerprint of a whole folder to compare at once (as Seafile's server has), so it is listed: one
/// request for each folder of the sync folder.
/// </remarks>
internal sealed class DriveComparison(IRemoteEventLogClientFactory inner) : IRemoteEventLogClientFactory
{
    private readonly Lock _lock = new();
    private readonly List<Feed> _feeds = [];

    /// <summary>Asked for while no feed of the engine's was taking entries: put in as soon as one is.</summary>
    private bool _wanted;

    /// <summary>The engine has taken the entry in: it lists the folder in the pass it is in now.</summary>
    public event EventHandler? TakenIn;

    public IEventLogClient<string> CreateClientForShare(string shareId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) =>
        Add(new Feed(inner.CreateClientForShare(shareId, anchorIdRepository, pollInterval), this));

    public IEventLogClient<string> CreateClientForVolume(string volumeId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) =>
        Add(new Feed(inner.CreateClientForVolume(volumeId, anchorIdRepository, pollInterval), this));

    /// <summary>Has the engine list the folder again: now, or as soon as it takes entries from the feed.</summary>
    public void Ask()
    {
        List<Feed> taking;
        lock (_lock)
        {
            taking = [.. _feeds.Where(f => f.Taking)];
            _wanted = taking.Count == 0;
        }

        taking.ForEach(f => f.PutIn());
    }

    private Feed Add(Feed feed)
    {
        lock (_lock)
        {
            _feeds.Add(feed);
        }

        return feed;
    }

    private void Enabled(Feed feed)
    {
        lock (_lock)
        {
            if (!_wanted)
            {
                return;
            }

            _wanted = false;
        }

        feed.PutIn();
    }

    private void Gone(Feed feed)
    {
        lock (_lock)
        {
            _feeds.Remove(feed);
        }
    }

    private sealed class Feed : IEventLogClient<string>, IDisposable
    {
        private readonly IEventLogClient<string> _inner;
        private readonly DriveComparison _owner;
        private volatile bool _taking;

        public Feed(IEventLogClient<string> inner, DriveComparison owner)
        {
            _inner = inner;
            _owner = owner;
            _inner.LogEntriesReceived += OnEntries;
        }

        public event EventHandler<EventLogEntriesReceivedEventArgs<string>>? LogEntriesReceived;

        public bool Taking => _taking;

        public void Enable()
        {
            _inner.Enable();
            _taking = true;
            _owner.Enabled(this);
        }

        public void Disable()
        {
            _taking = false;
            _inner.Disable();
        }

        public Task GetEventsAsync() => _inner.GetEventsAsync();

        /// <summary>
        /// The entry, on its own: its place in the feed is none (nothing is acknowledged to the Drive for it). Proton's
        /// decorator above gives it the volume and scope of the folder, which is what the engine marks by.
        /// </summary>
        public void PutIn() =>
            LogEntriesReceived?.Invoke(this, new EventLogEntriesReceivedEventArgs<string>(
                [new EventLogEntry<string>(EventLogChangeType.Skipped)],
                () => _owner.TakenIn?.Invoke(_owner, EventArgs.Empty)));

        public void Dispose()
        {
            _taking = false;
            _inner.LogEntriesReceived -= OnEntries;
            _owner.Gone(this);
            (_inner as IDisposable)?.Dispose();
        }

        private void OnEntries(object? sender, EventLogEntriesReceivedEventArgs<string> args) => LogEntriesReceived?.Invoke(this, args);
    }
}
