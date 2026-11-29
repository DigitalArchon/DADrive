// SPDX-License-Identifier: GPL-3.0-or-later

namespace Stowage.Sync.EngineTests;

/// <summary>Changes made in the local folder while syncing must arrive on the Drive, unchanged and without side effects.</summary>
public sealed class LocalChangeTests
{
    [Fact]
    public async Task Local_changes_reach_the_drive()
    {
        await using var h = await EngineHarness.StartAsync();
        await h.ConvergeAsync();

        Directory.CreateDirectory(h.Local("docs"));
        h.WriteLocal("docs/a.txt", "first");
        h.WriteLocal("b.txt", "b");
        await h.ConvergeAsync();

        File.AppendAllText(h.Local("docs/a.txt"), " and more");
        await h.ConvergeAsync();
        Assert.Equal("first and more", h.Drive.Snapshot()["docs/a.txt"]);
        Assert.Equal(2, h.Drive.RevisionCountOf("docs/a.txt"));

        var idBefore = h.Drive.IdOf("b.txt");
        File.Move(h.Local("b.txt"), h.Local("docs", "renamed.txt"));
        await h.ConvergeAsync();
        Assert.Equal(idBefore, h.Drive.IdOf("docs/renamed.txt"));
        Assert.Contains("move b.txt to docs/renamed.txt", h.Drive.EngineActions);

        File.Delete(h.Local("docs", "renamed.txt"));
        await h.ConvergeAsync();
        Assert.Equal(["docs", "docs/a.txt"], h.Drive.Snapshot().Keys);
        Assert.Equal(["renamed.txt"], h.Drive.TrashSnapshot().Keys);
    }

    [Fact]
    public async Task Saving_a_file_the_way_editors_do_becomes_a_new_version_of_the_same_remote_file()
    {
        await using var h = await EngineHarness.StartAsync(x => x.WriteLocal("notes.md", "version 1"));
        await h.ConvergeAsync();
        var remoteId = h.Drive.IdOf("notes.md");

        // Write a new file beside the old one, then rename it over the old one.
        h.WriteLocal("notes.md.tmp-save", "version 2");
        File.Move(h.Local("notes.md.tmp-save"), h.Local("notes.md"), overwrite: true);
        await h.ConvergeAsync();

        Assert.Equal("version 2", h.Drive.Snapshot()["notes.md"]);
        Assert.Equal(remoteId, h.Drive.IdOf("notes.md"));
        Assert.Equal(2, h.Drive.RevisionCountOf("notes.md"));
        Assert.Empty(h.Drive.TrashSnapshot());
    }

    [Fact]
    public async Task Renaming_a_local_folder_moves_it_remotely_without_uploading_its_files_again()
    {
        await using var h = await EngineHarness.StartAsync(x =>
        {
            Directory.CreateDirectory(x.Local("album", "2024"));
            x.WriteLocal("album/2024/1.jpg", "one");
            x.WriteLocal("album/2024/2.jpg", "two");
        });
        await h.ConvergeAsync();
        h.Drive.EngineActions.Clear();

        Directory.Move(h.Local("album"), h.Local("photos"));
        await h.ConvergeAsync();

        Assert.Equal(["move album to photos"], h.Drive.EngineActions);
        Assert.Equal(["photos", "photos/2024", "photos/2024/1.jpg", "photos/2024/2.jpg"], h.Drive.Snapshot().Keys);
    }

    [Fact]
    public async Task A_folder_tree_dropped_into_the_sync_folder_is_uploaded_whole()
    {
        await using var h = await EngineHarness.StartAsync();
        await h.ConvergeAsync();

        var outside = Path.Combine(Path.GetDirectoryName(h.LocalRoot)!, "elsewhere");
        Directory.CreateDirectory(Path.Combine(outside, "a", "b"));
        File.WriteAllText(Path.Combine(outside, "top.txt"), "top");
        File.WriteAllText(Path.Combine(outside, "a", "b", "leaf.txt"), "leaf");

        Directory.Move(outside, h.Local("dropped"));
        await h.ConvergeAsync();

        Assert.Equal(["dropped", "dropped/a", "dropped/a/b", "dropped/a/b/leaf.txt", "dropped/top.txt"], h.Drive.Snapshot().Keys);
    }

    [Fact]
    public async Task Symbolic_links_stay_local_and_are_left_alone()
    {
        await using var h = await EngineHarness.StartAsync(x =>
        {
            x.WriteLocal("real.txt", "real");
            File.CreateSymbolicLink(x.Local("link.txt"), x.Local("real.txt"));
            File.CreateSymbolicLink(x.Local("link-to-etc"), "/etc");
        });
        await h.ConvergeAsync();

        Assert.Equal(["real.txt"], h.Drive.Snapshot().Keys);
        Assert.Equal("/etc", new FileInfo(h.Local("link-to-etc")).LinkTarget);
        Assert.Equal(h.Local("real.txt"), new FileInfo(h.Local("link.txt")).LinkTarget);
    }
}
