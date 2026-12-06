// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem.Integration;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>Answers the engine's questions about the file system a folder is on.</summary>
internal sealed class LinuxVolumeInfoProvider : ILocalVolumeInfoProvider
{
    private readonly ILogger<LinuxVolumeInfoProvider> _logger;

    public LinuxVolumeInfoProvider(ILogger<LinuxVolumeInfoProvider> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// The engine asks this before it accepts a sync folder, and refuses the folder on "no". On Windows
    /// the question is literally "is it NTFS", because that is where its file IDs can be trusted. Here it
    /// is answered with the same meaning: yes on the file systems in <see cref="SupportedFileSystem"/>.
    /// </summary>
    public bool IsNtfsFileSystem(string path)
    {
        if (!TryGetFileSystemType(path, out var type, out _))
        {
            return false;
        }

        if (!SupportedFileSystem.IsSupported(type))
        {
            _logger.LogWarning("Folder is on an unsupported file system: {FileSystem}", SupportedFileSystem.Describe(type));

            return false;
        }

        return true;
    }

    /// <summary>
    /// The room the engine checks a download against before it starts: what is free less what a download always leaves
    /// free (see <see cref="DiskReserve"/>). Each download is held to that again as it writes (see FdStream.Room),
    /// since the downloads beside it are checked against the same free space.
    /// </summary>
    public long? GetAvailableFreeSpace(string path)
    {
        try
        {
            using var fd = LinuxFs.OpenPath(Libc.AT_FDCWD, path);
            var (available, whole) = LinuxFs.GetSpace(fd);

            return whole > 0 ? Math.Max(0, available - DiskReserve.LeftFree(whole)) : available;
        }
        catch (LinuxIoException ex)
        {
            _logger.LogWarning("Could not read file system information: error {ErrorCode}", ex.Errno);

            return null;
        }
    }

    public DriveType GetDriveType(string path)
    {
        if (!TryGetFileSystemType(path, out var type, out _))
        {
            return DriveType.Unknown;
        }

        return SupportedFileSystem.IsRemote(type) ? DriveType.Network : DriveType.Fixed;
    }

    private bool TryGetFileSystemType(string path, out long type, out long availableBytes)
    {
        try
        {
            using var fd = LinuxFs.OpenPath(Libc.AT_FDCWD, path);
            type = LinuxFs.GetFileSystemType(fd, out availableBytes);

            return true;
        }
        catch (LinuxIoException ex)
        {
            _logger.LogWarning("Could not read file system information: error {ErrorCode}", ex.Errno);
            type = 0;
            availableBytes = 0;

            return false;
        }
    }
}
