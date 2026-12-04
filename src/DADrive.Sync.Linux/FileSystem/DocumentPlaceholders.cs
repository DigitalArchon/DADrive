// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>
/// The files that stand for Proton Docs and Sheets in a sync folder: Proton's engine names them by adding one of two
/// endings to the document's name, and DA Drive gives each a line that says what it is. A file with such a name is
/// only taken for a placeholder while it holds exactly that line, and what opens a document is decided by what the
/// Drive says the item is, never by the file's name or content.
/// </summary>
public static unsafe class DocumentPlaceholders
{
    public const string DocEnding = ".protondoc";
    public const string SheetEnding = ".protonsheet";

    /// <summary>
    /// What a placeholder holds on this computer: a line for whoever opens it in an editor. It is there because the
    /// GNOME and Cinnamon desktops take every empty file for "an empty file" whatever its name, and would never hand
    /// one to DA Drive to open; with something in it, the file is taken by its ending. Nothing reads it for anything.
    /// </summary>
    public const string Note = "This file stands for a Proton Doc or Sheet on your Drive. It holds nothing of the document: open it with DA Drive, or in Proton's web app. Nothing written here is uploaded.\n";

    /// <summary>
    /// Said when the Drive calls a file a document that holds content here: what a file is called on the Drive is the
    /// server's word, and a file of the user's is not made to look like a placeholder on it.
    /// </summary>
    public const string BecomesDocumentRefusal = "The Drive now calls this file a Proton Doc or Sheet, which a file of yours never becomes: it keeps its name on this computer and is left as it is";

    /// <summary>Whether a file name is one the engine gives a document's placeholder.</summary>
    public static bool HasEnding(string name) =>
        name.EndsWith(DocEnding, StringComparison.OrdinalIgnoreCase) || name.EndsWith(SheetEnding, StringComparison.OrdinalIgnoreCase);

    /// <summary>The line as it is on the disk.</summary>
    internal static readonly byte[] NoteBytes = System.Text.Encoding.UTF8.GetBytes(Note);

    /// <summary>
    /// The attribute a placeholder carries: the time it was given, the document's on the Drive. Put back when that is
    /// all that changed (see <see cref="PutBackTime"/>).
    /// </summary>
    internal const string TimeMarker = "user.dadrive.placeholder-time";

    /// <summary>A placeholder's mode: read-only, for everyone who could read it.</summary>
    internal const uint Mode = 0x124;

    /// <summary>Notes on a placeholder just written the time it was given. A file system that keeps no attributes keeps none.</summary>
    internal static unsafe void MarkTime(SafeFd file, DateTime lastWriteTimeUtc)
    {
        var ticks = lastWriteTimeUtc.Ticks;
        _ = Libc.FSetXAttr(file.Value, TimeMarker, (byte*)&ticks, sizeof(long), 0);
    }

    /// <summary>
    /// Whether an open file is a placeholder: it holds exactly the line, or (made before placeholders had one) nothing
    /// and is read-only. Reads the file.
    /// </summary>
    internal static unsafe bool IsOne(SafeFd file, in NodeStat stat)
    {
        if (stat.Kind != NodeKind.File)
        {
            return false;
        }

        if (stat.Size == 0)
        {
            return (stat.Mode & 0x1FF) == Mode;
        }

        if (stat.Size != NoteBytes.Length)
        {
            return false;
        }

        var held = new byte[NoteBytes.Length + 1];
        var read = 0;
        fixed (byte* buffer = held)
        {
            while (read < held.Length)
            {
                var got = Libc.PRead(file.Value, buffer + read, (nuint)(held.Length - read), read);
                if (got < 0 && Marshal.GetLastPInvokeError() == Libc.EINTR)
                {
                    continue;
                }

                if (got <= 0)
                {
                    break;
                }

                read += (int)got;
            }
        }

        return read == NoteBytes.Length && held.AsSpan(0, read).SequenceEqual(NoteBytes);
    }

    /// <summary>
    /// A placeholder whose time alone changed (<c>touch</c>, a backup tool that puts files back, a copy over it of
    /// another placeholder) gets back the time it was given: it still holds exactly its line, and the engine would take
    /// the new time for an edit, which is refused at every try (fifth review, D10). Only a file that carries the time it
    /// was given (<see cref="TimeMarker"/>) is touched, and only while it holds the line.
    /// </summary>
    /// <param name="stat">What was found at the name; updated with the time put back.</param>
    /// <returns>Whether the time was put back.</returns>
    internal static unsafe bool PutBackTime(int directoryFd, string name, ref NodeStat stat)
    {
        if (stat.Kind != NodeKind.File || stat.Size != NoteBytes.Length || !HasEnding(name))
        {
            return false;
        }

        var fd = Libc.OpenAt(directoryFd, name, Libc.O_RDONLY | Libc.O_NOFOLLOW | Libc.O_NONBLOCK | Libc.O_NOCTTY | Libc.O_CLOEXEC, 0);
        if (fd < 0)
        {
            return false;
        }

        using var file = new SafeFd(fd);
        long ticks;
        if (Libc.FGetXAttr(file.Value, TimeMarker, (byte*)&ticks, sizeof(long)) != sizeof(long)
            || ticks <= 0
            || ticks > DateTime.MaxValue.Ticks
            || stat.LastWriteTimeUtc.Ticks == ticks)
        {
            return false;
        }

        // Still the file that was looked at, and still only the line.
        if (!LinuxFs.TryGetId(file.Value, out var id, out _) || id != stat.Id)
        {
            return false;
        }

        var now = LinuxFs.Describe(file);
        if (now.LastWriteTimeUtc.Ticks == ticks || !IsOne(file, now) || now.Size == 0)
        {
            return false;
        }

        var given = new DateTime(ticks, DateTimeKind.Utc);
        var times = stackalloc Libc.Timespec[2];
        times[0] = new Libc.Timespec { Seconds = 0, Nanoseconds = Libc.UTIME_OMIT };
        times[1] = LinuxFs.ToTimespec(given);
        if (Libc.FUtimeNs(file.Value, times) != 0)
        {
            return false;
        }

        stat = LinuxFs.Describe(file);

        return true;
    }
}
