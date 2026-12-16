// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.RegularExpressions;

namespace DADrive.Core.OnDemand;

/// <summary>What the system says of a running process.</summary>
/// <param name="Executable">Its program file, in full and as <see cref="ProgramFiles.Kept"/> keeps it; null where the system does not say (the process ended, or may not be looked at).</param>
/// <param name="StartTime">When it started, in the system's ticks since boot: with its number, the process itself (a number is used again).</param>
/// <param name="Parent">The process that started it.</param>
internal readonly record struct ProcessFacts(string? Executable, ulong StartTime, int Parent);

/// <summary>
/// The program file a process runs, for the brake of folders with files on demand: DA Drive remembers an answer by it,
/// not by the process's name, which is cut to 15 characters and is the same for unrelated programs (a script's name is
/// its own, but so may another's be).
/// </summary>
internal static partial class ProgramFiles
{
    /// <summary>What the system says of a process; null if it cannot be read (it ended).</summary>
    public static ProcessFacts? Of(int process)
    {
        if (process <= 0)
        {
            return null;
        }

        string stat;
        try
        {
            stat = File.ReadAllText($"/proc/{process}/stat");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        // The name, in brackets, may hold spaces and brackets of its own: the fields after it start after the last one.
        // The state is the third field, the parent the fourth and the start time the 22nd.
        var end = stat.LastIndexOf(')');
        var fields = end < 0 || end + 2 > stat.Length ? [] : stat[(end + 2)..].Split(' ');
        if (fields.Length < 20 || !int.TryParse(fields[1], out var parent) || !ulong.TryParse(fields[19], out var start))
        {
            return null;
        }

        string? executable = null;
        try
        {
            executable = Kept(new FileInfo($"/proc/{process}/exe").LinkTarget);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A program that may not be looked at (it made itself so, or is another user's): known by its name alone.
        }

        return new ProcessFacts(executable, start, parent);
    }

    /// <summary>
    /// A program file as kept: the path the system gives, without the " (deleted)" it adds once the file was replaced
    /// (the program was updated while it ran); an AppImage's file, which is in a folder of a new name each time it runs,
    /// with that name's changing part as <c>*</c>. Null for no path.
    /// </summary>
    public static string? Kept(string? link)
    {
        if (link is null || !link.StartsWith('/') || link.Any(char.IsControl))
        {
            return null;
        }

        const string Deleted = " (deleted)";
        if (link.EndsWith(Deleted, StringComparison.Ordinal))
        {
            link = link[..^Deleted.Length];
        }

        return AppImageMount().Replace(link, "$1*$2", 1);
    }

    /// <summary>
    /// Whether a program file runs other programs in its own process, so that DA Drive cannot tell them apart by it: an
    /// interpreter (of a Python, shell or Node.js script, a Java or .NET program, an Electron app) or a program that is
    /// many in one (BusyBox, Rust's coreutils). An answer for one is for that run only. (A program that starts another,
    /// as <c>env</c> or <c>nice</c> do, is not one: the other runs as itself.)
    /// </summary>
    public static bool RunsOthers(string executable) => RunsOthersName().IsMatch(Path.GetFileName(executable));

    [GeneratedRegex(@"^(.*/\.mount_)[^/]+(/.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex AppImageMount();

    [GeneratedRegex(
        @"^(python|pypy|perl|ruby|node|nodejs|deno|bun|electron|bash|sh|dash|zsh|fish|ksh|mksh|tcsh|csh|busybox|toybox|coreutils|php|php-cgi|lua|luajit|tclsh|wish|java|Rscript|R|julia|gjs|cjs|guile|pwsh|mono|dotnet|ld-linux.*|ld-musl.*|ld\.so|qemu-.*|wine|wine64|wine-preloader|wine64-preloader)[-0-9.]*$",
        RegexOptions.CultureInvariant)]
    private static partial Regex RunsOthersName();
}
