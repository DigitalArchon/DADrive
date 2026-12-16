// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.Tests;

/// <summary>Whether a program has a file open for writing, as the file layer asks before replacing or removing it.</summary>
public sealed class WritersTests : IDisposable
{
    private readonly TestFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    // Written holding Programs' gate: a program another test starts in this process would otherwise hold the file open
    // for writing for an instant after it was closed here, and rightly be found doing so.
    private static void Write(string path, string text)
    {
        lock (Programs.Gate)
        {
            File.WriteAllText(path, text);
        }
    }

    [Fact]
    public void A_file_open_only_for_reading_has_no_writer()
    {
        Write(_folder.Combine("file.txt"), "content");
        using var reader = File.OpenHandle(_folder.Combine("file.txt"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var folder = LinuxFs.OpenDirectory(Libc.AT_FDCWD, _folder.Path);

        Assert.False(Writers.At(folder, "file.txt"));
    }

    [Fact]
    public void A_file_another_program_holds_open_for_writing_has_a_writer_until_it_lets_go()
    {
        var path = _folder.Combine("log.txt");
        Write(path, "content");
        using var folder = LinuxFs.OpenDirectory(Libc.AT_FDCWD, _folder.Path);

        // The shell opens the file for appending and hands it, open, to a program that keeps it.
        using var program = Programs.Start("sh", ["-c", "exec 3>>\"$1\"; exec sleep 600", "sh", path]);
        try
        {
            Until(() => Writers.At(folder, "log.txt") == true, "the program's writer seen");
        }
        finally
        {
            program.Kill();
            program.WaitForExit();
        }

        Assert.False(Writers.At(folder, "log.txt"));
    }

    [Fact]
    public void A_file_this_process_has_open_for_writing_has_a_writer()
    {
        Write(_folder.Combine("file.txt"), "content");
        using var writer = File.OpenHandle(_folder.Combine("file.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        using var folder = LinuxFs.OpenDirectory(Libc.AT_FDCWD, _folder.Path);

        Assert.True(Writers.At(folder, "file.txt"));
    }

    [Fact]
    public void What_cannot_be_asked_about_is_said_to_be_unknown_not_free()
    {
        Directory.CreateDirectory(_folder.Combine("folder"));
        File.CreateSymbolicLink(_folder.Combine("link"), _folder.Combine("folder"));
        using var folder = LinuxFs.OpenDirectory(Libc.AT_FDCWD, _folder.Path);

        Assert.Null(Writers.At(folder, "missing"));
        Assert.Null(Writers.At(folder, "link"));
        Assert.Null(Writers.At(folder, "folder"));
    }

    /// <summary>
    /// A program that opens the file to write while the question is being asked waits until it is answered, then goes
    /// on. The kernel tells the asker by a signal; by default that is SIGIO, which ends a process that does not handle
    /// it: the file layer has it send one that is ignored instead, so this process lives on.
    /// </summary>
    [Fact]
    public void A_program_opening_the_file_to_write_while_it_is_asked_about_waits_and_both_go_on()
    {
        var path = _folder.Combine("data.txt");
        Write(path, "content");
        using var folder = LinuxFs.OpenDirectory(Libc.AT_FDCWD, _folder.Path);

        Process? program = null;
        var asked = Writers.At(folder, "data.txt", whileHeld: () =>
        {
            program = Programs.Start("sh", ["-c", "echo ' and more' >> \"$1\"", "sh", path]);

            // Held by the lease: in the open (system call 257, openat), and not running.
            Until(() => Blocked(program.Id), "the program waiting in its open");
        });

        Assert.False(asked);

        Assert.NotNull(program);
        Assert.True(program.WaitForExit(TimeSpan.FromSeconds(30)), "the program went on once the question was answered");
        Assert.Equal(0, program.ExitCode);
        Assert.Equal("content and more\n", File.ReadAllText(path));
        program.Dispose();
    }

    private static bool Blocked(int pid)
    {
        try
        {
            var syscall = File.ReadAllText($"/proc/{pid}/syscall");
            var state = File.ReadAllLines($"/proc/{pid}/status").FirstOrDefault(l => l.StartsWith("State:", StringComparison.Ordinal));

            return syscall.StartsWith("257 ", StringComparison.Ordinal) && state?.Contains('S') == true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static void Until(Func<bool> condition, string what)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"Timed out waiting for {what}");
            Thread.Sleep(10);
        }
    }
}
