// SPDX-License-Identifier: GPL-3.0-or-later

using Microsoft.Extensions.Logging.Abstractions;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Linux.Tests;
using DADrive.Sync.Safety;

namespace DADrive.Sync.EngineTests;

/// <summary>The rules of the gate in front of removals, on their own.</summary>
public sealed class RemovalGateTests : IDisposable
{
    private static readonly RemovalBrakeOptions Brake = new()
    {
        Threshold = 10,
        Window = TimeSpan.FromMinutes(10),
    };

    private readonly TestFolder _folder = new();
    private readonly string _root;
    private readonly ManualTime _time = new();
    private readonly RemovalGate _gate;
    private readonly List<HeldFolderRemoval> _askedAboutFolders = [];
    private readonly List<HeldMassRemoval> _askedAboutMass = [];

    public RemovalGateTests()
    {
        _root = _folder.Combine("sync");
        Directory.CreateDirectory(_root);
        var identity = new SyncRootIdentity(_root, TestFolder.IdOf(_root));

        _gate = new RemovalGate(() => [identity], new LinuxRootInspector(), NullLogger<RemovalGate>.Instance, Brake, _time);
        _gate.FolderRemovalHeld += (_, held) => _askedAboutFolders.Add(held);
        _gate.MassRemovalHeld += (_, held) => _askedAboutMass.Add(held);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task A_file_may_be_removed_from_the_drive_when_the_sync_folder_is_in_place()
    {
        Assert.Null(await RemoteFile("file-1"));
        Assert.Empty(_gate.HeldFolderRemovals);
    }

    [Fact]
    public async Task Nothing_may_be_removed_from_the_drive_while_the_sync_folder_is_gone()
    {
        Directory.Delete(_root);

        Assert.NotNull(await RemoteFile("file-1"));
        Assert.NotNull(await RemoteFolder("folder-1", contents: 0));

        // Not even what the user had already agreed to: the question was asked about another situation.
        _gate.ConfirmRemoval("folder-2");
        Assert.NotNull(await RemoteFolder("folder-2", contents: 0));
    }

    [Fact]
    public async Task Nothing_may_be_removed_from_the_drive_while_another_folder_sits_at_the_sync_folders_path()
    {
        // An unmounted disk: the path exists, as an empty folder that is not the sync folder.
        Directory.Move(_root, _root + "-real");
        Directory.CreateDirectory(_root);

        Assert.NotNull(await RemoteFile("file-1"));

        Directory.Delete(_root);
        Directory.Move(_root + "-real", _root);

        Assert.Null(await RemoteFile("file-1"));
    }

    [Fact]
    public async Task A_folder_removal_nobody_saw_is_held_and_the_user_is_asked_once()
    {
        Assert.NotNull(await RemoteFolder("folder-1", contents: 0, name: "docs"));
        Assert.NotNull(await RemoteFolder("folder-1", contents: 0, name: "docs"));

        var held = Assert.Single(_gate.HeldFolderRemovals);
        Assert.Equal(("folder-1", "docs"), (held.RemoteFolderId, held.Name));
        Assert.Equal([held], _askedAboutFolders);
    }

    [Fact]
    public async Task A_folder_removal_goes_ahead_once_the_user_confirms_it_however_large()
    {
        Assert.NotNull(await RemoteFolder("folder-1", contents: 5000));

        _gate.ConfirmRemoval("folder-1");

        Assert.Null(await RemoteFolder("folder-1", contents: 5000));
        Assert.Empty(_gate.HeldFolderRemovals);
        Assert.Empty(_gate.HeldMassRemovals);
    }

    [Fact]
    public async Task A_held_folder_the_engine_stops_asking_to_remove_goes_from_view_and_is_forgotten_after_a_day_of_it_running()
    {
        Assert.NotNull(await RemoteFolder("folder-1", contents: 3));

        // Restored from the Trash, as the banner says: the engine no longer asks.
        Run(TimeSpan.FromMinutes(16));
        Assert.Empty(_gate.HeldFolderRemovals);
        Assert.Single(_gate.Export().HeldFolders);

        Run(TimeSpan.FromHours(25), folders: [2]);
        Assert.Single(_gate.Export().HeldFolders);

        Run(TimeSpan.FromHours(25));
        Assert.Empty(_gate.Export().HeldFolders);
    }

    [Fact]
    public async Task An_answer_for_a_folder_that_is_not_held_is_not_kept()
    {
        // A banner left from before: no answer is given in advance.
        Assert.False(_gate.ConfirmRemoval("folder-1"));
        Assert.False(_gate.DeclineFolderRemoval("folder-1"));

        Assert.NotNull(await RemoteFolder("folder-1", contents: 3));
        Assert.Single(_gate.HeldFolderRemovals);
    }

    [Fact]
    public async Task Keep_it_on_the_drive_keeps_a_held_folder_without_asking_until_asked_again()
    {
        Assert.NotNull(await RemoteFolder("folder-1", contents: 3));
        Assert.True(_gate.DeclineFolderRemoval("folder-1"));

        Assert.NotNull(await RemoteFolder("folder-1", contents: 3));
        Assert.Empty(_gate.HeldFolderRemovals);
        Assert.Equal(1, _gate.DeclinedRemovals[1]);

        Assert.Equal(1, _gate.AskAgain(1));
        Assert.Single(_gate.HeldFolderRemovals);
    }

    [Fact]
    public async Task A_sync_folder_taken_off_the_list_takes_its_held_folders_with_it()
    {
        Assert.NotNull(await RemoteFolder("folder-1", contents: 3));

        _gate.ForgetFolder(1);

        Assert.Empty(_gate.Export().HeldFolders);
    }

    [Fact]
    public async Task A_small_folder_removal_that_was_seen_happening_is_not_held()
    {
        _gate.RecordWitnessedRemoval("folder-1");

        Assert.Null(await RemoteFolder("folder-1", contents: 3));
        Assert.NotNull(await RemoteFolder("folder-2", contents: 3));
        Assert.Equal(["folder-2"], _gate.HeldFolderRemovals.Select(h => h.RemoteFolderId));
    }

    [Fact]
    public async Task A_folder_seen_being_removed_before_its_Drive_folder_was_known_is_not_held_and_that_answers_once()
    {
        // The sync folder's engine saw "build" go from the folder synced with parent-1 while the Drive was still
        // making its folder: it says so when asked, by place and name, once.
        var seen = new HashSet<(string?, string)> { ("parent-1", "build") };
        _gate.SetLateWitness(1, (parent, name) => seen.Remove((parent, name)));

        Assert.Null(await _gate.GetRemoteRemovalRefusalAsync(1, "folder-1", "build", isFolder: true, (_, _) => Task.FromResult(3), Ct, "parent-1"));
        Assert.Empty(_gate.HeldFolderRemovals);

        // Another folder of that name there, one of another name, one elsewhere, and one in another sync folder: held.
        Assert.NotNull(await _gate.GetRemoteRemovalRefusalAsync(1, "folder-2", "build", isFolder: true, (_, _) => Task.FromResult(3), Ct, "parent-1"));
        seen.Add(("parent-1", "build"));
        Assert.NotNull(await _gate.GetRemoteRemovalRefusalAsync(1, "folder-3", "src", isFolder: true, (_, _) => Task.FromResult(3), Ct, "parent-1"));
        Assert.NotNull(await _gate.GetRemoteRemovalRefusalAsync(1, "folder-4", "build", isFolder: true, (_, _) => Task.FromResult(3), Ct, "parent-2"));
        Assert.NotNull(await _gate.GetRemoteRemovalRefusalAsync(2, "folder-5", "build", isFolder: true, (_, _) => Task.FromResult(3), Ct, "parent-1"));
        Assert.Equal(["folder-2", "folder-3", "folder-4", "folder-5"], _gate.HeldFolderRemovals.Select(h => h.RemoteFolderId).Order());
        Assert.Single(seen);

        // A sync folder taken off the list no longer answers.
        _gate.ForgetFolder(1);
        Assert.NotNull(await _gate.GetRemoteRemovalRefusalAsync(1, "folder-6", "build", isFolder: true, (_, _) => Task.FromResult(3), Ct, "parent-1"));
    }

    [Fact]
    public async Task Removals_up_to_the_threshold_go_ahead_and_the_next_one_engages_the_brake()
    {
        for (var i = 0; i < 10; i++)
        {
            Assert.Null(await RemoteFile($"file-{i}"));
        }

        Assert.NotNull(await RemoteFile("file-10"));
        Assert.NotNull(await RemoteFile("file-11"));

        var held = Assert.Single(_gate.HeldMassRemovals);
        Assert.Equal((RemovalDirection.ToDrive, 2, 2), (held.Direction, held.ItemsHeld, held.FilesHeld));
        Assert.Single(_askedAboutMass);
    }

    [Fact]
    public async Task The_engine_asking_again_about_the_same_item_is_not_counted_twice()
    {
        for (var round = 0; round < 5; round++)
        {
            for (var i = 0; i < 10; i++)
            {
                Assert.Null(await RemoteFile($"file-{i}"));
            }
        }

        Assert.Empty(_gate.HeldMassRemovals);
    }

    /// <summary>
    /// Third review, S45: a removal let through stayed let through for the day, however much its folder had grown
    /// meanwhile. The engine's tries of one that did not go through are let through again for an hour; after that it
    /// is weighed again, as it is now, and counted once.
    /// </summary>
    [Fact]
    public async Task A_removal_let_through_is_weighed_again_when_asked_for_much_later()
    {
        _gate.RecordWitnessedRemoval("folder-1");
        Assert.Null(await RemoteFolder("folder-1", contents: 4));

        _time.Advance(TimeSpan.FromMinutes(30));
        Assert.Null(await RemoteFolder("folder-1", contents: 400));

        // Much later, the same folder is asked for again, and by then holds far more: weighed, and held.
        _time.Advance(TimeSpan.FromHours(2));
        Assert.NotNull(await RemoteFolder("folder-1", contents: 400));
        Assert.Single(_gate.HeldMassRemovals);
    }

    [Fact]
    public async Task A_folder_counts_with_everything_in_it()
    {
        _gate.RecordWitnessedRemoval("folder-1");
        _gate.RecordWitnessedRemoval("folder-2");

        Assert.Null(await RemoteFolder("folder-1", contents: 5));
        Assert.NotNull(await RemoteFolder("folder-2", contents: 5));

        Assert.Equal(6, Assert.Single(_gate.HeldMassRemovals).FilesHeld);
    }

    [Fact]
    public async Task A_single_folder_with_more_than_the_threshold_engages_the_brake_even_when_seen_being_removed()
    {
        _gate.RecordWitnessedRemoval("folder-1");

        Assert.NotNull(await RemoteFolder("folder-1", contents: 5000));

        var held = Assert.Single(_gate.HeldMassRemovals);

        // Counting stops just past the threshold: there is no need to list all five thousand.
        Assert.Equal(Brake.Threshold + 2, held.FilesHeld);
    }

    [Fact]
    public async Task Going_ahead_lets_through_what_was_shown_and_counting_starts_afresh()
    {
        for (var i = 0; i < 12; i++)
        {
            await RemoteFile($"file-{i}");
        }

        Assert.Equal(2, Confirm(RemovalDirection.ToDrive));

        Assert.Null(await RemoteFile("file-10"));
        Assert.Null(await RemoteFile("file-11"));

        // What comes after is not let through without end: ten more go, and the next is asked about again.
        for (var i = 12; i < 22; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(10));
            Assert.Null(await RemoteFile($"file-{i}"));
        }

        Assert.NotNull(await RemoteFile("file-22"));
        Assert.Equal(2, _askedAboutMass.Count);
    }

    [Fact]
    public async Task Going_ahead_lets_through_no_more_than_was_shown()
    {
        for (var i = 0; i < 12; i++)
        {
            await RemoteFile($"file-{i}");
        }

        var shown = Assert.Single(_gate.HeldMassRemovals);

        // More is held while the user reads.
        _time.Advance(TimeSpan.FromSeconds(30));
        for (var i = 12; i < 40; i++)
        {
            Assert.NotNull(await RemoteFile($"file-{i}"));
        }

        Assert.Equal(2, _gate.ConfirmMassRemoval(RemovalDirection.ToDrive, shown.FolderId, shown.ItemsHeld));
        Assert.Null(await RemoteFile("file-10"));
        Assert.Null(await RemoteFile("file-11"));
        Assert.NotNull(await RemoteFile("file-12"));
        Assert.Equal(28, Assert.Single(_gate.HeldMassRemovals).ItemsHeld);
    }

    /// <summary>
    /// Sync-failure review of 6 December, item 184: the answer let through a number of removals, those held longest
    /// first. One held earlier and asked for again while the question was open went in place of the one shown: a
    /// folder of hundreds for a file. The answer now names exactly what was shown.
    /// </summary>
    [Fact]
    public async Task An_answer_is_for_exactly_the_removals_shown_and_for_none_if_what_is_held_changed_meanwhile()
    {
        for (var i = 0; i < 40; i++)
        {
            await RemoteFile($"file-{i}");
        }

        // Paused for longer than a held removal is shown; resumed, the engine asks again for one.
        Run(TimeSpan.FromMinutes(20), folders: []);
        Assert.NotNull(await RemoteFile("file-12"));
        var shown = Assert.Single(_gate.HeldMassRemovals);
        Assert.Equal(1, shown.ItemsHeld);

        // While the question is open, one held longer is asked for again. Neither answer does anything now.
        Assert.NotNull(await RemoteFile("file-10"));
        Assert.Equal(0, _gate.ConfirmMassRemoval(RemovalDirection.ToDrive, shown.FolderId, shown.ItemsHeld, shown.Shown));
        Assert.Equal(0, _gate.DeclineMassRemoval(RemovalDirection.ToDrive, shown.FolderId, shown.ItemsHeld, shown.Shown));
        Assert.NotNull(await RemoteFile("file-10"));
        Assert.NotNull(await RemoteFile("file-12"));

        // Asked again, with both shown: the answer is for both, and only them.
        var again = Assert.Single(_gate.HeldMassRemovals);
        Assert.Equal(2, again.ItemsHeld);
        Assert.NotEqual(shown.Shown, again.Shown);
        Assert.Equal(2, _gate.ConfirmMassRemoval(RemovalDirection.ToDrive, again.FolderId, again.ItemsHeld, again.Shown));
        Assert.Null(await RemoteFile("file-10"));
        Assert.Null(await RemoteFile("file-12"));
        Assert.NotNull(await RemoteFile("file-11"));
    }

    [Fact]
    public async Task A_go_ahead_with_nothing_held_does_nothing()
    {
        // A double click, or a window showing something already answered: nothing is approved in advance.
        Assert.Equal(0, _gate.ConfirmMassRemoval(RemovalDirection.ToDrive, 1, 100));

        for (var i = 0; i < 10; i++)
        {
            Assert.Null(await RemoteFile($"file-{i}"));
        }

        Assert.NotNull(await RemoteFile("file-10"));
    }

    [Fact]
    public async Task Every_removal_held_is_weighed_so_that_the_count_shown_is_what_would_go()
    {
        for (var i = 0; i < 11; i++)
        {
            await RemoteFile($"file-{i}");
        }

        // Held after the brake engaged: a folder of fifty, counted as itself and up to the threshold plus one inside.
        _gate.RecordWitnessedRemoval("folder-1");
        Assert.NotNull(await RemoteFolder("folder-1", contents: 50));

        var held = Assert.Single(_gate.HeldMassRemovals);
        Assert.Equal((2, 1 + (1 + Brake.Threshold + 1)), (held.ItemsHeld, held.FilesHeld));
    }

    [Fact]
    public async Task Held_removals_the_engine_stops_asking_for_are_no_longer_shown_and_are_forgotten_after_a_day_of_it_running()
    {
        for (var i = 0; i < 12; i++)
        {
            await RemoteFile($"file-{i}");
        }

        Assert.Single(_gate.HeldMassRemovals);

        // The user put the files back, so the engine no longer asks.
        Run(TimeSpan.FromMinutes(16));
        Assert.Empty(_gate.HeldMassRemovals);

        // Asked for again, it is still held, and shown again.
        Assert.NotNull(await RemoteFile("file-10"));
        Assert.Equal(1, Assert.Single(_gate.HeldMassRemovals).ItemsHeld);

        // Not asked for in a day of the engine running, it is forgotten: asked for later, it counts as any new removal.
        Run(TimeSpan.FromHours(25));
        Assert.Null(await RemoteFile("file-10"));
        Assert.Empty(_gate.HeldMassRemovals);
    }

    [Fact]
    public async Task A_held_removal_does_not_lapse_while_the_folders_engine_is_not_running()
    {
        await EngageAsync();

        // Paused on seeing the question, or signed out, or the service stopped: only other folders' engines run.
        Run(TimeSpan.FromDays(3), folders: [2]);

        Assert.NotNull(await RemoteFile("file-10"));
        Assert.Equal(1, Assert.Single(_gate.HeldMassRemovals).ItemsHeld);
    }

    [Fact]
    public async Task Go_ahead_after_a_pause_lets_through_what_is_shown_again_and_keeps_the_rest_held()
    {
        // Thirty held.
        await EngageAsync();
        for (var i = 11; i < 40; i++)
        {
            Assert.NotNull(await RemoteFile($"file-{i}"));
        }

        Assert.Equal(30, Assert.Single(_gate.HeldMassRemovals).ItemsHeld);

        // The folder is paused for longer than a held removal is shown, then resumed: the engine has asked again for
        // three so far when the user answers the question that shows those three.
        Run(TimeSpan.FromMinutes(20), folders: []);
        for (var i = 10; i < 13; i++)
        {
            Assert.NotNull(await RemoteFile($"file-{i}"));
        }

        Assert.Equal(3, Assert.Single(_gate.HeldMassRemovals).ItemsHeld);
        Assert.Equal(3, Confirm(RemovalDirection.ToDrive));

        // Those three go. The other twenty-seven were not shown, so the answer was not for them: asked for again, each
        // is still held, and the user is asked about them.
        for (var i = 10; i < 13; i++)
        {
            Assert.Null(await RemoteFile($"file-{i}"));
        }

        for (var i = 13; i < 40; i++)
        {
            Assert.NotNull(await RemoteFile($"file-{i}"));
        }

        Assert.Equal(27, Assert.Single(_gate.HeldMassRemovals).ItemsHeld);

        // After a restart too: nothing has been asked for again yet when the first question is answered.
        var restarted = NewGate();
        restarted.Restore(RoundTrip(_gate.Export()));
        _time.Advance(TimeSpan.FromHours(2));
        Assert.NotNull(await restarted.GetRemoteRemovalRefusalAsync(1, "file-13", "f", isFolder: false, (_, _) => Task.FromResult(0), Ct));
        Assert.Equal(1, restarted.ConfirmMassRemoval(RemovalDirection.ToDrive, 1, 1));
        Assert.NotNull(await restarted.GetRemoteRemovalRefusalAsync(1, "file-14", "f", isFolder: false, (_, _) => Task.FromResult(0), Ct));
    }

    [Fact]
    public async Task Held_removals_the_engine_had_time_to_ask_for_and_did_not_still_go_with_the_answer()
    {
        await EngageAsync();
        Assert.NotNull(await RemoteFile("file-11"));

        // The user put file-11 back: the engine, running all along, asks only for file-10 from then on.
        Run(TimeSpan.FromMinutes(16));
        Assert.NotNull(await RemoteFile("file-10"));
        Assert.Equal(1, Confirm(RemovalDirection.ToDrive));

        // Nothing is left held, so the next removals are counted afresh.
        Assert.Empty(_gate.HeldMassRemovals);
        Assert.Null(await RemoteFile("file-11"));
    }

    [Fact]
    public async Task A_held_removal_does_not_lapse_while_another_sync_folder_is_missing()
    {
        var disks = new Disks();
        var gate = new RemovalGate(() => [new SyncRootIdentity(_root, TestFolder.IdOf(_root))], disks, NullLogger<RemovalGate>.Instance, Brake, _time);
        Task<string?> Ask(string id, bool isFolder = false) =>
            gate.GetRemoteRemovalRefusalAsync(1, id, id, isFolder, (_, _) => Task.FromResult(0), Ct);

        for (var i = 0; i < 10; i++)
        {
            Assert.Null(await Ask($"file-{i}"));
        }

        Assert.NotNull(await Ask("file-10"));
        Assert.NotNull(await Ask("folder-1", isFolder: true));
        Assert.Single(gate.HeldMassRemovals);
        Assert.Single(gate.HeldFolderRemovals);

        // A sync folder's disk is unplugged for more than a day. The engine runs and goes on asking; it is refused for
        // the missing folder, before the brake is reached.
        disks.InPlace = false;
        gate.CountRunningTime([1]);
        for (var hour = 0; hour < 26; hour++)
        {
            for (var minute = 0; minute < 60; minute++)
            {
                _time.Advance(TimeSpan.FromMinutes(1));
                gate.CountRunningTime([1]);
            }

            Assert.Contains("missing", await Ask("file-10"), StringComparison.Ordinal);
            Assert.Contains("missing", await Ask("folder-1", isFolder: true), StringComparison.Ordinal);
        }

        // The disk is back: what was held is held still, not counted afresh and let through unasked.
        disks.InPlace = true;
        Assert.Contains("until the user", await Ask("file-10"), StringComparison.Ordinal);
        Assert.Contains("until the user", await Ask("folder-1", isFolder: true), StringComparison.Ordinal);
        Assert.Equal(1, Assert.Single(gate.HeldMassRemovals).ItemsHeld);
        Assert.Single(gate.HeldFolderRemovals);
    }

    [Fact]
    public async Task A_held_removal_does_not_lapse_while_the_computer_sleeps()
    {
        await EngageAsync();
        _gate.CountRunningTime([1]);

        // Asleep for a weekend, the engine "running" all along.
        _time.Advance(TimeSpan.FromDays(3));
        _gate.CountRunningTime([1]);

        Assert.NotNull(await RemoteFile("file-10"));
    }

    [Fact]
    public async Task A_held_removal_survives_a_restart_however_long_the_service_was_stopped()
    {
        await EngageAsync();

        // Held for more than a day of running, asked for all along; the last of those asks was never saved on its own.
        for (var hour = 0; hour < 25; hour++)
        {
            Run(TimeSpan.FromHours(1));
            Assert.NotNull(await RemoteFile("file-10"));
        }

        var saved = RoundTrip(_gate.Export());
        _time.Advance(TimeSpan.FromDays(3));
        var restarted = NewGate();
        restarted.Restore(saved);
        restarted.CountRunningTime([1]);
        _time.Advance(TimeSpan.FromMinutes(1));
        restarted.CountRunningTime([1]);

        Assert.NotNull(await restarted.GetRemoteRemovalRefusalAsync(1, "file-10", "f", isFolder: false, (_, _) => Task.FromResult(0), Ct));
        Assert.Equal(1, Assert.Single(restarted.HeldMassRemovals).ItemsHeld);
    }

    [Fact]
    public async Task Keep_them_keeps_what_was_shown_held_without_asking_and_ask_again_asks()
    {
        await EngageAsync();
        Assert.NotNull(await RemoteFile("file-11"));
        var shown = Assert.Single(_gate.HeldMassRemovals);

        Assert.Equal(2, _gate.DeclineMassRemoval(RemovalDirection.ToDrive, 1, shown.ItemsHeld));
        Assert.Empty(_gate.HeldMassRemovals);
        Assert.Equal(2, _gate.DeclinedRemovals[1]);

        // Still refused when asked for, and not asked about; kept across a restart.
        Assert.NotNull(await RemoteFile("file-10"));
        Assert.Empty(_gate.HeldMassRemovals);
        var restarted = NewGate();
        restarted.Restore(RoundTrip(_gate.Export()));
        Assert.NotNull(await restarted.GetRemoteRemovalRefusalAsync(1, "file-10", "f", isFolder: false, (_, _) => Task.FromResult(0), Ct));
        Assert.Empty(restarted.HeldMassRemovals);

        // Another removal while the window is still full is a question of its own.
        Assert.NotNull(await RemoteFile("file-12"));
        Assert.Equal(1, Assert.Single(_gate.HeldMassRemovals).ItemsHeld);

        // Asked about again: all of them.
        Assert.Equal(2, _gate.AskAgain(1));
        Assert.NotNull(await RemoteFile("file-10"));
        Assert.NotNull(await RemoteFile("file-11"));
        Assert.Equal(3, Assert.Single(_gate.HeldMassRemovals).ItemsHeld);
        Assert.Empty(_gate.DeclinedRemovals);
        Assert.Equal(3, Confirm(RemovalDirection.ToDrive));
    }

    [Fact]
    public async Task Each_sync_folder_has_its_own_brake_and_its_own_answer()
    {
        for (var i = 0; i < 11; i++)
        {
            await RemoteFile($"file-{i}");
        }

        Assert.Equal(1, Assert.Single(_gate.HeldMassRemovals).FolderId);

        // Another sync folder is counted on its own.
        for (var i = 0; i < 11; i++)
        {
            var refusal = await _gate.GetRemoteRemovalRefusalAsync(2, $"other-{i}", "o", isFolder: false, (_, _) => Task.FromResult(0), Ct);
            Assert.Equal(i < 10, refusal is null);
        }

        Assert.Equal([1, 2], _gate.HeldMassRemovals.Select(h => h.FolderId).Order());

        // An answer for one folder lets nothing through in another.
        Assert.Equal(0, _gate.ConfirmMassRemoval(RemovalDirection.ToDrive, 3, 100));
        Assert.Equal(1, _gate.ConfirmMassRemoval(RemovalDirection.ToDrive, 1, 1));
        Assert.Equal(2, Assert.Single(_gate.HeldMassRemovals).FolderId);
        Assert.NotNull(await _gate.GetRemoteRemovalRefusalAsync(2, "other-10", "o", isFolder: false, (_, _) => Task.FromResult(0), Ct));
    }

    [Fact]
    public async Task Removals_spread_over_more_than_the_window_do_not_engage_the_brake_below_the_daily_limit()
    {
        for (var i = 0; i < 100; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(2));
            Assert.Null(await RemoteFile($"file-{i}"));
        }

        Assert.Empty(_askedAboutMass);
    }

    [Fact]
    public async Task Removals_spread_out_still_stop_at_ten_times_the_limit_in_a_day()
    {
        // Under the limit in every window, but not without end: a hundred (ten times ten) in a day, then a question.
        for (var i = 0; i < 100; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(11));
            Assert.Null(await RemoteFile($"file-{i}"));
        }

        _time.Advance(TimeSpan.FromMinutes(11));
        Assert.NotNull(await RemoteFile("file-100"));
        Assert.Single(_askedAboutMass);

        // A day on, counting starts again.
        Confirm(RemovalDirection.ToDrive);
        _time.Advance(TimeSpan.FromHours(25));
        Assert.Null(await RemoteFile("file-101"));
    }

    [Fact]
    public async Task The_two_directions_are_braked_separately()
    {
        for (var i = 0; i < 11; i++)
        {
            await LocalFile(i);
        }

        Assert.Equal(RemovalDirection.ToLocal, Assert.Single(_gate.HeldMassRemovals).Direction);
        Assert.Null(await RemoteFile("file-1"));

        Confirm(RemovalDirection.ToLocal);
        Assert.Null(await LocalFile(10));
        Assert.Empty(_gate.HeldMassRemovals);
    }

    [Fact]
    public async Task A_folder_whose_contents_cannot_be_counted_is_not_removed_now()
    {
        _gate.RecordWitnessedRemoval("folder-1");

        var refusal = await _gate.GetRemoteRemovalRefusalAsync(1, "folder-1", "f", isFolder: true, (_, _) => throw new IOException("offline"), Ct);

        Assert.NotNull(refusal);
        Assert.Empty(_gate.HeldMassRemovals);
        Assert.Null(await RemoteFolder("folder-1", contents: 1));
    }

    [Fact]
    public async Task What_is_held_and_what_went_through_are_taken_up_again_by_a_new_gate()
    {
        for (var i = 0; i < 12; i++)
        {
            await RemoteFile($"file-{i}");
        }

        Assert.NotNull(await RemoteFolder("folder-1", contents: 0, name: "docs"));
        var saved = RoundTrip(_gate.Export());

        // As after a restart: a new gate, given what the old one kept.
        var restarted = NewGate();
        restarted.Restore(saved);

        var held = Assert.Single(restarted.HeldMassRemovals);
        Assert.Equal((RemovalDirection.ToDrive, 2, 2), (held.Direction, held.ItemsHeld, held.FilesHeld));
        Assert.Equal(["folder-1"], restarted.HeldFolderRemovals.Select(h => h.RemoteFolderId));
        Assert.NotNull(await restarted.GetRemoteRemovalRefusalAsync(1, "file-10", "file-10", isFolder: false, (_, _) => Task.FromResult(0), Ct));
        Assert.NotNull(await restarted.GetRemoteRemovalRefusalAsync(1, "file-99", "file-99", isFolder: false, (_, _) => Task.FromResult(0), Ct));

        // What went through before still counts: a new gate in the same window holds what is past the threshold.
        var fresh = NewGate();
        for (var i = 0; i < 8; i++)
        {
            await fresh.GetRemoteRemovalRefusalAsync(1, $"file-{i}", "f", isFolder: false, (_, _) => Task.FromResult(0), Ct);
        }

        var again = NewGate();
        again.Restore(RoundTrip(fresh.Export()));
        Assert.Null(await again.GetRemoteRemovalRefusalAsync(1, "file-8", "f", isFolder: false, (_, _) => Task.FromResult(0), Ct));
        Assert.Null(await again.GetRemoteRemovalRefusalAsync(1, "file-9", "f", isFolder: false, (_, _) => Task.FromResult(0), Ct));
        Assert.NotNull(await again.GetRemoteRemovalRefusalAsync(1, "file-10", "f", isFolder: false, (_, _) => Task.FromResult(0), Ct));
    }

    [Fact]
    public async Task Changing_the_settings_never_lets_anything_through()
    {
        for (var i = 0; i < 12; i++)
        {
            await RemoteFile($"file-{i}");
        }

        _gate.SetBrakeOptions(Brake);
        _gate.SetBrakeOptions(Brake with { Threshold = 1000 });

        Assert.Equal(2, Assert.Single(_gate.HeldMassRemovals).ItemsHeld);
        Assert.NotNull(await RemoteFile("file-10"));
        Assert.NotNull(await RemoteFile("file-12"));

        // Once the user lets them go ahead, the new threshold applies.
        Confirm(RemovalDirection.ToDrive);
        Assert.Null(await RemoteFile("file-10"));
        Assert.Empty(_gate.HeldMassRemovals);
    }

    [Fact]
    public async Task A_confirmed_folder_is_used_up_once_removed_and_an_unused_answer_lapses()
    {
        Assert.NotNull(await RemoteFolder("folder-1", contents: 5));
        Assert.NotNull(await RemoteFolder("folder-2", contents: 5));
        _gate.ConfirmRemoval("folder-1");
        _gate.ConfirmRemoval("folder-2");

        // The engine may ask more than once before the removal is done; the answer stands until it is.
        Assert.Null(await RemoteFolder("folder-1", contents: 5));
        Assert.Null(await RemoteFolder("folder-1", contents: 5));
        _gate.RecordRemoved("folder-1");

        // The same folder found missing again later is asked about again.
        Assert.NotNull(await RemoteFolder("folder-1", contents: 5));

        // An answer not used within a day lapses.
        _time.Advance(TimeSpan.FromHours(25));
        Assert.NotNull(await RemoteFolder("folder-1", contents: 5));
        Assert.NotNull(await RemoteFolder("folder-2", contents: 5));
        Assert.Equal(["folder-1", "folder-2"], _gate.HeldFolderRemovals.Select(h => h.RemoteFolderId).Order());
    }

    [Fact]
    public async Task Holding_everything_holds_even_one_removal_until_the_user_answers()
    {
        _gate.HoldAllRemovals([1]);

        Assert.NotNull(await RemoteFile("file-1"));
        Assert.NotNull(await LocalFile(1));
        Assert.Equal(2, _gate.HeldMassRemovals.Count);
        Assert.Equal(2, _askedAboutMass.Count);

        // Kept across a restart until answered.
        var restarted = NewGate();
        restarted.Restore(RoundTrip(_gate.Export()));
        Assert.NotNull(await restarted.GetRemoteRemovalRefusalAsync(1, "file-2", "f", isFolder: false, (_, _) => Task.FromResult(0), Ct));

        Confirm(RemovalDirection.ToDrive);
        Assert.Null(await RemoteFile("file-1"));
        Assert.NotNull(await LocalFile(1));
    }

    /// <summary>
    /// Review of 2e7d00a, finding 5: every removal held (what was held before is not known), a removal let through within
    /// the hour before, and tried again by the engine, went through on that old yes. It is held with the rest.
    /// </summary>
    [Fact]
    public async Task Holding_everything_holds_a_removal_let_through_within_the_hour_too()
    {
        Assert.Null(await RemoteFile("file-1"));
        Assert.Null(await LocalFile(1));

        var restarted = NewGate();
        restarted.Restore(RoundTrip(_gate.Export()));
        restarted.HoldAllRemovals([1]);

        Assert.NotNull(await restarted.GetRemoteRemovalRefusalAsync(1, "file-1", "f", isFolder: false, (_, _) => Task.FromResult(0), Ct));
        Assert.NotNull(await restarted.GetLocalRemovalRefusalAsync(1, 1, isFolder: false, (_, _) => Task.FromResult(0), Ct));
    }

    /// <summary>
    /// Review of c844157, finding 5: the user's "keep them" ended holding everything, and the engine's next try at a
    /// removal let through within the hour before went through on that old yes. It stays held, and so after a restart.
    /// </summary>
    [Fact]
    public async Task Keep_them_after_everything_was_held_is_not_outweighed_by_a_yes_from_before()
    {
        Assert.Null(await RemoteFile("file-1"));
        Assert.Null(await LocalFile(1));

        var restarted = NewGate();
        restarted.Restore(RoundTrip(_gate.Export()));
        restarted.HoldAllRemovals([1]);
        Assert.NotNull(await restarted.GetRemoteRemovalRefusalAsync(1, "file-1", "f", isFolder: false, (_, _) => Task.FromResult(0), Ct));
        Assert.NotNull(await restarted.GetLocalRemovalRefusalAsync(1, 1, isFolder: false, (_, _) => Task.FromResult(0), Ct));

        Assert.Equal(1, restarted.DeclineMassRemoval(RemovalDirection.ToDrive, 1, int.MaxValue));
        Assert.Equal(1, restarted.DeclineMassRemoval(RemovalDirection.ToLocal, 1, int.MaxValue));
        Assert.NotNull(await restarted.GetRemoteRemovalRefusalAsync(1, "file-1", "f", isFolder: false, (_, _) => Task.FromResult(0), Ct));
        Assert.NotNull(await restarted.GetLocalRemovalRefusalAsync(1, 1, isFolder: false, (_, _) => Task.FromResult(0), Ct));

        var again = NewGate();
        again.Restore(RoundTrip(restarted.Export()));
        Assert.NotNull(await again.GetRemoteRemovalRefusalAsync(1, "file-1", "f", isFolder: false, (_, _) => Task.FromResult(0), Ct));
        Assert.NotNull(await again.GetLocalRemovalRefusalAsync(1, 1, isFolder: false, (_, _) => Task.FromResult(0), Ct));
    }

    [Fact]
    public async Task Only_a_change_is_announced_for_saving()
    {
        var changes = 0;
        _gate.StateChanged += (_, _) => changes++;

        Assert.Null(await RemoteFile("file-1"));
        Assert.Equal(1, changes);

        // Asked again about what already went through: nothing new to keep.
        Assert.Null(await RemoteFile("file-1"));
        Assert.Equal(1, changes);

        Assert.NotNull(await RemoteFolder("folder-1", contents: 0));
        Assert.Equal(2, changes);
        _gate.ConfirmRemoval("folder-1");
        Assert.Equal(3, changes);
    }

    [Fact]
    public void A_folder_with_the_right_id_on_another_file_system_is_not_the_folder_that_was_set_up()
    {
        // The top folder of every ext4 file system has the same ID, as has that of every btrfs subvolume: another disk
        // mounted at the same place, or a snapshot rolled back to, would pass on the ID alone.
        Assert.True(LinuxRootInspector.TryIdentify(_root, out var identity));
        Assert.Equal(TestFolder.IdOf(_root), identity.FolderId);
        Assert.NotEqual(0UL, identity.FileSystemId);

        var inspector = new LinuxRootInspector();
        Assert.True(inspector.IsInPlace(identity));
        Assert.False(inspector.IsInPlace(identity with { FileSystemId = identity.FileSystemId ^ 1 }));

        // Recorded before file systems were: the ID alone decides.
        Assert.True(inspector.IsInPlace(identity with { FileSystemId = 0 }));
    }

    [Fact]
    public void The_local_contents_counter_counts_at_any_depth_and_stops_at_the_cap()
    {
        var tree = _folder.Combine("tree");
        Directory.CreateDirectory(Path.Combine(tree, "a", "b"));
        for (var i = 0; i < 5; i++)
        {
            File.WriteAllText(Path.Combine(tree, "a", "b", $"{i}"), "x");
        }

        File.CreateSymbolicLink(Path.Combine(tree, "link"), "/etc");

        Assert.Equal(7, LocalTreeCounter.Count(tree, 100, Ct));
        Assert.Equal(3, LocalTreeCounter.Count(tree, 3, Ct));
    }

    /// <summary>Ten removals go through and the eleventh ("file-10") is held: the brake is engaged in sync folder 1.</summary>
    private async Task EngageAsync()
    {
        for (var i = 0; i < 10; i++)
        {
            Assert.Null(await RemoteFile($"file-{i}"));
        }

        Assert.NotNull(await RemoteFile("file-10"));
        Assert.Single(_gate.HeldMassRemovals);
    }

    /// <summary>Time passes with these sync folders' engines running (sync folder 1's unless said), counted every minute.</summary>
    private void Run(TimeSpan time, int[]? folders = null)
    {
        _gate.CountRunningTime(folders ?? [1]);
        for (var passed = TimeSpan.Zero; passed < time; passed += TimeSpan.FromMinutes(1))
        {
            _time.Advance(TimeSpan.FromMinutes(1));
            _gate.CountRunningTime(folders ?? [1]);
        }
    }

    /// <summary>The user's "go ahead" for what is held in one direction, as the app sends it: as many as it shows.</summary>
    private int Confirm(RemovalDirection direction)
    {
        var held = _gate.HeldMassRemovals.Single(h => h.Direction == direction);

        return _gate.ConfirmMassRemoval(direction, held.FolderId, held.ItemsHeld);
    }

    /// <summary>Through JSON and back, as the service keeps it.</summary>
    private static RemovalGateState RoundTrip(RemovalGateState state) =>
        System.Text.Json.JsonSerializer.Deserialize<RemovalGateState>(System.Text.Json.JsonSerializer.Serialize(state))!;

    private RemovalGate NewGate() =>
        new(() => [new SyncRootIdentity(_root, TestFolder.IdOf(_root))], new LinuxRootInspector(), NullLogger<RemovalGate>.Instance, Brake, _time);

    private Task<string?> RemoteFile(string id) =>
        _gate.GetRemoteRemovalRefusalAsync(1, id, id, isFolder: false, (_, _) => Task.FromResult(0), Ct);

    private Task<string?> RemoteFolder(string id, int contents, string? name = null) =>
        _gate.GetRemoteRemovalRefusalAsync(1, id, name ?? id, isFolder: true, (cap, _) => Task.FromResult(Math.Min(contents, cap)), Ct);

    private Task<string?> LocalFile(long id) =>
        _gate.GetLocalRemovalRefusalAsync(1, id, isFolder: false, (_, _) => Task.FromResult(0), Ct);

    /// <summary>Whether the sync folders are in place, as the test says.</summary>
    private sealed class Disks : ILocalRootInspector
    {
        public bool InPlace { get; set; } = true;

        public bool IsInPlace(SyncRootIdentity root) => InPlace;
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
