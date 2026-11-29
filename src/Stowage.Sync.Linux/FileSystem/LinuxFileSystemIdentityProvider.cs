// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Integration;
using Stowage.Sync.Linux.Interop;

namespace Stowage.Sync.Linux.FileSystem;

/// <summary>Gives the engine the file ID of a file or folder, from its path.</summary>
internal sealed class LinuxFileSystemIdentityProvider : IFileSystemIdentityProvider<long>
{
    private readonly ILogger<LinuxFileSystemIdentityProvider> _logger;

    public LinuxFileSystemIdentityProvider(ILogger<LinuxFileSystemIdentityProvider> logger)
    {
        _logger = logger;
    }

    public bool TryGetIdFromPath(string path, out long id)
    {
        try
        {
            using var fd = LinuxFs.OpenPath(Libc.AT_FDCWD, path);
            var stat = LinuxFs.Describe(fd);
            id = stat.Id;

            return stat.Kind != NodeKind.Other;
        }
        catch (LinuxIoException ex)
        {
            // The path is the user's and stays out of the log.
            _logger.LogError("Could not get identity of file system object: error {ErrorCode}", ex.Errno);
            id = 0;

            return false;
        }
    }
}
