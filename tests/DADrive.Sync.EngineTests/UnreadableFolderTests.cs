// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.EngineTests;

/// <summary>
/// A folder that was synced and can no longer be read (its permissions taken away, a disk that answers with errors): what
/// cannot be read is not what was deleted. Another Linux client for Proton Drive read such a folder as empty, and moved
/// everything in it to the Drive's trash; these keep that from coming here.
/// </summary>
public class UnreadableFolderTests : EngineScenario
{
    [Fact]
    public async Task A_synced_folder_that_can_no_longer_be_read_keeps_its_files_on_the_drive()
    {
        Assert.SkipWhen(Environment.UserName == "root", "root reads every folder");
        await using var h = await StartAsync(Fill);
        await h.ConvergeAsync();

        File.SetUnixFileMode(h.Local("docs"), UnixFileMode.None);
        try
        {
            await ChangeElsewhereAndLookAgainAsync(h);

            Assert.Equal(["docs", "docs/a.txt", "docs/b.txt", "other.txt"], h.Drive.Snapshot().Keys);
            Assert.Empty(h.Drive.TrashSnapshot());
        }
        finally
        {
            File.SetUnixFileMode(h.Local("docs"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task A_synced_folder_found_unreadable_at_the_start_keeps_its_files_on_the_drive()
    {
        Assert.SkipWhen(Environment.UserName == "root", "root reads every folder");
        await using var h = await StartAsync(Fill);
        await h.ConvergeAsync();
        await h.StopAgentAsync();

        File.SetUnixFileMode(h.Local("docs"), UnixFileMode.None);
        try
        {
            await h.StartAgentAsync();
            await ChangeElsewhereAndLookAgainAsync(h);

            Assert.Equal(["docs", "docs/a.txt", "docs/b.txt", "other.txt"], h.Drive.Snapshot().Keys);
            Assert.Empty(h.Drive.TrashSnapshot());
        }
        finally
        {
            File.SetUnixFileMode(h.Local("docs"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static void Fill(EngineHarness x)
    {
        Directory.CreateDirectory(x.Local("docs"));
        x.WriteLocal("docs/a.txt", "a");
        x.WriteLocal("docs/b.txt", "b");
        x.WriteLocal("other.txt", "o");
    }

    /// <summary>A change elsewhere in the folder, synced: the engine has looked at the folder since, and had its chance.</summary>
    private static async Task ChangeElsewhereAndLookAgainAsync(EngineHarness h)
    {
        h.WriteLocal("other.txt", "o2");
        await h.WaitUntilAsync(() => h.Drive.Snapshot().GetValueOrDefault("other.txt") == "o2", "the edit elsewhere uploaded");
        h.SyncNow();
        await h.SettleAsync();
    }
}

/// <summary><see cref="UnreadableFolderTests"/> in a folder with files on demand.</summary>
public sealed class UnreadableFolderOnDemandTests : UnreadableFolderTests
{
    protected override bool OnDemand => true;
}
