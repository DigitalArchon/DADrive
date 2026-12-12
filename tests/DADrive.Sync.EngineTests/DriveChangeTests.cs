// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.EngineTests;

/// <summary>Changes made on the Drive (by another device or the web app) while syncing must arrive in the local folder.</summary>
public class DriveChangeTests : EngineScenario
{
    private static readonly DateTime SomeTime = new(2025, 6, 1, 8, 15, 30, DateTimeKind.Utc);

    [Fact]
    public async Task Drive_changes_reach_the_local_folder_and_what_they_remove_goes_to_the_trash()
    {
        await using var h = await StartAsync();
        await h.ConvergeAsync();

        h.Drive.CreateFolder("docs");
        h.Drive.PutFile("docs/a.txt", "first", SomeTime);
        h.Drive.PutFile("b.txt", "b");
        await h.ConvergeAsync();
        Assert.Equal(SomeTime, File.GetLastWriteTimeUtc(h.Local("docs", "a.txt")));

        h.Drive.PutFile("docs/a.txt", "second version", SomeTime.AddHours(1));
        await h.ConvergeAsync();

        // With files on demand, the newer version is on the Drive only until a program opens the file.
        Assert.Equal(OnDemand, h.IsOnDemand && h.IsOnTheDriveOnly("docs/a.txt"));
        Assert.Equal("second version", await h.ReadLocalAsync("docs/a.txt"));
        Assert.Equal(SomeTime.AddHours(1), File.GetLastWriteTimeUtc(h.Local("docs", "a.txt")));

        var idBefore = TestFolderId(h.Local("b.txt"));
        h.Drive.Move("b.txt", "docs/renamed.txt");
        await h.ConvergeAsync();
        Assert.Equal(idBefore, TestFolderId(h.Local("docs", "renamed.txt")));

        h.Drive.Trash("docs");
        await h.ConvergeAsync();
        Assert.Empty(h.LocalSnapshot());

        // Removed locally means moved to the desktop Trash, whole and restorable. With files on demand, only what was
        // fetched: a file on the Drive only held nothing here, and is in the Drive's trash.
        Assert.Equal("second version", File.ReadAllText(Path.Combine(h.TrashPath, "files", "docs", "a.txt")));
        if (OnDemand)
        {
            Assert.False(File.Exists(Path.Combine(h.TrashPath, "files", "docs", "renamed.txt")));
        }
        else
        {
            Assert.Equal("b", File.ReadAllText(Path.Combine(h.TrashPath, "files", "docs", "renamed.txt")));
        }
        Assert.Contains("Path=", File.ReadAllText(Path.Combine(h.TrashPath, "info", "docs.trashinfo")));

        // Nothing the engine downloaded was sent back up.
        Assert.DoesNotContain(h.Drive.EngineActions, a => a.StartsWith("upload", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Drive_items_named_like_the_Trash_are_left_alone_at_the_top_and_synced_below_it()
    {
        await using var h = await StartAsync();
        await h.ConvergeAsync();

        // Below the top of the sync folder: ordinary names.
        h.Drive.CreateFolder("docs");
        h.Drive.CreateFolder("docs/.Trash");
        h.Drive.PutFile("docs/.Trash/kept.txt", "kept");
        await h.ConvergeAsync();
        Assert.Equal("kept", await h.ReadLocalAsync("docs/.Trash/kept.txt"));

        // At the top, where the desktop Trash can live: left out on both sides. Another change after it shows that the
        // engine has seen it.
        h.Drive.CreateFolder(".Trash-1000");
        h.Drive.PutFile(".Trash-1000/old.txt", "old");
        h.Drive.PutFile("docs/later.txt", "later");
        await h.WaitUntilAsync(() => File.Exists(h.Local("docs", "later.txt")), "the later file");
        await h.SettleAsync();

        Assert.False(Directory.Exists(h.Local(".Trash-1000")));

        // And nothing on the Drive was taken as removed here.
        Assert.Empty(h.Drive.TrashSnapshot());
        Assert.Equal("old", System.Text.Encoding.UTF8.GetString(h.Drive.ReadContent(h.Drive.IdOf(".Trash-1000/old.txt")!)));
    }

    private static long TestFolderId(string path) => DADrive.Sync.Linux.Tests.TestFolder.IdOf(path);
}

/// <summary><see cref="DriveChangeTests"/> in a folder with files on demand.</summary>
public sealed class DriveChangeOnDemandTests : DriveChangeTests
{
    protected override bool OnDemand => true;
}
