// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.Interop;

namespace DADrive.Sync.Linux.Tests;

/// <summary>
/// A scratch folder for one test, on a real ext4 or btrfs file system (the tests are about how those
/// behave, so a RAM disk will not do). It is created next to the test binaries unless DADRIVE_TEST_DIR
/// names another place, which is how the suite is pointed at a particular file system.
/// </summary>
internal sealed class TestFolder : IDisposable
{
    public TestFolder()
    {
        var parent = Environment.GetEnvironmentVariable("DADRIVE_TEST_DIR");
        if (string.IsNullOrEmpty(parent))
        {
            parent = System.IO.Path.Combine(AppContext.BaseDirectory, "work");
        }

        Path = System.IO.Path.Combine(parent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    /// <summary>Gives a file a second name (a hard link), as <c>ln</c> does.</summary>
    public static void HardLink(string existing, string newName)
    {
        using var ln = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ln", [existing, newName]) { UseShellExecute = false })!;
        if (!ln.WaitForExit(10_000) || ln.ExitCode != 0)
        {
            throw new IOException($"ln failed for {newName}");
        }
    }

    public static long IdOf(string path)
    {
        using var fd = LinuxFs.OpenPath(Libc.AT_FDCWD, path);

        return LinuxFs.Describe(fd).Id;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
