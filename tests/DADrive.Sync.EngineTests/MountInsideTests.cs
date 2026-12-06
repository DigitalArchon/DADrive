// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;

namespace DADrive.Sync.EngineTests;

/// <summary>
/// A folder of the same disk bind-mounted inside a sync folder (sync-failure review of 6 December, items 148 and 199).
/// It has the same device number as the sync folder, so only the kernel's "top of a mount" says it is elsewhere. It
/// must not be synced, and the folder holding it must not be taken to the Trash when the Drive removes it: emptying the
/// Trash would then delete the mounted folder's own files, which are not in the sync folder at all.
/// </summary>
/// <remarks>
/// Needs to make a bind mount: run inside a user namespace (<c>unshare -rm dotnet test ...</c>), where the test may
/// mount, or as root. Elsewhere it says it was skipped.
/// </remarks>
public sealed class MountInsideTests
{
    [Fact]
    public async Task A_bind_mount_inside_a_sync_folder_is_not_synced_and_its_folder_is_kept_when_the_Drive_removes_it()
    {
        string? outside = null;
        string? mountPoint = null;
        EngineHarness? h = null;
        try
        {
            var mounted = false;
            h = await EngineHarness.StartAsync(x =>
            {
                outside = Path.Combine(Path.GetDirectoryName(x.LocalRoot)!, "outside");
                Directory.CreateDirectory(outside);
                File.WriteAllText(Path.Combine(outside, "precious.txt"), "not in the sync folder");
                Directory.CreateDirectory(x.Local("P", "mnt"));
                x.WriteLocal("P/own.txt", "own");
                mountPoint = x.Local("P", "mnt");
                mounted = Run("mount", "--bind", outside, mountPoint);
            });
            Assert.SkipUnless(mounted, "A bind mount could not be made here: run inside a user namespace (unshare -rm) or as root.");

            // What is the sync folder's own goes up; the mounted folder is left out, as another disk is.
            await h.WaitUntilAsync(() => h.DriveSnapshot().ContainsKey("P/own.txt"), "own.txt up");
            await h.SettleAsync();
            Assert.DoesNotContain(h.DriveSnapshot().Keys, path => path.StartsWith("P/mnt", StringComparison.Ordinal));

            // Removed on the Drive: the folder stays here, with the mount in it, and nothing of the mounted folder goes.
            h.Drive.Trash("P");
            await h.WaitUntilAsync(() => h.LogLines("which was never on the Drive") > 0, "the folder's removal refused");
            Assert.True(Directory.Exists(h.Local("P", "mnt")));
            Assert.Equal("not in the sync folder", File.ReadAllText(Path.Combine(outside!, "precious.txt")));
            Assert.False(Directory.Exists(Path.Combine(h.TrashPath, "files", "P")));
        }
        finally
        {
            if (h is not null)
            {
                await h.StopAgentAsync();
            }

            if (mountPoint is not null)
            {
                // Unmounted before anything removes the test's folders, so the mounted folder is never reached through it.
                Run("umount", "-l", mountPoint);
            }

            if (h is not null)
            {
                await h.DisposeAsync();
            }
        }
    }

    private static bool Run(string program, params string[] arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardError = true, RedirectStandardOutput = true })!;
            if (!process.WaitForExit(TimeSpan.FromSeconds(10)))
            {
                process.Kill();

                return false;
            }

            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
