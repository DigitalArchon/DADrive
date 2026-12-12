// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.EngineTests;

/// <summary>What the engine does with the state it finds when it starts: first run, and after having been stopped.</summary>
public class StartupTests : EngineScenario
{
    private static readonly DateTime SomeTime = new(2025, 6, 1, 8, 15, 30, DateTimeKind.Utc);

    [Fact]
    public async Task What_is_already_on_each_side_at_the_start_ends_up_on_both()
    {
        await using var h = await StartAsync(x =>
        {
            Directory.CreateDirectory(x.Local("local-folder", "inner"));
            x.WriteLocal("local-only.txt", "from this computer");
            x.WriteLocal("local-folder/inner/deep.txt", "deep");

            x.Drive.CreateFolder("remote-folder");
            x.Drive.PutFile("remote-only.txt", "from the cloud", SomeTime);
            x.Drive.PutFile("remote-folder/photo.jpg", "not really a photo");
        });

        await h.ConvergeAsync();

        Assert.Equal(
            [
                "local-folder", "local-folder/inner", "local-folder/inner/deep.txt", "local-only.txt",
                "remote-folder", "remote-folder/photo.jpg", "remote-only.txt",
            ],
            h.LocalSnapshot().Keys);
        Assert.Equal(OnDemand, h.IsOnDemand && h.IsOnTheDriveOnly("remote-only.txt"));
        Assert.Equal("from the cloud", await h.ReadLocalAsync("remote-only.txt"));
        Assert.Equal(SomeTime, File.GetLastWriteTimeUtc(h.Local("remote-only.txt")));
        Assert.Equal("from this computer", h.Drive.Snapshot()["local-only.txt"]);
        Assert.Empty(h.Drive.TrashSnapshot());
        Assert.False(Directory.Exists(Path.Combine(h.TrashPath, "files")));
    }

    [Fact]
    public async Task Changes_made_on_both_sides_while_the_app_was_not_running_are_synced_when_it_starts()
    {
        await using var h = await StartAsync(x =>
        {
            x.WriteLocal("keep.txt", "keep");
            x.WriteLocal("edit-locally.txt", "old");
            x.WriteLocal("edit-remotely.txt", "old");
            x.WriteLocal("delete-locally.txt", "x");
            x.WriteLocal("delete-remotely.txt", "x");
        });
        await h.ConvergeAsync();
        await h.StopAgentAsync();

        h.WriteLocal("edit-locally.txt", "new local content");
        File.Delete(h.Local("delete-locally.txt"));
        h.WriteLocal("created-locally.txt", "hello");
        h.Drive.PutFile("edit-remotely.txt", "new remote content");
        h.Drive.Trash("delete-remotely.txt");
        h.Drive.PutFile("created-remotely.txt", "hi");

        await h.StartAgentAsync();
        await h.ConvergeAsync();

        Assert.Equal(
            new SortedDictionary<string, string?>(StringComparer.Ordinal)
            {
                ["created-locally.txt"] = "hello",
                ["created-remotely.txt"] = "hi",
                ["edit-locally.txt"] = "new local content",
                ["edit-remotely.txt"] = "new remote content",
                ["keep.txt"] = "keep",
            },
            await h.LocalContentAsync());
        Assert.Equal(["delete-locally.txt", "delete-remotely.txt"], h.Drive.TrashSnapshot().Keys);
        Assert.True(File.Exists(Path.Combine(h.TrashPath, "files", "delete-remotely.txt")));
    }

    /// <summary>
    /// The engine makes a folder here, and is paused at that moment, before it has recorded the folder as made: what is
    /// put into the folder meanwhile is synced when it goes on. The engine took it for something in a folder it did not
    /// know, and dropped it for good (patch 0025; found by LateSeedingTests, 2026-12-05).
    /// </summary>
    [Fact]
    public async Task What_is_put_into_a_folder_the_engine_had_just_made_when_it_was_paused_is_synced_when_it_goes_on()
    {
        await using var h = await StartAsync();
        await h.ConvergeAsync();

        h.PauseWhenLogged("Executed Create Directory");
        h.Drive.CreateFolder("sub");
        h.Drive.PutFile("sub/scan.bin", "from the cloud", SomeTime);
        await h.Pausing.WaitAsync(TimeSpan.FromSeconds(90), TestContext.Current.CancellationToken);
        Assert.Equal(1, h.LogLines("Executed Create Directory"));
        Assert.True(Directory.Exists(h.Local("sub")), "paused before the folder was made");
        Assert.False(File.Exists(h.Local("sub", "scan.bin")), "paused only after the Drive's file came down");

        h.WriteLocal("sub/mine.txt", "from this computer");
        await h.StartAgentAsync();
        await h.ConvergeAsync();

        Assert.Equal(
            new SortedDictionary<string, string?>(StringComparer.Ordinal)
            {
                ["sub"] = null,
                ["sub/mine.txt"] = "from this computer",
                ["sub/scan.bin"] = "from the cloud",
            },
            await h.LocalContentAsync());
        Assert.Empty(h.Drive.TrashSnapshot());
        Assert.Equal(0, h.LogLines("Inconsistent detected update"));
    }

    [Fact]
    public async Task What_was_moved_or_renamed_here_while_the_app_was_not_running_is_moved_on_the_drive_not_sent_again()
    {
        await using var h = await StartAsync(x =>
        {
            Directory.CreateDirectory(x.Local("a"));
            Directory.CreateDirectory(x.Local("b"));
            Directory.CreateDirectory(x.Local("c", "deep"));
            x.WriteLocal("a/one.txt", "one");
            x.WriteLocal("a/two.txt", "two");
            x.WriteLocal("c/deep/three.txt", "three");
            x.WriteLocal("rename-me.txt", "four");
        });
        await h.ConvergeAsync();
        var ids = new[] { "a/one.txt", "a/two.txt", "c", "c/deep/three.txt", "rename-me.txt" }.ToDictionary(p => p, h.Drive.IdOf);
        await h.StopAgentAsync();

        File.Move(h.Local("a", "one.txt"), h.Local("b", "one.txt"));
        File.Move(h.Local("rename-me.txt"), h.Local("renamed.txt"));
        Directory.Move(h.Local("c"), h.Local("b", "c"));
        File.Move(h.Local("a", "two.txt"), h.Local("b", "two.txt"));
        h.WriteLocal("b/two.txt", "two, changed after the move");

        await h.StartAgentAsync();
        await h.ConvergeAsync();

        Assert.Equal(
            new SortedDictionary<string, string?>(StringComparer.Ordinal)
            {
                ["a"] = null,
                ["b"] = null,
                ["b/c"] = null,
                ["b/c/deep"] = null,
                ["b/c/deep/three.txt"] = "three",
                ["b/one.txt"] = "one",
                ["b/two.txt"] = "two, changed after the move",
                ["renamed.txt"] = "four",
            },
            h.Drive.Snapshot());

        // The same items on the Drive, moved: nothing uploaded as new, nothing put in the Drive's trash.
        Assert.Equal(ids["a/one.txt"], h.Drive.IdOf("b/one.txt"));
        Assert.Equal(ids["a/two.txt"], h.Drive.IdOf("b/two.txt"));
        Assert.Equal(ids["c"], h.Drive.IdOf("b/c"));
        Assert.Equal(ids["c/deep/three.txt"], h.Drive.IdOf("b/c/deep/three.txt"));
        Assert.Equal(ids["rename-me.txt"], h.Drive.IdOf("renamed.txt"));
        Assert.Equal(2, h.Drive.RevisionCountOf("b/two.txt"));
        Assert.Empty(h.Drive.TrashSnapshot());
    }

    [Fact]
    public async Task What_was_moved_or_renamed_on_the_drive_while_the_app_was_not_running_is_moved_here_not_fetched_again()
    {
        await using var h = await StartAsync(x =>
        {
            x.Drive.CreateFolder("r");
            x.Drive.CreateFolder("s");
            x.Drive.PutFile("r/four.txt", "four", SomeTime);
            x.Drive.PutFile("r/five.txt", "five", SomeTime);
            x.Drive.PutFile("rename-me.txt", "six", SomeTime);
        });
        await h.ConvergeAsync();
        var inodes = new[] { "r", "r/four.txt", "r/five.txt", "rename-me.txt" }.ToDictionary(p => p, h.InodeOf);
        await h.StopAgentAsync();

        h.Drive.Move("r/four.txt", "s/four.txt");
        h.Drive.Move("rename-me.txt", "renamed.txt");
        h.Drive.Move("r", "s/r");

        await h.StartAgentAsync();
        await h.ConvergeAsync();

        Assert.Equal(
            new SortedDictionary<string, string?>(StringComparer.Ordinal)
            {
                ["renamed.txt"] = "six",
                ["s"] = null,
                ["s/four.txt"] = "four",
                ["s/r"] = null,
                ["s/r/five.txt"] = "five",
            },
            await h.LocalContentAsync());

        // The same files here, moved: none fetched again, none put in the computer's trash.
        Assert.Equal(inodes["r"], h.InodeOf("s/r"));
        Assert.Equal(inodes["r/four.txt"], h.InodeOf("s/four.txt"));
        Assert.Equal(inodes["r/five.txt"], h.InodeOf("s/r/five.txt"));
        Assert.Equal(inodes["rename-me.txt"], h.InodeOf("renamed.txt"));
        Assert.False(Directory.Exists(Path.Combine(h.TrashPath, "files")));
        Assert.Empty(h.Drive.TrashSnapshot());
    }
}

/// <summary><see cref="StartupTests"/> in a folder with files on demand.</summary>
public sealed class StartupOnDemandTests : StartupTests
{
    protected override bool OnDemand => true;
}
