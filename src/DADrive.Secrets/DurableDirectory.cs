// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;

namespace DADrive.Secrets;

/// <summary>
/// Writes a folder's entries through to the disk: a file written to a temporary name, flushed, and renamed into place
/// is in place after a power cut only once its folder is. Without it the rename can be undone, and a reader that saw
/// the new file finds the old one (third review, S45: a vault item, or a sequence number used again).
/// </summary>
public static partial class DurableDirectory
{
    private const int ReadOnly = 0;
    private const int Directory = 0x10000;
    private const int CloseOnExec = 0x80000;

    /// <summary>Writes the folder's entries through to the disk. Whether it could: a failure leaves the file in place all the same.</summary>
    public static bool Sync(string directory)
    {
        var fd = Open(directory, ReadOnly | Directory | CloseOnExec);
        if (fd < 0)
        {
            return false;
        }

        try
        {
            return FSync(fd) == 0;
        }
        finally
        {
            _ = Close(fd);
        }
    }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int FSync(int fd);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int fd);
}
