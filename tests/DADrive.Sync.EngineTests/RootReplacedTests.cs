// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.Sync.Linux.Tests;

namespace DADrive.Sync.EngineTests;

/// <summary>
/// Another file system put at a sync folder's path while it syncs (sync-failure review of 6 December, item 7): here a
/// btrfs snapshot of the folder rolled back to, as snapper or Timeshift do, or another disk mounted at the path. The top
/// of each has the same file ID as the folder's (256 for every btrfs subvolume, 2 on ext4), and the running checks went
/// by that alone: the snapshot was taken for the folder, the Drive's changes were written into it, and its own files
/// were never looked at. Only a restart said "Missing".
/// </summary>
/// <remarks>Needs the sync folder on btrfs, with the btrfs tool: elsewhere it says it was skipped.</remarks>
public sealed class RootReplacedTests
{
    [Fact]
    public async Task A_btrfs_snapshot_put_in_the_sync_folders_place_while_it_syncs_is_not_taken_for_it()
    {
        var subvolume = false;
        await using var h = await EngineHarness.StartAsync(
            x => x.WriteLocal("keep.txt", "as in the snapshot"),
            makeRoot: path =>
            {
                subvolume = Btrfs("subvolume", "create", path);
                if (!subvolume)
                {
                    Directory.CreateDirectory(path);
                }
            });
        Assert.SkipUnless(subvolume, "The sync folder could not be made a btrfs subvolume here: the test needs btrfs and its tool.");
        await h.ConvergeAsync();

        // Rolled back while syncing: the folder moved aside, a snapshot of it put in its place.
        var snapshot = Path.Combine(Path.GetDirectoryName(h.LocalRoot)!, "snapshot");
        Assert.True(Btrfs("subvolume", "snapshot", h.LocalRoot, snapshot));
        Assert.Equal(TestFolder.IdOf(h.LocalRoot), TestFolder.IdOf(snapshot));
        Directory.Move(h.LocalRoot, h.LocalRoot + ".old");
        Directory.Move(snapshot, h.LocalRoot);

        // The folder is reported gone (the app then stops it and says "Missing"), and what the Drive brings meanwhile
        // goes into neither: the engine tried, and was refused.
        h.Drive.PutFile("after.txt", "made on another computer after the rollback");
        await h.WaitUntilAsync(() => h.RootsReportedDeleted.Count > 0, "the folder reported gone");
        await h.WaitUntilAsync(() => h.LogLines("does not lead to the folder that was set up") > 0, "the Drive's change refused");
        Assert.False(File.Exists(h.Local("after.txt")));
        Assert.False(File.Exists(Path.Combine(h.LocalRoot + ".old", "after.txt")));
        Assert.Equal("as in the snapshot", File.ReadAllText(h.Local("keep.txt")));
    }

    private static bool Btrfs(params string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo("btrfs") { RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start)!;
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
