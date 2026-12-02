// SPDX-License-Identifier: GPL-3.0-or-later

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
/// Removed only: a regular file with one name, named exactly as the engine (or this file layer, for a name the
/// engine's would make too long) names its own, and last written before this run of the folder's sync began. What
/// this run itself is downloading was written after that, so it is never touched.
/// </remarks>
internal static partial class StaleTemporaries
{
    /// <summary>The engine's own pattern (".~{OriginalName}-Temp-{RandomSuffix}.tmp", six characters), and this layer's (twelve).</summary>
    [GeneratedRegex(@"\A\.~.*-Temp-[0-9A-Za-z]{6,12}\.tmp\z", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex Pattern();

    public static bool IsNamedAsOne(string name) => name.Length >= 16 && name[0] == '.' && name[1] == '~' && Pattern().IsMatch(name);

    /// <summary>Removes the entry if it is an unfinished download from before; false if it is not one, or stays.</summary>
    /// <param name="before">When this run of the folder's sync began.</param>
    public static bool TryRemove(SafeFd directory, string name, DateTime before)
    {
        return IsNamedAsOne(name)
            && LinuxFs.TryDescribeAt(directory.Value, name, out var stat)
            && stat.Kind == NodeKind.File
            && stat.LinkCount == 1
            && stat.LastWriteTimeUtc < before
            && Libc.UnlinkAt(directory.Value, name, 0) == 0;
    }
}
