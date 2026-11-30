// SPDX-License-Identifier: GPL-3.0-or-later

using Proton.Drive.Sdk.Sync.Agent.Account;
using Proton.Drive.Sdk.Sync.Agent.Devices;
using Proton.Drive.Sdk.Sync.Agent.FileSystem.Remote;
using Proton.Drive.Sdk.Sync.Agent.Health.FileConsistency;
using Proton.Drive.Sdk.Sync.Agent.Mapping;
using Proton.Drive.Sdk.Sync.Agent.Settings;
using Proton.Drive.Sdk.Sync.Shared.Diagnostics.TemporaryFiles;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Integration;
using Proton.Drive.Shared.Features;
using Proton.Drive.Shared.Reporting;
using Proton.Drive.Shared.Telemetry;
using DADrive.Core.Backend;

namespace DADrive.Core.Sync;

// The parts of Proton's app the sync engine asks for, reduced to what DA Drive needs. Telemetry, error
// reporting and feature flags are off: DA Drive talks to no one but the Drive.

/// <summary>Gives the engine the account's storage use, which it checks before uploading.</summary>
internal sealed class BackendUserService(IDriveBackend backend) : IUserService
{
    public void Start(IReadOnlyCollection<string> sessionScopes)
    {
    }

    public Task StopAsync() => Task.CompletedTask;

    public void Refresh()
    {
    }

    public async Task<UserState> GetUserAsync(CancellationToken cancellationToken)
    {
        var use = await backend.GetStorageUseAsync(cancellationToken).ConfigureAwait(false);

        return new UserState { Id = backend.AccountName, UsedSpace = use.UsedBytes, MaxSpace = use.TotalBytes };
    }

    public void ApplyUpdate(
        Proton.Drive.Sdk.Sync.Client.Contracts.User? user = null,
        Proton.Drive.Sdk.Sync.Client.Contracts.Organization? organization = null,
        Proton.Drive.Sdk.Sync.Client.Contracts.UserSubscription? subscription = null,
        long? usedSpace = null,
        long? driveUsedSpace = null)
    {
    }
}

/// <summary>DA Drive always follows the Drive's changes per volume, the current way.</summary>
internal sealed class VolumeEvents : ISwitchingToVolumeEventsHandler
{
    public bool HasSwitched => true;

    public Task<bool> TrySwitchAsync(IReadOnlyCollection<RemoteToLocalMapping> mappings, CancellationToken cancellationToken) => Task.FromResult(true);
}

/// <summary>Passes on the engine's "a sync folder's root has gone".</summary>
internal sealed class RootDeletionReporter(Action<IEnumerable<int>> onRootsDeleted) : IRootDeletionHandler
{
    public void HandleRootDeletion(IEnumerable<int> rootIds) => onRootsDeleted(rootIds.ToList());
}

/// <summary>Windows protects a sync folder's structure with NTFS permissions. Linux has nothing that fits, and it is not needed.</summary>
internal sealed class NoFolderProtection : ISyncFolderStructureProtector
{
    public bool ProtectFolder(string folderPath, FolderProtectionType protectionType) => true;

    public bool UnprotectFolder(string folderPath, FolderProtectionType protectionType) => true;

    public bool ProtectFile(string filePath, FileProtectionType protectionType) => true;

    public bool UnprotectFile(string filerPath, FileProtectionType protectionType) => true;

    public bool UnprotectBranch(string folderPath, FolderProtectionType folderProtectionType, FileProtectionType fileProtectionType) => true;
}

/// <summary>
/// Proton's periodic check that reports files that differ between the two sides, for telemetry. Off.
/// </summary>
internal sealed class NoFileConsistencyGuard : IFileConsistencyGuardFactory, IFileConsistencyGuard
{
    public IFileConsistencyGuard Create(
        IReadOnlyCollection<RemoteToLocalMapping> mappings,
        Proton.Drive.Sdk.Sync.Shared.Adapters.IFileRevisionProvider<long> localFileRevisionProvider,
        Proton.Drive.Sdk.Sync.Shared.Adapters.IFileRevisionProvider<long> remoteFileRevisionProvider,
        Proton.Drive.Sdk.Sync.Shared.ITransactedScheduler localAdapterSyncScheduler,
        Proton.Drive.Sdk.Sync.DataAccess.Databases.LocalAdapterDatabase localAdapterDatabase,
        Proton.Drive.Sdk.Sync.Shared.ITransactedScheduler remoteAdapterSyncScheduler,
        Proton.Drive.Sdk.Sync.DataAccess.Databases.RemoteAdapterDatabase remoteAdapterDatabase,
        Proton.Drive.Sdk.Sync.Adapter.IManagedAdapter<long> remoteAdapter) => this;

    public void StartExecuting()
    {
    }

    public Task StopExecutingAsync() => Task.CompletedTask;
}

internal sealed class NoTelemetry : IErrorCounter, IExcelTemporaryFileDetectionCounter, IErrorReporting, IRemoteDeviceEventsAware
{
    public bool IsEnabled
    {
        get => false;
        set
        {
        }
    }

    public void Add(ErrorScope scope, Exception exception)
    {
    }

    public void Increment()
    {
    }

    public void CaptureException(Exception ex, params ErrorTag[] tags)
    {
    }

    public void CaptureException(Exception ex)
    {
    }

    public void CaptureError(string message)
    {
    }

    public void CaptureWarning(string message)
    {
    }

    public void OnDeviceCreated(string deviceLinkId)
    {
    }

    public void OnDeviceDeleted(string deviceLinkId)
    {
    }
}

/// <summary>Every feature flag off: DA Drive does not fetch Proton's feature flags.</summary>
internal sealed class FeatureFlagsOff : IFeatureFlagProvider
{
    public Task<bool> IsEnabledAsync(Feature feature, CancellationToken cancellationToken) => Task.FromResult(false);
}
