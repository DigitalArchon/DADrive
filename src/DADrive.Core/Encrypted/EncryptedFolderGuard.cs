// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.CompilerServices;
using System.Text.Json;
using DADrive.Encryption;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Shared.IO;
using Proton.Drive.Shared.Repository;

namespace DADrive.Core.Encrypted;

/// <summary>
/// Keeps a plain sync folder from syncing an encrypted Drive folder found inside it (every encrypted folder is, for
/// a sync folder of the whole Drive; elsewhere, one that was moved there). Synced as plain, its encrypted names and
/// content would land on the computer as files, and anything put into it here would go up unencrypted, into a folder
/// whose every other computer expects encryption. An encrypted folder is synced only as a sync folder of its own.
/// </summary>
/// <remarks>
/// <para>
/// A folder is taken for encrypted when it holds the header file (<see cref="FolderHeader.FileName"/>): seen in a
/// listing of it, or in the change feed. From then on, and for good (the IDs are kept with the sync folder's state):
/// </para>
/// <list type="bullet">
/// <item>everything in it is shown to the engine as held: nothing is downloaded, and nothing is taken as removed;</item>
/// <item>the folder itself is shown as held where its parent is listed, and cannot be moved, renamed or removed through
/// this sync folder;</item>
/// <item>nothing can be made in it or moved into it;</item>
/// <item>the feed's entries about it and about what is in it are dropped.</item>
/// </list>
/// <para>
/// And the other way: a file called <see cref="FolderHeader.FileName"/> on the computer is never uploaded from a plain
/// sync folder. On the Drive it would mark its folder as encrypted for every other computer, and switch it off there.
/// </para>
/// <para>
/// A listing is read through before any of it is passed on: the header may come last, and by then the engine must not
/// have been shown the items before it as files to download. A server that plants a header in a plain folder thereby
/// stops that folder syncing, and the app says so; it can stop a folder syncing in any case. Nothing local is removed.
/// </para>
/// </remarks>
internal sealed class EncryptedFolderGuard
{
    private readonly string? _stateFile;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly HashSet<string> _encrypted = new(StringComparer.Ordinal);

    /// <param name="stateFile">Where the IDs of the encrypted folders found are kept; null to keep them for this run only.</param>
    public EncryptedFolderGuard(string? stateFile, ILogger logger)
    {
        _stateFile = stateFile;
        _logger = logger;
        if (stateFile is not null && File.Exists(stateFile))
        {
            try
            {
                foreach (var id in JsonSerializer.Deserialize<string[]>(File.ReadAllText(stateFile)) ?? [])
                {
                    _encrypted.Add(id);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Found again as the folders are listed, or change. Until then they are not guarded: said loudly.
                logger.LogWarning("The list of encrypted folders found in this sync folder could not be read ({ExceptionType})", ex.GetType().Name);
            }
        }
    }

    /// <summary>The set of encrypted folders found changed.</summary>
    public event EventHandler? Changed;

    /// <summary>The Drive IDs of the encrypted folders found inside this sync folder.</summary>
    public IReadOnlyCollection<string> Found
    {
        get
        {
            lock (_lock)
            {
                return [.. _encrypted];
            }
        }
    }

    public IRemoteFileSystemClientFactory Wrap(IRemoteFileSystemClientFactory inner) => new Files(inner, this);

    public IRemoteEventLogClientFactory Wrap(IRemoteEventLogClientFactory inner) => new Events(inner, this);

    internal bool IsEncrypted(string? id)
    {
        if (id is null)
        {
            return false;
        }

        lock (_lock)
        {
            return _encrypted.Contains(id);
        }
    }

    internal void Add(string folderId)
    {
        string[] all;
        lock (_lock)
        {
            if (!_encrypted.Add(folderId))
            {
                return;
            }

            all = [.. _encrypted.Order(StringComparer.Ordinal)];
        }

        _logger.LogWarning("An encrypted folder is inside this sync folder (ID={FolderId}): it is not synced here", folderId);
        if (_stateFile is not null)
        {
            try
            {
                var temporary = _stateFile + ".new";
                File.WriteAllText(temporary, JsonSerializer.Serialize(all));
                File.Move(temporary, _stateFile, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("The list of encrypted folders found in this sync folder could not be saved ({ExceptionType})", ex.GetType().Name);
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static bool IsHeader(string? name, FileAttributes attributes) =>
        name == FolderHeader.FileName && !attributes.HasFlag(FileAttributes.Directory);

    /// <summary>As for a held removal: the engine leaves its own records alone and tries again later.</summary>
    private static FileSystemClientException<string> Refused(string? id) =>
        new("This is an encrypted folder, which is synced only as a sync folder of its own", FileSystemErrorCode.UnauthorizedAccess, id);

    private static FileSystemClientException<string> NotAHeaderFromHere(string? id) =>
        new($"A file called {FolderHeader.FileName} marks an encrypted folder for DA Drive on every computer: it is not uploaded from a sync folder that is not encrypted", FileSystemErrorCode.UnauthorizedAccess, id);

    private sealed class Files(IRemoteFileSystemClientFactory inner, EncryptedFolderGuard guard) : IRemoteFileSystemClientFactory
    {
        public IFileSystemClient<string> CreateClient(FileSystemClientParameters parameters) => new Client(inner.CreateClient(parameters), guard);
    }

    private sealed class Client(IFileSystemClient<string> inner, EncryptedFolderGuard guard) : FileSystemClientDecoratorBase<string>(inner)
    {
        public override async IAsyncEnumerable<NodeInfo<string>> EnumerateAsync(NodeInfo<string> info, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var children = new List<NodeInfo<string>>();
            await foreach (var child in base.EnumerateAsync(info, cancellationToken).ConfigureAwait(false))
            {
                children.Add(child);
            }

            if (info.Id is { Length: > 0 } id && !guard.IsEncrypted(id) && children.Any(child => !child.IsHeld && IsHeader(child.Name, child.Attributes)))
            {
                guard.Add(id);
            }

            var all = guard.IsEncrypted(info.Id);
            foreach (var child in children)
            {
                yield return child.IsHeld || !(all || guard.IsEncrypted(child.Id))
                    ? child
                    : EncryptedFileSystemClient.Held(child.Id, info.Id, child.Attributes.HasFlag(FileAttributes.Directory));
            }
        }

        // Each refusal comes as the call's failed result, as any other failure of the Drive's would.
        public override async Task<NodeInfo<string>> GetInfoAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            if (Touches(info))
            {
                throw new FileSystemClientException<string>("This is an encrypted folder, which is synced only as a sync folder of its own", FileSystemErrorCode.IntegrityFailure, info.Id);
            }

            return await base.GetInfoAsync(info, cancellationToken).ConfigureAwait(false);
        }

        public override async Task<NodeInfo<string>> CreateDirectoryAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            ThrowIfInto(info);

            return await base.CreateDirectoryAsync(info, cancellationToken).ConfigureAwait(false);
        }

        public override async Task<IDestinationRevision<string>> CreateFileAsync(
            NodeInfo<string> info,
            string? tempFileName,
            IThumbnailProvider thumbnailProvider,
            IFileMetadataProvider fileMetadataProvider,
            Action<Progress>? progressCallback,
            CancellationToken cancellationToken)
        {
            ThrowIfInto(info);
            if (IsHeader(info.Name, info.Attributes))
            {
                throw NotAHeaderFromHere(info.Id);
            }

            return await base.CreateFileAsync(info, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken).ConfigureAwait(false);
        }

        public override async Task<IDestinationRevision<string>> CreateRevisionAsync(
            NodeInfo<string> info,
            long size,
            DateTime lastWriteTime,
            string? tempFileName,
            IThumbnailProvider thumbnailProvider,
            IFileMetadataProvider fileMetadataProvider,
            Action<Progress>? progressCallback,
            CancellationToken cancellationToken)
        {
            ThrowIfTouched(info);

            return await base.CreateRevisionAsync(info, size, lastWriteTime, tempFileName, thumbnailProvider, fileMetadataProvider, progressCallback, cancellationToken).ConfigureAwait(false);
        }

        public override async Task<ISourceRevision> OpenFileForReadingAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            ThrowIfTouched(info);

            return await base.OpenFileForReadingAsync(info, cancellationToken).ConfigureAwait(false);
        }

        public override async Task MoveAsync(NodeInfo<string> info, NodeInfo<string> destinationInfo, CancellationToken cancellationToken)
        {
            ThrowIfTouched(info);
            ThrowIfInto(destinationInfo);
            if (IsHeader(destinationInfo.Name, info.Attributes))
            {
                throw NotAHeaderFromHere(info.Id);
            }

            await base.MoveAsync(info, destinationInfo, cancellationToken).ConfigureAwait(false);
        }

        public override async Task MoveAsync(IReadOnlyList<NodeInfo<string>> sourceNodes, NodeInfo<string> destinationInfo, CancellationToken cancellationToken)
        {
            // Several items into one folder: the destination is the folder itself.
            foreach (var source in sourceNodes)
            {
                ThrowIfTouched(source);
            }

            ThrowIfTouched(destinationInfo);
            await base.MoveAsync(sourceNodes, destinationInfo, cancellationToken).ConfigureAwait(false);
        }

        public override async Task DeleteAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            ThrowIfTouched(info);
            await base.DeleteAsync(info, cancellationToken).ConfigureAwait(false);
        }

        public override async Task DeletePermanentlyAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            ThrowIfTouched(info);
            await base.DeletePermanentlyAsync(info, cancellationToken).ConfigureAwait(false);
        }

        public override async Task DeleteRevisionAsync(NodeInfo<string> info, CancellationToken cancellationToken)
        {
            ThrowIfTouched(info);
            await base.DeleteRevisionAsync(info, cancellationToken).ConfigureAwait(false);
        }

        private void ThrowIfTouched(NodeInfo<string> info)
        {
            if (Touches(info))
            {
                throw Refused(info.Id);
            }
        }

        /// <summary>Something to be made in, or moved into, an encrypted folder.</summary>
        private void ThrowIfInto(NodeInfo<string> info)
        {
            if (guard.IsEncrypted(info.ParentId))
            {
                throw Refused(info.Id);
            }
        }

        /// <summary>The item is an encrypted folder, or directly in one.</summary>
        private bool Touches(NodeInfo<string> info) => guard.IsEncrypted(info.Id) || guard.IsEncrypted(info.ParentId);
    }

    private sealed class Events(IRemoteEventLogClientFactory inner, EncryptedFolderGuard guard) : IRemoteEventLogClientFactory
    {
        public IEventLogClient<string> CreateClientForShare(string shareId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) =>
            new EventLog(inner.CreateClientForShare(shareId, anchorIdRepository, pollInterval), guard);

        public IEventLogClient<string> CreateClientForVolume(string volumeId, IRepository<string> anchorIdRepository, TimeSpan pollInterval) =>
            new EventLog(inner.CreateClientForVolume(volumeId, anchorIdRepository, pollInterval), guard);
    }

    private sealed class EventLog : IEventLogClient<string>, IDisposable
    {
        private readonly IEventLogClient<string> _inner;
        private readonly EncryptedFolderGuard _guard;

        public EventLog(IEventLogClient<string> inner, EncryptedFolderGuard guard)
        {
            _inner = inner;
            _guard = guard;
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
            // A header among them first: what else the same batch says of its folder is then dropped too.
            foreach (var entry in args.Entries)
            {
                if (entry.ParentId is { Length: > 0 } parent && IsHeader(entry.Name, entry.Attributes) && entry.ChangeType is not (EventLogChangeType.Deleted or EventLogChangeType.DeletedOrMovedFrom))
                {
                    _guard.Add(parent);
                }
            }

            var kept = args.Entries.Where(entry => !_guard.IsEncrypted(entry.Id) && !_guard.IsEncrypted(entry.ParentId)).ToList();
            if (kept.Count == args.Entries.Count)
            {
                LogEntriesReceived?.Invoke(this, args);

                return;
            }

            LogEntriesReceived?.Invoke(this, new EventLogEntriesReceivedEventArgs<string>(kept, args.ConsiderEventsProcessed)
            {
                VolumeId = args.VolumeId,
                Scope = args.Scope,
            });
        }
    }
}
