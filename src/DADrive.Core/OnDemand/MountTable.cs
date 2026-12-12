// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;

namespace DADrive.Core.OnDemand;

/// <summary>
/// What is mounted where, as the kernel lists it (/proc/self/mountinfo, which is read without touching any mount: a
/// mount whose program hangs is never looked into), and the clearing of a mount of DA Drive's that was left behind.
/// </summary>
internal static class MountTable
{
    /// <summary>The type the kernel gives DA Drive's mounts (FUSE, subtype "dadrive").</summary>
    public const string OwnType = "fuse.dadrive";

    private static readonly TimeSpan UnmountLimit = TimeSpan.FromSeconds(10);

    /// <summary>The distribution's fusermount3, or null if it has none.</summary>
    public static string? FindFuse3()
    {
        string[] places = ["/usr/bin/fusermount3", "/bin/fusermount3", "/usr/local/bin/fusermount3"];

        return places.FirstOrDefault(File.Exists);
    }

    /// <summary>The type of what is mounted exactly at <paramref name="path"/> (the last mount there), or null if nothing is.</summary>
    public static string? TypeAt(string path, string mountInfo = "/proc/self/mountinfo")
    {
        path = Path.TrimEndingDirectorySeparator(path);
        string? type = null;
        foreach (var line in File.ReadLines(mountInfo))
        {
            // "36 35 98:0 /mnt1 /mnt2 rw,noatime master:1 - ext3 /dev/root rw,errors=continue": the fifth field is where,
            // the first after " - " the type.
            var fields = line.Split(' ');
            var separator = Array.IndexOf(fields, "-");
            if (fields.Length < 5 || separator < 6 || separator + 1 >= fields.Length)
            {
                continue;
            }

            if (Unescape(fields[4]) == path)
            {
                type = fields[separator + 1];
            }
        }

        return type;
    }

    /// <summary>The kernel writes a space, a tab, a line break and a backslash in a path as \040, \011, \012 and \134.</summary>
    internal static string Unescape(string field)
    {
        if (!field.Contains('\\', StringComparison.Ordinal))
        {
            return field;
        }

        var bytes = new List<byte>(field.Length);
        var raw = Encoding.UTF8.GetBytes(field);
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == (byte)'\\' && i + 3 < raw.Length
                && IsOctal(raw[i + 1]) && IsOctal(raw[i + 2]) && IsOctal(raw[i + 3]))
            {
                bytes.Add((byte)(((raw[i + 1] - '0') << 6) | ((raw[i + 2] - '0') << 3) | (raw[i + 3] - '0')));
                i += 3;
            }
            else
            {
                bytes.Add(raw[i]);
            }
        }

        return Encoding.UTF8.GetString([.. bytes]);

        static bool IsOctal(byte b) => b is >= (byte)'0' and <= (byte)'7';
    }

    /// <summary>
    /// Clears a mount of DA Drive's left at the place (its program ended without unmounting: a crash, a killed service),
    /// lazily: a program still in it keeps it until it leaves. Something else mounted there is never touched: that is
    /// refused, with why.
    /// </summary>
    public static async Task ClearLeftOverAsync(string path, ILogger logger, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3 && TypeAt(path) is { } type; attempt++)
        {
            if (type != OwnType)
            {
                throw new MountException("Something else is mounted where the folder is to be shown; it is left alone.");
            }

            logger.LogInformation("A mount left from before is cleared");
            if (FindFuse3() is not { } fuse3)
            {
                throw new MountException("fusermount3 is not installed: install your distribution's fuse3 package to use folders with files on demand.");
            }

            await RunAsync(fuse3, ["-u", "-z", path], cancellationToken).ConfigureAwait(false);
        }

        if (TypeAt(path) is not null)
        {
            throw new MountException("A mount left from before could not be cleared.");
        }
    }

    /// <summary>Runs a program with a limit; one that does not end in time is killed, and not waited for again.</summary>
    private static async Task RunAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start);
        if (process is null)
        {
            return;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(UnmountLimit);
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}

/// <summary>The place a folder with files on demand is shown: prepared for a mount, and kept from being written into without one.</summary>
internal static class MountPoint
{
    private const UnixFileMode Open = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                      UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private const UnixFileMode Closed = UnixFileMode.UserRead | UnixFileMode.UserExecute |
                                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    /// <summary>
    /// Makes the place ready to be mounted on: an empty folder of the user's (made if missing), which fusermount3 needs to
    /// be able to write into.
    /// </summary>
    public static void Prepare(string path)
    {
        var info = new DirectoryInfo(path);
        if (info.Exists && info.LinkTarget is not null)
        {
            throw new MountException("The place for the folder is a link; choose a folder.");
        }

        if (!info.Exists)
        {
            if (File.Exists(path))
            {
                throw new MountException("The place for the folder is a file; choose a folder.");
            }

            Directory.CreateDirectory(path, Open);
        }

        if (Directory.EnumerateFileSystemEntries(path).Any())
        {
            throw new MountException("The place for the folder must be an empty folder: something was saved there.");
        }

        File.SetUnixFileMode(path, Open);
    }

    /// <summary>
    /// While nothing is mounted: the place, still empty, is made read-only, so that nothing is saved beside the drive in
    /// the belief it went into it. Left alone if anything is mounted there, or something is in it.
    /// </summary>
    public static void Protect(string path)
    {
        try
        {
            if (MountTable.TypeAt(path) is null && Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                File.SetUnixFileMode(path, Closed);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
