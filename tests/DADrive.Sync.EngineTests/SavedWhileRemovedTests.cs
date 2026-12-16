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

    /// <summary>
    /// A save into a folder removed on the Drive, met by Proton's engine while the save is still too new to be uploaded
    /// (the engine waits until a file has been left alone for a moment: four seconds in Proton's app).
    /// The engine takes the file out of the folder, to the top of the sync folder, to make it anew on the Drive; that
    /// fails as the file is too new, and the engine removed the folder all the same. Its record of the file went with the
    /// folder's, and at its next pass the engine stopped for good ("Node with Id=… does not exist in the tree", then
    /// "Database is faulty"): the save never reached the Drive, and nothing more in the sync folder was synced. Engine
    /// patch 42 holds the folder's removal until the file is on the Drive.
    /// </summary>
    [Fact]
    public async Task A_save_too_new_to_upload_in_a_folder_removed_on_the_Drive_goes_up_and_then_the_folder_goes()
    {
        await using var h = await StartAsync(x =>
        {
            Directory.CreateDirectory(x.Local("project"));
            x.WriteLocal("project/data.db", "rows");
            x.WriteLocal("project/notes.txt", "notes");
        });
        await h.ConvergeAsync();
        await h.StopAgentAsync();

        // Removed on the Drive while this computer was not syncing, and saved here just before it starts again: the engine
        // meets both at its start, with the save too new to upload. How soon it starts depends on the machine; the time a
        // save counts as too new is made longer than any start takes, so that it is met so on any (fifteen seconds).
        var tooNew = TimeSpan.FromSeconds(15);
        h.MinDelayBeforeFileUpload = tooNew;
        h.Drive.Trash("project");
        File.WriteAllText(h.Local("project", "data.db"), "SAVED JUST NOW");
        var savedAt = DateTime.UtcNow;
        await h.StartAgentAsync();
        await h.WaitUntilAsync(() => h.LogLines("has been recently modified") > 0, "the save found too new to upload");

        // Looked at again once the save is old enough to upload, rather than at the engine's own pace for a failed
        // operation (a minute). (The file is no longer where it was saved: the engine has moved it, under a name of its own.)
        var left = savedAt + tooNew + TimeSpan.FromSeconds(1) - DateTime.UtcNow;
        if (left > TimeSpan.Zero)
        {
            await Task.Delay(left, TestContext.Current.CancellationToken);
        }

        h.SyncNow();

        await h.WaitUntilAsync(
            () => !Directory.Exists(h.Local("project")) && h.DriveSnapshot().Values.Contains("SAVED JUST NOW"),
            "the save on the Drive, then the folder removed here");
        Assert.Equal(0, h.LogLines("Synchronization failed"));
        Assert.Contains("SAVED JUST NOW", (await h.LocalContentAsync()).Values);
    }
}

/// <summary><see cref="SavedWhileRemovedTests"/> in a folder with files on demand.</summary>
public sealed class SavedWhileRemovedOnDemandTests : SavedWhileRemovedTests
{
    protected override bool OnDemand => true;
}
