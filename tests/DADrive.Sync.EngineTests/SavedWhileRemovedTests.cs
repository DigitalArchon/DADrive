// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.EngineTests;

/// <summary>
/// A folder removed on the Drive while, in the same sync cycle, a file in it is saved here (sync-failure review of
/// 6 December, items 58 and 46). The engine planned the folder's removal before it saw the save; the folder went to the
/// Trash with the save in it, which never reached the Drive. Now the folder stays, and the save goes up.
/// </summary>
public class SavedWhileRemovedTests : EngineScenario
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_folder_removed_on_the_Drive_while_a_file_in_it_is_saved_here_stays_with_the_save(bool edit)
    {
        await using var h = await StartAsync(x =>
        {
            Directory.CreateDirectory(x.Local("P", "sub"));
            x.WriteLocal("P/sub/old.txt", "old v1");

            // With files on demand, a new file from the Drive is not downloaded, and a newer version of one whose content is
            // here is: that is the download here.
            if (OnDemand)
            {
                x.WriteLocal("big.bin", "made here");
            }
        });
        await h.ConvergeAsync();

        // The cycle that removes P is held open by a download, and a file in P is saved meanwhile.
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Drive.DownloadGate = async name =>
        {
            if (name == "big.bin")
            {
                reached.TrySetResult();
                await release.Task;
            }
        };
        h.Drive.PutFile("big.bin", "big");
        h.Drive.Trash("P");
        var saved = edit ? h.Local("P", "sub", "old.txt") : h.Local("P", "sub", "new.txt");
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            File.WriteAllText(saved, "SAVED HERE DURING THE CYCLE");

            // Once the watcher has handed the save on, the cycle goes on. It waits for a file to be quiet for two seconds
            // first, and says nothing the harness can see when it has: a fixed wait, the one in this test.
            await Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            release.TrySetResult();
            h.Drive.DownloadGate = null;
        }

        // The save is not lost to the Trash: it is here still, or went up to the Drive (as Proton's engine keeps an
        // edit made under a removal), and never only in the Trash.
        await h.WaitUntilAsync(
            () => h.DriveSnapshot().Values.Contains("SAVED HERE DURING THE CYCLE"),
            "the save on the Drive");
        var trashed = Path.Combine(h.TrashPath, "files");
        Assert.DoesNotContain(
            Directory.Exists(trashed) ? Directory.EnumerateFiles(trashed, "*", SearchOption.AllDirectories) : [],
            f => File.ReadAllText(f) == "SAVED HERE DURING THE CYCLE" && !File.Exists(saved));
    }
}

/// <summary><see cref="SavedWhileRemovedTests"/> in a folder with files on demand.</summary>
public sealed class SavedWhileRemovedOnDemandTests : SavedWhileRemovedTests
{
    protected override bool OnDemand => true;
}
