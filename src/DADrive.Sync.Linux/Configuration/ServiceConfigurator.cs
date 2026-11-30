// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.DependencyInjection;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Integration;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.Client;

namespace DADrive.Sync.Linux.Configuration;

public static class ServiceConfigurator
{
    /// <summary>
    /// Registers the Linux implementations of what the sync engine needs from the local file system.
    /// The counterpart of <c>AddWindowsSyncServices</c> in Proton's Windows client; it covers the file
    /// system itself (identity, volume checks, file operations, change watching) and expects the
    /// thumbnail, file metadata and photo tag generators to be registered by the application.
    /// </summary>
    public static IServiceCollection AddLinuxSyncServices(this IServiceCollection services)
    {
        services.AddSingleton<ILocalVolumeInfoProvider, LinuxVolumeInfoProvider>();
        services.AddSingleton<IFileSystemIdentityProvider<long>, LinuxFileSystemIdentityProvider>();
        services.AddSingleton<DesktopTrash>(_ => new DesktopTrash());
        services.AddSingleton<ILocalFileSystemClientFactory, LinuxFileSystemClientFactory>();
        services.AddSingleton<ILocalEventLogClientFactory, LinuxEventLogClientFactory>();

        return services;
    }
}
