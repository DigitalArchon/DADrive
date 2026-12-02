// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Encryption;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.Repository;

namespace DADrive.Core.Encrypted;

/// <summary>Gives a sync engine the change feed of its encrypted folder in plain (see <see cref="EncryptedEventLog"/>).</summary>
internal sealed class EncryptedEventLogClientFactory(IRemoteEventLogClientFactory inner, EncryptedFolder folder, IEncryptionWitness? witness) : IRemoteEventLogClientFactory
{
    public IEventLogClient<string> CreateClientForShare(string shareId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) =>
        new EncryptedEventLog(inner.CreateClientForShare(shareId, anchorIdRepository, pollInterval), folder, witness);

    public IEventLogClient<string> CreateClientForVolume(string volumeId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) =>
        new EncryptedEventLog(inner.CreateClientForVolume(volumeId, anchorIdRepository, pollInterval), folder, witness);
}

/// <summary>
/// The Drive's change feed, for the engine of an encrypted sync folder: names decrypted and sizes turned to plain sizes.
/// </summary>
/// <remarks>
/// <para>
/// The feed is the whole Drive's, and an entry says only its parent's ID, not which sync folder it is in. So the rule
/// here needs no knowledge of the tree: <b>an entry that carries a name is passed on only if that name decrypts with
/// this folder's key</b> (and, for a file, its size is one an encrypted file has). Everything else is dropped:
/// </para>
/// <list type="bullet">
/// <item>items elsewhere on the Drive, which the engine would ignore anyway;</item>
/// <item>the folder's header file;</item>
/// <item>items in the folder that DA Drive did not make (uploaded or renamed on the web, or put there by the server).
/// The engine never hears of them, so nothing is downloaded and nothing it has is renamed or removed because of them.</item>
/// </list>
/// <para>
/// Never, in particular, does a name reach the engine as the Drive has it: the engine would take an encrypted name
/// for the item's new plain name. Entries without a name (removals) and those about the encrypted folder itself, whose
/// own name is plain, pass as they are; what is done about a removal is for the layers above.
/// </para>
/// </remarks>
internal sealed class EncryptedEventLog : IEventLogClient<string>, IDisposable
{
    private readonly IEventLogClient<string> _inner;
    private readonly EncryptedFolder _folder;
    private readonly IEncryptionWitness? _witness;

    public EncryptedEventLog(IEventLogClient<string> inner, EncryptedFolder folder, IEncryptionWitness? witness)
    {
        _inner = inner;
        _folder = folder;
        _witness = witness;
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

    /// <summary>The entry in plain, or null if it is not to be passed on.</summary>
    internal EventLogEntry<string>? ToPlain(EventLogEntry<string> entry)
    {
        // The encrypted folder itself: its own name is plain. (An entry that says it is a file is not about it.)
        if (entry.Id == _folder.RootId)
        {
            Tell(w => w.Root(_folder.RootId, entry.ParentId));

            return entry.Attributes.HasFlag(FileAttributes.Directory) || entry.ChangeType is EventLogChangeType.Deleted or EventLogChangeType.DeletedOrMovedFrom ? entry : null;
        }

        // A removal (an item trashed comes with its name, one deleted for good without): whatever was said of the item
        // before is over, whether it was ours or not.
        var removal = entry.ChangeType is EventLogChangeType.Deleted or EventLogChangeType.DeletedOrMovedFrom;
        if (removal && entry.Id is { Length: > 0 } gone)
        {
            Tell(w => w.Gone(_folder.RootId, gone));
        }

        // Without a name: a removal, or the feed's own marks. Anything else without a name is not passed on as it is
        // (the engine would take the sizes in it for the item's, which are the Drive's).
        if (string.IsNullOrEmpty(entry.Name))
        {
            return entry.ChangeType is EventLogChangeType.Deleted or EventLogChangeType.DeletedOrMovedFrom or EventLogChangeType.Skipped or EventLogChangeType.Error ? entry : null;
        }

        var isFolder = entry.Attributes.HasFlag(FileAttributes.Directory);
        if (!isFolder && entry.Name == FolderHeader.FileName && entry.ParentId == _folder.RootId)
        {
            if (entry.Id is { Length: > 0 } headerId)
            {
                Tell(w => w.Header(_folder.RootId, headerId, listed: false));
            }

            return null;
        }

        if (!_folder.Names.TryDecrypt(entry.Name, out var name))
        {
            // Not ours (or not this folder's at all). Its removal is nothing to count.
            if (!removal)
            {
                Foreign(entry, ForeignReason.Name);
            }

            return null;
        }

        long? size = entry.Size;
        if (!isFolder && entry.Size is { } encrypted)
        {
            if (!ContentFormat.TryPlainSize(encrypted, out var plain))
            {
                if (!removal)
                {
                    Foreign(entry, ForeignReason.Size);
                }

                return null;
            }

            size = plain;
        }

        if (entry.Id is { Length: > 0 } id)
        {
            Tell(w =>
            {
                w.Passed(_folder.RootId, id, content: false);
                if (isFolder && !removal)
                {
                    w.Inside(_folder.RootId, id);
                }
            });
        }

        // The paths are for the engine's log only, and are as the Drive has them: left out.
        return entry with { Name = name, Size = size, Path = null, OldPath = null };
    }

    private void Foreign(EventLogEntry<string> entry, ForeignReason reason)
    {
        if (entry.Id is { Length: > 0 } id)
        {
            Tell(w => w.Foreign(_folder.RootId, id, entry.ParentId, reason, inFolderForSure: false));
        }
    }

    /// <summary>Tells the witness, whose trouble is never the feed's: a batch is delivered whatever it does.</summary>
    private void Tell(Action<IEncryptionWitness> what)
    {
        if (_witness is null)
        {
            return;
        }

        try
        {
            what(_witness);
        }
        catch (Exception)
        {
            // Nothing to do about it here, and nothing of the feed depends on it.
        }
    }

    private void OnEntries(object? sender, EventLogEntriesReceivedEventArgs<string> args)
    {
        var plain = new List<EventLogEntry<string>>(args.Entries.Count);
        foreach (var entry in args.Entries)
        {
            if (ToPlain(entry) is { } kept)
            {
                plain.Add(kept);
            }
        }

        // The engine's acknowledgement still reaches the source, so the feed's position moves on past what was dropped.
        LogEntriesReceived?.Invoke(this, new EventLogEntriesReceivedEventArgs<string>(plain, args.ConsiderEventsProcessed)
        {
            VolumeId = args.VolumeId,
            Scope = args.Scope,
        });
    }
}
