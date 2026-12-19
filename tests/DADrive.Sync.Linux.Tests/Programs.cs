// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;

namespace DADrive.Sync.Linux.Tests;

/// <summary>
/// How every test here starts another program, so that none is started while a watcher's folder is being filled.
/// </summary>
/// <remarks>
/// A new process begins as a copy of this one, with every file this one has open at that instant, and keeps them until
/// it becomes the program asked for. A file a test writes and closes meanwhile is then still open in the copy, and the
/// kernel tells of its closing only when the copy lets go: a moment later, after a watcher started since has begun to
/// listen. The watcher rightly reports the file as changed, and a test that prepared the file before watching saw a
/// change it had not made (once in a full run on a busy lab machine; 46 times in 300 with programs started beside it on
/// purpose, never in 300 without). A file written holding <see cref="Gate"/> is never open while a copy is made, so no
/// copy holds it, whenever the copy lets go of what it held (the kernel may finish closing those after
/// <see cref="Process.Start()"/> has returned). That holds only while every program the tests start is started here:
/// three started with Process.Start itself beside the watcher's tests brought the failure back (2026-12-19). The system
/// may show the copy as the program that started it a moment longer (ProgramBrakeTests).
/// </remarks>
internal static class Programs
{
    /// <summary>Held while a program is being started, and while files are written whose closing must be told of at once.</summary>
    public static Lock Gate { get; } = new();

    public static Process Start(ProcessStartInfo info)
    {
        lock (Gate)
        {
            return Process.Start(info) ?? throw new InvalidOperationException($"{info.FileName} did not start.");
        }
    }

    public static Process Start(string program, IEnumerable<string> arguments) => Start(new ProcessStartInfo(program, arguments));
}
