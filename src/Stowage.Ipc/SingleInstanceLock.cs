// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;

namespace Stowage.Ipc;

/// <summary>
/// Makes sure only one sync service runs for a user: an exclusive lock on a file, which the kernel releases
/// when the process ends however it ends, so a crash never leaves a stale lock behind.
/// </summary>
public sealed partial class SingleInstanceLock : IDisposable
{
    private const int LockExclusive = 2;
    private const int LockNonBlocking = 4;
    private const int OpenReadWrite = 2;
    private const int OpenCreate = 0x40;
    private const int OpenCloseOnExec = 0x80000;

    private readonly int _fd;

    private SingleInstanceLock(int fd)
    {
        _fd = fd;
    }

    /// <returns>The lock, or null if another process holds it.</returns>
    public static SingleInstanceLock? TryAcquire(string path)
    {
        var fd = Open(path, OpenReadWrite | OpenCreate | OpenCloseOnExec, 0x180);
        if (fd < 0)
        {
            throw new IOException($"The lock file could not be opened (error {Marshal.GetLastPInvokeError()})");
        }

        if (Flock(fd, LockExclusive | LockNonBlocking) != 0)
        {
            Close(fd);

            return null;
        }

        return new SingleInstanceLock(fd);
    }

    public void Dispose()
    {
        Close(_fd);
    }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string path, int flags, uint mode);

    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static partial int Flock(int fd, int operation);

    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int fd);
}
