// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Configuration;
using DADrive.Ipc;
using DADrive.Sync.Linux.FileSystem;
using DADrive.Sync.Safety;

namespace DADrive.Core.Tests;

/// <summary>
/// What DA Drive holds for the user's answer (removals, damaged files, Drive items) is never let through by a restart or
/// a change of settings.
/// </summary>
public sealed class SafetyStateTests : IDisposable
{
    // What is held is saved a twentieth of a second after a change here, not a second: this harness's own setting.
    private readonly ProtonDriveHarness _drive = new() { Options = options => options with { SafetySaveDelay = TimeSpan.FromMilliseconds(50) } };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _drive.Dispose();
    }

    [Fact]
    public async Task Held_removals_stay_held_through_a_settings_save_and_a_restart()
    {
        await using (var service = await _drive.StartServiceAsync())
        {
            var settings = service.GetState().Settings;
            await service.UpdateSettingsAsync(settings with { MassRemovalThreshold = 3 }, Ct);

            for (var i = 0; i < 5; i++)
            {
                await LocalRemoval(service.Gate, i);
            }

            Assert.Equal(2, Assert.Single(service.GetState().HeldMassRemovals).Items);

            // Saving any setting, even one that has nothing to do with removals, lets nothing through.
            await service.UpdateSettingsAsync(service.GetState().Settings with { DetailedLog = true }, Ct);
            Assert.Equal(2, Assert.Single(service.GetState().HeldMassRemovals).Items);
            Assert.NotNull(await LocalRemoval(service.Gate, 3));
        }

        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            // Held as before, with nothing asked again; the engine asking again gets the same answer, and so does anything new.
            var held = Assert.Single(service.GetState().HeldMassRemovals);
            Assert.Equal((nameof(RemovalDirection.ToLocal), 2), (held.Direction, held.Items));
            Assert.NotNull(await LocalRemoval(service.Gate, 4));
            Assert.NotNull(await LocalRemoval(service.Gate, 99));

            // Raising the threshold does not let them through either; the user's answer does.
            await service.UpdateSettingsAsync(service.GetState().Settings with { MassRemovalThreshold = 1000 }, Ct);
            Assert.NotNull(await LocalRemoval(service.Gate, 4));
            service.ConfirmMassRemoval(nameof(RemovalDirection.ToLocal), Folder, 3);
            Assert.Null(await LocalRemoval(service.Gate, 4));
        }

        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            Assert.Empty(service.GetState().HeldMassRemovals);
        }
    }

    [Fact]
    public async Task A_held_folder_removal_is_still_asked_about_after_a_restart()
    {
        await using (var service = await _drive.StartServiceAsync())
        {
            Assert.NotNull(await RemoteFolderRemoval(service.Gate, "folder-1", "Projects"));
            Assert.Equal("Projects", Assert.Single(service.GetState().HeldFolderRemovals).Name);
        }

        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            Assert.Equal("Projects", Assert.Single(service.GetState().HeldFolderRemovals).Name);
            service.ConfirmFolderRemoval("folder-1");
        }

        // The answer is kept until it is used.
        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            Assert.Empty(service.GetState().HeldFolderRemovals);
            Assert.Null(await RemoteFolderRemoval(service.Gate, "folder-1", "Projects"));
        }
    }

    [Fact]
    public async Task A_record_that_cannot_be_read_is_set_aside_and_every_removal_waits_for_the_user()
    {
        int folder;
        await using (var service = await _drive.StartServiceAsync())
        {
            var remote = await service.CreateDriveFolderAsync(service.DriveRoot(), "Sync", Ct);
            folder = (await service.AddFolderAsync(Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName, remote, "Sync", Ct)).Id;
            await service.SetFolderPausedAsync(folder, true, Ct);
        }

        await File.WriteAllTextAsync(_drive.Paths.SafetyFile, "{ \"Removals\": { cut short", Ct);

        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            // Kept for looking at, not overwritten.
            var aside = Assert.Single(Directory.GetFiles(_drive.Paths.DataDirectory, "safety.json.damaged-*"));
            Assert.Equal("{ \"Removals\": { cut short", await File.ReadAllTextAsync(aside, Ct));

            // What was held before is not known, so even a single removal in the sync folder waits, in either direction.
            Assert.NotNull(await LocalRemoval(service.Gate, 1, folder));
            Assert.NotNull(await RemoteFolderRemoval(service.Gate, "file-1", "f", isFolder: false, folder));
            Assert.Equal(2, service.GetState().HeldMassRemovals.Count);
        }

        // Until the user answers, a restart changes nothing.
        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            Assert.NotNull(await LocalRemoval(service.Gate, 2, folder));
            service.ConfirmMassRemoval(nameof(RemovalDirection.ToLocal), folder, 2);
            Assert.Null(await LocalRemoval(service.Gate, 2, folder));
            Assert.NotNull(await RemoteFolderRemoval(service.Gate, "file-1", "f", isFolder: false, folder));
        }
    }

    [Fact]
    public async Task Signing_out_forgets_what_was_held()
    {
        await using (var service = await _drive.StartServiceAsync())
        {
            await service.UpdateSettingsAsync(service.GetState().Settings with { MassRemovalThreshold = 1 }, Ct);
            await LocalRemoval(service.Gate, 1);
            await LocalRemoval(service.Gate, 2);
            Assert.NotNull(await RemoteFolderRemoval(service.Gate, "folder-1", "Projects"));
            Assert.NotEmpty(service.GetState().HeldMassRemovals);

            await service.SignOutAsync(forgetSetUp: true, Ct);

            Assert.Empty(service.GetState().HeldMassRemovals);
            Assert.Empty(service.GetState().HeldFolderRemovals);
        }

        await using (var service = await _drive.StartServiceAsync())
        {
            Assert.Empty(service.GetState().HeldMassRemovals);
            Assert.Empty(service.GetState().HeldFolderRemovals);
        }
    }

    [Fact]
    public async Task A_sync_folder_found_on_another_file_system_is_not_synced()
    {
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        string remote;
        await using (var service = await _drive.StartServiceAsync())
        {
            remote = await service.CreateDriveFolderAsync(service.DriveRoot(), "Sync", Ct);
            var folder = await service.AddFolderAsync(local, remote, "Sync", Ct);
            await service.SetFolderPausedAsync(folder.Id, true, Ct);
        }

        // Recorded with the file system it is on.
        var folders = Configuration.JsonFile.Read<SyncFolderList>(_drive.Paths.FoldersFile)!;
        var recorded = Assert.Single(folders.Folders);
        Assert.True(LinuxRootInspector.TryIdentify(local, out var now));
        Assert.Equal((now.FolderId, now.FileSystemId), (recorded.LocalFolderId, recorded.LocalFileSystemId));

        // As if another disk were mounted in its place, with a top folder of the same ID, holding a file.
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "notes.txt"), "on the other disk");
        Configuration.JsonFile.Write(_drive.Paths.FoldersFile, folders with
        {
            Folders = [recorded with { Paused = false, LocalFileSystemId = recorded.LocalFileSystemId ^ 1 }],
        });

        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Problem is not null, "the folder refused");
            var shown = service.GetState().Folders.Single();
            Assert.Contains("not the folder that was set up", shown.Problem, StringComparison.Ordinal);
            Assert.Null(service.ContentRecordsOf(shown.Id));

            // Nothing synced either way.
            await Task.Delay(TimeSpan.FromSeconds(3), Ct);
            Assert.Empty(await service.ListDriveAsync(remote, Ct));
        }
    }

    [Fact]
    public async Task A_sync_folder_whose_own_record_is_damaged_is_not_synced_and_says_what_to_do()
    {
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        string remote;
        int id;
        await using (var service = await _drive.StartServiceAsync())
        {
            remote = await service.CreateDriveFolderAsync(service.DriveRoot(), "Sync", Ct);
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "paper.txt"), "paper");
            id = (await service.AddFolderAsync(local, remote, "Sync", Ct)).Id;
            await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == 1 && service.GetState().Status == OverallStatus.UpToDate, "the file up");
        }

        // The engine's databases cut short, as a full disk or a power cut can leave them. Seen on a real account:
        // the card said "Syncing could not start for this folder." and no more.
        var databases = Directory.GetFiles(Path.Combine(_drive.Paths.EngineStateDirectory, id.ToString(System.Globalization.CultureInfo.InvariantCulture)), "*.sqlite");
        Assert.NotEmpty(databases);
        foreach (var database in databases)
        {
            using var stream = new FileStream(database, FileMode.Open, FileAccess.Write);
            stream.SetLength(Math.Min(stream.Length, 1000));
        }

        foreach (var beside in Directory.GetFiles(Path.GetDirectoryName(databases[0])!, "*.sqlite-*"))
        {
            File.Delete(beside);
        }

        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Problem is not null, "the folder saying why it is not synced");
            var shown = service.GetState().Folders.Single();
            Assert.Equal(FolderStatus.Failed, shown.Status);
            Assert.Contains("own record of what is synced in this folder is damaged", shown.Problem, StringComparison.Ordinal);
            Assert.Contains("take it off the list and add it again", shown.Problem, StringComparison.Ordinal);

            // Nothing is touched on either side.
            Assert.Equal(["paper.txt"], Directory.GetFiles(local).Select(Path.GetFileName));
            Assert.Equal(["paper.txt"], (await service.ListDriveAsync(remote, Ct)).Select(i => i.Name));
        }
    }

    /// <summary>
    /// Third review, S45: an engine that failed to start while its folder was in place was not tried again until the
    /// folder was paused and resumed, or DA Drive restarted. It is now tried again by itself.
    /// </summary>
    [Fact]
    public async Task A_sync_folder_whose_engine_could_not_start_is_started_again_by_itself()
    {
        Assert.SkipWhen(Environment.UserName == "root", "root reads every file");
        using var drive = new ProtonDriveHarness { Options = options => options with { StartAgainAfter = TimeSpan.FromMilliseconds(500) } };
        var local = Directory.CreateDirectory(drive.Folder.Combine("Sync here")).FullName;
        string remote;
        int id;
        await using (var service = await drive.StartServiceAsync())
        {
            remote = await service.CreateDriveFolderAsync(service.DriveRoot(), "Sync", Ct);
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "paper.txt"), "paper");
            id = (await service.AddFolderAsync(local, remote, "Sync", Ct)).Id;
            await drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == 1 && service.GetState().Status == OverallStatus.UpToDate, "the file up");
        }

        // The engine's own records cannot be opened for now.
        var state = Path.Combine(drive.Paths.EngineStateDirectory, id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        File.SetUnixFileMode(state, UnixFileMode.None);
        try
        {
            await using var service = await drive.StartServiceAsync(signIn: false);
            await drive.WaitUntilAsync(() => service.GetState().Folders.Single().Status == FolderStatus.Failed, () => $"the start failed ({service.GetState().Folders.Single()})");

            File.SetUnixFileMode(state, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "later.txt"), "later");
            await drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == 2, () => $"started again by itself ({service.GetState().Folders.Single()})");
        }
        finally
        {
            File.SetUnixFileMode(state, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task A_folder_list_that_cannot_be_read_is_set_aside_and_said_and_its_numbers_are_not_given_out_again()
    {
        int first;
        await using (var service = await _drive.StartServiceAsync())
        {
            var remote = await service.CreateDriveFolderAsync(service.DriveRoot(), "Sync", Ct);
            first = (await service.AddFolderAsync(Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName, remote, "Sync", Ct)).Id;
        }

        await File.WriteAllTextAsync(_drive.Paths.FoldersFile, "{ \"NextId\": 2, \"Folders\": [ cut short", Ct);

        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            var state = service.GetState();
            Assert.Empty(state.Folders);
            Assert.Contains("The list of sync folders was damaged, so nothing is synced.", state.Problem, StringComparison.Ordinal);
            var aside = Assert.Single(Directory.GetFiles(_drive.Paths.ConfigDirectory, "folders.json.damaged-*"));
            Assert.Contains(Path.GetFileName(aside), state.Problem, StringComparison.Ordinal);

            // Added again: under a new number, as the old one's records are still there; the notice has been acted on.
            var remote = await service.CreateDriveFolderAsync(service.DriveRoot(), "Again", Ct);
            var again = await service.AddFolderAsync(Directory.CreateDirectory(_drive.Folder.Combine("Again here")).FullName, remote, "Again", Ct);
            Assert.NotEqual(first, again.Id);
            Assert.DoesNotContain("was damaged", service.GetState().Problem ?? string.Empty, StringComparison.Ordinal);
            Assert.Equal("{ \"NextId\": 2, \"Folders\": [ cut short", await File.ReadAllTextAsync(aside, Ct));
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    public async Task A_folder_list_that_reads_but_is_not_a_list_is_taken_as_damaged(string written)
    {
        await (await _drive.StartServiceAsync()).DisposeAsync();
        await File.WriteAllTextAsync(_drive.Paths.FoldersFile, written, Ct);

        await using var service = await _drive.StartServiceAsync(signIn: false);
        Assert.Contains("The list of sync folders was damaged", service.GetState().Problem, StringComparison.Ordinal);
        Assert.Single(Directory.GetFiles(_drive.Paths.ConfigDirectory, "folders.json.damaged-*"));
    }

    [Theory]
    [InlineData("missing mount")]
    [InlineData("wrong store")]
    [InlineData("duplicate")]
    [InlineData("wrong list")]
    [InlineData("null entry")]
    public async Task Invalid_on_demand_records_are_set_aside_before_any_folder_is_used(string damage)
    {
        await (await _drive.StartServiceAsync()).DisposeAsync();
        var folder = new SyncFolder(1, _drive.Paths.OnDemandStoreOf(1), 42, "remote", "Sync", Paused: true, MountPath: _drive.Folder.Combine("Shown"));
        var path = _drive.Paths.OnDemandFoldersFile;
        if (damage == "wrong list")
        {
            path = _drive.Paths.FoldersFile;
            JsonFile.Write(path, new SyncFolderList(2, [folder]));
        }
        else
        {
            SyncFolder[] records = damage switch
            {
                "missing mount" => [folder with { MountPath = null }],
                "wrong store" => [folder with { LocalPath = _drive.Folder.Combine("ordinary", "folder") }],
                "duplicate" => [folder, folder],
                _ => [null!],
            };
            JsonFile.Write(path, new OnDemandFolderList(records));
        }

        var original = await File.ReadAllTextAsync(path, Ct);
        await using var service = await _drive.StartServiceAsync(signIn: false);
        Assert.Empty(service.GetState().Folders);
        Assert.Contains("damaged", service.GetState().Problem, StringComparison.Ordinal);
        var aside = Assert.Single(Directory.GetFiles(_drive.Paths.ConfigDirectory, Path.GetFileName(path) + ".damaged-*"));
        Assert.Equal(original, await File.ReadAllTextAsync(aside, Ct));
    }

    [Fact]
    public async Task A_folder_list_the_disk_will_not_give_is_left_as_it_is_and_never_written_over()
    {
        Assert.SkipWhen(Environment.UserName == "root", "root reads every file");
        await using (var service = await _drive.StartServiceAsync())
        {
            var remote = await service.CreateDriveFolderAsync(service.DriveRoot(), "Sync", Ct);
            await service.AddFolderAsync(Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName, remote, "Sync", Ct);
        }

        var kept = await File.ReadAllTextAsync(_drive.Paths.FoldersFile, Ct);
        File.SetUnixFileMode(_drive.Paths.FoldersFile, UnixFileMode.None);
        try
        {
            await using var service = await _drive.StartServiceAsync(signIn: false, before: s => s.ReadRetryDelay = TimeSpan.FromMilliseconds(10));
            Assert.Empty(service.GetState().Folders);
            Assert.Contains("could not be read from the disk", service.GetState().Problem, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFiles(_drive.Paths.ConfigDirectory, "folders.json.damaged-*"));

            // Adding one would write over it: refused, and the list is as it was.
            var remote = await service.CreateDriveFolderAsync(service.DriveRoot(), "Again", Ct);
            await Assert.ThrowsAsync<ServiceException>(() => service.AddFolderAsync(Directory.CreateDirectory(_drive.Folder.Combine("Again here")).FullName, remote, "Again", Ct));
            File.SetUnixFileMode(_drive.Paths.FoldersFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Assert.Equal(kept, await File.ReadAllTextAsync(_drive.Paths.FoldersFile, Ct));
        }
        finally
        {
            File.SetUnixFileMode(_drive.Paths.FoldersFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /// <summary>
    /// Third review, S45: at a start where the list of sync folders could not be read, no folder is known, and the
    /// damaged files found in them were dropped by the first save of the record, as was the mark to check all their
    /// files again. Both are kept for the start that reads the list.
    /// </summary>
    [Fact]
    public async Task What_was_found_damaged_survives_a_start_that_could_not_read_the_folder_list()
    {
        Assert.SkipWhen(Environment.UserName == "root", "root reads every file");
        int folder;
        await using (var service = await _drive.StartServiceAsync())
        {
            var remote = await service.CreateDriveFolderAsync(service.DriveRoot(), "Sync", Ct);
            folder = (await service.AddFolderAsync(Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName, remote, "Sync", Ct)).Id;
            await service.SetFolderPausedAsync(folder, true, Ct);
        }

        var damaged = new DamagedFileRecord(folder, 42, "Thesis.odt", DADrive.Core.Integrity.IntegrityProblem.ContentChanged, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
        DADrive.Core.Configuration.JsonFile.Write(_drive.Paths.SafetyFile, new SafetyRecord { DamagedFiles = [damaged], RecheckContent = [folder] });
        File.SetUnixFileMode(_drive.Paths.FoldersFile, UnixFileMode.None);
        try
        {
            await using var service = await _drive.StartServiceAsync(signIn: false, before: s => s.ReadRetryDelay = TimeSpan.FromMilliseconds(10));
            Assert.Empty(service.GetState().Folders);

            // Something held: the record is written again.
            var written = File.GetLastWriteTimeUtc(_drive.Paths.SafetyFile);
            service.Gate.HoldAllRemovals([folder]);
            await _drive.WaitUntilAsync(() => File.GetLastWriteTimeUtc(_drive.Paths.SafetyFile) != written, "the record written again");
        }
        finally
        {
            File.SetUnixFileMode(_drive.Paths.FoldersFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        var kept = DADrive.Core.Configuration.JsonFile.Read<SafetyRecord>(_drive.Paths.SafetyFile)!;
        Assert.Equal([damaged], kept.DamagedFiles);
        Assert.Equal([folder], kept.RecheckContent);

        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            Assert.Equal("Thesis.odt", Assert.Single(service.GetState().DamagedFiles!).Path);
        }
    }

    /// <summary>The change journal is a convenience: a damaged one is said, and stops nothing.</summary>
    [Fact]
    public async Task A_journal_whose_key_is_damaged_is_said_and_the_service_starts_and_syncs_all_the_same()
    {
        await using (var service = await _drive.StartServiceAsync())
        {
            await service.UpdateSettingsAsync(service.GetState().Settings with { JournalEnabled = true }, Ct);
        }

        var key = Path.Combine(_drive.Paths.VaultDirectory, DADrive.Sync.Journal.ChangeJournal.KeyName + ".bin");
        Assert.True(File.Exists(key));
        await File.WriteAllBytesAsync(key, [1, 2, 3, 4, 5], Ct);

        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            Assert.Contains("The Drive history could not be opened", service.GetState().Problem, StringComparison.Ordinal);

            var remote = await service.CreateDriveFolderAsync(service.DriveRoot(), "Sync", Ct);
            var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "notes.txt"), "still syncs");
            await service.AddFolderAsync(local, remote, "Sync", Ct);
            await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "notes.txt"), "the file uploaded");

            // Wiped, it starts afresh, and the notice goes.
            await service.WipeJournalAsync(Ct);
            Assert.DoesNotContain("Drive history", service.GetState().Problem ?? string.Empty, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Signing out leaves nothing of the account: the journal's history and key, any download for a restore, and what was
    /// left from earlier.
    /// </summary>
    [Fact]
    public async Task Signing_out_removes_the_journal_its_key_and_any_restore_download()
    {
        await using var service = await _drive.StartServiceAsync();
        await service.UpdateSettingsAsync(service.GetState().Settings with { JournalEnabled = true }, Ct);
        var key = Path.Combine(_drive.Paths.VaultDirectory, DADrive.Sync.Journal.ChangeJournal.KeyName + ".bin");
        var oldKey = await File.ReadAllBytesAsync(key, Ct);
        var history = Path.Combine(_drive.Paths.JournalDirectory, "2026-11-30.seg");
        await File.WriteAllBytesAsync(history, [1, 2, 3], Ct);
        Directory.CreateDirectory(_drive.Paths.RestoreDirectory);
        await File.WriteAllTextAsync(Path.Combine(_drive.Paths.RestoreDirectory, "download"), "plain content", Ct);

        // Left from earlier: a folder list set aside as damaged (paths, Drive names), and the records of the sync
        // folder it listed.
        var aside = _drive.Paths.FoldersFile + ".damaged-20261130T120000Z";
        await File.WriteAllTextAsync(aside, "{ \"Folders\": [ { \"LocalPath\": \"/home/someone/Tax\" ", Ct);
        var orphan = Directory.CreateDirectory(Path.Combine(_drive.Paths.EngineStateDirectory, "7")).FullName;

        await service.SignOutAsync(Ct);

        Assert.False(File.Exists(history));
        Assert.False(Directory.Exists(_drive.Paths.RestoreDirectory));
        Assert.False(File.Exists(aside));
        Assert.False(Directory.Exists(orphan));

        // Still on, it starts afresh for whoever signs in next, under a key of its own.
        var newKey = File.Exists(key) ? await File.ReadAllBytesAsync(key, Ct) : [];
        Assert.NotEqual(oldKey, newKey);
    }

    [Fact]
    public async Task The_journals_history_older_than_its_retention_is_dropped_while_the_service_runs()
    {
        await using (var service = await _drive.StartServiceAsync())
        {
            await service.UpdateSettingsAsync(service.GetState().Settings with { JournalEnabled = true }, Ct);
        }

        // A day long past the 90 days kept.
        var old = Path.Combine(_drive.Paths.JournalDirectory, DateTime.UtcNow.AddDays(-200).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + ".seg");
        await File.WriteAllBytesAsync(old, [], Ct);

        await using (var service = await _drive.StartServiceAsync(signIn: false, before: s => s.JournalPruneDelay = TimeSpan.FromMilliseconds(500)))
        {
            await _drive.WaitUntilAsync(() => !File.Exists(old), "the old day dropped");
        }
    }

    [Fact]
    public async Task Settings_that_cannot_be_read_are_set_aside_and_said_and_the_defaults_used()
    {
        Directory.CreateDirectory(_drive.Paths.ConfigDirectory);
        await File.WriteAllTextAsync(_drive.Paths.SettingsFile, "not settings", Ct);

        await using var service = await _drive.StartServiceAsync();
        var state = service.GetState();
        Assert.Equal(100, state.Settings.MassRemovalThreshold);
        Assert.Contains("Settings could not be read, so the defaults are used.", state.Problem, StringComparison.Ordinal);
        var aside = Assert.Single(Directory.GetFiles(_drive.Paths.ConfigDirectory, "settings.json.damaged-*"));
        Assert.Equal("not settings", await File.ReadAllTextAsync(aside, Ct));

        await service.UpdateSettingsAsync(state.Settings, Ct);
        Assert.DoesNotContain("Settings could not be read", service.GetState().Problem ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Folder_numbers_are_not_given_out_again_after_signing_out()
    {
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot(), "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        var first = (await service.AddFolderAsync(local, remote, "Sync", Ct)).Id;

        await service.SignOutAsync(forgetSetUp: true, Ct);
        await service.BeginSignInAsync();
        await _drive.WaitUntilAsync(() => service.GetState().Account.SignInUrl is not null, "the sign-in link");
        _drive.Proton.SignInInBrowser(service.GetState().Account.SignInUrl!);
        await _drive.WaitUntilAsync(() => service.GetState().Account.SignedIn, "signed in again");
        await _drive.WaitUntilAsync(async () => { try { await service.ListDriveAsync(remote, Ct); return true; } catch (ServiceException) { return false; } }, "the Drive ready");

        Assert.NotEqual(first, (await service.AddFolderAsync(local, remote, "Sync", Ct)).Id);
    }

    [Fact]
    public async Task The_record_is_readable_only_by_the_user()
    {
        await using (var service = await _drive.StartServiceAsync())
        {
            await RemoteFolderRemoval(service.Gate, "folder-1", "Projects");
        }

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_drive.Paths.SafetyFile));
    }

    /// <summary>The sync folder the removals are asked about for, where it does not matter which.</summary>
    private const int Folder = 7;

    private static Task<string?> LocalRemoval(RemovalGate gate, long id, int folder = Folder) =>
        gate.GetLocalRemovalRefusalAsync(folder, id, isFolder: false, (_, _) => Task.FromResult(0), Ct);

    private static Task<string?> RemoteFolderRemoval(RemovalGate gate, string id, string name, bool isFolder = true, int folder = Folder) =>
        gate.GetRemoteRemovalRefusalAsync(folder, id, name, isFolder, (_, _) => Task.FromResult(0), Ct);
}
