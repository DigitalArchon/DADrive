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
            () => service.GetState().Folders.Single().NotSynced == "An item here is not synced: Papers/sealed.pdf (this computer does not allow it to be read or changed). It is tried again from time to time.",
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

    [Fact]
    public async Task A_folder_is_not_up_to_date_while_a_file_the_Drive_refused_waits_to_be_tried_again()
    {
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        // The Drive turns the new file down for now: the engine leaves it until its next try, a minute or more away,
        // and is idle meanwhile. Seen in a test of the file manager's marks: the folder said "up to date" all along.
        _drive.Proton.AnswerWith = request => request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal)
            ? new HttpResponseMessage(System.Net.HttpStatusCode.UnprocessableEntity)
            {
                Content = new StringContent("""{"Code":2001,"Error":"Not now"}""", System.Text.Encoding.UTF8, "application/json"),
            }
            : null;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "new.txt"), "a new paper");
        await _drive.WaitUntilAsync(() => service.GetState().Activity.Any(a => a.Name == "new.txt" && a.Status == ActivityStatus.Failed), "the file turned down");
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Status == FolderStatus.Syncing, "the folder saying it is not done");
        Assert.NotEqual(OverallStatus.UpToDate, service.GetState().Status);
        Assert.Null(service.GetState().Folders.Single().NotSynced);

        // Taken at the next try (asked for now, as "Sync now" does): up to date.
        _drive.Proton.AnswerWith = null;
        service.SyncNow();
        await _drive.WaitUntilAsync(() => service.GetState() is { Status: OverallStatus.UpToDate } state && state.Folders.Single().Status == FolderStatus.UpToDate, "up to date again");
        Assert.Single(await service.ListDriveAsync(remote, Ct), f => f.Name == "new.txt");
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

    [Fact]
    public async Task Signing_out_keeps_the_sync_folders_and_signing_in_again_goes_on_without_doubling_a_file()
    {
        var service = await _drive.StartServiceAsync();
        await using var _ = service;
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        for (var i = 0; i < 4; i++)
        {
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, $"paper {i}.txt"), $"paper {i}");
        }

        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == 4 && service.GetState().Status == OverallStatus.UpToDate, "all four up");

        // Signed out: the folder stays on the list, and the app says that it is not being synced. What the Drive page
        // had listed of the account (file names) can no longer be fetched.
        var listing = service.StartListing(remote);
        await _drive.WaitUntilAsync(() => service.ListingPage(listing, 0).Items.Count == 4, "the folder listed for the Drive page");
        await service.SignOutAsync(Ct);
        Assert.Contains("listing has ended", Assert.Throws<ServiceException>(() => service.ListingPage(listing, 0)).Message, StringComparison.Ordinal);
        var signedOut = service.GetState();
        Assert.False(signedOut.Account.SignedIn);
        Assert.Equal(local, Assert.Single(signedOut.Folders).LocalPath);
        Assert.Equal(OverallStatus.NeedsAttention, signedOut.Status);
        Assert.Contains("still set up here", signedOut.Account.SignInError, StringComparison.Ordinal);
        var kept = Configuration.JsonFile.Read<Configuration.SyncFolderList>(_drive.Paths.FoldersFile)!;
        Assert.NotNull(kept.SignedOutSinceUtc);

        // Work goes on meanwhile, here and on the Drive.
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "written while signed out.txt"), "written while signed out");
        File.Delete(Path.Combine(local, "paper 3.txt"));

        // Signed in again, as the same account: it goes on from where it was. Nothing is set up anew, so no file is
        // taken for two ("Name clash"), and what was done meanwhile is synced as what it was.
        await service.BeginSignInAsync();
        await _drive.WaitUntilAsync(() => service.GetState().Account.SignInUrl is not null, "the sign-in link");
        _drive.Proton.SignInInBrowser(service.GetState().Account.SignInUrl!);
        await _drive.WaitUntilAsync(() => service.GetState().Account.SignedIn, "signed in again");
        await _drive.WaitUntilAsync(
            async () => service.GetState() is { Status: OverallStatus.UpToDate }
                && (await service.ListDriveAsync(remote, Ct)).Select(i => i.Name).Order().SequenceEqual(["paper 0.txt", "paper 1.txt", "paper 2.txt", "written while signed out.txt"]),
            "syncing again, with what was done while signed out");
        Assert.Equal(4, Directory.GetFiles(local).Length);
        Assert.DoesNotContain(Directory.GetFiles(local), f => f.Contains("Name clash", StringComparison.Ordinal));
        Assert.Null(Configuration.JsonFile.Read<Configuration.SyncFolderList>(_drive.Paths.FoldersFile)!.SignedOutSinceUtc);

        // Signing out with "forget the folders" is what signing out was: the list is empty, the files stay.
        await service.SignOutAsync(forgetSetUp: true, Ct);
        Assert.Empty(service.GetState().Folders);
        Assert.Equal(4, Directory.GetFiles(local).Length);
        Assert.Empty(_drive.Proton.Unexpected);
    }

    /// <summary>
    /// Review of 16 December, A1: a folder with files on demand syncs a store of DA Drive's, and is shown at another place;
    /// the reminder named it by the store's folder ("store") instead of the folder the user knows.
    /// </summary>
    [Fact]
    public async Task A_folder_with_files_on_demand_left_paused_is_said_by_the_name_it_is_shown_by()
    {
        Assert.SkipUnless(File.Exists("/dev/fuse") && DADrive.Core.OnDemand.MountTable.FindFuse3() is not null && File.Exists(Path.Combine(AppContext.BaseDirectory, "dadrive-mount")),
            "Needs /dev/fuse, fusermount3 and the built mount program");
        var shown = _drive.Folder.Combine("Photos here");
        await using (var service = await _drive.StartServiceAsync())
        {
            var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Photos", Ct);
            var folder = await service.AddOnDemandFolderAsync(shown, remote, "Photos", Ct);
            await service.SetFolderPausedAsync(folder.Id, true, Ct);
        }

        var list = Configuration.JsonFile.Read<Configuration.OnDemandFolderList>(_drive.Paths.OnDemandFoldersFile)!;
        Configuration.JsonFile.Write(_drive.Paths.OnDemandFoldersFile, list with { Folders = [list.Folders.Single() with { PausedSinceUtc = DateTime.UtcNow.AddDays(-5) }] });
        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            await _drive.WaitUntilAsync(() => service.GetState().Reminder is not null, "the reminder");
            Assert.Equal("\"Photos here\" has been paused for 3 days: nothing in it is being synced. Resume it on the Folders page.", service.GetState().Reminder);
        }
    }

    [Fact]
    public async Task A_folder_left_paused_for_days_is_said_and_asks_for_attention()
    {
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        await using (var service = await _drive.StartServiceAsync())
        {
            var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
            var folder = await service.AddFolderAsync(local, remote, "Sync", Ct);
            await service.SetFolderPausedAsync(folder.Id, true, Ct);
            var paused = service.GetState();
            Assert.NotNull(paused.Folders.Single().PausedSinceUtc);
            Assert.Null(paused.Reminder);
            Assert.Equal(OverallStatus.Paused, paused.Status);
        }

        // Five days on (the day it was paused is moved back in what is kept).
        var list = Configuration.JsonFile.Read<Configuration.SyncFolderList>(_drive.Paths.FoldersFile)!;
        Configuration.JsonFile.Write(_drive.Paths.FoldersFile, list with { Folders = [list.Folders.Single() with { PausedSinceUtc = DateTime.UtcNow.AddDays(-5) }] });
        await using (var service = await _drive.StartServiceAsync(signIn: false))
        {
            await _drive.WaitUntilAsync(() => service.GetState().Reminder is not null, "the reminder");
            var state = service.GetState();
            Assert.Equal("\"Sync here\" has been paused for 3 days: nothing in it is being synced. Resume it on the Folders page.", state.Reminder);
            Assert.Equal(OverallStatus.NeedsAttention, state.Status);
            Assert.Contains(state.Reminder!, state.Problem, StringComparison.Ordinal);

            // Resumed: nothing more to say.
            await service.SetFolderPausedAsync(state.Folders.Single().Id, false, Ct);
            Assert.Null(service.GetState().Reminder);
            Assert.Null(service.GetState().Folders.Single().PausedSinceUtc);
        }
    }
}
