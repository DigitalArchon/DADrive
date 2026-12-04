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
/// Nothing is known to be lost by syncing on: items this build cannot read are held, not removed. But what the sync
/// engine does with a Drive it can only partly read was never tried, and the user asked to be stopped and told. So
/// syncing waits, as it does for a wrong clock, and the hold is kept across restarts of this build. A build that differs
/// (DA Drive updated) starts without it and looks for itself. The user may sync on all the same with this build.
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
    internal sealed record ProtonChangeRecord(ProtonChangeKind Kind, string What, DateTime SeenUtc, string Build, bool SyncAnyway);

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

    /// <summary>A sign was seen on the backend in use: syncing stops, and the hold is kept.</summary>
    private async Task FollowProtonChangeAsync(IDriveBackend backend)
    {
        if (backend.ProtonChange is null || _protonChange is not null)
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
            if (_backend != backend || _protonChange is not null || backend.ProtonChange is not { } signal)
            {
                return;
            }

            await TakeUpProtonChangeAsync(signal).ConfigureAwait(false);
            await StopEnginesAsync().ConfigureAwait(false);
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

    /// <summary>A sign becomes the hold, and is written down. Called holding <see cref="_changes"/>.</summary>
    private async Task TakeUpProtonChangeAsync(ProtonChangeSignal signal)
    {
        var record = new ProtonChangeRecord(signal.Kind, signal.What, signal.SeenUtc, BuildInfo.Version, SyncAnyway: false);
        _protonChange = record;
        _logger.LogWarning("Proton changed something this build cannot follow ({Kind}): syncing stops until DA Drive is updated", signal.Kind);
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

    /// <summary>Writes the hold down, within a limit: the data folder is the user's, and may be on a share.</summary>
    private async Task SaveProtonChangeAsync(ProtonChangeRecord record)
    {
        try
        {
            await Task.Run(() => JsonFile.Write(ProtonChangeFile, record), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10), _stopping.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            // Held all the same while this runs; seen again after a restart, if it is still there.
            _logger.LogWarning("The record of a change of Proton's could not be written: {ExceptionType}", ex.GetType().Name);
        }
    }

    /// <summary>What is said of the hold, for the account's problem; called under the lock.</summary>
    private string? ProtonChangeProblem() => _protonChange switch
    {
        null => null,
        { SyncAnyway: true } => "Proton has changed something this version of DA Drive cannot follow, and you chose to sync on with it. Update DA Drive as soon as an update is out.",
        { Kind: ProtonChangeKind.NewEncryption } =>
            "Proton's Drive has started using a new kind of encryption that this version of DA Drive does not know, so syncing has stopped on this computer to keep your files safe. Nothing here was changed. Update DA Drive; syncing starts again by itself after the update.",
        _ =>
            "Proton says this version of DA Drive needs updating, so syncing has stopped on this computer to keep your files safe. Nothing here was changed. Update DA Drive; syncing starts again by itself after the update.",
    };

    /// <summary>The hold as the app shows it; called under the lock.</summary>
    private ProtonChangeInfo? DescribeProtonChange() =>
        _protonChange is { } held ? new ProtonChangeInfo(held.Kind.ToString(), held.What, held.SeenUtc, held.SyncAnyway) : null;
}
