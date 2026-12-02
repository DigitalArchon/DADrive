// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// What a sync folder says of the items in it that are not synced. In a class of its own: the engine tries a failing
/// item again only every minute, so these wait on it, beside the other classes and not in line with their tests.
/// </summary>
public sealed class NotSyncedTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task A_file_this_computer_does_not_let_it_read_is_said_on_the_folder_until_it_can_be_synced()
    {
        Assert.SkipWhen(Environment.UserName == "root", "root reads every file");
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        Directory.CreateDirectory(Path.Combine(local, "Papers"));
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        // Seen on a real account: the activity list said "Failed", and the folder beside it "up to date" and no more.
        var path = Path.Combine(local, "Papers", "sealed.pdf");
        await File.WriteAllTextAsync(path, "copied from elsewhere, with nobody allowed to read it", Ct);
        File.SetUnixFileMode(path, UnixFileMode.None);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
        await _drive.WaitUntilAsync(
            () => service.GetState().Folders.Single().NotSynced == "An item here is not synced: Papers/sealed.pdf (this computer does not allow it to be read or changed). It is tried again every minute or so.",
            "the file that may not be read said on the folder");
        Assert.Contains(service.GetState().Activity, a => a.Name == "sealed.pdf" && a.Status == ActivityStatus.Failed);

        // And neither the folder nor the app says "up to date" while it lasts.
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Status == FolderStatus.Incomplete, "the folder saying that not all is synced");
        Assert.Equal(OverallStatus.NeedsAttention, service.GetState().Status);

        // Allowed, it goes up when the engine next tries it (within its minute: a change to the file does not bring
        // that forward), and there is nothing more to say.
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().NotSynced is null, "nothing left out");
        await _drive.WaitUntilAsync(() => service.GetState() is { Status: OverallStatus.UpToDate } state && state.Folders.Single().Status == FolderStatus.UpToDate, "up to date again");
        await _drive.WaitUntilAsync(
            async () => (await service.ListDriveAsync((await service.ListDriveAsync(remote, Ct)).Single().Id, Ct)).Any(f => f.Name == "sealed.pdf"),
            "the file on the Drive");
        Assert.Empty(_drive.Proton.Unexpected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sync_folder_moved_away_while_syncing_is_said_and_nothing_is_removed_from_the_Drive(bool anEmptyFolderInItsPlace)
    {
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        for (var i = 0; i < 5; i++)
        {
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, $"paper {i}.txt"), $"paper {i}");
        }

        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == 5 && service.GetState().Status == OverallStatus.UpToDate, "all five up");

        // Moved somewhere else (or an unplugged disk's empty mount point left in its place), seen on a real account:
        // nothing was removed, rightly, but the folder went on saying "syncing" and nothing else.
        var away = local + " moved away";
        Directory.Move(local, away);
        if (anEmptyFolderInItsPlace)
        {
            Directory.CreateDirectory(local);
        }

        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Status == FolderStatus.Missing, "the folder said to be missing");
        Assert.StartsWith("The folder is not where it was", service.GetState().Folders.Single().Problem, StringComparison.Ordinal);
        Assert.Equal(OverallStatus.NeedsAttention, service.GetState().Status);
        Assert.Equal(5, (await service.ListDriveAsync(remote, Ct)).Count);
        Assert.Equal(5, Directory.GetFiles(away).Length);
        if (anEmptyFolderInItsPlace)
        {
            // What is put into the folder that is not the one set up goes nowhere, and what changes on the Drive
            // does not come down into it.
            await File.WriteAllTextAsync(Path.Combine(local, "in the wrong folder.txt"), "x", Ct);
        }

        await service.TrashDriveItemAsync((await service.ListDriveAsync(remote, Ct)).Single(i => i.Name == "paper 4.txt").Id, Ct);

        // Put back: it syncs again by itself. What changed on the Drive meanwhile comes down, and the folder is watched
        // again: a file written into it goes up. (A file written into it while it was away goes up too, as after any
        // start, but only on the engine's next pass a minute later: not waited for here.)
        if (anEmptyFolderInItsPlace)
        {
            Assert.Equal(["in the wrong folder.txt"], Directory.EnumerateFileSystemEntries(local).Select(Path.GetFileName));
            Directory.Delete(local, recursive: true);
        }

        Directory.Move(away, local);
        await _drive.WaitUntilAsync(
            () => service.GetState().Folders.Single() is { Status: FolderStatus.UpToDate, Problem: null } && !File.Exists(Path.Combine(local, "paper 4.txt")),
            "the folder syncing again once it is back");
        await File.WriteAllTextAsync(Path.Combine(local, "written once back.txt"), "back", Ct);
        await _drive.WaitUntilAsync(
            async () => (await service.ListDriveAsync(remote, Ct)).Select(i => i.Name).Order().SequenceEqual(["paper 0.txt", "paper 1.txt", "paper 2.txt", "paper 3.txt", "written once back.txt"]),
            "a file written into the folder once it is back going up");
        Assert.Equal(5, Directory.GetFiles(local).Length);
        Assert.Empty(_drive.Proton.Unexpected);
    }
    [Fact]
    public async Task A_sync_folder_missing_when_DA_Drive_starts_is_synced_once_it_is_back()
    {
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        var away = local + " unplugged";
        string remote;
        await using (var service = await _drive.StartServiceAsync())
        {
            remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "paper.txt"), "paper");
            await service.AddFolderAsync(local, remote, "Sync", Ct);
            await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == 1 && service.GetState().Status == OverallStatus.UpToDate, "the file up");
        }

        // As a disk not plugged in: its empty mount point is where the folder was.
        Directory.Move(local, away);
        Directory.CreateDirectory(local);
        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Status == FolderStatus.Missing, "the folder said to be missing");
            Assert.Single(await service.ListDriveAsync(remote, Ct));

            Directory.Delete(local);
            Directory.Move(away, local);
            await _drive.WaitUntilAsync(() => service.GetState().Folders.Single() is { Status: FolderStatus.UpToDate, Problem: null }, "the folder syncing once it is back");
            await File.WriteAllTextAsync(Path.Combine(local, "second.txt"), "second", Ct);
            await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == 2, "a file written into it going up");
            Assert.True(File.Exists(Path.Combine(local, "paper.txt")));
            Assert.Empty(_drive.Proton.Unexpected);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sync_folders_Drive_folder_moved_to_the_trash_is_said_nothing_is_removed_here_and_it_syncs_again_once_restored(bool whileStopped)
    {
        var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        for (var i = 0; i < 5; i++)
        {
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, $"paper {i}.txt"), $"paper {i}");
        }

        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == 5 && service.GetState().Status == OverallStatus.UpToDate, "all five up");

        // Not from the Drive page here: what is synced on this computer is not thrown away there with one click.
        Assert.Contains("is synced with", (await Assert.ThrowsAsync<ServiceException>(() => service.TrashDriveItemAsync(remote, Ct))).Message, StringComparison.Ordinal);

        // From Proton's web app, then; with DA Drive running, or while it is not.
        var web = await _drive.SignInAsync();
        if (whileStopped)
        {
            await service.DisposeAsync();
        }

        await web.Browser.TrashAsync(remote, Ct);
        if (whileStopped)
        {
            service = await _drive.StartServiceAsync(signIn: false);
        }

        await using var _ = service;
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Problem?.Contains("is no longer there", StringComparison.Ordinal) == true, "the folder saying its Drive folder is gone");
        var shown = service.GetState().Folders.Single();
        Assert.Equal(FolderStatus.Missing, shown.Status);
        Assert.Contains("Nothing is removed from this computer", shown.Problem, StringComparison.Ordinal);
        Assert.Equal(OverallStatus.NeedsAttention, service.GetState().Status);

        // A file made meanwhile stays here; nothing is removed here; and it goes on saying so (it is asked again
        // several times in this second).
        await File.WriteAllTextAsync(Path.Combine(local, "made meanwhile.txt"), "made meanwhile", Ct);
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        Assert.Equal(6, Directory.GetFiles(local).Length);
        Assert.Contains("is no longer there", service.GetState().Folders.Single().Problem, StringComparison.Ordinal);

        // Restored from the trash: it syncs again by itself, with what was made meanwhile.
        _drive.Proton.Drive.Find(remote)!.State = FakeDrive.LinkState.Active;
        await _drive.WaitUntilAsync(
            async () => service.GetState().Folders.Single() is { Problem: null } && (await service.ListDriveAsync(remote, Ct)).Count == 6,
            "the folder syncing again once its Drive folder is back");
        Assert.Equal(6, Directory.GetFiles(local).Length);
        Assert.Empty(_drive.Proton.Unexpected);
    }
}
