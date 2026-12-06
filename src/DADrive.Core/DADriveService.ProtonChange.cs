// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Core.Configuration;
using DADrive.Ipc;
using Microsoft.Extensions.Logging;

namespace DADrive.Core;

/// <summary>
/// When Proton changes something this build cannot follow (its announced change of the Drive's encryption model, above
/// all: see <see cref="ProtonChangeWatch"/>), syncing stops on this computer and the user is told to update DA Drive.
/// </summary>
/// <remarks>
/// <para>
/// Nothing is known to be lost by syncing on: items this build cannot read are held, not removed. But what the sync
/// engine does with a Drive it can only partly read was never tried, and the user asked to be stopped and told. So
/// syncing waits, as it does for a wrong clock, and the hold is kept across restarts of this build. A build that differs
/// (DA Drive updated) starts without it and looks for itself. The user may sync on all the same with this build.
/// </para>
/// <para>
/// Proton refusing this app (its answers 5002 and 5003) outweighs every other sign: it takes the place of a hold for
/// another, also one the user chose to sync on past, and the user may not sync on past it. It is let go of once Proton
/// answers a request sent after it as it answers an app it takes: in practice at the next start, as Proton's library
/// sends nothing more once refused, and Proton's own app tries again when started anew. Otherwise a refusal Proton took
/// back would stop this build for good, with no way on. The weaker hold it took the place of is then held again, for
/// the user to choose anew.
/// </para>
/// </remarks>
public sealed partial class DADriveService
{
    /// <summary>The hold in force, or null; kept in <see cref="ProtonChangeFile"/>.</summary>
    private volatile ProtonChangeRecord? _protonChange;

    private string ProtonChangeFile => Path.Combine(_paths.DataDirectory, "proton-change.json");

    /// <summary>Whether syncing waits: the clocks differ too much, or Proton changed something this build cannot follow.</summary>
    private bool SyncWaits => _clockHeld || _protonChange is { SyncAnyway: false };

    /// <summary>What is kept of a change of Proton's this build cannot follow.</summary>
    /// <param name="Build">The build that saw it: a build that differs does not take it up.</param>
    /// <param name="SyncAnyway">The user chose to sync on with this build all the same.</param>
    /// <param name="Beneath">
    /// The weaker hold this one took the place of, held again once this one is let go of; the user's word to sync on
    /// past it no longer stands (they gave it for less than came after).
    /// </param>
    internal sealed record ProtonChangeRecord(ProtonChangeKind Kind, string What, DateTime SeenUtc, string Build, bool SyncAnyway, ProtonChangeRecord? Beneath = null);

    /// <summary>Takes up the hold kept by this build, at start. A record of another build is removed.</summary>
    private void TakeUpProtonChange()
    {
        try
        {
            var record = JsonFile.Read<ProtonChangeRecord>(ProtonChangeFile);
            if (record is null)
            {
                return;
            }

            if (record.Build != BuildInfo.Version)
            {
                _logger.LogInformation("DA Drive was updated since Proton's change was seen: syncing is tried again, and the change looked for anew");
                File.Delete(ProtonChangeFile);

                return;
            }

            _protonChange = record;
            _logger.LogWarning("Proton changed something this build cannot follow ({Kind}); syncing {Waits}", record.Kind, record.SyncAnyway ? "goes on, as the user chose" : "waits for an update");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            // Unreadable: the change is looked for anew, and seen again if it is still there.
            _logger.LogWarning("The record of a change of Proton's could not be read: {ExceptionType}", ex.GetType().Name);
        }
    }

    /// <summary>What the backend in use tells of Proton changes the hold: a stronger sign, or Proton taking this app again.</summary>
    private enum ProtonChangeStep
    {
        None,
        Hold,
        LetGo,
    }

    /// <summary>What the backend's signs ask of the hold in force.</summary>
    private ProtonChangeStep NextProtonChangeStep(IDriveBackend backend)
    {
        var held = _protonChange;
        if (held is { Kind: ProtonChangeKind.AppRefused } && backend.ProtonTakesThisApp)
        {
            return ProtonChangeStep.LetGo;
        }

        return backend.ProtonChange is { } signal && (held is null || ProtonChangeWatch.Outweighs(signal.Kind, held.Kind))
            ? ProtonChangeStep.Hold
            : ProtonChangeStep.None;
    }

    /// <summary>The backend in use saw a sign, or Proton taking this app again: the hold follows.</summary>
    private async Task FollowProtonChangeAsync(IDriveBackend backend)
    {
        if (NextProtonChangeStep(backend) == ProtonChangeStep.None)
        {
            return;
        }

        try
        {
            await _changes.WaitAsync(_stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (_backend != backend)
            {
                return;
            }

            var wasWaiting = SyncWaits;
            await SettleProtonChangeAsync(backend).ConfigureAwait(false);
            if (SyncWaits && !wasWaiting)
            {
                await StopEnginesAsync().ConfigureAwait(false);
            }
            else if (!SyncWaits && wasWaiting && _backendReady)
            {
                await StartSyncingAsync(backend, _stopping.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>
    /// Brings the hold in line with the backend's signs: a stronger sign takes the hold's place, and a refusal Proton
    /// took back is let go of (a weaker sign standing is then held in its place). Called holding <see cref="_changes"/>.
    /// </summary>
    private async Task SettleProtonChangeAsync(IDriveBackend backend)
    {
        switch (NextProtonChangeStep(backend))
        {
            case ProtonChangeStep.LetGo:
                _logger.LogInformation("Proton takes this version of DA Drive again: its refusal is let go of");
                if (_protonChange?.Beneath is { } beneath)
                {
                    _protonChange = beneath;
                    await SaveProtonChangeAsync(beneath).ConfigureAwait(false);
                }
                else
                {
                    _protonChange = null;
                    await RemoveProtonChangeAsync().ConfigureAwait(false);
                }

                if (backend.ProtonChange is { } other && (_protonChange is null || ProtonChangeWatch.Outweighs(other.Kind, _protonChange.Kind)))
                {
                    await TakeUpProtonChangeAsync(other).ConfigureAwait(false);
                }

                break;

            case ProtonChangeStep.Hold when backend.ProtonChange is { } signal:
                await TakeUpProtonChangeAsync(signal).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>
    /// A sign becomes the hold, and is written down. A hold the user chose to sync on past is replaced too: they chose
    /// for a weaker sign. Called holding <see cref="_changes"/>.
    /// </summary>
    private async Task TakeUpProtonChangeAsync(ProtonChangeSignal signal)
    {
        var replaced = _protonChange;
        var record = new ProtonChangeRecord(signal.Kind, signal.What, signal.SeenUtc, BuildInfo.Version, SyncAnyway: false, replaced is null ? null : replaced with { SyncAnyway = false, Beneath = null });
        _protonChange = record;
        if (replaced is null)
        {
            _logger.LogWarning("Proton changed something this build cannot follow ({Kind}): syncing stops until DA Drive is updated", signal.Kind);
        }
        else
        {
            _logger.LogWarning("Proton changed something this build cannot follow ({Kind}), more than seen before ({Before}{Anyway}): syncing stops until DA Drive is updated", signal.Kind, replaced.Kind, replaced.SyncAnyway ? ", synced on past" : string.Empty);
        }

        await SaveProtonChangeAsync(record).ConfigureAwait(false);
    }

    /// <summary>The user's word: sync on with this build all the same, until DA Drive is updated.</summary>
    public async Task SyncDespiteProtonChangeAsync(CancellationToken cancellationToken)
    {
        await _changes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_protonChange is not { SyncAnyway: false } held)
            {
                return;
            }

            if (held.Kind == ProtonChangeKind.AppRefused)
            {
                throw new ServiceException("Proton no longer accepts this version of DA Drive, so syncing cannot go on with it. Update DA Drive.");
            }

            var record = held with { SyncAnyway = true };
            _protonChange = record;
            _logger.LogWarning("The user chose to sync on despite Proton's change");
            await SaveProtonChangeAsync(record).ConfigureAwait(false);
            if (_backend is { } backend && _backendReady)
            {
                await StartSyncingAsync(backend, _stopping.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            _changes.Release();
        }

        OnChanged();
    }

    /// <summary>
    /// The record's writes, one after another in the order they were made. One let go of (past its limit, or at a stop)
    /// still lands before the next, and a stop waits for the last (within the same limit): a write of a run that was
    /// stopped landed after the next run had read the record, which then held a hold nothing would let go of (seen on a
    /// busy test machine, 2026-12-06).
    /// </summary>
    private Task _protonChangeWrites = Task.CompletedTask;

    private readonly Lock _protonChangeWritesLock = new();

    private Task WriteProtonChangeRecord(Action write)
    {
        lock (_protonChangeWritesLock)
        {
            _protonChangeWrites = _protonChangeWrites.ContinueWith(_ => write(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

            return _protonChangeWrites;
        }
    }

    /// <summary>At a stop: waits for the record's last write, within its limit.</summary>
    private async Task ProtonChangeWrittenAsync()
    {
        Task last;
        lock (_protonChangeWritesLock)
        {
            last = _protonChangeWrites;
        }

        try
        {
            await last.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            // Said when it was made; one still stuck is let go of.
        }
    }

    /// <summary>Removes the hold's record, within a limit as <see cref="SaveProtonChangeAsync"/> writes it.</summary>
    private async Task RemoveProtonChangeAsync()
    {
        try
        {
            await WriteProtonChangeRecord(() => File.Delete(ProtonChangeFile)).WaitAsync(TimeSpan.FromSeconds(10), _stopping.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            // Taken up again at the next start, and let go of again once Proton is seen to take this app.
            _logger.LogWarning("The record of a change of Proton's could not be removed: {ExceptionType}", ex.GetType().Name);
        }
    }

    /// <summary>Writes the hold down, within a limit: the data folder is the user's, and may be on a share.</summary>
    private async Task SaveProtonChangeAsync(ProtonChangeRecord record)
    {
        try
        {
            await WriteProtonChangeRecord(() => JsonFile.Write(ProtonChangeFile, record)).WaitAsync(TimeSpan.FromSeconds(10), _stopping.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            // Held all the same while this runs; seen again after a restart, if it is still there.
            _logger.LogWarning("The record of a change of Proton's could not be written: {ExceptionType}", ex.GetType().Name);
        }
    }

    /// <summary>
    /// What is said of the hold among the account's problems; called under the lock. While syncing waits the app says it
    /// in a banner of its own (from <see cref="ServiceState.ProtonChange"/>), with the way on; once the user chose to sync
    /// on, it is a reminder here.
    /// </summary>
    private string? ProtonChangeProblem() => _protonChange is { SyncAnyway: true }
        ? "Proton has changed something this version of DA Drive cannot follow, and you chose to sync on with it. Update DA Drive as soon as an update is out."
        : null;

    /// <summary>The hold as the app shows it; called under the lock.</summary>
    private ProtonChangeInfo? DescribeProtonChange() =>
        _protonChange is { } held ? new ProtonChangeInfo(held.Kind.ToString(), held.What, held.SeenUtc, held.SyncAnyway) : null;
}
