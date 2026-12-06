// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.CompilerServices;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Repository;

namespace DADrive.Sync.Journal;

/// <summary>
/// Lets the change journal see the folder listings the engine reads from the Drive. Nothing is asked of the
/// Drive on the journal's behalf.
/// </summary>
/// <param name="journal">The journal, or null while it is off. Asked at every listing, so turning it off takes effect at once.</param>
public sealed class JournalingRemoteFileSystemClientFactory(IRemoteFileSystemClientFactory inner, Func<ChangeJournal?> journal) : IRemoteFileSystemClientFactory
{
    public IFileSystemClient<string> CreateClient(FileSystemClientParameters parameters)
    {
        return new JournalingClient(inner.CreateClient(parameters), journal);
    }

    private sealed class JournalingClient(IFileSystemClient<string> inner, Func<ChangeJournal?> journal) : FileSystemClientDecoratorBase<string>(inner)
    {
        public override IAsyncEnumerable<NodeInfo<string>> EnumerateAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            return Observe(info.Id, base.EnumerateAsync(info, cancellationToken), cancellationToken);
        }

        private async IAsyncEnumerable<NodeInfo<string>> Observe(
            string? folderId,
            IAsyncEnumerable<NodeInfo<string>> listing,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var seen = new List<NodeInfo<string>>();

            await foreach (var child in listing.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                seen.Add(child);

                yield return child;
            }

            // Only a listing read to the end says what the folder holds; one cut short says nothing about what is missing.
            if (string.IsNullOrEmpty(folderId) || journal() is not { } target)
            {
                yield break;
            }

            var ids = new List<string>(seen.Count);
            foreach (var child in seen.Where(c => !string.IsNullOrEmpty(c.Id)))
            {
                target.RecordPresent(
                    child.Id!,
                    child.ParentId ?? folderId,
                    child.Name,
                    child.Attributes.HasFlag(FileAttributes.Directory),
                    child.RevisionId,
                    child.Size >= 0 ? child.Size : null,
                    child.LastWriteTimeUtc == default ? null : child.LastWriteTimeUtc);
                ids.Add(child.Id!);
            }

            target.RecordListing(folderId, ids);
        }
    }
}

/// <summary>Lets the change journal see the Drive's change events on their way to the engine.</summary>
/// <param name="journal">The journal, or null while it is off.</param>
public sealed class JournalingRemoteEventLogClientFactory(IRemoteEventLogClientFactory inner, Func<ChangeJournal?> journal) : IRemoteEventLogClientFactory
{
    public IEventLogClient<string> CreateClientForShare(string shareId, IRepository<string> anchorIdRepository, TimeSpan pollInterval)
    {
        return new JournalingEventLogClient(inner.CreateClientForShare(shareId, anchorIdRepository, pollInterval), journal);
    }

    public IEventLogClient<string> CreateClientForVolume(string volumeId, IRepository<string> anchorIdRepository, TimeSpan pollInterval)
    {
        return new JournalingEventLogClient(inner.CreateClientForVolume(volumeId, anchorIdRepository, pollInterval), journal);
    }

    private sealed class JournalingEventLogClient : IEventLogClient<string>, IDisposable
    {
        private readonly IEventLogClient<string> _inner;
        private readonly Func<ChangeJournal?> _journal;

        public JournalingEventLogClient(IEventLogClient<string> inner, Func<ChangeJournal?> journal)
        {
            _inner = inner;
            _journal = journal;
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

        private static void Record(ChangeJournal journal, EventLogEntry<string> entry)
        {
            switch (entry.ChangeType)
            {
                case EventLogChangeType.Skipped or EventLogChangeType.Error:
                    journal.RecordGap();
                    break;

                case EventLogChangeType.Deleted or EventLogChangeType.DeletedOrMovedFrom when !string.IsNullOrEmpty(entry.Id):
                    journal.RecordRemoved(entry.Id);
                    break;

                case EventLogChangeType.Created or EventLogChangeType.CreatedOrMovedTo or EventLogChangeType.Changed
                    or EventLogChangeType.ChangedOrMoved or EventLogChangeType.Moved
                    when !string.IsNullOrEmpty(entry.Id) && !string.IsNullOrEmpty(entry.Name):
                    journal.RecordPresent(
                        entry.Id,
                        entry.ParentId,
                        entry.Name,
                        entry.Attributes.HasFlag(FileAttributes.Directory),
                        entry.RevisionId,
                        entry.Size,
                        entry.LastWriteTimeUtc == default ? null : entry.LastWriteTimeUtc,
                        made: entry.ChangeType is EventLogChangeType.Created or EventLogChangeType.CreatedOrMovedTo);
                    break;
            }
        }

        private void OnEntries(object? sender, EventLogEntriesReceivedEventArgs<string> args)
        {
            if (_journal() is { } journal)
            {
                foreach (var entry in args.Entries)
                {
                    Record(journal, entry);
                }
            }

            // The same object goes on, so the engine's acknowledgement of the events still reaches the source.
            LogEntriesReceived?.Invoke(this, args);
        }
    }
}
