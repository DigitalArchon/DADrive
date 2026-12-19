// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using DADrive.Core.Integrity;
using DADrive.Ipc;
using DADrive.Secrets;
using DADrive.Sync.Linux.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.Core.Tests;

/// <summary>Silent corruption of synced files (docs/integrity-plan.md).</summary>
public sealed class IntegrityTests : IDisposable
{
    // The record of a folder's content is saved a tenth of a second after a change here, not half a minute: this
    // harness's own setting, not one for every test in the process.
    private readonly ProtonDriveHarness _drive = new() { Options = options => options with { ContentRecordsSaveDelay = TimeSpan.FromMilliseconds(100) } };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _drive.Dispose();
    }

    [Fact]
    public async Task Every_synced_file_has_its_content_recorded_and_the_record_survives_a_restart()
    {
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        var here = RandomNumberGenerator.GetBytes(100_000);
        var there = RandomNumberGenerator.GetBytes(120_000);
        int folderId;

        await using (var service = await _drive.StartServiceAsync())
        {
            var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "made here.bin"), here);
            folderId = (await service.AddFolderAsync(local, remote, "Sync", Ct)).Id;

            var source = Path.Combine(Directory.CreateDirectory(_drive.Folder.Combine("elsewhere")).FullName, "made there.bin");
            await ProtonDriveHarness.WriteOldAsync(source, there);
            service.StartUpload(source, remote);

            await _drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "made there.bin")), "the Drive's file downloaded");
            await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "made here.bin"), "the local file uploaded");
            await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

            var records = service.ContentRecordsOf(folderId)!;
            AssertRecorded(records, Path.Combine(local, "made here.bin"), here);
            AssertRecorded(records, Path.Combine(local, "made there.bin"), there);
        }

        // Saved in the vault, encrypted, and with no names in it even once decrypted.
        var vault = await SecretVault.OpenAsync(_drive.Keyring, _drive.Paths.VaultDirectory, NullLogger.Instance, Ct);
        var saved = vault.Read(ContentRecords.ItemName(folderId))!;
        Assert.DoesNotContain("made", Encoding.Latin1.GetString(saved), StringComparison.Ordinal);
        var hash = SHA256.HashData(here);
        Assert.Contains(Chunks(saved), c => c.AsSpan().SequenceEqual(hash));
        Assert.All(Directory.GetFiles(_drive.Paths.VaultDirectory), f => Assert.DoesNotContain(Chunks(File.ReadAllBytes(f)), c => c.AsSpan().SequenceEqual(hash)));

        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            await _drive.WaitUntilAsync(() => service.ContentRecordsOf(folderId) is not null, "the folder's engine started");
            var records = service.ContentRecordsOf(folderId)!;
            AssertRecorded(records, Path.Combine(local, "made here.bin"), here);
            AssertRecorded(records, Path.Combine(local, "made there.bin"), there);
        }
    }

    [Fact]
    public async Task The_next_scheduled_pass_uses_the_mains_rate_chosen_in_settings()
    {
        _drive.Integrity = Quick() with { BytesPerSecond = 10 * 1024 * 1024 };
        var (service, _, _) = await SyncedFolderAsync(("recorded.txt", 4000));
        await using var lifetime = service;
        bool Observed(long rate) => _drive.Log.Lines.Any(line => line.Contains($"Scheduled damage check reading at {rate} bytes per second", StringComparison.Ordinal));
        await _drive.WaitUntilAsync(() => Observed(10 * 1024 * 1024), "the scheduled pass used the standard rate");
        await service.UpdateSettingsAsync(service.GetState().Settings with { FasterDamageCheck = true }, Ct);
        await _drive.WaitUntilAsync(() => Observed(40 * 1024 * 1024), "the next scheduled pass used the faster rate");
    }

    [Fact]
    public async Task Damage_found_while_a_folder_stops_for_the_wipe_keeps_its_checksums()
    {
        // Found by the review of rc.10 (the fix: rc.11) and asked for as a test by the review of rc.12: damage a check
        // found after the question "anything damaged?" and before its folder had stopped lost its record, and Restore
        // from Drive then could not work. Here it is found in that moment, as a check that ends during the stop finds it.
        var (service, local, _) = await SyncedFolderAsync(("recorded.txt", 4000));
        await using var _ = service;
        var id = service.GetState().Folders.Single().Id;
        service.CheckForDamageNow(id);
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single() is { CheckingForDamage: false, DamageCheckRead: 1 }, "the checksum recorded");
        var path = Path.Combine(local, "recorded.txt");
        service.AfterStopForWipe = folder =>
        {
            service.OnDamagedFile(folder, new IntegrityFinding(TestFolder.IdOf(path), "recorded.txt", IntegrityProblem.ContentChanged, DateTime.UtcNow));
            return Task.CompletedTask;
        };

        Assert.Contains("Damage was found while the records were being deleted", (await Assert.ThrowsAsync<ServiceException>(() => service.WipeDamageRecordsAsync(Ct))).Message, StringComparison.Ordinal);

        var vault = await SecretVault.OpenAsync(_drive.Keyring, _drive.Paths.VaultDirectory, NullLogger.Instance, Ct);
        Assert.NotNull(vault.Read(ContentRecords.ItemName(id)));
        Assert.Single(service.GetState().DamagedFiles!);
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single() is { Paused: false, Status: not FolderStatus.Paused }, "the folder syncing again");
    }

    [Fact]
    public async Task The_check_settings_survive_a_restart_and_wiping_starts_a_fresh_baseline()
    {
        var (service, _, _) = await SyncedFolderAsync(("recorded.txt", 4000));
        var id = service.GetState().Folders.Single().Id;
        await using (service)
        {
            await service.UpdateSettingsAsync(service.GetState().Settings with { DamageCheckDays = 7, FasterDamageCheck = true }, Ct);
            service.CheckForDamageNow(id);
            await _drive.WaitUntilAsync(() => service.GetState().Folders.Single() is { CheckingForDamage: false, DamageCheckRead: 1, DamageCheckTotal: 1, DamageCheckedUtc: not null }, "whole pass on the card");
        }
        await using var reopened = await _drive.StartServiceAsync(signIn: false);
        Assert.True(reopened.GetState().Settings.FasterDamageCheck);
        Assert.Equal(7, reopened.GetState().Settings.DamageCheckDays);
        await _drive.WaitUntilAsync(() => reopened.GetState().Folders.Single().DamageCheckRead == 1, "saved pass count");
        await reopened.WipeDamageRecordsAsync(Ct);
        var vault = await SecretVault.OpenAsync(_drive.Keyring, _drive.Paths.VaultDirectory, NullLogger.Instance, Ct);
        Assert.Null(vault.Read(ContentRecords.ItemName(id)));
        Assert.Null(reopened.GetState().Folders.Single().DamageCheckedUtc);
        reopened.CheckForDamageNow(id);
        await _drive.WaitUntilAsync(() => reopened.GetState().Folders.Single().DamageCheckRead == 1, "fresh checksum recorded");
    }

    [Fact]
    public async Task A_file_that_changed_on_disk_without_being_edited_is_reported_and_not_uploaded()
    {
        _drive.Integrity = Quick();
        var (service, local, remote) = await SyncedFolderAsync(("Thesis.odt", 300_000), ("Notes.txt", 2_000));
        await using var _ = service;
        var drive = _drive.Proton.Drive;
        var thesis = Path.Combine(local, "Thesis.odt");
        var versionBefore = DriveFile(remote, "Thesis.odt").ActiveRevisionId;

        // As rot leaves it: one byte different, the same size and the same time.
        var time = File.GetLastWriteTimeUtc(thesis);
        var flipped = (byte)~ReadByteAt(thesis, 150_000);
        using (var file = File.OpenWrite(thesis))
        {
            file.Position = 150_000;
            file.WriteByte(flipped);
        }

        File.SetLastWriteTimeUtc(thesis, time);

        await _drive.WaitUntilAsync(() => service.GetState().DamagedFiles?.Any(d => d.Path == thesis) == true, "the damage reported");
        var state = service.GetState();
        var damaged = Assert.Single(state.DamagedFiles!);
        Assert.Contains("changed while its size and time stayed as they were", damaged.Problem, StringComparison.Ordinal);
        Assert.Equal(OverallStatus.NeedsAttention, state.Status);

        // The Drive keeps the good copy: nothing was uploaded.
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        Assert.Equal(versionBefore, DriveFile(remote, "Thesis.odt").ActiveRevisionId);
        Assert.Single(drive.Find(DriveFile(remote, "Thesis.odt").Id)!.Revisions);
    }

    [Fact]
    public async Task A_file_written_in_place_with_its_old_time_put_back_is_noticed_soon_and_not_at_the_next_monthly_pass()
    {
        // No pass of the check runs in this test: what is found is found because the write was seen.
        _drive.Integrity = new IntegrityCheckOptions { StartDelay = TimeSpan.FromDays(1), WrittenSettle = TimeSpan.FromMilliseconds(300), OnBattery = () => false };
        var (service, local, remote) = await SyncedFolderAsync(("container.hc", 400_000), ("Notes.txt", 2_000));
        await using var _ = service;
        var container = Path.Combine(local, "container.hc");
        var versionBefore = DriveFile(remote, "container.hc").ActiveRevisionId;
        await _drive.WaitUntilAsync(() => service.ContentRecordsOf(service.GetState().Folders.Single().Id)?.Count == 2, "both files recorded");

        // As an encrypted container is changed by default: in place, the same size, and the old time put back.
        var time = File.GetLastWriteTimeUtc(container);
        using (var file = File.OpenWrite(container))
        {
            file.Position = 100_000;
            file.Write(new byte[50_000]);
        }

        File.SetLastWriteTimeUtc(container, time);

        // An ordinary edit beside it is not read for this at all, and syncs as usual.
        await File.AppendAllTextAsync(Path.Combine(local, "Notes.txt"), "one more line", Ct);

        await _drive.WaitUntilAsync(() => service.GetState().DamagedFiles?.Any(d => d.Path == container) == true, "the change that the engine cannot see, said");
        Assert.Single(service.GetState().DamagedFiles!);
        Assert.Equal(versionBefore, DriveFile(remote, "container.hc").ActiveRevisionId);

        // "Keep this version" is the answer for a change that was the user's own: it then goes up as an edit.
        await service.KeepDamagedFileAsync(service.GetState().Folders.Single().Id, container, Ct);
        await _drive.WaitUntilAsync(() => DriveFile(remote, "container.hc").ActiveRevisionId != versionBefore, "the container's new content on the Drive");
        Assert.Empty(service.GetState().DamagedFiles ?? []);
    }

    /// <summary>
    /// Live-readiness review of 16 December: the same change made while the folder was paused (or DA Drive was not
    /// running) was seen by nothing, and stayed unsynced, unsaid, until the next monthly pass. When the folder resumes,
    /// the check looks at what changed meanwhile: it is said, and Keep sends it up.
    /// </summary>
    [Fact]
    public async Task A_file_written_in_place_with_its_old_time_put_back_while_paused_is_noticed_when_the_folder_resumes()
    {
        _drive.Integrity = new IntegrityCheckOptions { StartDelay = TimeSpan.FromDays(1), WrittenSettle = TimeSpan.FromMilliseconds(300), OnBattery = () => false };
        var (service, local, remote) = await SyncedFolderAsync(("container.hc", 400_000), ("Notes.txt", 2_000));
        await using var _ = service;
        var container = Path.Combine(local, "container.hc");
        var versionBefore = DriveFile(remote, "container.hc").ActiveRevisionId;
        var folderId = service.GetState().Folders.Single().Id;
        await _drive.WaitUntilAsync(() => service.ContentRecordsOf(folderId)?.Count == 2, "both files recorded");

        await service.SetFolderPausedAsync(folderId, true, Ct);
        var time = File.GetLastWriteTimeUtc(container);
        using (var file = File.OpenWrite(container))
        {
            file.Position = 100_000;
            file.Write(new byte[50_000]);
        }

        File.SetLastWriteTimeUtc(container, time);
        await service.SetFolderPausedAsync(folderId, false, Ct);

        await _drive.WaitUntilAsync(() => service.GetState().DamagedFiles?.Any(d => d.Path == container) == true, "the change made while paused, said");
        Assert.Single(service.GetState().DamagedFiles!);
        Assert.Equal(versionBefore, DriveFile(remote, "container.hc").ActiveRevisionId);

        await service.KeepDamagedFileAsync(folderId, container, Ct);
        await _drive.WaitUntilAsync(() => DriveFile(remote, "container.hc").ActiveRevisionId != versionBefore, "the container's new content on the Drive");
    }

    [Fact]
    public async Task An_ordinary_edit_is_not_reported_and_syncs_as_usual()
    {
        _drive.Integrity = Quick();
        var (service, local, remote) = await SyncedFolderAsync(("Notes.txt", 2_000));
        await using var _ = service;
        var notes = Path.Combine(local, "Notes.txt");
        var before = DriveFile(remote, "Notes.txt").ActiveRevisionId;

        await ProtonDriveHarness.WriteOldAsync(notes, "rewritten on purpose");
        File.SetLastWriteTimeUtc(notes, DateTime.UtcNow.AddSeconds(-30));

        await _drive.WaitUntilAsync(() => DriveFile(remote, "Notes.txt").ActiveRevisionId != before, "the edit uploaded");
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        Assert.Empty(service.GetState().DamagedFiles ?? []);
    }

    [Fact]
    public async Task Stopping_the_service_stops_a_slow_check_within_seconds()
    {
        // A check reading a large file very slowly: stopping must not wait for it.
        _drive.Integrity = Quick() with { BytesPerSecond = 10_000 };
        var (service, _, _) = await SyncedFolderAsync(("Big.bin", 2_000_000));

        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        var stopping = System.Diagnostics.Stopwatch.StartNew();
        await service.DisposeAsync();

        Assert.InRange(stopping.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Restore_puts_the_Drives_copy_back_into_the_same_file_and_keeps_the_damaged_one_in_the_Trash()
    {
        _drive.Integrity = Quick();
        var (service, local, remote) = await SyncedFolderAsync(("Thesis.odt", 300_000));
        await using var _ = service;
        var thesis = Path.Combine(local, "Thesis.odt");
        var (id, time) = (TestFolder.IdOf(thesis), File.GetLastWriteTimeUtc(thesis));
        var damaged = await DamageAsync(service, thesis);

        var folderId = Assert.Single(service.GetState().Folders).Id;
        Assert.Equal(ActivityStatus.Done, (await RestoreAsync(service, folderId, thesis)).Status);

        Assert.Equal(_contents["Thesis.odt"], await File.ReadAllBytesAsync(thesis, Ct));
        Assert.Equal(id, TestFolder.IdOf(thesis));
        Assert.Equal(time, File.GetLastWriteTimeUtc(thesis));
        Assert.Empty(service.GetState().DamagedFiles ?? []);

        // The damaged copy is in the Trash, recorded as coming from the file's own place.
        var trashed = Assert.Single(Directory.GetFiles(Path.Combine(_drive.TrashPath, "files")));
        Assert.Equal(damaged, await File.ReadAllBytesAsync(trashed, Ct));
        var info = await File.ReadAllTextAsync(Path.Combine(_drive.TrashPath, "info", Path.GetFileName(trashed) + ".trashinfo"), Ct);
        Assert.Contains("Thesis.odt", Uri.UnescapeDataString(info), StringComparison.Ordinal);

        // Afterwards the Drive has the good content, and never had the damaged one. Usually nothing is uploaded at all.
        // On a busy computer the engine can catch the file half-way through being put back (written, its time not yet
        // set back) and take that for an edit: it then uploads the restored content once more, as a second version
        // with the same content. Harmless, so not held against it; what would matter is the damaged content going up.
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        var file = _drive.Proton.Drive.Find(DriveFile(remote, "Thesis.odt").Id)!;
        Assert.InRange(file.Revisions.Count, 1, 2);
        var downloads = Directory.CreateDirectory(_drive.Folder.Combine("downloads")).FullName;
        Assert.Equal(_contents["Thesis.odt"], await DownloadAsync(service, file.Id, downloads));
    }

    [Fact]
    public async Task A_damaged_file_found_before_signing_out_is_restored_after_signing_in_again()
    {
        _drive.Integrity = Quick();
        var (service, local, _) = await SyncedFolderAsync(("Thesis.odt", 300_000));
        await using var _s = service;
        var thesis = Path.Combine(local, "Thesis.odt");
        await DamageAsync(service, thesis);
        var folderId = Assert.Single(service.GetState().Folders).Id;

        // Signed out and in again, the folder kept: the file is still held as damaged, and what it held when it was
        // last synced is still known, so the Drive's copy can be checked against it and put back.
        await service.SignOutAsync(Ct);
        Assert.Single(service.GetState().Folders);
        await service.BeginSignInAsync();
        await _drive.WaitUntilAsync(() => service.GetState().Account.SignInUrl is not null, "the sign-in link");
        _drive.Proton.SignInInBrowser(service.GetState().Account.SignInUrl!);
        await _drive.WaitUntilAsync(
            () => service.GetState().Account.SignedIn && service.GetState().Folders.Single().Status is FolderStatus.UpToDate or FolderStatus.Syncing,
            () => service.GetState() is var state ? $"signed in again, the folder syncing; signed in {state.Account.SignedIn}, the folder {state.Folders.Single().Status} ({state.Folders.Single().Problem})" : string.Empty);
        Assert.Single(service.GetState().DamagedFiles ?? []);

        var restored = await RestoreAsync(service, folderId, thesis);
        Assert.Equal((ActivityStatus.Done, null), (restored.Status, restored.Error));
        Assert.Equal(_contents["Thesis.odt"], await File.ReadAllBytesAsync(thesis, Ct));
        Assert.Empty(service.GetState().DamagedFiles ?? []);
    }

    [Fact]
    public async Task Keep_uploads_the_file_as_it_is_now_and_a_held_edit_waits_for_the_choice()
    {
        _drive.Integrity = Quick();
        var (service, local, remote) = await SyncedFolderAsync(("Thesis.odt", 300_000));
        await using var _ = service;
        var thesis = Path.Combine(local, "Thesis.odt");
        var file = DriveFile(remote, "Thesis.odt");
        await DamageAsync(service, thesis);

        // An edit of a held file is not uploaded over the Drive's good copy: the engine tries, and is refused.
        var edited = RandomNumberGenerator.GetBytes(1_000);
        await File.WriteAllBytesAsync(thesis, edited, Ct);
        File.SetLastWriteTimeUtc(thesis, DateTime.UtcNow.AddSeconds(-30));
        await UploadRefusedAsync(service, "Thesis.odt");
        Assert.Single(_drive.Proton.Drive.Find(file.Id)!.Revisions);

        var folderId = Assert.Single(service.GetState().Folders).Id;
        await service.KeepDamagedFileAsync(folderId, thesis, Ct);

        await _drive.WaitUntilAsync(() => _drive.Proton.Drive.Find(file.Id)!.Revisions.Count(r => r.State == FakeDrive.RevisionState.Active) == 1 && _drive.Proton.Drive.Find(file.Id)!.Revisions.Count == 2, "the kept file uploaded");
        Assert.Empty(service.GetState().DamagedFiles ?? []);

        // The Drive page knows of the new version once the change feed has told of it, a moment later: until then a
        // download gives the version before (see the plan). So it is asked for until it comes.
        var downloads = Directory.CreateDirectory(_drive.Folder.Combine("downloads")).FullName;
        await _drive.WaitUntilAsync(async () => (await DownloadAsync(service, file.Id, downloads)).AsSpan().SequenceEqual(edited), "the kept version from the Drive");
    }

    private int _downloads;

    /// <summary>Downloads a file from the Drive page into a new file, and returns what it got (nothing if it failed).</summary>
    private async Task<byte[]> DownloadAsync(DADriveService service, string id, string folder)
    {
        var name = $"download {++_downloads}.bin";
        var transfer = service.StartDownload(id, name, folder);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == transfer && t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting)), "a download");

        return File.Exists(Path.Combine(folder, name)) ? await File.ReadAllBytesAsync(Path.Combine(folder, name), Ct) : [];
    }

    [Fact]
    public async Task A_damaged_file_is_still_held_after_a_restart_without_waiting_for_the_next_check()
    {
        _drive.Integrity = Quick();
        var (service, local, remote) = await SyncedFolderAsync(("Thesis.odt", 300_000));
        var thesis = Path.Combine(local, "Thesis.odt");
        var file = DriveFile(remote, "Thesis.odt");
        await using (service)
        {
            await DamageAsync(service, thesis);
        }

        // Restarted with the next check a day away: what was found does not wait for it.
        _drive.Integrity = new IntegrityCheckOptions { StartDelay = TimeSpan.FromDays(1) };
        await using var restarted = await _drive.StartServiceAsync(signIn: false);
        Assert.Equal(thesis, Assert.Single(restarted.GetState().DamagedFiles!).Path);

        // So an edit is not uploaded over the Drive's good copy: the engine tries, and is refused.
        await File.WriteAllBytesAsync(thesis, RandomNumberGenerator.GetBytes(1_000), Ct);
        File.SetLastWriteTimeUtc(thesis, DateTime.UtcNow.AddSeconds(-30));
        await UploadRefusedAsync(restarted, "Thesis.odt");
        Assert.Single(_drive.Proton.Drive.Find(file.Id)!.Revisions);
        Assert.Single(restarted.GetState().DamagedFiles!);
    }

    [Fact]
    public async Task A_folder_taken_off_the_list_takes_its_damaged_files_with_it()
    {
        _drive.Integrity = Quick();
        var (service, local, _) = await SyncedFolderAsync(("Thesis.odt", 300_000));
        await using (service)
        {
            await DamageAsync(service, Path.Combine(local, "Thesis.odt"));
            await service.RemoveFolderAsync(Assert.Single(service.GetState().Folders).Id, Ct);
            Assert.Empty(service.GetState().DamagedFiles ?? []);
        }

        await using var restarted = await _drive.StartServiceAsync(signIn: false);
        Assert.Empty(restarted.GetState().DamagedFiles ?? []);
    }

    /// <summary>
    /// Most editors save by writing a new file and renaming it over the old one, so the file in that place gets a new
    /// ID. Opened and saved after the damage, it may carry the damage on: it stays held, and is shown as saved over.
    /// </summary>
    [Fact]
    public async Task A_damaged_file_saved_over_by_an_editor_stays_held_and_Keep_uploads_it()
    {
        _drive.Integrity = Quick();
        var (service, local, remote) = await SyncedFolderAsync(("Thesis.odt", 300_000));
        await using var _ = service;
        var thesis = Path.Combine(local, "Thesis.odt");
        var file = DriveFile(remote, "Thesis.odt");
        await DamageAsync(service, thesis);

        var saved = await SaveByRenameAsync(thesis);
        Assert.NotEqual(saved.OldId, TestFolder.IdOf(thesis));

        // Not uploaded over the Drive's good copy: the engine tries, and is refused, with passes of the check (one every
        // half second here) in between; shown as saved over.
        await UploadRefusedAsync(service, "Thesis.odt");
        Assert.Single(_drive.Proton.Drive.Find(file.Id)!.Revisions);
        var damaged = Assert.Single(service.GetState().DamagedFiles!);
        Assert.Equal(thesis, damaged.Path);
        Assert.Contains("saved over", damaged.Problem, StringComparison.Ordinal);

        var folderId = Assert.Single(service.GetState().Folders).Id;
        await service.KeepDamagedFileAsync(folderId, thesis, Ct);

        await _drive.WaitUntilAsync(() => _drive.Proton.Drive.Find(file.Id)!.Revisions.Count == 2, "the kept file uploaded as the next version");
        Assert.Empty(service.GetState().DamagedFiles ?? []);
        Assert.Equal(saved.Content, await File.ReadAllBytesAsync(thesis, Ct));
    }

    [Fact]
    public async Task Restore_puts_the_Drives_copy_back_over_a_file_saved_over_and_keeps_that_in_the_Trash()
    {
        _drive.Integrity = Quick();
        var (service, local, remote) = await SyncedFolderAsync(("Thesis.odt", 300_000));
        await using var _ = service;
        var thesis = Path.Combine(local, "Thesis.odt");
        await DamageAsync(service, thesis);
        var saved = await SaveByRenameAsync(thesis);
        await _drive.WaitUntilAsync(() => service.GetState().DamagedFiles?.Any(d => d.Problem.Contains("saved over", StringComparison.Ordinal)) == true, "the save seen");

        var folderId = Assert.Single(service.GetState().Folders).Id;
        Assert.Equal(ActivityStatus.Done, (await RestoreAsync(service, folderId, thesis)).Status);

        Assert.Equal(_contents["Thesis.odt"], await File.ReadAllBytesAsync(thesis, Ct));
        Assert.Empty(service.GetState().DamagedFiles ?? []);
        var trashed = Assert.Single(Directory.GetFiles(Path.Combine(_drive.TrashPath, "files")));
        Assert.Equal(saved.Content, await File.ReadAllBytesAsync(trashed, Ct));

        // The file in that place is new to the engine, so the Drive's content may go up again as a version of its own;
        // what the Drive holds is the good content either way, and the copy here stays as restored.
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        var revisions = _drive.Proton.Drive.Find(DriveFile(remote, "Thesis.odt").Id)!.Revisions;
        Assert.InRange(revisions.Count, 1, 2);
        Assert.All(revisions, r => Assert.Equal(revisions[0].EncryptedSize, r.EncryptedSize));
        Assert.Equal(_contents["Thesis.odt"], await File.ReadAllBytesAsync(thesis, Ct));
        Assert.Empty(service.GetState().DamagedFiles ?? []);
    }

    /// <summary>
    /// A large file takes as long as it takes: Restore gives up only when the download stops making progress, and then
    /// leaves the file as it was, still held.
    /// </summary>
    [Fact]
    public async Task Restore_waits_for_a_slow_download_that_keeps_going_and_gives_up_on_one_that_stops()
    {
        _drive.Integrity = Quick();
        {
                        var (service, local, remote) = await SyncedFolderAsync(("Film.mkv", (4 * 4 * 1024 * 1024) + 1000));
            await using var _ = service;
            // Proton's SDK asks for all five blocks at once, and the stand-in answers them 2 s apart, so whatever stretches
            // a gap past this limit is on DA Drive's side: the lookup on the Drive and the first block's request at the
            // start (the limit counts from the restore's start, and the first block comes at once), or decrypting,
            // checking and writing a block. A lab machine running five suites at once took more than 2.5 s for one of
            // those three times (8 December and 19 December, Omarchy; 19 December again, Ubuntu, after its margin went
            // from 2.5 s to all of the limit at the start). The limit and the gaps are in proportion again: 4 s to spare
            // at every gap, all 6 s at the start, and the download as a whole (8 s) still longer than the limit.
            service.RestoreStallLimit = TimeSpan.FromSeconds(6);
            var film = Path.Combine(local, "Film.mkv");
            var damaged = await DamageAsync(service, film);
            var folderId = Assert.Single(service.GetState().Folders).Id;
            var blobs = _drive.Proton.Drive.Find(DriveFile(remote, "Film.mkv").Id)!.Active!.Blocks.Values.OrderBy(b => b.Index).Select(b => b.BlobId).ToList();

            // One block stops coming: given up, and nothing changed here.
            _drive.Proton.DelayFor = path => path.EndsWith("/" + blobs[1], StringComparison.Ordinal) ? TimeSpan.FromSeconds(30) : TimeSpan.Zero;
            var stopped = await RestoreAsync(service, folderId, film);
            Assert.Equal(ActivityStatus.Failed, stopped.Status);
            Assert.Contains("stopped making progress", stopped.Error, StringComparison.Ordinal);
            Assert.Equal(damaged, await File.ReadAllBytesAsync(film, Ct));
            Assert.False(Assert.Single(service.GetState().DamagedFiles!).Restoring);

                        // Each block slower than the one before, all of it longer than the limit, but something comes all the time.
            _drive.Proton.DelayFor = path => blobs.FindIndex(b => path.EndsWith("/" + b, StringComparison.Ordinal)) is var i and >= 0 ? TimeSpan.FromSeconds(2 * i) : TimeSpan.Zero;
            var took = System.Diagnostics.Stopwatch.StartNew();
            var restored = await RestoreAsync(service, folderId, film);
            Assert.True(restored.Status == ActivityStatus.Done, $"{restored.Status} after {took.Elapsed.TotalSeconds:F1} s (about 6 s: no block came in time; more: a gap after one): {restored.Error}");
            Assert.Equal(_contents["Film.mkv"], await File.ReadAllBytesAsync(film, Ct));
            Assert.Empty(service.GetState().DamagedFiles ?? []);
        }
    }

    /// <summary>
    /// Third review, U19: the restore's own half, putting the file in place, ran with no limit while every other change
    /// waited for it; on the failing disk a restore is for, Pause, Remove and sign-out waited with it. It is let go of
    /// at a limit, and the folder starts syncing again once it has ended.
    /// </summary>
    [Fact]
    public async Task A_restore_the_disk_does_not_finish_is_let_go_of_and_the_folder_waits_for_it()
    {
        _drive.Integrity = Quick();
        var release = new ManualResetEventSlim();
        var trash = new DADrive.Sync.Linux.FileSystem.Client.DesktopTrash(_drive.TrashPath) { BeforeMove = () => release.Wait(TimeSpan.FromSeconds(60)) };
        _drive.Options = options => options with { Trash = trash };
        var (service, local, _) = await SyncedFolderAsync(("Thesis.odt", 3000));
        await using var _ = service;
        service.RestoreLocalLimit = TimeSpan.FromSeconds(1);
        var thesis = Path.Combine(local, "Thesis.odt");
        await DamageAsync(service, thesis);
        var folderId = Assert.Single(service.GetState().Folders).Id;

        var stuck = await RestoreAsync(service, folderId, thesis);
        Assert.Equal(ActivityStatus.Failed, stuck.Status);
        Assert.Contains("did not finish putting the file back in time", stuck.Error, StringComparison.Ordinal);

        // The folder's changes do not wait for it: pausing answers at once. Resumed, the folder waits for the write.
        await service.SetFolderPausedAsync(folderId, true, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await service.SetFolderPausedAsync(folderId, false, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.NotEqual(FolderStatus.UpToDate, service.GetState().Folders.Single().Status);

        // The disk answers again: the file is put back, no longer held as damaged, and the folder syncs.
        release.Set();
        await _drive.WaitUntilAsync(() => service.GetState() is { DamagedFileCount: 0 } now && now.Folders.Single().Status == FolderStatus.UpToDate, "the folder syncing again");
        Assert.Equal(_contents["Thesis.odt"], await File.ReadAllBytesAsync(thesis, Ct));
    }

    [Fact]
    public async Task Stop_after_a_restores_last_check_is_too_late_and_its_line_says_it_went_through()
    {
        _drive.Integrity = Quick();
        var (service, local, _) = await SyncedFolderAsync(("Thesis.odt", 3000));
        await using var _ = service;
        var thesis = Path.Combine(local, "Thesis.odt");
        await DamageAsync(service, thesis);
        var folderId = Assert.Single(service.GetState().Folders).Id;

        // Stop pressed once the file is being put right: too late, and it goes through. The line said "Stopped".
        var past = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.PastRestoreStopPoint = async () =>
        {
            past.TrySetResult();
            await goOn.Task;
        };
        var id = service.StartRestoreDamagedFile(folderId, thesis);
        await past.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        service.CancelTransfer(id);
        goOn.SetResult();

        await _drive.WaitUntilAsync(
            () => service.GetState().Transfers.Single(t => t.Id == id).Status == ActivityStatus.Done,
            () => "the line saying it went through; it says " + service.GetState().Transfers.Single(t => t.Id == id).Status);
        Assert.Equal(_contents["Thesis.odt"], await File.ReadAllBytesAsync(thesis, Ct));
        Assert.Empty(service.GetState().DamagedFiles ?? []);
    }

    [Fact]
    public async Task A_download_a_restore_left_behind_is_removed_at_the_next_start()
    {
        Directory.CreateDirectory(_drive.Paths.RestoreDirectory);
        await File.WriteAllTextAsync(Path.Combine(_drive.Paths.RestoreDirectory, "left behind"), "plain content", Ct);

        await using var service = await _drive.StartServiceAsync();

        Assert.False(Directory.Exists(_drive.Paths.RestoreDirectory));
    }

    /// <summary>
    /// Waits for the engine to have tried to upload the file and been refused: what shows that it had its chance, where
    /// a fixed wait of eight seconds stood for that.
    /// </summary>
    private Task UploadRefusedAsync(DADriveService service, string name) => _drive.WaitUntilAsync(
        () => service.GetState().Activity.Any(a => a.Name == name && a.Direction == TransferDirection.Upload && a.Status == ActivityStatus.Failed),
        "the upload of " + name + " tried, and refused");

    /// <summary>Restores a damaged file, waits for the restore to end, and returns how it ended.</summary>
    private async Task<TransferInfo> RestoreAsync(DADriveService service, int folderId, string path)
    {
        var id = service.StartRestoreDamagedFile(folderId, path);
        Assert.True(service.GetState().DamagedFiles!.Single(d => d.Path == path).Restoring);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == id && t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting)), "the restore to end");

        return service.GetState().Transfers.Single(t => t.Id == id);
    }

    /// <summary>Saves a file as most editors do: a new file beside it, renamed over it. Returns the old ID and what was saved.</summary>
    private async Task<(long OldId, byte[] Content)> SaveByRenameAsync(string path)
    {
        var oldId = TestFolder.IdOf(path);
        byte[] content = [.. await File.ReadAllBytesAsync(path, Ct), .. "saved in an editor"u8.ToArray()];
        var beside = Path.Combine(Path.GetDirectoryName(path)!, ".~lock-save-" + Path.GetFileName(path));
        await File.WriteAllBytesAsync(beside, content, Ct);
        File.SetLastWriteTimeUtc(beside, DateTime.UtcNow.AddSeconds(-30));
        File.Move(beside, path, overwrite: true);

        return (oldId, content);
    }

    /// <summary>Damages a synced file the way rot does, waits until it is reported, and returns its content now.</summary>
    private async Task<byte[]> DamageAsync(DADriveService service, string path)
    {
        var time = File.GetLastWriteTimeUtc(path);
        var flipped = (byte)~ReadByteAt(path, 1_000);
        using (var file = File.OpenWrite(path))
        {
            file.Position = 1_000;
            file.WriteByte(flipped);
            file.Flush();

            // Its time put back at once, on the open file: the sync engine, told of the write, must find the time it
            // knew when it looks, or this is an edit to it and goes up as a new version.
            File.SetLastWriteTimeUtc(file.SafeFileHandle, time);
        }

        File.SetLastWriteTimeUtc(path, time);
        await _drive.WaitUntilAsync(() => service.GetState().DamagedFiles?.Any(d => d.Path == path) == true, "the damage reported");

        return await File.ReadAllBytesAsync(path, Ct);
    }

    /// <summary>Checks over and over, with no pause, as if a month went by every second.</summary>
    private static IntegrityCheckOptions Quick() => new()
    {
        StartDelay = TimeSpan.Zero,
        Interval = TimeSpan.FromMilliseconds(500),
        Recheck = TimeSpan.FromMilliseconds(100),
        BytesPerSecond = 0,
        OnBattery = () => false,
    };

    private static int ReadByteAt(string path, long position)
    {
        using var file = File.OpenRead(path);
        file.Position = position;

        return file.ReadByte();
    }

    private FakeDrive.Node DriveFile(string folderId, string name) =>
        _drive.Proton.Drive.ChildrenOf(folderId).Single(n => n.Type == FakeDrive.LinkType.File && NameOf(n) == name);

    /// <summary>Which stored file is which: the stand-in cannot read names, so it is told them as files are synced.</summary>
    private string NameOf(FakeDrive.Node node) => _names.GetValueOrDefault(node.Id, string.Empty);

    private readonly Dictionary<string, string> _names = [];

    /// <summary>A folder synced with a Drive folder, holding files of the given sizes, all up to date.</summary>
    private readonly Dictionary<string, byte[]> _contents = [];

    private async Task<(DADriveService Service, string Local, string Remote)> SyncedFolderAsync(params (string Name, int Size)[] files)
    {
        var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        foreach (var (name, size) in files)
        {
            _contents[name] = RandomNumberGenerator.GetBytes(size);
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, name), _contents[name]);
        }

        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == files.Length, "the files uploaded");
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        foreach (var item in await service.ListDriveAsync(remote, Ct))
        {
            _names[item.Id] = item.Name;
        }

        return (service, local, remote);
    }

    private static void AssertRecorded(ContentRecords records, string path, byte[] content)
    {
        Assert.True(records.TryGet(TestFolder.IdOf(path), out var record), $"no record for {Path.GetFileName(path)}");
        Assert.True(record.Verified);
        Assert.Equal(content.Length, record.Size);
        Assert.Equal(File.GetLastWriteTimeUtc(path), record.LastWriteTimeUtc);
        Assert.Equal(SHA256.HashData(content), record.Sha256);
        Assert.Equal(SHA1.HashData(content), record.Sha1);
    }

    /// <summary>Every 32-byte window of a file, to look for a hash stored in the clear.</summary>
    private static IEnumerable<byte[]> Chunks(byte[] bytes) =>
        Enumerable.Range(0, Math.Max(0, bytes.Length - 31)).Select(i => bytes[i..(i + 32)]);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_unconfirmed_edit_survives_discarding_downloads_or_a_new_Drive_version(bool discard)
    {
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var source = _drive.Folder.Combine("note.txt");
        await ProtonDriveHarness.WriteOldAsync(source, "data"u8.ToArray());
        var transfer = service.StartUpload(source, remote);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == transfer && t.Status == ActivityStatus.Done), "file uploaded");
        var shown = Directory.CreateDirectory(_drive.Folder.Combine("Shown")).FullName;
        var folder = await service.AddOnDemandFolderAsync(shown, remote, "Sync", Ct);
        var stored = Path.Combine(_drive.Paths.OnDemandStoreOf(folder.Id), "note.txt");
        var at = Path.Combine(shown, "note.txt");
        await _drive.WaitUntilAsync(() => File.Exists(stored), "file arrived");
        await service.SetAvailabilityAsync([at], "keep", Ct);
        await _drive.WaitUntilAsync(() => File.ReadAllText(stored) == "data" && service.ContentRecordsOf(folder.Id)?.Count == 1, "verified local file");
        await service.SetFolderPausedAsync(folder.Id, true, Ct);
        if (discard) await service.WipeDamageRecordsAsync(Ct);
        var time = File.GetLastWriteTimeUtc(stored);
        File.WriteAllText(stored, "edit");
        File.SetLastWriteTimeUtc(stored, time);
        await service.SetFolderPausedAsync(folder.Id, false, Ct);
        await _drive.WaitUntilAsync(() => service.ContentRecordsOf(folder.Id) != null, "resumed");
        if (!discard)
        {
            await service.SetAvailabilityAsync([at], "free", Ct);
            await using var other = await _drive.SignInAsync();
            var file = Assert.Single(await other.Browser.ListAsync(remote, Ct));
            await File.WriteAllTextAsync(source, "newer elsewhere", Ct);
            await other.Browser.UploadNewVersionAsync(file.Id, source, null, Ct);
            await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().NotSynced?.Contains("cannot confirm", StringComparison.Ordinal) == true
                || new FileInfo(stored).Length != 4, "the newer version held");
            Assert.Equal("edit", File.ReadAllText(stored));
            var copy = _drive.Folder.Combine("read-back");
            await other.Browser.DownloadAsync(file.Id, copy, null, Ct);
            Assert.Equal("newer elsewhere", File.ReadAllText(copy));
            return;
        }

        service.CheckForDamageNow(folder.Id);
        await _drive.WaitUntilAsync(() => service.ContentRecordsOf(folder.Id)?.LastPassFinishedUtc != null, "recheck");
        Assert.Empty(service.GetState().DamagedFiles!);
        var records = service.ContentRecordsOf(folder.Id)!;
        Assert.True(records.TryGet(TestFolder.IdOf(stored), out var baseline));
        Assert.False(baseline.Verified);
        await service.SetFolderPausedAsync(folder.Id, true, Ct);
        await service.RemoveFolderAsync(folder.Id, Ct, keepFetched: false);
        Assert.Equal("edit", File.ReadAllText(at));
    }
}
