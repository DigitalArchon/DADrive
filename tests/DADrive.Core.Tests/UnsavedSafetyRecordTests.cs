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
}
