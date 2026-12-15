// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.FileSystem.Watcher;

namespace DADrive.Sync.Linux.Tests;

public sealed class DirectoryTreeWatcherTests
{
    [Fact]
    public async Task New_file_is_reported_with_its_id_and_parent_and_ends_with_its_written_state()
    {
        using var h = await WatcherHarness.StartAsync();

        File.WriteAllText(h.InRoot("a.txt"), "hello");
        var events = await h.SettleAsync();
        var id = TestFolder.IdOf(h.InRoot("a.txt"));

        Assert.Equal(WatcherChange.CreatedOrMovedTo, events[0].Change);
        Assert.Equal(id, events[0].Id);
        Assert.Equal(h.RootId, events[0].ParentId);
        Assert.Equal("a.txt", events[0].Name);
        Assert.False(events[0].IsDirectory);

        // The kernel may report creation and writing as one event or as several; either way the
        // last word on the file is what was written.
        Assert.All(events.Skip(1), e => Assert.Equal((WatcherChange.Changed, id), (e.Change, e.Id)));
        Assert.Equal(5, events[^1].Size);
        Assert.Equal(File.GetLastWriteTimeUtc(h.InRoot("a.txt")).Ticks, events[^1].LastWriteTimeUtc.Ticks);
    }

    /// <summary>
    /// Folders made with folders in them at once ("mkdir -p"): the last time said of each is its time on the disk. What is
    /// made in a folder before the watcher has taken it up changes the folder's time without an event of its own; the
    /// engine kept the time from before, and its removal of the folder later failed on it (MetadataMismatch). (What is
    /// below such a folder the engine reads itself, with the times it has then.) Each time here, a folder is made in the
    /// new one just after the watcher has looked at it and before it watches it: under load that moment came by itself.
    /// </summary>
    [Fact]
    public async Task Folders_made_with_folders_in_them_at_once_end_with_their_time_on_the_disk()
    {
        using var h = await WatcherHarness.StartAsync();
        h.Watcher.BeforeTakingUpFolder = path =>
        {
            if (Path.GetDirectoryName(path) is "" or null)
            {
                Directory.CreateDirectory(h.InRoot(path, "made meanwhile"));
            }
        };

        for (var i = 0; i < 40; i++)
        {
            Directory.CreateDirectory(h.InRoot($"made {i}", "sub", "deep", "deeper"));
        }

        var events = await h.SettleAsync(includeFolderTimeChanges: true);
        var stale = new List<string>();
        for (var i = 0; i < 40; i++)
        {
            foreach (var folder in new[] { h.InRoot($"made {i}") })
            {
                var id = TestFolder.IdOf(folder);
                var said = events.Where(e => e.Id == id && e.IsDirectory).Select(e => (WatcherEvent?)e).LastOrDefault();
                if (said is not { } last || last.LastWriteTimeUtc != Directory.GetLastWriteTimeUtc(folder))
                {
                    stale.Add($"{Path.GetRelativePath(h.Root, folder)}: said {said?.LastWriteTimeUtc:O}, is {Directory.GetLastWriteTimeUtc(folder):O}");
                }
            }
        }

        Assert.Empty(stale);
    }

    /// <summary>
    /// A copy that makes a folder and writes a file in it at once: the file is found when the new folder is read, and was
    /// told of only as it was written on after, half written, as changed. It is told of once, as new, as it is once left
    /// alone, as a file made in a folder already watched is (live, 2026-12-05).
    /// </summary>
    [Fact]
    public async Task A_file_written_in_a_folder_as_it_appears_is_told_of_once_as_new_as_it_is_when_left_alone()
    {
        using var h = await WatcherHarness.StartAsync();
        var file = h.InRoot("copied", "paper.txt");
        using var written = new ManualResetEventSlim();
        h.Watcher.BeforeTakingUpFolder = path =>
        {
            if (path == "copied")
            {
                File.WriteAllText(file, "the first half");
                written.Set();
            }
        };

        Directory.CreateDirectory(h.InRoot("copied"));
        Assert.True(written.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
        File.AppendAllText(file, ", and the second");
        var time = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(file, time);

        var events = await h.SettleAsync();
        var id = TestFolder.IdOf(file);
        var told = events.Where(e => e.Id == id).ToList();
        Assert.Equal([WatcherChange.CreatedOrMovedTo], told.Select(e => e.Change));
        Assert.Equal(("the first half, and the second".Length, time), (told[0].Size, told[0].LastWriteTimeUtc));
    }

    [Fact]
    public async Task A_folder_moved_into_a_folder_made_a_moment_before_goes_on_being_watched()
    {
        // "mkdir new && mv old new/", or a file manager's "new folder with selection": the move lands before the
        // watcher has taken up the new folder. What is written in the moved folder afterwards must still be reported.
        using var h = await WatcherHarness.StartAsync(x =>
        {
            Directory.CreateDirectory(x.InRoot("old", "deep"));
            File.WriteAllText(x.InRoot("old", "a.txt"), "a");
        });

        var at = h.InRoot("old");
        var folder = TestFolder.IdOf(at);
        for (var round = 0; round < 4; round++)
        {
            var into = h.InRoot($"new {round}");
            Directory.CreateDirectory(into);
            Directory.Move(at, Path.Combine(into, "old"));
            at = Path.Combine(into, "old");

            // Reported as moved, never as having left: a departure was taken for a removal seen here, and for a day
            // the Drive folder's removal skipped its hold.
            var moved = await h.SettleAsync();
            Assert.DoesNotContain(moved, e => e.Change == WatcherChange.DeletedOrMovedFrom && e.Id == folder);
            Assert.Contains(moved, e => e.Id == folder && e.Change is WatcherChange.Moved or WatcherChange.CreatedOrMovedTo);

            File.WriteAllText(Path.Combine(at, "deep", $"written {round}.txt"), "x");
            File.WriteAllText(Path.Combine(at, $"beside {round}.txt"), "x");
            var events = await h.SettleAsync();
            Assert.True(events.Any(e => e.Name == $"written {round}.txt") && events.Any(e => e.Name == $"beside {round}.txt"), $"nothing was reported from the moved folder after move {round + 1}: {string.Join(", ", events.Select(e => $"{e.Change} {e.Name}"))}");
        }
    }

    [Fact]
    public async Task Appending_to_a_file_is_reported_with_the_final_size()
    {
        using var h = await WatcherHarness.StartAsync(x => File.WriteAllText(x.InRoot("a.txt"), "12345"));
        var id = TestFolder.IdOf(h.InRoot("a.txt"));

        File.AppendAllText(h.InRoot("a.txt"), "678");
        var events = await h.SettleAsync();

        Assert.NotEmpty(events);
        Assert.All(events, e => Assert.Equal((WatcherChange.Changed, id), (e.Change, e.Id)));
        Assert.Equal(8, events[^1].Size);
    }

    [Fact]
    public async Task A_file_written_to_for_a_long_time_is_reported_sparingly_and_ends_with_its_final_state()
    {
        using var h = await WatcherHarness.StartAsync(x => File.WriteAllText(x.InRoot("big.bin"), string.Empty));
        var id = TestFolder.IdOf(h.InRoot("big.bin"));

        const int writes = 400;
        using (var stream = new FileStream(h.InRoot("big.bin"), FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            var block = new byte[4096];
            var start = Stopwatch.GetTimestamp();
            for (var i = 0; i < writes; i++)
            {
                stream.Write(block);
                stream.Flush();
                await Task.Delay(5, TestContext.Current.CancellationToken);
            }

            // Still open: the last write must be reported without waiting for the file to be closed.
            var whileOpen = await h.SettleAsync();
            var seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;

            Assert.All(whileOpen, e => Assert.Equal((WatcherChange.Changed, id), (e.Change, e.Id)));
            Assert.Equal(writes * 4096L, whileOpen[^1].Size);
            Assert.InRange(whileOpen.Count, 2, (int)(seconds * 2) + 3);
        }

        var afterClose = await h.SettleAsync();
        Assert.All(afterClose, e => Assert.Equal((WatcherChange.Changed, id, writes * 4096L), (e.Change, e.Id, e.Size)));
    }

    [Fact]
    public async Task Rename_is_reported_as_a_move_that_keeps_the_id()
    {
        using var h = await WatcherHarness.StartAsync(x => File.WriteAllText(x.InRoot("old.txt"), "x"));
        var id = TestFolder.IdOf(h.InRoot("old.txt"));

        File.Move(h.InRoot("old.txt"), h.InRoot("new.txt"));
        var moved = Assert.Single(await h.SettleAsync());

        Assert.Equal(WatcherChange.Moved, moved.Change);
        Assert.Equal(id, moved.Id);
        Assert.Equal(h.RootId, moved.ParentId);
        Assert.Equal("new.txt", moved.Name);
        Assert.Equal("new.txt", moved.Path);
        Assert.Equal("old.txt", moved.OldPath);
    }

    [Fact]
    public async Task Move_to_another_folder_is_reported_with_the_new_parent()
    {
        using var h = await WatcherHarness.StartAsync(x =>
        {
            Directory.CreateDirectory(x.InRoot("a"));
            Directory.CreateDirectory(x.InRoot("b", "deep"));
            File.WriteAllText(x.InRoot("a", "f.txt"), "x");
        });
        var id = TestFolder.IdOf(h.InRoot("a", "f.txt"));

        File.Move(h.InRoot("a", "f.txt"), h.InRoot("b", "deep", "g.txt"));
        var moved = Assert.Single(await h.SettleAsync());

        Assert.Equal((WatcherChange.Moved, id), (moved.Change, moved.Id));
        Assert.Equal(TestFolder.IdOf(h.InRoot("b", "deep")), moved.ParentId);
        Assert.Equal("g.txt", moved.Name);
        Assert.Equal("b/deep/g.txt", moved.Path);
        Assert.Equal("a/f.txt", moved.OldPath);
    }

    [Fact]
    public async Task Deletion_is_reported_with_the_id_of_the_deleted_file()
    {
        using var h = await WatcherHarness.StartAsync(x => File.WriteAllText(x.InRoot("a.txt"), "x"));
        var id = TestFolder.IdOf(h.InRoot("a.txt"));

        File.Delete(h.InRoot("a.txt"));
        var deleted = Assert.Single(await h.SettleAsync());

        Assert.Equal(new WatcherEvent(WatcherChange.DeletedOrMovedFrom, id, h.RootId, "a.txt", Path: "a.txt"), deleted);
    }

    [Fact]
    public async Task Renaming_over_another_file_reports_the_replaced_file_as_gone_first()
    {
        using var h = await WatcherHarness.StartAsync(x =>
        {
            File.WriteAllText(x.InRoot("doc.txt"), "old content");
            File.WriteAllText(x.InRoot("doc.txt.new"), "new content!");
        });
        var replacedId = TestFolder.IdOf(h.InRoot("doc.txt"));
        var newId = TestFolder.IdOf(h.InRoot("doc.txt.new"));

        File.Move(h.InRoot("doc.txt.new"), h.InRoot("doc.txt"), overwrite: true);
        var events = await h.SettleAsync();

        Assert.Equal(2, events.Count);
        Assert.Equal(new WatcherEvent(WatcherChange.DeletedOrMovedFrom, replacedId, h.RootId, "doc.txt", Path: "doc.txt"), events[0]);
        Assert.Equal((WatcherChange.Moved, newId, "doc.txt", 12L), (events[1].Change, events[1].Id, events[1].Name, events[1].Size));
    }

    [Fact]
    public async Task Saving_through_a_temporary_file_is_reported_as_the_old_file_replaced_by_a_new_one_of_the_same_name()
    {
        using var h = await WatcherHarness.StartAsync(x => File.WriteAllText(x.InRoot("notes.md"), "v1"));
        var oldId = TestFolder.IdOf(h.InRoot("notes.md"));

        // What most editors do: write a new file beside the old one, then rename it into place.
        // An unrelated process started by another test can inherit the open file and delay its close
        // until after the rename, which gives the watcher a real third event on notes.md.
        lock (Programs.Gate)
        {
            File.WriteAllText(h.InRoot(".notes.md.swp"), "version 2");
        }

        var newId = TestFolder.IdOf(h.InRoot(".notes.md.swp"));
        File.Move(h.InRoot(".notes.md.swp"), h.InRoot("notes.md"), overwrite: true);
        var events = await h.SettleAsync();

        // The temporary file is never reported under its own name: to the listener the save is one step.
        Assert.Equal(2, events.Count);
        Assert.Equal(new WatcherEvent(WatcherChange.DeletedOrMovedFrom, oldId, h.RootId, "notes.md", Path: "notes.md"), events[0]);
        Assert.Equal((WatcherChange.CreatedOrMovedTo, newId, "notes.md", 9L, (string?)null), (events[1].Change, events[1].Id, events[1].Name, events[1].Size, events[1].OldPath));
    }

    /// <summary>
    /// A file given its name by a rename (as a download is) and replaced there by another before the watcher has looked:
    /// the kernel reports neither rename's victim, and the first file was never in the watcher's picture, so nothing said
    /// it was gone. A listener that knew of it by itself (the engine, of its own download) went on taking it for there,
    /// and what was saved in its place was never uploaded (found on a loaded test machine, 15 December 2026).
    /// </summary>
    [Fact]
    public async Task A_file_renamed_into_place_and_replaced_before_it_was_looked_at_is_reported_as_gone_from_its_name()
    {
        using var h = await WatcherHarness.StartAsync();
        using var done = new ManualResetEventSlim();
        h.Watcher.BeforeReadingEvents = () => done.Wait(TimeSpan.FromSeconds(30));

        // The download, written under a temporary name and given its own; and at once a save over it, from elsewhere.
        File.WriteAllText(h.InOutside("download"), "as on the Drive");
        var downloadId = TestFolder.IdOf(h.InOutside("download"));
        File.Move(h.InOutside("download"), h.InRoot("Report.pdf"));
        File.WriteAllText(h.InOutside("saved"), "a new version, made here");
        var savedId = TestFolder.IdOf(h.InOutside("saved"));
        File.Move(h.InOutside("saved"), h.InRoot("Report.pdf"), overwrite: true);
        done.Set();
        var events = await h.SettleAsync();

        Assert.Equal(2, events.Count);
        Assert.Equal(new WatcherEvent(WatcherChange.DeletedOrMovedFrom, downloadId, h.RootId, "Report.pdf", Path: "Report.pdf"), events[0]);
        Assert.Equal((WatcherChange.CreatedOrMovedTo, savedId, "Report.pdf", 24L), (events[1].Change, events[1].Id, events[1].Name, events[1].Size));

        // One that is only gone from its name by then (removed, or renamed on) is said by the events that follow, as before.
        using var again = new ManualResetEventSlim();
        h.Watcher.BeforeReadingEvents = () => again.Wait(TimeSpan.FromSeconds(30));
        File.WriteAllText(h.InOutside("second"), "another");
        var secondId = TestFolder.IdOf(h.InOutside("second"));
        File.Move(h.InOutside("second"), h.InRoot("Other.pdf"));
        File.Move(h.InRoot("Other.pdf"), h.InRoot("Renamed.pdf"));
        again.Set();
        var renamed = await h.SettleAsync();
        Assert.Equal((WatcherChange.CreatedOrMovedTo, secondId, "Renamed.pdf"), Assert.Single(renamed.Select(e => (e.Change, e.Id, e.Name))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Saving_as_vim_does_through_a_backup_name_is_reported_as_the_old_file_replaced_by_a_new_one(bool readTogether)
    {
        using var h = await WatcherHarness.StartAsync(x => File.WriteAllText(x.InRoot("notes.md"), "v1"));
        var oldId = TestFolder.IdOf(h.InRoot("notes.md"));

        // Read together: the watcher comes to the rename only once the backup is gone, as on a busy computer (seen on a
        // test machine under load), for vim takes a millisecond or two for the whole save.
        using var done = new ManualResetEventSlim(!readTogether);
        h.Watcher.BeforeReadingEvents = () => done.Wait(TimeSpan.FromSeconds(30));

        // vim's default save: the file renamed to its backup name, written anew, and the backup removed (sync-failure
        // review of 6 December, item 24). Reported as it happened, the Drive's file began anew at every save.
        File.Move(h.InRoot("notes.md"), h.InRoot("notes.md~"));
        File.WriteAllText(h.InRoot("notes.md"), "version 2");
        var newId = TestFolder.IdOf(h.InRoot("notes.md"));
        File.Delete(h.InRoot("notes.md~"));
        done.Set();
        var events = await h.SettleAsync();

        Assert.Equal(2, events.Count);
        Assert.Equal(new WatcherEvent(WatcherChange.DeletedOrMovedFrom, oldId, h.RootId, "notes.md", Path: "notes.md"), events[0]);
        Assert.Equal((WatcherChange.CreatedOrMovedTo, newId, "notes.md", 9L, (string?)null), (events[1].Change, events[1].Id, events[1].Name, events[1].Size, events[1].OldPath));
    }

    [Fact]
    public async Task A_backup_kept_after_a_save_and_a_rename_to_a_backup_name_by_hand_are_reported_as_the_renames_they_are()
    {
        using var h = await WatcherHarness.StartAsync(x =>
        {
            File.WriteAllText(x.InRoot("notes.md"), "v1");
            File.WriteAllText(x.InRoot("plan.txt"), "plan");
        });
        var notesId = TestFolder.IdOf(h.InRoot("notes.md"));
        var planId = TestFolder.IdOf(h.InRoot("plan.txt"));

        // As emacs does at its first save of a session: the backup is kept.
        File.Move(h.InRoot("notes.md"), h.InRoot("notes.md~"));
        File.WriteAllText(h.InRoot("notes.md"), "version 2");
        var newId = TestFolder.IdOf(h.InRoot("notes.md"));
        var saved = await h.SettleAsync();
        Assert.Equal(
            [(WatcherChange.Moved, notesId, "notes.md~", (string?)"notes.md"), (WatcherChange.CreatedOrMovedTo, newId, "notes.md", null)],
            saved.Select(e => (e.Change, e.Id, e.Name, e.OldPath)));

        // A rename to such a name with nothing after it: reported once it is clear no save follows.
        File.Move(h.InRoot("plan.txt"), h.InRoot("plan.txt~"));
        var renamed = Assert.Single(await h.SettleAsync(quietMilliseconds: 3000));
        Assert.Equal((WatcherChange.Moved, planId, "plan.txt~", (string?)"plan.txt"), (renamed.Change, renamed.Id, renamed.Name, renamed.OldPath));
    }

    [Fact]
    public async Task A_new_file_is_reported_once_it_has_been_left_alone_and_with_what_was_written()
    {
        using var h = await WatcherHarness.StartAsync();

        using (var stream = new FileStream(h.InRoot("slow.bin"), FileMode.CreateNew))
        {
            for (var i = 0; i < 10; i++)
            {
                stream.Write(new byte[1000]);
                stream.Flush();
                await Task.Delay(100, TestContext.Current.CancellationToken);
            }

            Assert.Empty(await h.SettleAsync(quietMilliseconds: 50, maxMilliseconds: 50));
        }

        var reported = Assert.Single(await h.SettleAsync());
        Assert.Equal((WatcherChange.CreatedOrMovedTo, "slow.bin", 10_000L), (reported.Change, reported.Name, reported.Size));
    }

    [Fact]
    public async Task A_file_saved_by_linking_it_into_place_and_unlinking_its_first_name_is_reported_under_the_new_name()
    {
        // As git writes its objects: a temporary file in one folder, linked into place in another, then unlinked.
        using var h = await WatcherHarness.StartAsync(x => Directory.CreateDirectory(x.InRoot("objects", "ab")));

        File.WriteAllText(h.InRoot("objects", "tmp_obj_1"), "object");
        TestFolder.HardLink(h.InRoot("objects", "tmp_obj_1"), h.InRoot("objects", "ab", "cdef"));
        File.Delete(h.InRoot("objects", "tmp_obj_1"));

        // The same, within one folder.
        File.WriteAllText(h.InRoot("objects", "tmp_pack"), "pack");
        TestFolder.HardLink(h.InRoot("objects", "tmp_pack"), h.InRoot("objects", "pack-1"));
        File.Delete(h.InRoot("objects", "tmp_pack"));

        // The kernel may fold the temporary name's coming and going into one event, which then reads as a removal of a
        // file nobody was told of (and the engine ignores). What matters is that the saved files are reported.
        var events = (await h.SettleAsync()).Where(e => !e.IsDirectory && e.Name?.StartsWith("tmp_", StringComparison.Ordinal) != true).ToList();
        Assert.Equal(
            [(WatcherChange.CreatedOrMovedTo, "cdef", TestFolder.IdOf(h.InRoot("objects", "ab"))), (WatcherChange.CreatedOrMovedTo, "pack-1", TestFolder.IdOf(h.InRoot("objects")))],
            events.Select(e => (e.Change, e.Name, e.ParentId)).OrderBy(e => e.Name, StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_second_name_for_a_known_file_is_never_a_move_and_its_changes_are_reported_under_the_first()
    {
        using var h = await WatcherHarness.StartAsync(x =>
        {
            File.WriteAllText(x.InRoot("a.txt"), "a");
            Directory.CreateDirectory(x.InRoot("docs"));
        });
        var id = TestFolder.IdOf(h.InRoot("a.txt"));

        TestFolder.HardLink(h.InRoot("a.txt"), h.InRoot("docs", "b.txt"));
        Assert.DoesNotContain(await h.SettleAsync(), e => !e.IsDirectory);

        File.AppendAllText(h.InRoot("docs", "b.txt"), "+");
        var changed = (await h.SettleAsync()).Where(e => !e.IsDirectory).ToList();
        Assert.NotEmpty(changed);
        Assert.All(changed, e => Assert.Equal((WatcherChange.Changed, id, "a.txt", 2L), (e.Change, e.Id, e.Name, e.Size)));

        // Its first name gone, it lives on under the second: for the engine, it moved.
        File.Delete(h.InRoot("a.txt"));
        var moved = Assert.Single(await h.SettleAsync(), e => !e.IsDirectory);
        Assert.Equal((WatcherChange.Moved, id, "b.txt", "a.txt"), (moved.Change, moved.Id, moved.Name, moved.OldPath));
    }

    [Fact]
    public async Task A_change_inside_a_folder_is_followed_by_the_folders_own_new_time()
    {
        using var h = await WatcherHarness.StartAsync(x =>
        {
            Directory.CreateDirectory(x.InRoot("docs", "sub"));
            File.WriteAllText(x.InRoot("docs", "old.txt"), "x");
        });
        var docsId = TestFolder.IdOf(h.InRoot("docs"));

        File.WriteAllText(h.InRoot("docs", "new.txt"), "x");
        var events = await h.SettleAsync(includeFolderTimeChanges: true);
        var folder = events.Last(e => e.Id == docsId);
        Assert.Equal((WatcherChange.Changed, true, h.RootId, "docs"), (folder.Change, folder.IsDirectory, folder.ParentId, folder.Name));
        Assert.Equal(Directory.GetLastWriteTimeUtc(h.InRoot("docs")).Ticks, folder.LastWriteTimeUtc.Ticks);

        File.Delete(h.InRoot("docs", "old.txt"));
        events = await h.SettleAsync(includeFolderTimeChanges: true);
        Assert.Equal(WatcherChange.DeletedOrMovedFrom, events[0].Change);
        Assert.Equal(Directory.GetLastWriteTimeUtc(h.InRoot("docs")).Ticks, events.Last(e => e.Id == docsId).LastWriteTimeUtc.Ticks);

        // Editing a file does not change the folder, so nothing is reported about the folder.
        File.AppendAllText(h.InRoot("docs", "new.txt"), "y");
        events = await h.SettleAsync(includeFolderTimeChanges: true);
        Assert.DoesNotContain(events, e => e.IsDirectory);
    }

    [Fact]
    public async Task The_desktop_trash_folder_inside_a_watched_folder_is_ignored()
    {
        using var h = await WatcherHarness.StartAsync(x => Directory.CreateDirectory(x.InRoot(".Trash-1000", "files")));
        Assert.Equal(1, h.Watcher.WatchedDirectoryCount);

        File.WriteAllText(h.InRoot(".Trash-1000", "files", "deleted.txt"), "x");
        Directory.CreateDirectory(h.InRoot(".Trash"));
        File.WriteAllText(h.InRoot("kept.txt"), "x");
        File.Move(h.InRoot("kept.txt"), h.InRoot(".Trash-1000", "files", "kept.txt"));

        // Nothing in or about the Trash is reported. The file moved into it was there too briefly to have been
        // announced; depending on how fast the watcher was, it is not mentioned at all or only as gone again.
        var events = await h.SettleAsync();
        Assert.All(events, e => Assert.Equal((WatcherChange.DeletedOrMovedFrom, "kept.txt"), (e.Change, e.Name)));
        Assert.InRange(events.Count, 0, 1);
        Assert.Equal(1, h.Watcher.WatchedDirectoryCount);
    }

    [Fact]
    public async Task Below_the_top_a_folder_named_like_the_Trash_is_watched_as_any_other()
    {
        using var h = await WatcherHarness.StartAsync(x => Directory.CreateDirectory(x.InRoot("docs")));

        Directory.CreateDirectory(h.InRoot("docs", ".Trash"));
        await h.SettleAsync();
        File.WriteAllText(h.InRoot("docs", ".Trash", "kept.txt"), "x");

        var events = await h.SettleAsync();
        Assert.Contains(events, e => (e.Change, e.Name) == (WatcherChange.CreatedOrMovedTo, "kept.txt"));
    }

    [Fact]
    public async Task New_folders_are_watched_as_deep_as_they_go()
    {
        using var h = await WatcherHarness.StartAsync();

        Directory.CreateDirectory(h.InRoot("a", "b", "c"));
        var events = await h.SettleAsync();

        var a = Assert.Single(events, e => e.Name == "a");
        Assert.Equal((WatcherChange.CreatedOrMovedTo, true, h.RootId), (a.Change, a.IsDirectory, a.ParentId));
        Assert.Equal(4, h.Watcher.WatchedDirectoryCount);

        File.WriteAllText(h.InRoot("a", "b", "c", "f.txt"), "x");
        events = await h.SettleAsync();

        var created = Assert.Single(events, e => e.Change == WatcherChange.CreatedOrMovedTo);
        Assert.Equal(TestFolder.IdOf(h.InRoot("a", "b", "c")), created.ParentId);
        Assert.Equal("a/b/c/f.txt", created.Path);
    }

    [Fact]
    public async Task A_folder_tree_moved_in_is_reported_once_and_watched_inside()
    {
        using var h = await WatcherHarness.StartAsync(x =>
        {
            Directory.CreateDirectory(x.InOutside("album", "2024", "raw"));
            File.WriteAllText(x.InOutside("album", "2024", "raw", "1.jpg"), "x");
        });

        Directory.Move(h.InOutside("album"), h.InRoot("album"));
        var arrived = Assert.Single(await h.SettleAsync());

        Assert.Equal((WatcherChange.CreatedOrMovedTo, true, "album"), (arrived.Change, arrived.IsDirectory, arrived.Name));
        Assert.Equal(TestFolder.IdOf(h.InRoot("album")), arrived.Id);
        Assert.Equal(4, h.Watcher.WatchedDirectoryCount);

        File.Delete(h.InRoot("album", "2024", "raw", "1.jpg"));
        var deleted = Assert.Single(await h.SettleAsync());
        Assert.Equal(WatcherChange.DeletedOrMovedFrom, deleted.Change);
        Assert.Equal(TestFolder.IdOf(h.InRoot("album", "2024", "raw")), deleted.ParentId);
    }

    [Fact]
    public async Task A_folder_moved_out_is_reported_gone_and_no_longer_watched()
    {
        using var h = await WatcherHarness.StartAsync(x =>
        {
            Directory.CreateDirectory(x.InRoot("keep"));
            Directory.CreateDirectory(x.InRoot("leaving", "sub"));
            File.WriteAllText(x.InRoot("leaving", "sub", "f.txt"), "x");
        });
        var id = TestFolder.IdOf(h.InRoot("leaving"));
        Assert.Equal(4, h.Watcher.WatchedDirectoryCount);

        Directory.Move(h.InRoot("leaving"), h.InOutside("left"));
        var gone = Assert.Single(await h.SettleAsync());

        Assert.Equal(new WatcherEvent(WatcherChange.DeletedOrMovedFrom, id, h.RootId, "leaving", IsDirectory: true, Path: "leaving"), gone);
        Assert.Equal(2, h.Watcher.WatchedDirectoryCount);

        File.WriteAllText(h.InOutside("left", "sub", "f.txt"), "changed outside");
        File.WriteAllText(h.InOutside("left", "sub", "new.txt"), "x");
        Assert.Empty(await h.SettleAsync());
    }

    [Fact]
    public async Task Changes_inside_a_renamed_folder_are_reported_under_its_new_name()
    {
        using var h = await WatcherHarness.StartAsync(x =>
        {
            Directory.CreateDirectory(x.InRoot("before", "sub"));
            File.WriteAllText(x.InRoot("before", "sub", "f.txt"), "x");
        });
        var folderId = TestFolder.IdOf(h.InRoot("before"));
        var subId = TestFolder.IdOf(h.InRoot("before", "sub"));

        Directory.Move(h.InRoot("before"), h.InRoot("after"));
        File.AppendAllText(h.InRoot("after", "sub", "f.txt"), "y");
        var events = await h.SettleAsync();

        Assert.Equal((WatcherChange.Moved, folderId, "after", "before"), (events[0].Change, events[0].Id, events[0].Path, events[0].OldPath));
        Assert.True(events[0].IsDirectory);
        Assert.All(events.Skip(1), e => Assert.Equal((WatcherChange.Changed, subId, "after/sub/f.txt"), (e.Change, e.ParentId, e.Path)));
        Assert.True(events.Count >= 2);
    }

    [Fact]
    public async Task Removing_a_folder_tree_reports_every_file_and_folder_in_it()
    {
        using var h = await WatcherHarness.StartAsync(x =>
        {
            Directory.CreateDirectory(x.InRoot("t", "u"));
            File.WriteAllText(x.InRoot("t", "1"), "x");
            File.WriteAllText(x.InRoot("t", "u", "2"), "x");
        });
        var ids = new[] { h.InRoot("t"), h.InRoot("t", "u"), h.InRoot("t", "1"), h.InRoot("t", "u", "2") }.Select(TestFolder.IdOf).ToHashSet();

        Directory.Delete(h.InRoot("t"), recursive: true);
        var events = await h.SettleAsync();

        Assert.All(events, e => Assert.Equal(WatcherChange.DeletedOrMovedFrom, e.Change));
        Assert.Equal(ids, events.Select(e => e.Id).ToHashSet());
        Assert.Equal(2, events.Count(e => e.IsDirectory));
        Assert.Equal(1, h.Watcher.WatchedDirectoryCount);
    }

    [Fact]
    public async Task Symbolic_links_are_neither_reported_nor_followed()
    {
        using var h = await WatcherHarness.StartAsync(x =>
        {
            Directory.CreateDirectory(x.InOutside("target"));
            File.CreateSymbolicLink(x.InRoot("existing-link"), x.InOutside("target"));
        });
        Assert.Equal(1, h.Watcher.WatchedDirectoryCount);

        File.CreateSymbolicLink(h.InRoot("link-to-folder"), h.InOutside("target"));
        File.CreateSymbolicLink(h.InRoot("link-to-nothing"), "/nonexistent");
        File.WriteAllText(h.InOutside("target", "f.txt"), "x");

        Assert.Empty(await h.SettleAsync());
        Assert.Equal(1, h.Watcher.WatchedDirectoryCount);
    }

    [Fact]
    public async Task A_file_created_and_removed_at_once_does_not_leave_a_false_report()
    {
        using var h = await WatcherHarness.StartAsync();

        for (var i = 0; i < 200; i++)
        {
            File.WriteAllText(h.InRoot($"tmp{i}"), "x");
            File.Delete(h.InRoot($"tmp{i}"));
        }

        var events = await h.SettleAsync();

        // Each file may or may not have been seen while it existed, but whatever was reported as
        // appearing must be reported as gone afterwards.
        var alive = new HashSet<long>();
        foreach (var e in events)
        {
            if (e.Change == WatcherChange.DeletedOrMovedFrom)
            {
                alive.Remove(e.Id);
            }
            else
            {
                alive.Add(e.Id);
            }
        }

        Assert.Empty(alive);
    }

    [Fact]
    public async Task A_flood_of_changes_is_either_reported_in_full_or_answered_with_a_rescan()
    {
        using var h = await WatcherHarness.StartAsync();
        Directory.CreateDirectory(h.InRoot("flood"));
        await h.SettleAsync();

        const int count = 40_000;
        Parallel.For(0, count, i => File.WriteAllBytes(h.InRoot("flood", $"f{i}"), []));
        var events = await h.SettleAsync();

        var skipped = events.Any(e => e.Change == WatcherChange.Skipped);
        var created = events.Where(e => e.Change == WatcherChange.CreatedOrMovedTo).Select(e => e.Id).Distinct().Count();
        Assert.True(skipped || created == count, $"{created} of {count} files reported and no rescan requested");

        // Either way the watcher must be in step again afterwards.
        File.Delete(h.InRoot("flood", "f123"));
        Directory.CreateDirectory(h.InRoot("flood", "later"));
        File.WriteAllText(h.InRoot("flood", "later", "x"), "x");
        events = await h.SettleAsync();

        Assert.Contains(events, e => e.Change == WatcherChange.DeletedOrMovedFrom && e.Name == "f123");
        Assert.Contains(events, e => e.Change == WatcherChange.CreatedOrMovedTo && e.Name == "later" && e.IsDirectory);
    }

    [Fact]
    public async Task Renaming_the_watched_folder_itself_is_reported_as_the_root_being_gone()
    {
        using var h = await WatcherHarness.StartAsync();
        var rootId = h.RootId;

        Directory.Move(h.Root, h.Root + "-renamed");
        var events = await h.SettleAsync(maxMilliseconds: 15_000);

        var gone = Assert.Single(events);
        Assert.Equal((WatcherChange.DeletedOrMovedFrom, rootId, true), (gone.Change, gone.Id, gone.IsDirectory));
    }

    [Fact]
    public async Task Renaming_a_folder_above_the_watched_one_is_noticed_within_seconds()
    {
        var folder = new TestFolder();
        try
        {
            Directory.CreateDirectory(folder.Combine("parent", "root"));
            var events = new List<WatcherEvent>();
            using var watcher = new DirectoryTreeWatcher(
                folder.Combine("parent", "root"),
                batch =>
                {
                    lock (events)
                    {
                        events.AddRange(batch);
                    }
                },
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

            watcher.Start();
            await watcher.Ready.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            Directory.Move(folder.Combine("parent"), folder.Combine("parent-renamed"));

            var start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(15))
            {
                lock (events)
                {
                    if (events.Any(e => e.Change == WatcherChange.DeletedOrMovedFrom && e.IsDirectory))
                    {
                        return;
                    }
                }

                await Task.Delay(100, TestContext.Current.CancellationToken);
            }

            Assert.Fail("the watcher did not notice that its folder is no longer at its path");
        }
        finally
        {
            folder.Dispose();
        }
    }

    [Fact]
    public async Task Stopping_is_quick_and_nothing_is_reported_afterwards()
    {
        using var h = await WatcherHarness.StartAsync(x =>
        {
            for (var i = 0; i < 50; i++)
            {
                Directory.CreateDirectory(x.InRoot($"d{i}", "sub"));
            }
        });

        var start = Stopwatch.GetTimestamp();
        h.Watcher.Stop();
        Assert.True(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(2));

        File.WriteAllText(h.InRoot("d1", "after-stop.txt"), "x");
        Assert.Empty(await h.SettleAsync(quietMilliseconds: 500));
    }

    [Fact]
    public async Task A_name_that_is_not_text_made_while_watching_is_told_of_until_it_is_gone_or_renamed()
    {
        using var folder = new TestFolder();
        var root = Directory.CreateDirectory(folder.Combine("root")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "old letters"));
        var skipped = new DADrive.Sync.Linux.FileSystem.SkippedEntries(root);
        var events = new List<WatcherEvent>();
        using var watcher = new DirectoryTreeWatcher(
            root,
            batch =>
            {
                lock (events)
                {
                    events.AddRange(batch);
                }
            },
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            onUnnamable: skipped.NamesChanged);
        watcher.Start();
        await watcher.Ready.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.Null(skipped.Describe());

        // The engine is told nothing of such a file (its names cannot hold the name), so no listing would count it.
        Shell("touch \"$1/old letters/$(printf 'caf\\351.txt')\"", root);
        await SaysAsync("A name here is not valid text (UTF-8), so it is not synced: it is in old letters.");
        Shell("touch \"$1/$(printf 'na\\357ve')\"", root);
        await SaysAsync("2 names here are not valid text (UTF-8), so they are not synced; one is at the top of this folder.");
        lock (events)
        {
            Assert.DoesNotContain(events, e => e.Change is WatcherChange.CreatedOrMovedTo);
        }

        // Given a name that is text, it is a file like any other from then on; removed, it is no longer told of.
        Shell("mv \"$1/$(printf 'na\\357ve')\" \"$1/naive\"", root);
        await SaysAsync("A name here is not valid text (UTF-8), so it is not synced: it is in old letters.");
        lock (events)
        {
            Assert.Contains(events, e => e.Change is WatcherChange.CreatedOrMovedTo && e.Name == "naive");
        }

        Shell("rm \"$1/old letters/$(printf 'caf\\351.txt')\"", root);
        await SaysAsync(null);

        async Task SaysAsync(string? wanted)
        {
            var start = Stopwatch.GetTimestamp();
            while (skipped.Describe() != wanted)
            {
                Assert.True(Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(15), $"still said: {skipped.Describe() ?? "nothing"}");
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
        }

        static void Shell(string command, string argument)
        {
            using var process = Programs.Start("bash", ["-c", command, "_", argument]);
            Assert.True(process.WaitForExit(5000));
            Assert.Equal(0, process.ExitCode);
        }
    }

    /// <summary>Gives a file the mark a download carries while it is in progress.</summary>
    private static void MarkAsDownload(string path)
    {
        using var file = new SafeFd(DADrive.Sync.Linux.Interop.Libc.OpenAt(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, path, DADrive.Sync.Linux.Interop.Libc.O_RDONLY, 0));
        Assert.True(StaleTemporaries.Mark(file));
    }

    [Fact]
    public async Task Unfinished_downloads_left_by_an_earlier_run_are_removed_at_the_start_and_nothing_else_is()
    {
        using var folder = new TestFolder();
        var root = Directory.CreateDirectory(folder.Combine("root")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "Films", "2024"));
        string In(params string[] parts) => Path.Combine([root, .. parts]);

        // Left by a run that was killed in the middle of two downloads (seen on a real account), named as the engine
        // names them, and as this file layer does for a name the engine's would make too long.
        // Each carries the mark a download is given when its file is made.
        File.WriteAllText(In(".~holiday.mkv-Temp-23jnjt.tmp"), "half of it");
        File.WriteAllText(In("Films", "2024", ".~dadrive-Temp-0123456789ab.tmp"), "half of another");
        MarkAsDownload(In(".~holiday.mkv-Temp-23jnjt.tmp"));
        MarkAsDownload(In("Films", "2024", ".~dadrive-Temp-0123456789ab.tmp"));

        // Not such a file, however like one it looks: a folder, a file with a second name, other names.
        Directory.CreateDirectory(In(".~folder-Temp-abc123.tmp"));
        File.WriteAllText(In("Films", ".~two names-Temp-abc123.tmp"), "kept");
        MarkAsDownload(In("Films", ".~two names-Temp-abc123.tmp"));
        TestFolder.HardLink(In("Films", ".~two names-Temp-abc123.tmp"), In("Films", "second name.txt"));
        string[] others = ["~holiday.mkv-Temp-23jnjt.tmp", ".~holiday.mkv-Temp-23jnjt.tmp.bak", ".~holiday.mkv-temp-23jnjt.tmp", ".~holiday.mkv-Temp-23.tmp", ".~lock.report.odt#", "holiday.mkv", ".~-Temp-toolongasuffix1.tmp"];
        foreach (var name in others)
        {
            File.WriteAllText(In(name), "kept");
            MarkAsDownload(In(name));
        }

        // And, above all, not the user's own file, left under a download's name by a run that was killed in the moment
        // a download had changed places with it and it had not reached the Trash yet: named as a download, one name,
        // old. It carries no mark, and it is the only copy of what the user had.
        File.WriteAllText(In("Films", ".~thesis.odt-Temp-k3j2h1.tmp"), "the user's own version, never synced");

        var began = DateTime.UtcNow;

        // What this run is downloading: written after it began.
        await Task.Delay(100, TestContext.Current.CancellationToken);
        File.WriteAllText(In("Films", ".~being downloaded.mkv-Temp-zz99zz.tmp"), "this run's own");
        MarkAsDownload(In("Films", ".~being downloaded.mkv-Temp-zz99zz.tmp"));

        using var watcher = new DirectoryTreeWatcher(root, _ => { }, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, staleTemporariesBefore: began);
        watcher.Start();
        await watcher.Ready.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.False(File.Exists(In(".~holiday.mkv-Temp-23jnjt.tmp")));
        Assert.False(File.Exists(In("Films", "2024", ".~dadrive-Temp-0123456789ab.tmp")));
        Assert.True(Directory.Exists(In(".~folder-Temp-abc123.tmp")));
        Assert.Equal("kept", File.ReadAllText(In("Films", "second name.txt")));
        Assert.True(File.Exists(In("Films", ".~two names-Temp-abc123.tmp")));
        Assert.All(others, name => Assert.True(File.Exists(In(name)), name));
        Assert.Equal("this run's own", File.ReadAllText(In("Films", ".~being downloaded.mkv-Temp-zz99zz.tmp")));
        Assert.Equal("the user's own version, never synced", File.ReadAllText(In("Films", ".~thesis.odt-Temp-k3j2h1.tmp")));

        // Without a time to go by (a watcher not started for a sync folder's run), nothing is removed.
        File.WriteAllText(In(".~holiday.mkv-Temp-23jnjt.tmp"), "half of it");
        MarkAsDownload(In(".~holiday.mkv-Temp-23jnjt.tmp"));
        File.SetLastWriteTimeUtc(In(".~holiday.mkv-Temp-23jnjt.tmp"), began.AddHours(-1));
        watcher.Stop();
        using var plain = new DirectoryTreeWatcher(root, _ => { }, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        plain.Start();
        await plain.Ready.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.True(File.Exists(In(".~holiday.mkv-Temp-23jnjt.tmp")));
    }

    [Fact]
    public void A_folder_that_does_not_exist_cannot_be_watched()
    {
        using var folder = new TestFolder();
        using var watcher = new DirectoryTreeWatcher(folder.Combine("missing"), _ => { }, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        var exception = Assert.Throws<DADrive.Sync.Linux.FileSystem.LinuxIoException>(watcher.Start);
        Assert.Equal(2, exception.Errno);
    }
}
