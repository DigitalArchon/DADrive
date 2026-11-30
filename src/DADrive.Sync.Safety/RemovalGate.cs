// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;

namespace DADrive.Sync.Safety;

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

/// <summary>A held folder the user said may be removed from the Drive, and until when that answer stands.</summary>
public sealed record ConfirmedFolderRemoval(string RemoteFolderId, DateTime ValidUntilUtc);

/// <summary>
/// What the gate must not forget when the service restarts or a setting changes: both brakes, the folder removals
/// waiting for the user, and the answers the user has given that have not been used yet.
/// </summary>
public sealed record RemovalGateState(
    RemovalBrakeState ToDrive,
    RemovalBrakeState ToLocal,
    IReadOnlyList<HeldFolderRemoval> HeldFolders,
    IReadOnlyList<ConfirmedFolderRemoval> ConfirmedFolders)
{
    public static readonly RemovalGateState Empty = new(RemovalBrakeState.Empty, RemovalBrakeState.Empty, [], []);
}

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
/// In each direction, once more files would be removed or replaced in a short time than
/// <see cref="RemovalBrakeOptions.Threshold"/> (counting the files inside removed folders), that one and every later
/// one in that direction are held until the user lets them go ahead. A replacement (a file given another version)
/// counts as a removal does: it takes away what was there, and a server replaying old versions, or a program
/// scrambling files here, does it to many files at once. Removals the user confirmed folder by folder do not count.
/// </item>
/// </list>
/// <para>
/// A refused removal fails as an ordinary failed operation; the engine keeps it pending and tries again
/// later, by which time the folder may be back, or the user may have answered.
/// </para>
/// <para>
/// What is held, what was let through, and the user's answers are kept across restarts (<see cref="Export"/>,
/// <see cref="Restore"/>, <see cref="StateChanged"/>); only "seen as it happened" is not, so that after a restart a
/// folder removal nobody has acted on yet is asked about.
/// </para>
/// </remarks>
public sealed class RemovalGate
{
    /// <summary>How long a "seen as it happened" stays valid. The engine acts on a removal within seconds or minutes.</summary>
    private static readonly TimeSpan WitnessLifetime = TimeSpan.FromHours(24);

    /// <summary>
    /// How long the user's "yes, remove it" for a held folder stands if it is not used. Once the folder has been
    /// removed it is used up, so a folder of the same ID found missing again later is asked about again.
    /// </summary>
    private static readonly TimeSpan ConfirmationLifetime = TimeSpan.FromHours(24);

    private readonly Func<IReadOnlyCollection<SyncRootIdentity>> _syncRoots;
    private readonly ILocalRootInspector _inspector;
    private readonly ILogger<RemovalGate> _logger;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, DateTime> _witnessedFolders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _confirmedFolders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HeldFolderRemoval> _heldFolders = new(StringComparer.Ordinal);
    private readonly RemovalBrake _toDrive;
    private readonly RemovalBrake _toLocal;

    /// <summary>Goes up when a held folder or an answer changes; with the brakes' own, tells when there is something to save.</summary>
    private int _version;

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

    /// <summary>Raised after anything <see cref="Export"/> returns has changed, so that it can be saved.</summary>
    public event EventHandler? StateChanged;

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
    /// Changes when the brake engages, from now on. What was let through still counts, and what is held stays held
    /// until the user answers: changing a setting never lets anything through.
    /// </summary>
    public void SetBrakeOptions(RemovalBrakeOptions options)
    {
        lock (_lock)
        {
            _toDrive.Options = options;
            _toLocal.Options = options;
        }
    }

    /// <summary>What the gate knows that must outlive the service, for saving.</summary>
    public RemovalGateState Export()
    {
        lock (_lock)
        {
            var now = UtcNow();

            return new RemovalGateState(
                _toDrive.Export(),
                _toLocal.Export(),
                [.. _heldFolders.Values.OrderBy(h => h.HeldSinceUtc)],
                [.. _confirmedFolders.Where(c => c.Value >= now).Select(c => new ConfirmedFolderRemoval(c.Key, c.Value))]);
        }
    }

    /// <summary>Takes up what was saved, before the engines start: what was held is held again, and what was let through still counts.</summary>
    public void Restore(RemovalGateState state)
    {
        lock (_lock)
        {
            _toDrive.Restore(state.ToDrive ?? RemovalBrakeState.Empty);
            _toLocal.Restore(state.ToLocal ?? RemovalBrakeState.Empty);

            _heldFolders.Clear();
            foreach (var held in state.HeldFolders ?? [])
            {
                _heldFolders[held.RemoteFolderId] = held;
            }

            _confirmedFolders.Clear();
            foreach (var confirmed in state.ConfirmedFolders ?? [])
            {
                _confirmedFolders[confirmed.RemoteFolderId] = confirmed.ValidUntilUtc;
            }

            _version++;
        }
    }

    /// <summary>
    /// Holds every removal, in both directions, until the user answers: for when what was held before cannot be known
    /// (the saved state was damaged).
    /// </summary>
    public void HoldAllRemovals()
    {
        lock (_lock)
        {
            _toDrive.HoldAll();
            _toLocal.HoldAll();
        }

        _logger.LogWarning("Every removal is held until the user answers");
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Forgets everything: the sync folders it was about are no longer synced (signed out).</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _toDrive.Restore(RemovalBrakeState.Empty);
            _toLocal.Restore(RemovalBrakeState.Empty);
            _heldFolders.Clear();
            _confirmedFolders.Clear();
            _witnessedFolders.Clear();
            _version++;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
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
            _confirmedFolders[remoteFolderId] = UtcNow() + ConfirmationLifetime;
            _heldFolders.Remove(remoteFolderId);
            _version++;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>An item was removed from the Drive: the answer or sighting that let it through is used up.</summary>
    public void RecordRemoved(string remoteId)
    {
        bool changed;
        lock (_lock)
        {
            _witnessedFolders.Remove(remoteId);
            changed = _confirmedFolders.Remove(remoteId);
            if (changed)
            {
                _version++;
            }
        }

        if (changed)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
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
        StateChanged?.Invoke(this, EventArgs.Empty);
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

    /// <summary>Asks whether a file on the Drive may be given a new version now, replacing the one there.</summary>
    /// <returns>Null if it may; otherwise why not, in words fit for a log.</returns>
    public Task<string?> GetRemoteReplacementRefusalAsync(string remoteId, CancellationToken cancellationToken) =>
        CheckBrakeAsync(_toDrive, RemovalBrake.ReplacementPrefix + "remote:" + remoteId, isFolder: false, NothingInside, cancellationToken);

    /// <summary>Asks whether a local file may be replaced now by another version (one downloaded from the Drive).</summary>
    /// <returns>Null if it may; otherwise why not, in words fit for a log.</returns>
    public Task<string?> GetLocalReplacementRefusalAsync(long localId, CancellationToken cancellationToken) =>
        CheckBrakeAsync(_toLocal, RemovalBrake.ReplacementPrefix + "local:" + localId, isFolder: false, NothingInside, cancellationToken);

    private static Task<int> NothingInside(int cap, CancellationToken cancellationToken) => Task.FromResult(0);

    private static string RefusalFor(RemovalDirection direction) => direction == RemovalDirection.ToDrive
        ? "Many items are being removed or replaced on the Drive at once; they stay as they are until the user lets this go ahead"
        : "Many items are being removed or replaced on this computer at once; they stay as they are until the user lets this go ahead";

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    private RemovalBrake BrakeFor(RemovalDirection direction) => direction == RemovalDirection.ToDrive ? _toDrive : _toLocal;

    private int Version => _version + _toDrive.Version + _toLocal.Version;

    private string? CheckFolderWasSeenOrConfirmed(string remoteId, string name, out bool confirmedByUser)
    {
        HeldFolderRemoval? newlyHeld = null;
        confirmedByUser = false;

        lock (_lock)
        {
            if (_confirmedFolders.TryGetValue(remoteId, out var confirmedUntil))
            {
                if (UtcNow() <= confirmedUntil)
                {
                    confirmedByUser = true;

                    return null;
                }

                _confirmedFolders.Remove(remoteId);
                _version++;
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
                _version++;
            }
        }

        if (newlyHeld is not null)
        {
            _logger.LogWarning("Held the removal of a folder from the Drive: its local removal was not seen as it happened, so the user is asked first");
            StateChanged?.Invoke(this, EventArgs.Empty);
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
        HeldMassRemoval? newlyHeld = null;
        bool changed;
        bool? decided;
        lock (_lock)
        {
            var (version, wasHeld) = (Version, brake.Held is not null);
            decided = brake.TryDecideWithoutWeight(key, UtcNow());
            changed = Version != version;
            if (!wasHeld && brake.Held is { } held)
            {
                newlyHeld = held;
            }

            cap = brake.WeightCap;
        }

        if (decided is not null)
        {
            Announce(brake, changed, newlyHeld);

            return decided.Value ? null : RefusalFor(brake.Direction);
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

        bool admitted;
        lock (_lock)
        {
            var (version, wasHeld) = (Version, brake.Held is not null);
            admitted = brake.Admit(key, weight, UtcNow());
            changed |= Version != version;
            if (!wasHeld && brake.Held is { } held)
            {
                newlyHeld = held;
            }
        }

        Announce(brake, changed, newlyHeld);

        return admitted ? null : RefusalFor(brake.Direction);
    }

    /// <summary>Tells those listening what changed: something to save, and the brake engaging.</summary>
    private void Announce(RemovalBrake brake, bool changed, HeldMassRemoval? newlyHeld)
    {
        if (changed)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        if (newlyHeld is not null)
        {
            _logger.LogWarning(
                "Mass-removal brake engaged in direction {Direction}: further removals are held until the user lets them go ahead",
                brake.Direction);
            MassRemovalHeld?.Invoke(this, newlyHeld);
        }
    }
}
