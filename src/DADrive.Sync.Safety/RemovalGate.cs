// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;

namespace DADrive.Sync.Safety;

/// <summary>A local sync folder as it was when syncing it was set up: where it is and which folder it is.</summary>
/// <param name="FolderId">The folder's file ID.</param>
/// <param name="FileSystemId">
/// Which file system (or btrfs subvolume) it is on; 0 if not known. A folder ID alone does not say which folder it is:
/// the top folder of every ext4 file system has the same one, and so does that of every btrfs subvolume.
/// </param>
public sealed record SyncRootIdentity(string Path, long FolderId, ulong FileSystemId = 0);

/// <summary>Looks at a local sync folder to see whether it is still the folder that was set up.</summary>
public interface ILocalRootInspector
{
    /// <summary>
    /// True if <see cref="SyncRootIdentity.Path"/> leads to a folder whose ID is <see cref="SyncRootIdentity.FolderId"/>,
    /// on the file system recorded (when one is). False if nothing is there, or another folder is (for example the empty
    /// mount point of a disk that is not mounted, or another disk mounted in its place).
    /// </summary>
    bool IsInPlace(SyncRootIdentity root);
}

/// <summary>A folder the engine wants to remove from the Drive, held until the user says whether that is right.</summary>
/// <param name="FolderId">The sync folder whose engine asked; 0 in records kept before this was.</param>
/// <param name="LastAskedUtc">When the engine last asked to remove it: it is shown only while the engine still asks.</param>
/// <param name="AskedAtRunning">The sync folder's engine time (<see cref="RemovalGate.CountRunningTime"/>) at that moment.</param>
/// <param name="Declined">The user said to keep it on the Drive: it stays held, and is no longer asked about.</param>
public sealed record HeldFolderRemoval(
    string RemoteFolderId,
    string Name,
    DateTime HeldSinceUtc,
    int FolderId = 0,
    DateTime LastAskedUtc = default,
    TimeSpan AskedAtRunning = default,
    bool Declined = false);

/// <summary>How long a sync folder's engine has run, in all (<see cref="RemovalGate.CountRunningTime"/>).</summary>
public sealed record FolderRunningTime(int FolderId, TimeSpan Running);

/// <summary>A held folder the user said may be removed from the Drive, and until when that answer stands.</summary>
public sealed record ConfirmedFolderRemoval(string RemoteFolderId, DateTime ValidUntilUtc);

/// <summary>
/// What the gate must not forget when the service restarts or a setting changes: the brakes, the folder removals
/// waiting for the user, and the answers the user has given that have not been used yet.
/// </summary>
public sealed record RemovalGateState(
    IReadOnlyList<RemovalBrakeState> Brakes,
    IReadOnlyList<HeldFolderRemoval> HeldFolders,
    IReadOnlyList<ConfirmedFolderRemoval> ConfirmedFolders,
    IReadOnlyList<FolderRunningTime>? RunningTimes = null)
{
    public static readonly RemovalGateState Empty = new([], [], []);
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
/// In each direction and each sync folder, once more files would be removed or replaced in a short time than
/// <see cref="RemovalBrakeOptions.Threshold"/> (counting the files inside removed folders), that one and every later
/// one there are held until the user lets them go ahead. A replacement (a file given another version) counts as a
/// removal does: it takes away what was there, and a server replaying old versions, or a program scrambling files
/// here, does it to many files at once. Removals the user confirmed folder by folder do not count. The user's answer
/// lets through what they were shown, no more; counting then starts afresh (<see cref="RemovalBrake"/>).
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
    private readonly Dictionary<int, Func<string?, string, bool>> _lateWitnesses = [];

    private static readonly TimeSpan WitnessLifetime = TimeSpan.FromHours(24);

    /// <summary>
    /// How long the user's "yes, remove it" for a held folder stands if it is not used. Once the folder has been
    /// removed it is used up, so a folder of the same ID found missing again later is asked about again.
    /// </summary>
    private static readonly TimeSpan ConfirmationLifetime = TimeSpan.FromHours(24);

    /// <summary>
    /// The most one count of running time adds. Counted every minute or so: a longer gap is the computer asleep (or the
    /// clock changed), which is not time the engine could ask in.
    /// </summary>
    private static readonly TimeSpan LongestStep = TimeSpan.FromMinutes(3);

    private readonly Func<IReadOnlyCollection<SyncRootIdentity>> _syncRoots;
    private readonly ILocalRootInspector _inspector;
    private readonly ILogger<RemovalGate> _logger;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, DateTime> _witnessedFolders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _confirmedFolders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HeldFolderRemoval> _heldFolders = new(StringComparer.Ordinal);
    private readonly Dictionary<(RemovalDirection Direction, int FolderId), RemovalBrake> _brakes = [];
    private readonly Dictionary<int, TimeSpan> _running = [];
    private DateTime? _lastCounted;
    private RemovalBrakeOptions _options;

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

        _options = brakeOptions ?? new RemovalBrakeOptions();
    }

    /// <summary>Raised when a folder removal is held for the first time, so the user can be asked.</summary>
    public event EventHandler<HeldFolderRemoval>? FolderRemovalHeld;

    /// <summary>Raised when a mass-removal brake engages (one direction, one sync folder), so the user can be asked.</summary>
    public event EventHandler<HeldMassRemoval>? MassRemovalHeld;

    /// <summary>Raised after anything <see cref="Export"/> returns has changed, so that it can be saved.</summary>
    public event EventHandler? StateChanged;

    /// <summary>The folder removals waiting for the user's answer: those the engine still asks for, and the user has not declined.</summary>
    public IReadOnlyCollection<HeldFolderRemoval> HeldFolderRemovals
    {
        get
        {
            lock (_lock)
            {
                var now = UtcNow();

                return [.. _heldFolders.Values.Where(h => !h.Declined && now - h.LastAskedUtc <= RemovalBrake.ShownFor)];
            }
        }
    }

    /// <summary>Per sync folder, how many removals the user said no to the engine still asks for (those folders only).</summary>
    public IReadOnlyDictionary<int, int> DeclinedRemovals
    {
        get
        {
            lock (_lock)
            {
                var now = UtcNow();
                var counts = new Dictionary<int, int>();
                foreach (var brake in _brakes.Values)
                {
                    if (brake.DeclinedCount(now) is > 0 and var count)
                    {
                        counts[brake.FolderId] = counts.GetValueOrDefault(brake.FolderId) + count;
                    }
                }

                foreach (var held in _heldFolders.Values.Where(h => h.Declined && now - h.LastAskedUtc <= RemovalBrake.ShownFor))
                {
                    counts[held.FolderId] = counts.GetValueOrDefault(held.FolderId) + 1;
                }

                return counts;
            }
        }
    }

    /// <summary>The mass removals waiting for the user's answer: at most one per direction and sync folder.</summary>
    public IReadOnlyCollection<HeldMassRemoval> HeldMassRemovals
    {
        get
        {
            lock (_lock)
            {
                var now = UtcNow();

                return [.. _brakes.Values.Select(b => b.Held(now)).OfType<HeldMassRemoval>().OrderBy(h => h.HeldSinceUtc)];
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
            _options = options;
            foreach (var brake in _brakes.Values)
            {
                brake.Options = options;
            }
        }
    }

    /// <summary>What the gate knows that must outlive the service, for saving.</summary>
    public RemovalGateState Export()
    {
        lock (_lock)
        {
            var now = UtcNow();

            return new RemovalGateState(
                [.. _brakes.Values.Where(b => !b.IsEmpty).OrderBy(b => b.FolderId).ThenBy(b => b.Direction).Select(b => b.Export())],
                [.. _heldFolders.Values.OrderBy(h => h.HeldSinceUtc)],
                [.. _confirmedFolders.Where(c => c.Value >= now).Select(c => new ConfirmedFolderRemoval(c.Key, c.Value))],
                [.. _running.OrderBy(r => r.Key).Select(r => new FolderRunningTime(r.Key, r.Value))]);
        }
    }

    /// <summary>Takes up what was saved, before the engines start: what was held is held again, and what was let through still counts.</summary>
    public void Restore(RemovalGateState state)
    {
        lock (_lock)
        {
            _brakes.Clear();
            foreach (var kept in state.Brakes ?? [])
            {
                BrakeFor(kept.Direction, kept.FolderId).Restore(kept);
            }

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

            _running.Clear();
            foreach (var running in state.RunningTimes ?? [])
            {
                _running[running.FolderId] = running.Running;
            }
        }
    }

    /// <summary>
    /// Counts the time since the last count as running time for the sync folders whose engines run now (called every
    /// minute or so), and forgets the held removals those engines have not asked for in a day of running. Time between
    /// counts beyond a few minutes is not counted: the computer was asleep, or the service stopped.
    /// </summary>
    public void CountRunningTime(IReadOnlyCollection<int> runningFolders)
    {
        var changed = false;
        lock (_lock)
        {
            var now = UtcNow();
            var step = _lastCounted is { } last ? now - last : TimeSpan.Zero;
            step = step < TimeSpan.Zero ? TimeSpan.Zero : step > LongestStep ? LongestStep : step;
            _lastCounted = now;

            foreach (var folderId in runningFolders)
            {
                var running = _running.GetValueOrDefault(folderId) + step;
                _running[folderId] = running;

                foreach (var direction in (RemovalDirection[])[RemovalDirection.ToDrive, RemovalDirection.ToLocal])
                {
                    if (_brakes.TryGetValue((direction, folderId), out var brake))
                    {
                        var version = brake.Version;
                        brake.PruneHeld(running);
                        changed |= brake.Version != version;
                    }
                }

                foreach (var stale in _heldFolders.Values.Where(h => h.FolderId == folderId && running - h.AskedAtRunning > RemovalBrake.KeptFor).ToList())
                {
                    _heldFolders.Remove(stale.RemoteFolderId);
                    changed = true;
                }
            }
        }

        if (changed)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Holds every removal in these sync folders, in both directions, until the user answers: for when what was held
    /// before cannot be known (the saved state was damaged).
    /// </summary>
    public void HoldAllRemovals(IEnumerable<int> folderIds)
    {
        lock (_lock)
        {
            foreach (var folderId in folderIds)
            {
                BrakeFor(RemovalDirection.ToDrive, folderId).HoldAll();
                BrakeFor(RemovalDirection.ToLocal, folderId).HoldAll();
            }
        }

        _logger.LogWarning("Every removal is held until the user answers");
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Forgets everything: the sync folders it was about are no longer synced (signed out).</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _brakes.Clear();
            _heldFolders.Clear();
            _confirmedFolders.Clear();
            _witnessedFolders.Clear();
            _running.Clear();
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A sync folder is no longer synced: what its brakes knew, and its held folder removals, are forgotten.</summary>
    public void ForgetFolder(int folderId)
    {
        lock (_lock)
        {
            _brakes.Remove((RemovalDirection.ToDrive, folderId));
            _brakes.Remove((RemovalDirection.ToLocal, folderId));
            _running.Remove(folderId);
            _lateWitnesses.Remove(folderId);
            foreach (var held in _heldFolders.Values.Where(h => h.FolderId == folderId).ToList())
            {
                _heldFolders.Remove(held.RemoteFolderId);
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// For a sync folder: what answers, for a Drive folder whose local folder's removal is not on record, whether that
    /// removal was seen all the same before the Drive folder was known (a folder made and removed again while it
    /// was still on its way up), given the Drive folder it is in and its name. Asked only then, outside the gate's lock.
    /// </summary>
    public void SetLateWitness(int folderId, Func<string?, string, bool>? witness)
    {
        lock (_lock)
        {
            if (witness is null)
            {
                _lateWitnesses.Remove(folderId);
            }
            else
            {
                _lateWitnesses[folderId] = witness;
            }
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

    /// <summary>
    /// Records the user's answer "yes, remove it from the Drive too" for a held folder. Only for a folder held: an
    /// answer is never given in advance (a banner left over from before is not one).
    /// </summary>
    /// <returns>False if that folder is not held.</returns>
    public bool ConfirmRemoval(string remoteFolderId)
    {
        lock (_lock)
        {
            if (!_heldFolders.Remove(remoteFolderId))
            {
                return false;
            }

            _confirmedFolders[remoteFolderId] = UtcNow() + ConfirmationLifetime;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);

        return true;
    }

    /// <summary>
    /// Records the user's answer "keep it on the Drive" for a held folder: it stays held for as long as the engine asks
    /// to remove it, and the user is not asked again.
    /// </summary>
    /// <returns>False if that folder is not held.</returns>
    public bool DeclineFolderRemoval(string remoteFolderId)
    {
        lock (_lock)
        {
            if (!_heldFolders.TryGetValue(remoteFolderId, out var held))
            {
                return false;
            }

            _heldFolders[remoteFolderId] = held with { Declined = true };
        }

        StateChanged?.Invoke(this, EventArgs.Empty);

        return true;
    }

    /// <summary>
    /// Records the user's answer "no, keep them" for the mass removal held in one direction and sync folder: at most
    /// <paramref name="count"/> held removals (the number shown) stay held without asking again.
    /// </summary>
    /// <param name="shown">As for <see cref="ConfirmMassRemoval"/>.</param>
    /// <returns>How many were declined.</returns>
    public int DeclineMassRemoval(RemovalDirection direction, int folderId, int count, string? shown = null)
    {
        int declined;
        lock (_lock)
        {
            declined = _brakes.TryGetValue((direction, folderId), out var brake) ? brake.Decline(UtcNow(), count, shown) : 0;
        }

        if (declined > 0)
        {
            _logger.LogInformation("{Count} held removals in direction {Direction} declined by the user", declined, direction);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        return declined;
    }

    /// <summary>Everything the user said no to in this sync folder is asked about again.</summary>
    /// <returns>How many.</returns>
    public int AskAgain(int folderId)
    {
        var count = 0;
        lock (_lock)
        {
            foreach (var direction in (RemovalDirection[])[RemovalDirection.ToDrive, RemovalDirection.ToLocal])
            {
                if (_brakes.TryGetValue((direction, folderId), out var brake))
                {
                    count += brake.AskAgain();
                }
            }

            foreach (var held in _heldFolders.Values.Where(h => h.FolderId == folderId && h.Declined).ToList())
            {
                _heldFolders[held.RemoteFolderId] = held with { Declined = false };
                count++;
            }
        }

        if (count > 0)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        return count;
    }

    /// <summary>An item was removed from the Drive: the answer or sighting that let it through is used up.</summary>
    public void RecordRemoved(string remoteId)
    {
        bool changed;
        lock (_lock)
        {
            _witnessedFolders.Remove(remoteId);
            changed = _confirmedFolders.Remove(remoteId);
        }

        if (changed)
        {
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Records the user's answer "yes, go ahead" for the mass removal held in one direction and sync folder: at most
    /// <paramref name="count"/> held removals (the number the user was shown) go ahead, those held longest first. When
    /// nothing is held there, it does nothing: an answer is never given in advance.
    /// </summary>
    /// <param name="shown">What stood for the removals the user was shown (<see cref="HeldMassRemoval.Shown"/>): if what is held is not that any more, nothing goes. Null for a count only.</param>
    /// <returns>How many removals were let through.</returns>
    public int ConfirmMassRemoval(RemovalDirection direction, int folderId, int count, string? shown = null)
    {
        int released;
        lock (_lock)
        {
            released = _brakes.TryGetValue((direction, folderId), out var brake) ? brake.Release(UtcNow(), count, _running.GetValueOrDefault(folderId), shown) : 0;
        }

        if (released > 0)
        {
            _logger.LogInformation("{Count} held removals in direction {Direction} released by the user", released, direction);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        return released;
    }

    /// <summary>Asks whether an item may be removed from the Drive now.</summary>
    /// <param name="folderId">The sync folder whose engine asks.</param>
    /// <param name="countContents">
    /// For a folder: counts the files and folders inside it, stopping at the number given. Called only when
    /// that number is needed.
    /// </param>
    /// <returns>Null if it may; otherwise why not, in words fit for a log.</returns>
    public async Task<string?> GetRemoteRemovalRefusalAsync(
        int folderId,
        string remoteId,
        string name,
        bool isFolder,
        Func<int, CancellationToken, Task<int>> countContents,
        CancellationToken cancellationToken,
        string? parentRemoteId = null)
    {
        foreach (var root in _syncRoots())
        {
            if (!_inspector.IsInPlace(root))
            {
                // Still asked for, all the same: a removal held before must not lapse for want of asking while a
                // sync folder is away, and then go through unasked once it is back.
                lock (_lock)
                {
                    var now = UtcNow();
                    var running = _running.GetValueOrDefault(folderId);
                    if (_brakes.TryGetValue((RemovalDirection.ToDrive, folderId), out var brake))
                    {
                        brake.StillAsked("remote:" + remoteId, now, running);
                    }

                    if (isFolder && _heldFolders.TryGetValue(remoteId, out var held))
                    {
                        _heldFolders[remoteId] = held with { LastAskedUtc = now, AskedAtRunning = running };
                    }
                }

                _logger.LogWarning("Refused to remove an item from the Drive: a local sync folder is missing or is not the folder that was set up");

                return "A local sync folder is missing or has been replaced; nothing is removed from the Drive until that is resolved";
            }
        }

        if (isFolder)
        {
            var folderRefusal = CheckFolderWasSeenOrConfirmed(folderId, remoteId, parentRemoteId, name, out var confirmedByUser);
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

        return await CheckBrakeAsync(RemovalDirection.ToDrive, folderId, "remote:" + remoteId, isFolder, countContents, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Asks whether a local item may be removed (moved to the desktop Trash) now.</summary>
    /// <param name="countContents">For a folder: counts the files and folders inside it, stopping at the number given.</param>
    /// <returns>Null if it may; otherwise why not, in words fit for a log.</returns>
    public Task<string?> GetLocalRemovalRefusalAsync(
        int folderId,
        long localId,
        bool isFolder,
        Func<int, CancellationToken, Task<int>> countContents,
        CancellationToken cancellationToken)
    {
        return CheckBrakeAsync(RemovalDirection.ToLocal, folderId, "local:" + localId, isFolder, countContents, cancellationToken);
    }

    /// <summary>Asks whether a file on the Drive may be given a new version now, replacing the one there.</summary>
    /// <returns>Null if it may; otherwise why not, in words fit for a log.</returns>
    public Task<string?> GetRemoteReplacementRefusalAsync(int folderId, string remoteId, CancellationToken cancellationToken) =>
        CheckBrakeAsync(RemovalDirection.ToDrive, folderId, RemovalBrake.ReplacementPrefix + "remote:" + remoteId, isFolder: false, NothingInside, cancellationToken);

    /// <summary>Asks whether a local file may be replaced now by another version (one downloaded from the Drive).</summary>
    /// <returns>Null if it may; otherwise why not, in words fit for a log.</returns>
    public Task<string?> GetLocalReplacementRefusalAsync(int folderId, long localId, CancellationToken cancellationToken) =>
        CheckBrakeAsync(RemovalDirection.ToLocal, folderId, RemovalBrake.ReplacementPrefix + "local:" + localId, isFolder: false, NothingInside, cancellationToken);

    private static Task<int> NothingInside(int cap, CancellationToken cancellationToken) => Task.FromResult(0);

    private static string RefusalFor(RemovalDirection direction) => direction == RemovalDirection.ToDrive
        ? "Many items are being removed or replaced on the Drive at once; they stay as they are until the user lets this go ahead"
        : "Many items are being removed or replaced on this computer at once; they stay as they are until the user lets this go ahead";

    private DateTime UtcNow() => _time.GetUtcNow().UtcDateTime;

    /// <summary>The brake for one direction and sync folder, made when first needed. Called under the lock.</summary>
    private RemovalBrake BrakeFor(RemovalDirection direction, int folderId)
    {
        if (!_brakes.TryGetValue((direction, folderId), out var brake))
        {
            brake = new RemovalBrake(direction, folderId, _options);
            _brakes[(direction, folderId)] = brake;
        }

        return brake;
    }

    private string? CheckFolderWasSeenOrConfirmed(int folderId, string remoteId, string? parentRemoteId, string name, out bool confirmedByUser)
    {
        HeldFolderRemoval? newlyHeld = null;
        confirmedByUser = false;

        Func<string?, string, bool>? late;
        lock (_lock)
        {
            late = _confirmedFolders.ContainsKey(remoteId) || _witnessedFolders.ContainsKey(remoteId) ? null : _lateWitnesses.GetValueOrDefault(folderId);
        }

        if (late is not null && late(parentRemoteId, name))
        {
            RecordWitnessedRemoval(remoteId);
        }

        lock (_lock)
        {
            var now = UtcNow();
            var running = _running.GetValueOrDefault(folderId);

            if (_confirmedFolders.TryGetValue(remoteId, out var confirmedUntil))
            {
                if (UtcNow() <= confirmedUntil)
                {
                    confirmedByUser = true;

                    return null;
                }

                _confirmedFolders.Remove(remoteId);
            }

            if (_witnessedFolders.TryGetValue(remoteId, out var validUntil))
            {
                if (UtcNow() <= validUntil)
                {
                    return null;
                }

                _witnessedFolders.Remove(remoteId);
            }

            if (_heldFolders.TryGetValue(remoteId, out var held))
            {
                // Still wanted: it stays held, and shown (unless declined). Not saved for this alone, as for the brakes.
                _heldFolders[remoteId] = held with { FolderId = folderId, LastAskedUtc = now, AskedAtRunning = running };
            }
            else
            {
                newlyHeld = new HeldFolderRemoval(remoteId, name, now, folderId, now, running);
                _heldFolders[remoteId] = newlyHeld;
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
        RemovalDirection direction,
        int folderId,
        string key,
        bool isFolder,
        Func<int, CancellationToken, Task<int>> countContents,
        CancellationToken cancellationToken)
    {
        int cap;
        HeldMassRemoval? newlyHeld = null;
        bool changed;
        bool? decided;
        RemovalBrake brake;
        lock (_lock)
        {
            brake = BrakeFor(direction, folderId);
            var now = UtcNow();
            var (version, wasHeld) = (brake.Version, brake.Held(now) is not null);
            decided = brake.TryDecideWithoutWeight(key, now, _running.GetValueOrDefault(folderId));
            changed = brake.Version != version;
            if (!wasHeld && brake.Held(now) is { } held)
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
            // Forgotten meanwhile (the folder was taken off the list, or the user signed out): nothing goes.
            if (!_brakes.TryGetValue((direction, folderId), out var current) || current != brake)
            {
                return RefusalFor(direction);
            }

            var now = UtcNow();
            var (version, wasHeld) = (brake.Version, brake.Held(now) is not null);
            admitted = brake.Admit(key, weight, now, _running.GetValueOrDefault(folderId));
            changed |= brake.Version != version;
            if (!wasHeld && brake.Held(now) is { } held)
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
                "Mass-removal brake engaged in direction {Direction} for sync folder {FolderId}: further removals are held until the user lets them go ahead",
                brake.Direction,
                brake.FolderId);
            MassRemovalHeld?.Invoke(this, newlyHeld);
        }
    }
}
