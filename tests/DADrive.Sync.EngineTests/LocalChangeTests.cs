// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.EngineTests;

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
    public async Task A_file_saved_the_way_git_saves_its_objects_reaches_the_drive()
    {
        await using var h = await EngineHarness.StartAsync(x => Directory.CreateDirectory(x.Local("objects", "ab")));
        await h.ConvergeAsync();

        h.WriteLocal("objects/tmp_obj_1", "object");
        Linux.Tests.TestFolder.HardLink(h.Local("objects", "tmp_obj_1"), h.Local("objects", "ab", "cdef"));
        File.Delete(h.Local("objects", "tmp_obj_1"));
        await h.ConvergeAsync();

        Assert.Equal("object", h.Drive.Snapshot()["objects/ab/cdef"]);
    }

    [Fact]
    public async Task A_second_name_for_a_synced_file_does_not_move_it_on_the_drive_even_after_a_restart()
    {
        await using var h = await EngineHarness.StartAsync(x =>
        {
            Directory.CreateDirectory(x.Local("docs"));
            x.WriteLocal("a.txt", "a");
        });
        await h.ConvergeAsync();
        var id = h.Drive.IdOf("a.txt");

        Linux.Tests.TestFolder.HardLink(h.Local("a.txt"), h.Local("docs", "b.txt"));
        await h.SettleAsync();
        Assert.Equal(id, h.Drive.IdOf("a.txt"));
        Assert.Null(h.Drive.IdOf("docs/b.txt"));

        // A restart lists the whole folder, both names included.
        await h.StopAgentAsync();
        await h.StartAgentAsync();
        await h.SettleAsync();

        Assert.Equal(id, h.Drive.IdOf("a.txt"));
        Assert.DoesNotContain(h.Drive.EngineActions, a => a.Contains("b.txt", StringComparison.Ordinal));
        Assert.Empty(h.Drive.TrashSnapshot());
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
    public async Task Two_names_that_differ_only_in_case_are_two_files()
    {
        // Linux tells them apart, and so does the Drive; Proton's engine, made for Windows, did not.
        await using var h = await EngineHarness.StartAsync(x =>
        {
            x.WriteLocal("Makefile", "upper");
            x.WriteLocal("makefile", "lower");
        });
        await h.ConvergeAsync();

        Assert.Equal(["Makefile", "makefile"], h.Drive.Snapshot().Keys);
        Assert.Equal(("upper", "lower"), (h.Drive.Snapshot()["Makefile"], h.Drive.Snapshot()["makefile"]));
        Assert.Equal(["Makefile", "makefile"], h.LocalSnapshot().Keys);
    }

    [Fact]
    public async Task A_file_made_beside_a_synced_one_of_the_same_name_in_another_case_is_a_new_file()
    {
        await using var h = await EngineHarness.StartAsync(x => x.WriteLocal("Notes.txt", "the notes"));
        await h.ConvergeAsync();
        var notesId = h.Drive.IdOf("Notes.txt");

        // Made while DA Drive is stopped: read first at the start, it must not be taken for an edit of the other.
        await h.StopAgentAsync();
        h.WriteLocal("notes.txt", "other notes");
        await h.StartAgentAsync();
        await h.ConvergeAsync();

        Assert.Equal(notesId, h.Drive.IdOf("Notes.txt"));
        Assert.Equal("the notes", h.Drive.Snapshot()["Notes.txt"]);
        Assert.Equal("other notes", h.Drive.Snapshot()["notes.txt"]);
        Assert.Equal(1, h.Drive.RevisionCountOf("Notes.txt"));
    }

    [Fact]
    public async Task A_folder_that_cannot_be_read_does_not_stop_deletions_elsewhere_from_reaching_the_drive()
    {
        Assert.SkipWhen(Environment.UserName == "root", "root reads every folder");

        // As lost+found at the top of a disk is (root's, mode 700), or any folder of another user's.
        await using var h = await EngineHarness.StartAsync(x =>
        {
            x.WriteLocal("a.txt", "a");
            x.WriteLocal("b.txt", "b");
            Directory.CreateDirectory(x.Local("locked"));
            x.WriteLocal("locked/inside.txt", "inside");
            File.SetUnixFileMode(x.Local("locked"), UnixFileMode.None);
        });
        try
        {
            await h.WaitUntilAsync(() => h.Drive.Snapshot().ContainsKey("a.txt") && h.Drive.Snapshot().ContainsKey("b.txt"), "the readable files uploaded");

            File.Delete(h.Local("a.txt"));

            await h.WaitUntilAsync(() => h.Drive.TrashSnapshot().ContainsKey("a.txt"), "the deleted file in the Drive's trash");
            Assert.DoesNotContain(h.Drive.Snapshot().Keys, k => k.StartsWith("locked", StringComparison.Ordinal));
        }
        finally
        {
            File.SetUnixFileMode(h.Local("locked"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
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
