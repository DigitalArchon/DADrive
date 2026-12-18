// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Sync.Safety;

namespace DADrive.Core.Tests;

/// <summary>
/// What DA Drive holds for the user, when its record could not be saved and DA Drive then stopped without saving it (a
/// full disk, then a crash or a power cut): the next start read the record from before and held nothing of what had
/// been held (security review of 18 December, finding 2). A change not yet saved is marked; a start that finds the mark
/// does not know what was held, and holds every removal until the user answers, as for a damaged record.
/// </summary>
public sealed class UnsavedSafetyRecordTests : IDisposable
{
    // What is held is saved a twentieth of a second after a change here, not a second: this harness's own setting.
    private readonly ProtonDriveHarness _drive = new() { Options = options => options with { SafetySaveDelay = TimeSpan.FromMilliseconds(50) } };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    private string Mark => _drive.Paths.SafetyFile + ".unsaved";

    private string SpareMark => _drive.Paths.SafetyUnsavedSpareMark;

    private async Task<int> PausedFolderAsync(DADriveService service)
    {
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var folder = (await service.AddFolderAsync(Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName, remote, "Sync", Ct)).Id;
        await service.SetFolderPausedAsync(folder, true, Ct);

        return folder;
    }

    private static Task<string?> LocalRemoval(RemovalGate gate, long id, int folder) =>
        gate.GetLocalRemovalRefusalAsync(folder, id, isFolder: false, (_, _) => Task.FromResult(0), Ct);

    private static Task<string?> RemoteFolderRemoval(RemovalGate gate, string id, string name, int folder) =>
        gate.GetRemoteRemovalRefusalAsync(folder, id, name, isFolder: true, (_, _) => Task.FromResult(0), Ct);

    [Fact]
    public async Task A_hold_that_was_saved_leaves_no_mark_and_the_next_start_holds_only_it()
    {
        int folder;
        await using (var service = await _drive.StartServiceAsync())
        {
            folder = await PausedFolderAsync(service);
            Assert.NotNull(await RemoteFolderRemoval(service.Gate, "folder-1", "Projects", folder));
            await _drive.WaitUntilAsync(() => !File.Exists(Mark) && File.ReadAllText(_drive.Paths.SafetyFile).Contains("folder-1", StringComparison.Ordinal), "the hold saved, and the mark gone");
        }

        Assert.False(File.Exists(Mark));
        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            Assert.Equal("Projects", Assert.Single(service.GetState().HeldFolderRemovals).Name);
            Assert.Null(await LocalRemoval(service.Gate, 1, folder));
        }
    }

    [Fact]
    public async Task A_hold_that_could_not_be_saved_before_a_stop_holds_every_removal_at_the_next_start()
    {
        var service = await _drive.StartServiceAsync();
        var folder = await PausedFolderAsync(service);
        await _drive.WaitUntilAsync(() => !File.Exists(Mark), "what the folder changed saved");

        // The record cannot be written (as on a full disk): the hold is not saved, and stays marked through the stop.
        var blocked = Directory.CreateDirectory(_drive.Paths.SafetyFile + ".new");
        Assert.NotNull(await RemoteFolderRemoval(service.Gate, "folder-1", "Projects", folder));
        await _drive.WaitUntilAsync(() => File.Exists(Mark), "the change marked");
        await service.DisposeAsync();
        Assert.True(File.Exists(Mark));
        Assert.DoesNotContain("folder-1", await File.ReadAllTextAsync(_drive.Paths.SafetyFile, Ct), StringComparison.Ordinal);
        blocked.Delete();

        // What was held is not known: even a single removal waits, in either direction, until the user answers.
        await using (service = await _drive.StartServiceAsync(signIn: false))
        {
            Assert.NotNull(await LocalRemoval(service.Gate, 1, folder));
            Assert.NotNull(await RemoteFolderRemoval(service.Gate, "folder-1", "Projects", folder));
            await _drive.WaitUntilAsync(() => !File.Exists(Mark), "the holds saved, and the mark gone");
        }

        // And a restart changes nothing until then.
        await using (service = await _drive.StartServiceAsync(signIn: false))
        {
            Assert.NotNull(await LocalRemoval(service.Gate, 2, folder));
            service.ConfirmMassRemoval(nameof(RemovalDirection.ToLocal), folder, 2);
            Assert.Null(await LocalRemoval(service.Gate, 2, folder));
        }
    }

    /// <summary>
    /// Review of 2e7d00a, finding 4: the mark was made beside the record, so a disk that would not take the record (full,
    /// or not writable) would not take the mark either, and a restart held nothing of what had been held. A second mark is
    /// kept in the runtime folder.
    /// </summary>
    [Fact]
    public async Task A_hold_whose_mark_could_not_be_made_beside_the_record_holds_every_removal_at_the_next_start()
    {
        var service = await _drive.StartServiceAsync();
        var folder = await PausedFolderAsync(service);
        await _drive.WaitUntilAsync(() => !File.Exists(Mark) && !File.Exists(SpareMark), "what the folder changed saved");

        // Neither the record nor the mark beside it can be written.
        var blocked = Directory.CreateDirectory(_drive.Paths.SafetyFile + ".new");
        var markBlocked = Directory.CreateDirectory(Mark);
        Assert.NotNull(await RemoteFolderRemoval(service.Gate, "folder-1", "Projects", folder));
        await _drive.WaitUntilAsync(() => File.Exists(SpareMark), "the change marked in the runtime folder");
        await service.DisposeAsync();
        Assert.True(File.Exists(SpareMark));
        Assert.DoesNotContain("folder-1", await File.ReadAllTextAsync(_drive.Paths.SafetyFile, Ct), StringComparison.Ordinal);
        blocked.Delete();
        markBlocked.Delete();

        await using (service = await _drive.StartServiceAsync(signIn: false))
        {
            Assert.NotNull(await LocalRemoval(service.Gate, 1, folder));
            Assert.NotNull(await RemoteFolderRemoval(service.Gate, "folder-1", "Projects", folder));
            await _drive.WaitUntilAsync(() => !File.Exists(Mark) && !File.Exists(SpareMark), "the holds saved, and both marks gone");
        }
    }

    /// <summary>
    /// Review of c844157, finding 4: the mark beside the record could not be made (a full disk), the runtime folder's
    /// mark went with a reboot or a logout, and the disk had room again by the next start: the older record was taken up
    /// as whole. The record's mark of being whole was taken away at the change, which needs no room: its absence says so.
    /// </summary>
    [Fact]
    public async Task A_hold_not_saved_before_a_reboot_holds_every_removal_when_the_disk_has_room_again()
    {
        var service = await _drive.StartServiceAsync();
        var folder = await PausedFolderAsync(service);
        await _drive.WaitUntilAsync(() => !File.Exists(Mark) && !File.Exists(SpareMark) && File.Exists(_drive.Paths.SafetyFile + ".saved"), "what the folder changed saved, and the record marked whole");

        // Nothing new can be written beside the record: not the record, nor the mark of a change not saved.
        var blocked = Directory.CreateDirectory(_drive.Paths.SafetyFile + ".new");
        var markBlocked = Directory.CreateDirectory(Mark);
        Assert.NotNull(await RemoteFolderRemoval(service.Gate, "folder-1", "Projects", folder));
        await _drive.WaitUntilAsync(() => File.Exists(SpareMark), "the change marked in the runtime folder");
        Assert.False(File.Exists(_drive.Paths.SafetyFile + ".saved"));
        await service.DisposeAsync();

        // A reboot: the runtime folder is emptied. And the disk has room again.
        File.Delete(SpareMark);
        blocked.Delete();
        markBlocked.Delete();

        await using (service = await _drive.StartServiceAsync(signIn: false))
        {
            Assert.NotNull(await LocalRemoval(service.Gate, 1, folder));
            Assert.NotNull(await RemoteFolderRemoval(service.Gate, "folder-1", "Projects", folder));
            await _drive.WaitUntilAsync(() => File.Exists(_drive.Paths.SafetyFile + ".saved"), "the holds saved, and the record marked whole");
        }
    }

    /// <summary>
    /// Review of 2e7d00a, finding 4: after the computer is turned off the runtime folder's mark is gone too. A record that
    /// still cannot be written at the start could not have taken the last change either: every removal is held.
    /// </summary>
    [Fact]
    public async Task A_record_that_cannot_be_written_at_the_start_holds_every_removal()
    {
        int folder;
        await using (var service = await _drive.StartServiceAsync())
        {
            folder = await PausedFolderAsync(service);
            await _drive.WaitUntilAsync(() => !File.Exists(Mark) && !File.Exists(SpareMark), "what the folder changed saved");
        }

        var blocked = Directory.CreateDirectory(_drive.Paths.SafetyFile + ".new");
        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            Assert.NotNull(await LocalRemoval(service.Gate, 1, folder));
            Assert.NotNull(await RemoteFolderRemoval(service.Gate, "folder-1", "Projects", folder));
        }

        // With room again, and nothing answered: still held, by the mark that could be made this time.
        blocked.Delete();
        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            Assert.NotNull(await LocalRemoval(service.Gate, 2, folder));
            service.ConfirmMassRemoval(nameof(RemovalDirection.ToLocal), folder, 2);
            Assert.Null(await LocalRemoval(service.Gate, 2, folder));
        }
    }
}
