// SPDX-License-Identifier: GPL-3.0-or-later

using System.Globalization;

namespace DADrive.Ipc;

/// <summary>
/// One process as the kernel tells of it: its ID, when it started (in clock ticks since boot) and the program its
/// command line names first. Two processes with the same three are the same process: an ID is given to another process
/// later, but not with the same start time and program.
/// </summary>
public sealed record ProcessIdentity(int Pid, string StartTime, string Program)
{
    /// <summary>The process with this ID as it is now; null if there is none, or it cannot be read.</summary>
    public static ProcessIdentity? Of(int pid)
    {
        try
        {
            // The start time is the 22nd field; the name before it (in brackets) may hold spaces, so counting starts after.
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
            if (fields.Length <= 19)
            {
                return null;
            }

            // The command line's first word: readable for every process of the user's, also one that is not dumpable
            // (as the service is), where the link to its program file is not.
            var commandLine = File.ReadAllText($"/proc/{pid}/cmdline");
            var end = commandLine.IndexOf('\0', StringComparison.Ordinal);
            var program = end < 0 ? commandLine : commandLine[..end];

            return program.Length == 0 ? null : new ProcessIdentity(pid, fields[19], program);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>Whether this process is still there, and is the same one.</summary>
    public bool IsAlive => Of(Pid) == this;
}

/// <summary>
/// The file the sync service writes as it starts, before anything that can take long: what the app ends when Quit finds
/// the service not answering (still starting, or stuck). It holds the service's ID, start time and program, so that a
/// process given the same ID since (the file outlives a service that was killed, and survives a reboot where the run
/// folder is a lasting one) is never taken for it.
/// </summary>
public static class ServiceProcessFile
{
    /// <summary>The name of the file in the service's run folder.</summary>
    public const string Name = "daemon.pid";

    /// <summary>
    /// The name of the word the app leaves in the run folder when it quits while a service it started has not yet said
    /// where it is: the service reads it as it starts and stops at once.
    /// </summary>
    public const string QuitWhileStartingName = "daemon.quit-while-starting";

    /// <summary>How long that word holds: longer than any start the app waits for, and not so long that a later start is stopped by it.</summary>
    public static readonly TimeSpan QuitWhileStartingHolds = TimeSpan.FromMinutes(1);

    /// <summary>Writes this process into the file, whole or not at all (a reader never sees half a file).</summary>
    /// <returns>Whether it could be written.</returns>
    public static bool WriteOwn(string path)
    {
        if (ProcessIdentity.Of(Environment.ProcessId) is not { } own)
        {
            return false;
        }

        var temporary = path + ".new";
        File.WriteAllText(temporary, string.Join('\n', own.Pid.ToString(CultureInfo.InvariantCulture), own.StartTime, own.Program) + "\n");
        File.Move(temporary, path, overwrite: true);

        return true;
    }

    /// <summary>
    /// The process the file names, if it is still the one that wrote it; null otherwise. A file of the old form (an ID
    /// alone) is not trusted: what has that ID now cannot be told from the service.
    /// </summary>
    public static ProcessIdentity? Read(string path)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (lines.Length != 3 || !int.TryParse(lines[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0)
        {
            return null;
        }

        var written = new ProcessIdentity(pid, lines[1], lines[2]);

        return written.IsAlive ? written : null;
    }

    /// <summary>Leaves the word that a service starting now is to stop (the app quits).</summary>
    public static void AskStartingToQuit(string runDirectory)
    {
        try
        {
            File.WriteAllText(Path.Combine(runDirectory, QuitWhileStartingName), string.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The service is then ended by its ID once it has written it, if the app is still there to see it.
        }
    }

    /// <summary>Takes the word back: before the app starts a service.</summary>
    public static void TakeBackQuitWhileStarting(string runDirectory)
    {
        try
        {
            File.Delete(Path.Combine(runDirectory, QuitWhileStartingName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A word that stays is old within a minute, and not heeded after.
        }
    }

    /// <summary>
    /// For the service, once its own file is written: whether the app quit while it was starting. The word is taken as
    /// it is read.
    /// </summary>
    public static bool QuitWhileStarting(string runDirectory, DateTime nowUtc)
    {
        var path = Path.Combine(runDirectory, QuitWhileStartingName);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return false;
            }

            var age = nowUtc - info.LastWriteTimeUtc;
            File.Delete(path);

            return age >= TimeSpan.FromSeconds(-5) && age <= QuitWhileStartingHolds;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
