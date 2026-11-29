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
/// Decides whether the engine may remove something, on either side. This is the last check before
/// the actions that can spread an accident from one side to the other.
/// </summary>
/// <remarks>
/// <para>
/// The engine removes on one side what it believes was removed on the other. It can be wrong about that
/// in ways that have nothing to do with what the user did: a disk that is not mounted, a folder restored
/// from an old snapshot, a sync folder replaced by another, a program gone wrong. So:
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
/// <item>
/// In each direction, once more files would be removed in a short time than <see cref="RemovalBrakeOptions.Threshold"/>
/// (counting the files inside removed folders), that removal and every later one in that direction are
/// held until the user lets them go ahead. Removals the user confirmed folder by folder do not count.
/// </item>
/// </list>
/// <para>
/// A refused removal fails as an ordinary failed operation; the engine keeps it pending and tries again
/// later, by which time the folder may be back, or the user may have answered.
/// </para>
/// </remarks>
public sealed class RemovalGate
{
    /// <summary>How long a "seen as it happened" stays valid. The engine acts on a removal within seconds or minutes.</summary>
    private static readonly TimeSpan WitnessLifetime = TimeSpan.FromHours(24);

    private readonly Func<IReadOnlyCollection<SyncRootIdentity>> _syncRoots;
    private readonly ILocalRootInspector _inspector;
    private readonly ILogger<RemovalGate> _logger;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, DateTime> _witnessedFolders = new(StringComparer.Ordinal);
    private readonly HashSet<string> _confirmedFolders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HeldFolderRemoval> _heldFolders = new(StringComparer.Ordinal);
    private RemovalBrake _toDrive;
    private RemovalBrake _toLocal;

    public RemovalGate(
        Func<IReadOnlyCollection<SyncRootIdentity>> syncRoots,
        ILocalRootInspector inspector,
        ILogger<RemovalGate> logger,
        RemovalBrakeOptions? brakeOptions = null,
        TimeProvider? time = null)
    {
        _syncRoots = syncRoots;
        _inspector = inspector;
        _logger = logger;
        _time = time ?? TimeProvider.System;

        brakeOptions ??= new RemovalBrakeOptions();
        _toDrive = new RemovalBrake(RemovalDirection.ToDrive, brakeOptions);
        _toLocal = new RemovalBrake(RemovalDirection.ToLocal, brakeOptions);
    }

    /// <summary>Raised when a folder removal is held for the first time, so the user can be asked.</summary>
    public event EventHandler<HeldFolderRemoval>? FolderRemovalHeld;

    /// <summary>Raised when the mass-removal brake engages in one direction, so the user can be asked.</summary>
    public event EventHandler<HeldMassRemoval>? MassRemovalHeld;

    /// <summary>The folder removals waiting for the user's answer.</summary>
    public IReadOnlyCollection<HeldFolderRemoval> HeldFolderRemovals
    {
        get
        {
            lock (_lock)
            {
                return [.. _heldFolders.Values];
            }
        }
    }

    /// <summary>The mass removals waiting for the user's answer: at most one per direction.</summary>
    public IReadOnlyCollection<HeldMassRemoval> HeldMassRemovals
    {
        get
        {
            lock (_lock)
            {
                return new[] { _toDrive.Held, _toLocal.Held }.OfType<HeldMassRemoval>().ToArray();
            }
        }
    }

    /// <summary>
    /// Changes when the brake engages, from now on. Removals held under the old limits are let go of here, and
    /// judged afresh under the new ones when the engine asks again.
    /// </summary>
    public void SetBrakeOptions(RemovalBrakeOptions options)
    {
        lock (_lock)
        {
            _toDrive = new RemovalBrake(RemovalDirection.ToDrive, options);
            _toLocal = new RemovalBrake(RemovalDirection.ToLocal, options);
        }
    }

    /// <summary>Records that the local folder synced with this Drive folder was seen being removed (or moved out) while the app was watching.</summary>
    public void RecordWitnessedRemoval(string remoteFolderId)
    {
        lock (_lock)
        {
            _witnessedFolders[remoteFolderId] = UtcNow() + WitnessLifetime;
            _heldFolders.Remove(remoteFolderId);
        }
    }

    /// <summary>Records the user's answer "yes, remove it from the Drive too" for a held folder.</summary>
    public void ConfirmRemoval(string remoteFolderId)
    {
        lock (_lock)
        {
            _confirmedFolders.Add(remoteFolderId);
            _heldFolders.Remove(remoteFolderId);
        }
    }

    /// <summary>Records the user's answer "yes, go ahead" for the mass removal held in one direction.</summary>
    public void ConfirmMassRemoval(RemovalDirection direction)
    {
        lock (_lock)
        {
            BrakeFor(direction).Release(UtcNow());
        }

        _logger.LogInformation("Mass removal in direction {Direction} released by the user", direction);
    }

    /// <summary>Asks whether an item may be removed from the Drive now.</summary>
    /// <param name="countContents">
    /// For a folder: counts the files and folders inside it, stopping at the number given. Called only when
    /// that number is needed.
    /// </param>
    /// <returns>Null if it may; otherwise why not, in words fit for a log.</returns>
    public async Task<string?> GetRemoteRemovalRefusalAsync(
        string remoteId,
        string name,
        bool isFolder,
        Func<int, CancellationToken, Task<int>> countContents,
        CancellationToken cancellationToken)
    {
        foreach (var root in _syncRoots())
        {
            if (!_inspector.IsInPlace(root))
            {
                _logger.LogWarning("Refused to remove an item from the Drive: a local sync folder is missing or is not the folder that was set up");

                return "A local sync folder is missing or has been replaced; nothing is removed from the Drive until that is resolved";
            }
        }

        if (isFolder)
        {
            var folderRefusal = CheckFolderWasSeenOrConfirmed(remoteId, name, out var confirmedByUser);
            if (folderRefusal is not null)
            {
                return folderRefusal;
            }

            if (confirmedByUser)
            {
                // The user has already said yes to this very folder.
                return null;
            }
        }

        return await CheckBrakeAsync(_toDrive, "remote:" + remoteId, isFolder, countContents, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Asks whether a local item may be removed (moved to the desktop Trash) now.</summary>
    /// <param name="countContents">For a folder: counts the files and folders inside it, stopping at the number given.</param>
    /// <returns>Null if it may; otherwise why not, in words fit for a log.</returns>
    public Task<string?> GetLocalRemovalRefusalAsync(
        long localId,
        bool isFolder,
        Func<int, CancellationToken, Task<int>> countContents,
        CancellationToken cancellationToken)
    {
        return CheckBrakeAsync(_toLocal, "local:" + localId, isFolder, countContents, cancellationToken);
    }

    private static string RefusalFor(RemovalDirection direction) => direction == RemovalDirection.ToDrive
        ? "Many items are being removed from the Drive at once; they stay until the user lets the removal go ahead"
        : "Many items are being removed from this computer at once; they stay until the user lets the removal go ahead";

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    private RemovalBrake BrakeFor(RemovalDirection direction) => direction == RemovalDirection.ToDrive ? _toDrive : _toLocal;

    private string? CheckFolderWasSeenOrConfirmed(string remoteId, string name, out bool confirmedByUser)
    {
        HeldFolderRemoval? newlyHeld = null;
        confirmedByUser = false;

        lock (_lock)
        {
            if (_confirmedFolders.Contains(remoteId))
            {
                confirmedByUser = true;

                return null;
            }

            if (_witnessedFolders.TryGetValue(remoteId, out var validUntil))
            {
                if (UtcNow() <= validUntil)
                {
                    return null;
                }

                _witnessedFolders.Remove(remoteId);
            }

            if (!_heldFolders.ContainsKey(remoteId))
            {
                newlyHeld = new HeldFolderRemoval(remoteId, name, UtcNow());
                _heldFolders[remoteId] = newlyHeld;
            }
        }

        if (newlyHeld is not null)
        {
            _logger.LogWarning("Held the removal of a folder from the Drive: its local removal was not seen as it happened, so the user is asked first");
            FolderRemovalHeld?.Invoke(this, newlyHeld);
        }

        return "The folder is missing locally but was not seen being removed; it stays on the Drive until the user confirms";
    }

    private async Task<string?> CheckBrakeAsync(
        RemovalBrake brake,
        string key,
        bool isFolder,
        Func<int, CancellationToken, Task<int>> countContents,
        CancellationToken cancellationToken)
    {
        int cap;
        lock (_lock)
        {
            var decided = brake.TryDecideWithoutWeight(key, UtcNow());
            if (decided is not null)
            {
                return decided.Value ? null : RefusalFor(brake.Direction);
            }

            cap = brake.WeightCap;
        }

        // Weighed outside the lock: counting a folder's contents can take a moment.
        var weight = 1;
        if (isFolder)
        {
            try
            {
                weight += Math.Min(await countContents(cap, cancellationToken).ConfigureAwait(false), cap);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Not knowing how much a removal takes away is no reason to let it through. It is tried again later.
                _logger.LogWarning("Could not count what a folder to be removed contains: {ExceptionType}", ex.GetType().Name);

                return "Could not tell how much the removal would take away; it is tried again later";
            }
        }

        HeldMassRemoval? newlyHeld = null;
        bool admitted;

        lock (_lock)
        {
            admitted = brake.Admit(key, weight, UtcNow(), out var newlyEngaged);
            if (newlyEngaged)
            {
                newlyHeld = brake.Held;
            }
        }

        if (newlyHeld is not null)
        {
            _logger.LogWarning(
                "Mass-removal brake engaged in direction {Direction}: further removals are held until the user lets them go ahead",
                newlyHeld.Direction);
            MassRemovalHeld?.Invoke(this, newlyHeld);
        }

        return admitted ? null : RefusalFor(brake.Direction);
    }
}
