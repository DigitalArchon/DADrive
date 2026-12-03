// SPDX-License-Identifier: GPL-3.0-or-later

using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.FileSystem;

/// <summary>
/// The unfinished downloads an earlier run of the sync left behind. The engine writes a download beside its place,
/// under a name of its own (<c>.~name-Temp-ab12cd.tmp</c>), and gives it its real name when it is whole; when the
/// download ends otherwise it removes the file. A run that is killed, or a computer that loses power, removes
/// nothing: the next run downloads the file anew, under another such name, and the old part stays in the folder for
/// good (seen on a real account). The engine never syncs such a name, so it is on no other computer and in no backup.
/// </summary>
/// <remarks>
/// <para>
/// A name alone does not make a file an unfinished download. When a download replaces a file, the two change places
/// (one rename, so that nothing is ever without its content), and until the file that was replaced has reached the
/// Trash it is <em>the user's file</em> that sits under the download's name. A run killed in that moment leaves it
/// there, and a cleaner going by name, link count and time unlinked it at the next start: the one place where sync
/// could destroy content (found in review; never seen).
/// </para>
/// <para>
/// So a download is marked as one when its file is made (an extended attribute, <see cref="Marker"/>), and the mark is
/// taken off again before the file changes places with anything. Removed only: a regular file with one name, named
/// as the engine (or this file layer, for a name the engine's would make too long) names its own, last written
/// before this run of the folder's sync began, <em>and carrying the mark</em>. A file of the user's never carries it.
/// What cannot be marked (a file system without such attributes) is never removed, and a download that was whole
/// and unmarked when its run was killed stays: left-overs are the lesser evil.
/// </para>
/// </remarks>
internal static partial class StaleTemporaries
{
    /// <summary>The attribute a download in progress carries.</summary>
    public const string Marker = "user.dadrive.download-in-progress";

    /// <summary>The engine's own pattern (".~{OriginalName}-Temp-{RandomSuffix}.tmp", six characters), and this layer's (twelve).</summary>
    [GeneratedRegex(@"\A\.~.*-Temp-[0-9A-Za-z]{6,12}\.tmp\z", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex Pattern();

    public static bool IsNamedAsOne(string name) => name.Length >= 16 && name[0] == '.' && name[1] == '~' && Pattern().IsMatch(name);

    /// <summary>Marks a file just made for a download. Whether it could be marked: if not, it is never cleaned up.</summary>
    public static unsafe bool Mark(SafeFd file)
    {
        byte one = (byte)'1';

        return Libc.FSetXAttr(file.Value, Marker, &one, 1, 0) == 0;
    }

    /// <summary>
    /// Takes the mark off a download that is whole, before it gets its name. False if the mark may still be there:
    /// the file must then not change places with another.
    /// </summary>
    public static bool Unmark(SafeFd file) =>
        Libc.FRemoveXAttr(file.Value, Marker) == 0 || Marshal.GetLastPInvokeError() == Libc.ENODATA || !IsMarked(file);

    /// <summary>Whether a file carries the mark of a download in progress.</summary>
    internal static unsafe bool IsMarked(SafeFd file)
    {
        byte value;

        return Libc.FGetXAttr(file.Value, Marker, &value, 1) >= 0 || Marshal.GetLastPInvokeError() == 34 /* ERANGE: there, and longer */;
    }

    /// <summary>Removes the entry if it is an unfinished download from before; false if it is not one, or stays.</summary>
    /// <param name="before">When this run of the folder's sync began.</param>
    public static bool TryRemove(SafeFd directory, string name, DateTime before)
    {
        if (!IsNamedAsOne(name)
            || !LinuxFs.TryDescribeAt(directory.Value, name, out var stat)
            || stat.Kind != NodeKind.File
            || stat.LinkCount != 1
            || stat.LastWriteTimeUtc >= before)
        {
            return false;
        }

        // The mark is read from the file itself, and it must still be the file that was looked at.
        var fd = Libc.OpenAt(directory.Value, name, Libc.O_RDONLY | Libc.O_NOFOLLOW | Libc.O_NONBLOCK | Libc.O_NOCTTY | Libc.O_CLOEXEC, 0);
        if (fd < 0)
        {
            return false;
        }

        using var file = new SafeFd(fd);

        return LinuxFs.TryGetId(file.Value, out var id, out _)
            && id == stat.Id
            && IsMarked(file)
            && Libc.UnlinkAt(directory.Value, name, 0) == 0;
    }
}
