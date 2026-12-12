// SPDX-License-Identifier: GPL-3.0-or-later

namespace DADrive.Sync.EngineTests;

/// <summary>Changes made in the local folder while syncing must arrive on the Drive, unchanged and without side effects.</summary>
public class LocalChangeTests : EngineScenario
{
    [Fact]
    public async Task Local_changes_reach_the_drive()
    {
        await using var h = await StartAsync();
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
        await using var h = await StartAsync(x => Directory.CreateDirectory(x.Local("objects", "ab")));
        await h.ConvergeAsync();

        h.WriteLocal("objects/tmp_obj_1", "object");
        Linux.Tests.TestFolder.HardLink(h.Local("objects", "tmp_obj_1"), h.Local("objects", "ab", "cdef"));
        File.Delete(h.Local("objects", "tmp_obj_1"));
        await h.ConvergeAsync();

        Assert.Equal("object", h.Drive.Snapshot()["objects/ab/cdef"]);
    }

    [Fact]
    public async Task Saving_a_file_the_way_editors_do_becomes_a_new_version_of_the_same_remote_file()
    {
        await using var h = await StartAsync(x => x.WriteLocal("notes.md", "version 1"));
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
        await using var h = await StartAsync(x =>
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
        await using var h = await StartAsync();
        await h.ConvergeAsync();

        var outside = Path.Combine(Path.GetDirectoryName(h.LocalRoot)!, "elsewhere");
        Directory.CreateDirectory(Path.Combine(outside, "a", "b"));
        File.WriteAllText(Path.Combine(outside, "top.txt"), "top");
        File.WriteAllText(Path.Combine(outside, "a", "b", "leaf.txt"), "leaf");

        Directory.Move(outside, h.Local("dropped"));
        await h.ConvergeAsync();

        Assert.Equal(["dropped", "dropped/a", "dropped/a/b", "dropped/a/b/leaf.txt", "dropped/top.txt"], h.Drive.Snapshot().Keys);
    }
}

/// <summary><see cref="LocalChangeTests"/> in a folder with files on demand.</summary>
public sealed class LocalChangeOnDemandTests : LocalChangeTests
{
    protected override bool OnDemand => true;
}

/// <summary>Files with more than one name (hard links): synced under one of them, and never taken for a move.</summary>
public class SeveralNamesTests : EngineScenario
{
    [Fact]
    public async Task A_second_name_for_a_synced_file_does_not_move_it_on_the_drive_even_after_a_restart()
    {
        await using var h = await StartAsync(x =>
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
    public async Task A_file_with_two_names_stays_under_the_name_it_was_synced_under_after_a_restart()
    {
        await using var h = await StartAsync(x =>
        {
            Directory.CreateDirectory(x.Local("docs"));
            x.WriteLocal("docs/a.txt", "a");
        });
        await h.ConvergeAsync();
        var id = h.Drive.IdOf("docs/a.txt");

        // The second name is at the top, which a full read comes to before the folder below it.
        Linux.Tests.TestFolder.HardLink(h.Local("docs", "a.txt"), h.Local("b.txt"));
        await h.SettleAsync();

        await h.StopAgentAsync();
        await h.StartAgentAsync();
        await h.SettleAsync();

        Assert.Equal(id, h.Drive.IdOf("docs/a.txt"));
        Assert.Null(h.Drive.IdOf("b.txt"));
        Assert.DoesNotContain(h.Drive.EngineActions, a => a.Contains("b.txt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_name_given_while_a_new_file_is_held_back_keeps_the_file_on_the_drive_when_the_other_goes()
    {
        await using var h = await StartAsync();
        await h.ConvergeAsync();

        // A second name at once, while the new file is still held back.
        h.WriteLocal("a.txt", "a");
        Linux.Tests.TestFolder.HardLink(h.Local("a.txt"), h.Local("b.txt"));
        await h.WaitUntilAsync(() => h.Drive.Snapshot().Count == 1, "the file uploaded under one of its names");
        var synced = h.Drive.Snapshot().Keys.Single();
        var id = h.Drive.IdOf(synced);
        var other = synced == "a.txt" ? "b.txt" : "a.txt";

        // The name it was synced under goes: the file is still here, under the other.
        File.Delete(h.Local(synced));
        await h.WaitUntilAsync(() => h.Drive.IdOf(other) == id, "the file moved to the name left");
        await h.SettleAsync();
        Assert.Equal([other], h.Drive.Snapshot().Keys);
        Assert.Empty(h.Drive.TrashSnapshot());
    }

    [Fact]
    public async Task A_file_saved_over_by_a_rename_lives_on_under_its_further_name()
    {
        await using var h = await StartAsync(x =>
        {
            Directory.CreateDirectory(x.Local("project"));
            x.WriteLocal("project/x.txt", "old");
        });
        await h.ConvergeAsync();
        var id = h.Drive.IdOf("project/x.txt");

        // As "cp -al project backup" leaves it: the backup's name is a further name.
        Directory.CreateDirectory(h.Local("backup"));
        Linux.Tests.TestFolder.HardLink(h.Local("project", "x.txt"), h.Local("backup", "x.txt"));
        await h.SettleAsync();

        // An editor saves by writing a new file and renaming it over the old one.
        File.WriteAllText(h.Local("project", "x.txt.new"), "new");
        File.Move(h.Local("project", "x.txt.new"), h.Local("project", "x.txt"), overwrite: true);

        await h.WaitUntilAsync(
            () => h.Drive.Snapshot().GetValueOrDefault("backup/x.txt") == "old" && h.Drive.Snapshot().GetValueOrDefault("project/x.txt") == "new",
            "both on the Drive, each under its name");
        Assert.Equal(id, h.Drive.IdOf("backup/x.txt"));
        Assert.Empty(h.Drive.TrashSnapshot());
    }

    [Fact]
    public async Task A_file_in_a_folder_moved_out_whole_lives_on_under_its_further_name_inside()
    {
        await using var h = await StartAsync(x =>
        {
            Directory.CreateDirectory(x.Local("project"));
            Directory.CreateDirectory(x.Local("keep"));
            x.WriteLocal("project/x.txt", "x");
        });
        await h.ConvergeAsync();
        var id = h.Drive.IdOf("project/x.txt");
        Linux.Tests.TestFolder.HardLink(h.Local("project", "x.txt"), h.Local("keep", "x.txt"));
        await h.SettleAsync();

        Directory.Move(h.Local("project"), Path.Combine(Path.GetDirectoryName(h.LocalRoot)!, "project elsewhere"));

        await h.WaitUntilAsync(() => h.Drive.IdOf("keep/x.txt") == id && h.Drive.IdOf("project") is null, "the file moved to the name left, the folder gone");
        Assert.Equal("x", h.Drive.Snapshot()["keep/x.txt"]);
        Assert.DoesNotContain("project/x.txt", h.Drive.TrashSnapshot().Keys);
    }
}

/// <summary><see cref="SeveralNamesTests"/> in a folder with files on demand.</summary>
public sealed class SeveralNamesOnDemandTests : SeveralNamesTests
{
    protected override bool OnDemand => true;
}

/// <summary>Names that differ only in case, and what is in a sync folder but never synced.</summary>
public class LocalNamesAndLeftOutTests : EngineScenario
{
    [Fact]
    public async Task Two_names_that_differ_only_in_case_are_two_files()
    {
        // Linux tells them apart, and so does the Drive; Proton's engine, made for Windows, did not.
        await using var h = await StartAsync(x =>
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
        await using var h = await StartAsync(x => x.WriteLocal("Notes.txt", "the notes"));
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
        await using var h = await StartAsync(x =>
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
        await using var h = await StartAsync(x =>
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

/// <summary><see cref="LocalNamesAndLeftOutTests"/> in a folder with files on demand.</summary>
public sealed class LocalNamesAndLeftOutOnDemandTests : LocalNamesAndLeftOutTests
{
    protected override bool OnDemand => true;
}
