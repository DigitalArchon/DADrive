// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using DADrive.Sync.Linux.Interop;
using Microsoft.Extensions.Logging;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>
/// Whether a program has a file open for writing.
/// <para>
/// On Windows, where Proton's sync engine comes from, a file a program holds open for writing cannot be replaced or
/// removed: the engine is told it is in use, and tries again later. On Linux nothing stops either. A newer version from
/// the Drive put in the file's place, or the file moved to the Trash because it was removed on the Drive, leaves the
/// program writing into the file that was taken away: what it saves from then on lands in the Trash, and never reaches
/// the Drive, while the sync folder says it is up to date. (A database, a log, a disk image, an editor that saves into
/// the file it opened.) So the file layer does as Windows does: it leaves such a file as it is while the program has it open,
/// says why, and the engine tries again later. Once the program has closed it, what it saved is an edit like any other.
/// </para>
/// <para>
/// The kernel is asked with a read lease, which it refuses while any process has the file open for writing (a mapping
/// it may write to included) and grants otherwise. The lease is given back at once. While it is held (for as long as
/// two calls take), a program opening the file to write waits for it to be given back, and the kernel signals the
/// holder: with the signal named here, which nothing asks for and the system ignores, not the default one, which would
/// end the process.
/// </para>
/// </summary>
internal static class Writers
{
    /// <summary>The words for the refusal; DA Drive shows them as they are.</summary>
    public const string Refusal =
        "A program has the file open for writing; the change from the Drive waits until it is closed, so that nothing the program saves is lost";

    /// <summary>What is found in a folder removed on the Drive when a file in it is open for writing.</summary>
    public const string Found = "a file a program has open for writing";

    /// <summary>Whether the file <paramref name="name"/> in <paramref name="folder"/> is open for writing.</summary>
    /// <param name="whileHeld">For tests: called while the lease is held, between asking for it and giving it back.</param>
    /// <returns>True when a program has it open for writing, false when none has, null when the kernel cannot say
    /// (the file is another user's, is not a regular file, is gone, or the system gives no leases).</returns>
    public static bool? At(SafeFd folder, string name, Action? whileHeld = null)
    {
        int fd;
        do
        {
            // Opened only to be asked about, never read: no link is followed, and nothing can hang on a pipe.
            fd = Libc.OpenAt(folder.Value, name, Libc.O_RDONLY | Libc.O_NOFOLLOW | Libc.O_NONBLOCK | Libc.O_NOCTTY | Libc.O_CLOEXEC, 0);
        }
        while (fd < 0 && Marshal.GetLastPInvokeError() == Libc.EINTR);

        if (fd < 0)
        {
            return null;
        }

        using var file = new SafeFd(fd);

        return Of(file, whileHeld);
    }

    /// <summary>Whether the file <paramref name="file"/> (open for reading only) is open for writing elsewhere.</summary>
    private static bool? Of(SafeFd file, Action? whileHeld)
    {
        if (Libc.Fcntl(file.Value, Libc.F_SETSIG, Libc.SIGURG) != 0)
        {
            return null;
        }

        if (Libc.Fcntl(file.Value, Libc.F_SETLEASE, Libc.F_RDLCK) == 0)
        {
            try
            {
                whileHeld?.Invoke();
            }
            finally
            {
                _ = Libc.Fcntl(file.Value, Libc.F_SETLEASE, Libc.F_UNLCK);
            }

            return false;
        }

        return Marshal.GetLastPInvokeError() == Libc.EAGAIN ? true : null;
    }

    /// <summary>What the log says of a refusal (it names no file).</summary>
    public const string Logged = "A file a program has open for writing is left as it is for now: the change from the Drive is tried again later";

    /// <summary>Refuses, with the words above, when a program has the file open for writing.</summary>
    /// <param name="id">The file's ID: once the program closes it, <paramref name="watching"/> has the engine try again.</param>
    public static void ThrowIfAny(SafeFd folder, string name, long id, ILogger logger, WatchingState? watching)
    {
        if (At(folder, name) == true)
        {
            logger.LogWarning(Logged);
            watching?.HeldForWriters(id);

            throw DADrive.Sync.Safety.Refusal.Of(Refusal, FileSystemErrorCode.SharingViolation, id);
        }
    }
}
