// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.EngineTests;

/// <summary>
/// vim's default save (sync-failure review of 6 December, item 24): the file renamed to its backup name, written anew,
/// and the backup removed. On the Drive each save began a new file with a single version, the old one went to the trash
/// as a file of its own, and a removal counted towards the brake. Now it is the same file, with a new version.
/// </summary>
public class BackupSaveTests : EngineScenario
{
    [Fact]
    public async Task A_file_saved_as_vim_saves_it_keeps_its_history_on_the_Drive()
    {
        await using var h = await StartAsync(x => x.WriteLocal("notes.md", "version 1"));
        await h.ConvergeAsync();
        var before = h.Drive.EngineActions.Count;

        for (var save = 2; save <= 3; save++)
        {
            File.Move(h.Local("notes.md"), h.Local("notes.md~"));
            File.WriteAllText(h.Local("notes.md"), $"version {save}");
            File.Delete(h.Local("notes.md~"));
            await h.WaitUntilAsync(() => h.DriveSnapshot().GetValueOrDefault("notes.md") == $"version {save}", $"save {save} on the Drive");
            await h.ConvergeAsync();
        }

        // One file all along, with a version for each save; nothing went to the Drive's trash.
        Assert.Equal(3, h.Drive.RevisionCountOf("notes.md"));
        Assert.DoesNotContain(h.Drive.EngineActions.Skip(before), a => a.StartsWith("trash", StringComparison.Ordinal) || a.StartsWith("delete", StringComparison.Ordinal));
    }
}

/// <summary><see cref="BackupSaveTests"/> in a folder with files on demand.</summary>
public sealed class BackupSaveOnDemandTests : BackupSaveTests
{
    protected override bool OnDemand => true;
}
