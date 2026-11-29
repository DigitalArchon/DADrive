// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;

namespace Stowage.Sync.Safety;

/// <summary>A local sync folder as it was when syncing it was set up: where it is and which folder it is.</summary>
public sealed record SyncRootIdentity(string Path, long FolderId);

/// <summary>Looks at a local sync folder to see whether it is still the folder that was set up.</summary>
public interface ILocalRootInspector
{
    /// <summary>
    /// True if <see cref="SyncRootIdentity.Path"/> leads to a folder whose ID is <see cref="SyncRootIdentity.FolderId"/>.
    /// False if nothing is there, or another folder is (for example the empty mount point of a disk that is not mounted).
    /// </summary>
    bool IsInPlace(SyncRootIdentity root);
}

/// <summary>A folder the engine wants to remove from the Drive, held until the user says whether that is right.</summary>
public sealed record HeldFolderRemoval(string RemoteFolderId, string Name, DateTime HeldSinceUtc);

/// <summary>
/// Decides whether the engine may remove something from the Drive. This is the last check before the
/// one kind of action that can spread a local accident to the cloud.
/// </summary>
/// <remarks>
/// <para>
/// The engine removes from the Drive what it believes was removed locally. It can be wrong about that
/// in ways that have nothing to do with what the user did: a disk that is not mounted, a folder
/// restored from an old snapshot, a sync folder replaced by another. So:
/// </para>
/// <list type="number">
/// <item>
/// Nothing is removed from the Drive while any local sync folder is missing or is not the folder that
/// was set up. That state is never "the user deleted everything".
/// </item>
/// <item>
/// A folder is removed from the Drive only if its local removal was seen as it happened (the app was
/// running and watching), or the user confirmed it. A folder that is simply found missing, at startup
/// or after the watcher lost track, is held and offered to the user, however small it is.
/// </item>
/// </list>
/// <para>
/// A removal that is refused fails as an ordinary failed operation; the engine keeps it pending and
/// tries again later, by which time the folder may be back, or the user may have answered.
/// </para>
/// </remarks>
public sealed class RemoteDeletionGate
{
    /// <summary>How long a "seen as it happened" stays valid. The engine acts on a removal within seconds or minutes.</summary>
    private static readonly TimeSpan WitnessLifetime = TimeSpan.FromHours(24);

    private readonly Func<IReadOnlyCollection<SyncRootIdentity>> _syncRoots;
    private readonly ILocalRootInspector _inspector;
    private readonly ILogger<RemoteDeletionGate> _logger;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, DateTime> _allowedFolders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HeldFolderRemoval> _held = new(StringComparer.Ordinal);

    public RemoteDeletionGate(Func<IReadOnlyCollection<SyncRootIdentity>> syncRoots, ILocalRootInspector inspector, ILogger<RemoteDeletionGate> logger)
    {
        _syncRoots = syncRoots;
        _inspector = inspector;
        _logger = logger;
    }

    /// <summary>Raised when a folder removal is held for the first time, so the user can be asked.</summary>
    public event EventHandler<HeldFolderRemoval>? FolderRemovalHeld;

    /// <summary>The folder removals waiting for the user's answer.</summary>
    public IReadOnlyCollection<HeldFolderRemoval> HeldFolderRemovals
    {
        get
        {
            lock (_lock)
            {
                return [.. _held.Values];
            }
        }
    }

    /// <summary>Records that the local folder synced with this Drive folder was seen being removed (or moved out) while the app was watching.</summary>
    public void RecordWitnessedRemoval(string remoteFolderId)
    {
        lock (_lock)
        {
            _allowedFolders[remoteFolderId] = DateTime.UtcNow + WitnessLifetime;
            _held.Remove(remoteFolderId);
        }
    }

    /// <summary>Records the user's answer "yes, remove it from the Drive too" for a held folder.</summary>
    public void ConfirmRemoval(string remoteFolderId)
    {
        lock (_lock)
        {
            _allowedFolders[remoteFolderId] = DateTime.MaxValue;
            _held.Remove(remoteFolderId);
        }
    }

    /// <summary>
    /// Asks whether an item may be removed from the Drive now.
    /// </summary>
    /// <returns>Null if it may; otherwise why not, in words fit for a log.</returns>
    public string? GetRefusal(string remoteId, string name, bool isFolder)
    {
        foreach (var root in _syncRoots())
        {
            if (!_inspector.IsInPlace(root))
            {
                _logger.LogWarning("Refused to remove an item from the Drive: a local sync folder is missing or is not the folder that was set up");

                return "A local sync folder is missing or has been replaced; nothing is removed from the Drive until that is resolved";
            }
        }

        if (!isFolder)
        {
            return null;
        }

        HeldFolderRemoval? newlyHeld = null;

        lock (_lock)
        {
            if (_allowedFolders.TryGetValue(remoteId, out var validUntil))
            {
                if (DateTime.UtcNow <= validUntil)
                {
                    return null;
                }

                _allowedFolders.Remove(remoteId);
            }

            if (!_held.ContainsKey(remoteId))
            {
                newlyHeld = new HeldFolderRemoval(remoteId, name, DateTime.UtcNow);
                _held[remoteId] = newlyHeld;
            }
        }

        if (newlyHeld is not null)
        {
            _logger.LogWarning("Held the removal of a folder from the Drive: its local removal was not seen as it happened, so the user is asked first");
            FolderRemovalHeld?.Invoke(this, newlyHeld);
        }

        return "The folder is missing locally but was not seen being removed; it stays on the Drive until the user confirms";
    }
}
