// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.EngineTests;

/// <summary>Changes made on the Drive (by another device or the web app) while syncing must arrive in the local folder.</summary>
public sealed class DriveChangeTests
{
    private static readonly DateTime SomeTime = new(2025, 6, 1, 8, 15, 30, DateTimeKind.Utc);

    [Fact]
    public async Task Drive_changes_reach_the_local_folder_and_what_they_remove_goes_to_the_trash()
    {
        await using var h = await EngineHarness.StartAsync();
        await h.ConvergeAsync();

        h.Drive.CreateFolder("docs");
        h.Drive.PutFile("docs/a.txt", "first", SomeTime);
        h.Drive.PutFile("b.txt", "b");
        await h.ConvergeAsync();
        Assert.Equal(SomeTime, File.GetLastWriteTimeUtc(h.Local("docs", "a.txt")));

        h.Drive.PutFile("docs/a.txt", "second version", SomeTime.AddHours(1));
        await h.ConvergeAsync();
        Assert.Equal("second version", File.ReadAllText(h.Local("docs", "a.txt")));
        Assert.Equal(SomeTime.AddHours(1), File.GetLastWriteTimeUtc(h.Local("docs", "a.txt")));

        var idBefore = TestFolderId(h.Local("b.txt"));
        h.Drive.Move("b.txt", "docs/renamed.txt");
        await h.ConvergeAsync();
        Assert.Equal(idBefore, TestFolderId(h.Local("docs", "renamed.txt")));

        h.Drive.Trash("docs");
        await h.ConvergeAsync();
        Assert.Empty(h.LocalSnapshot());

        // Removed locally means moved to the desktop Trash, whole and restorable.
        Assert.Equal("second version", File.ReadAllText(Path.Combine(h.TrashPath, "files", "docs", "a.txt")));
        Assert.Equal("b", File.ReadAllText(Path.Combine(h.TrashPath, "files", "docs", "renamed.txt")));
        Assert.Contains("Path=", File.ReadAllText(Path.Combine(h.TrashPath, "info", "docs.trashinfo")));

        // Nothing the engine downloaded was sent back up.
        Assert.DoesNotContain(h.Drive.EngineActions, a => a.StartsWith("upload", StringComparison.Ordinal));
    }

    private static long TestFolderId(string path) => DADrive.Sync.Linux.Tests.TestFolder.IdOf(path);
}
