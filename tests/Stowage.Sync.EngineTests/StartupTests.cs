// SPDX-License-Identifier: GPL-3.0-or-later

namespace Stowage.Sync.EngineTests;

/// <summary>What the engine does with the state it finds when it starts: first run, and after having been stopped.</summary>
public sealed class StartupTests
{
    private static readonly DateTime SomeTime = new(2025, 6, 1, 8, 15, 30, DateTimeKind.Utc);

    [Fact]
    public async Task What_is_already_on_each_side_at_the_start_ends_up_on_both()
    {
        await using var h = await EngineHarness.StartAsync(x =>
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
        Assert.Equal("from the cloud", File.ReadAllText(h.Local("remote-only.txt")));
        Assert.Equal(SomeTime, File.GetLastWriteTimeUtc(h.Local("remote-only.txt")));
        Assert.Equal("from this computer", h.Drive.Snapshot()["local-only.txt"]);
        Assert.Empty(h.Drive.TrashSnapshot());
        Assert.False(Directory.Exists(Path.Combine(h.TrashPath, "files")));
    }

    [Fact]
    public async Task Changes_made_on_both_sides_while_the_app_was_not_running_are_synced_when_it_starts()
    {
        await using var h = await EngineHarness.StartAsync(x =>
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
            h.LocalSnapshot());
        Assert.Equal(["delete-locally.txt", "delete-remotely.txt"], h.Drive.TrashSnapshot().Keys);
        Assert.True(File.Exists(Path.Combine(h.TrashPath, "files", "delete-remotely.txt")));
    }
}
