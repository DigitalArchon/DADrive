// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;
using DADrive.Secrets;

namespace DADrive.Core.Tests;

/// <summary>
/// DA Drive on a stand-in Drive with real cryptography, through Proton's own client code (both its Windows sync
/// client and its SDK). The account is new, so the client makes the volume with keys of its own, and everything
/// after that is kept exactly as the client sent it. This is the ground the attack tests stand on.
/// </summary>
public sealed class ProtonDriveTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task A_file_uploaded_through_Protons_SDK_comes_back_exactly_as_it_was()
    {
        await using var backend = await _drive.SignInAsync();
        var browser = backend.Browser;
        Assert.True(_drive.Proton.Drive.HasVolume);
        Assert.Empty(await browser.ListAsync(backend.RootFolderId, Ct));

        var folder = await browser.CreateFolderAsync(backend.RootFolderId, "Documents ü", Ct);
        Assert.Equal("Documents ü", Assert.Single(await browser.ListAsync(backend.RootFolderId, Ct)).Name);

        // More than two of Proton's 4 MiB blocks.
        var original = RandomNumberGenerator.GetBytes((9 * 1024 * 1024) + 123);
        var source = _drive.Folder.Combine("Tax return 2025.bin");
        await File.WriteAllBytesAsync(source, original, Ct);
        await browser.UploadAsync(source, folder, null, Ct);

        var item = Assert.Single(await browser.ListAsync(folder, Ct));
        Assert.Equal("Tax return 2025.bin", item.Name);
        Assert.Equal(original.Length, item.Size);
        Assert.Equal(3, _drive.Proton.Drive.Find(item.Id)!.Active!.Blocks.Count);

        var copy = _drive.Folder.Combine("copy.bin");
        await browser.DownloadAsync(item.Id, copy, null, Ct);
        Assert.Equal(original, await File.ReadAllBytesAsync(copy, Ct));

        // Nothing the client asked for was missing from the stand-in, and the server never saw a name.
        Assert.Empty(_drive.Proton.Unexpected);
        Assert.DoesNotContain(_drive.Proton.Requests, r => r.Body?.Contains("Tax return", StringComparison.Ordinal) == true);
        NothingWentToReports();
        OnlyTheHeadersTechnicalSays();
    }

    [Fact]
    public async Task A_sign_in_is_refused_while_the_keyring_has_not_answered_and_the_stored_session_then_resumes()
    {
        await (await _drive.StartServiceAsync()).DisposeAsync();

        // At login, the wallet asks to be unlocked; the user clicks "Sign in" in the meantime.
        _drive.Keyring.Locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var service = _drive.CreateService();
        var starting = service.StartAsync(Ct);
        await _drive.Keyring.Asked.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.True(service.GetState().Account.Starting);
        Assert.False(service.GetState().Account.SignedIn);
        await Assert.ThrowsAsync<ServiceException>(() => service.BeginSignInAsync());

        // Unlocked: the session kept is resumed, the one and only.
        _drive.Keyring.Locked.SetResult();
        await starting;
        await _drive.WaitUntilAsync(() => service.GetState().Account.SignedIn, "the session resumed");
        Assert.False(service.GetState().Account.Starting);
        Assert.False(service.GetState().Account.SignInInProgress);
        await Assert.ThrowsAsync<ServiceException>(() => service.BeginSignInAsync());
    }

    [Fact]
    public async Task The_versions_the_Drive_keeps_of_a_file_are_listed_downloaded_and_restored_as_a_new_version()
    {
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        var report = Path.Combine(local, "report.txt");
        await service.AddFolderAsync(local, remote, "Sync", Ct);

        // Three versions, each synced before the next is written.
        string[] texts = ["the first draft", "the second draft, longer than the first", "the third and current one"];
        string? fileId = null;
        for (var i = 0; i < texts.Length; i++)
        {
            await ProtonDriveHarness.WriteOldAsync(report, texts[i]);
            var wanted = i + 1;
            await _drive.WaitUntilAsync(
                async () => (await service.ListDriveAsync(remote, Ct)).SingleOrDefault(f => f.Name == "report.txt") is { } file
                    && _drive.Proton.Drive.Find(file.Id)!.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft) == wanted
                    && service.GetState().Status == OverallStatus.UpToDate,
                $"version {wanted} on the Drive");
            fileId ??= (await service.ListDriveAsync(remote, Ct)).Single(f => f.Name == "report.txt").Id;
        }

        // Listed: the newest first, and which one the file is now.
        var versions = (await service.ListDriveVersionsAsync(fileId!, Ct)).Versions;
        Assert.Equal(3, versions.Count);
        Assert.True(versions[0].Current);
        Assert.DoesNotContain(versions.Skip(1), v => v.Current);
        Assert.All(versions, v => Assert.True(v.StoredBytes > 0 && v.CreatedUtc is not null));
        var onDrive = _drive.Proton.Drive.Find(fileId!)!.Revisions;
        var oldest = Assert.Single(versions, v => v.Id == onDrive[0].Id);

        // An older one downloaded beside the others: the file itself is untouched, here and on the Drive.
        var downloads = Directory.CreateDirectory(_drive.Folder.Combine("downloads")).FullName;
        var fetched = service.StartDownloadVersion(fileId!, oldest.Id, "report (first version).txt", downloads);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == fetched && t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting)), "the old version downloaded");
        Assert.Equal(ActivityStatus.Done, service.GetState().Transfers.Single(t => t.Id == fetched).Status);
        Assert.Equal(texts[0], await File.ReadAllTextAsync(Path.Combine(downloads, "report (first version).txt"), Ct));
        Assert.Equal(texts[2], await File.ReadAllTextAsync(report, Ct));
        Assert.Equal(3, onDrive.Count);

        // Never over a file that is there; and a version that is not this file's is refused.
        var again = service.StartDownloadVersion(fileId!, oldest.Id, "report (first version).txt", downloads);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == again && t.Status == ActivityStatus.Failed), "refused over an existing file");
        var unknown = service.StartDownloadVersion(fileId!, "no-such-version", "nothing.txt", downloads);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == unknown && t.Status == ActivityStatus.Failed), "refused for a version that is not there");
        Assert.False(File.Exists(Path.Combine(downloads, "nothing.txt")));
        Assert.Empty(Directory.EnumerateFiles(downloads, ".~*"));

        // The file as it is now, saved under a name of the user's own; and that too is never written over.
        var saved = service.StartDownload(fileId!, "報告 as it is now.txt", downloads);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == saved && t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting)), "the file downloaded under another name");
        Assert.Equal(texts[2], await File.ReadAllTextAsync(Path.Combine(downloads, "報告 as it is now.txt"), Ct));
        await File.WriteAllTextAsync(Path.Combine(downloads, "mine.txt"), "something of the user's", Ct);
        var over = service.StartDownload(fileId!, "mine.txt", downloads);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == over && t.Status == ActivityStatus.Failed), "refused over the user's file");
        Assert.Contains("does not write over it", service.GetState().Transfers.Single(t => t.Id == over).Error, StringComparison.Ordinal);
        Assert.Equal("something of the user's", await File.ReadAllTextAsync(Path.Combine(downloads, "mine.txt"), Ct));
        Assert.Empty(Directory.EnumerateFiles(downloads, ".~*"));

        // Third review, U23: a run of the service killed mid-download left its temporary file, and every later
        // download of that name into that folder failed. Each download now has a working file of its own: a left-over
        // stops nothing, and is not taken either (it might not be DA Drive's: review of rc.12).
        var leftOver = Path.Combine(downloads, ".~again.txt-download.tmp");
        await File.WriteAllTextAsync(leftOver, "half of it", Ct);
        File.SetLastWriteTimeUtc(leftOver, DateTime.UtcNow.AddDays(-1));
        var again2 = service.StartDownload(fileId!, "again.txt", downloads);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == again2 && t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting)), "downloaded beside the left-over");
        Assert.Equal(texts[2], await File.ReadAllTextAsync(Path.Combine(downloads, "again.txt"), Ct));
        Assert.Equal("half of it", await File.ReadAllTextAsync(leftOver, Ct));
        File.Delete(leftOver);
        Assert.Empty(Directory.EnumerateFiles(downloads, ".~*"));

        // Restored: a fourth version with the first one's content, the three before it kept; it comes down to the sync
        // folder as any change does, and nothing is held.
        var restored = service.StartRestoreVersion(fileId!, oldest.Id, "report.txt");
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == restored && t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting)), "restored");
        Assert.Equal(ActivityStatus.Done, service.GetState().Transfers.Single(t => t.Id == restored).Status);
        Assert.Equal(4, onDrive.Count(r => r.State != FakeDrive.RevisionState.Draft));
        await _drive.WaitUntilAsync(() => File.ReadAllText(report) == texts[0], "the restored version in the sync folder");
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        Assert.Empty(service.GetState().HeldDriveItems ?? []);
        versions = (await service.ListDriveVersionsAsync(fileId!, Ct)).Versions;
        Assert.Equal(4, versions.Count);
        Assert.True(versions[0].Current);
        Assert.NotEqual(oldest.Id, versions[0].Id);

        // Nothing plain is left of the restore in DA Drive's own folder.
        Assert.False(Directory.Exists(_drive.Paths.RestoreDirectory) && Directory.EnumerateFileSystemEntries(_drive.Paths.RestoreDirectory).Any());

        // A version whose content stops coming is given up at the stall limit, said as a restore, and nothing changes
        // on the Drive. (Its download had no limit: the row said "Uploading" until Stop.)
        var never = new TaskCompletionSource();
        _drive.Proton.HoldAnswer = request => request.RequestUri!.AbsolutePath.StartsWith("/storage/blobs", StringComparison.Ordinal) ? never.Task : null;
        service.DownloadStallLimit = TimeSpan.FromSeconds(2);
        var stalled = service.StartRestoreVersion(fileId!, oldest.Id, "report.txt");
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == stalled && t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting)), "the stalled restore given up");
        var gaveUp = service.GetState().Transfers.Single(t => t.Id == stalled);
        Assert.Equal(ActivityStatus.Failed, gaveUp.Status);
        Assert.Contains("putting it back was given up", gaveUp.Error, StringComparison.Ordinal);
        Assert.Equal(4, (await service.ListDriveVersionsAsync(fileId!, Ct)).Versions.Count);
        _drive.Proton.HoldAnswer = null;
        never.SetResult();
        service.DownloadStallLimit = TimeSpan.FromMinutes(5);

        // A folder has no versions, and that is said in words (on the real account it was "It did not work").
        var refusal = await Assert.ThrowsAsync<ServiceException>(() => service.ListDriveVersionsAsync(remote, Ct));
        Assert.Equal("A folder has no versions: the Drive keeps them of files.", refusal.Message);
        Assert.Empty(_drive.Proton.Unexpected);
    }

    [Fact]
    public async Task A_file_whose_name_is_not_text_made_while_syncing_is_said_on_the_folder_not_passed_over_in_silence()
    {
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        Directory.CreateDirectory(Path.Combine(local, "from the old disk"));
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        Assert.Null(service.GetState().Folders.Single().NotSynced);

        // Named in Latin-1, as on a disk from an older system: the Drive's names are text, so it cannot go up. Seen on
        // a real account: the folder said "up to date" and nothing else, with the file on no other computer.
        Shell("touch \"$1/from the old disk/$(printf 'r\\351sum\\351.txt')\"", local);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "from the old disk", "resume.txt"), "one that can go up");
        await _drive.WaitUntilAsync(
            () => service.GetState().Folders.Single().NotSynced == "A name here is not valid text (UTF-8), so it is not synced: it is in from the old disk.",
            "the name that is not text said on the folder");
        await _drive.WaitUntilAsync(
            async () => (await service.ListDriveAsync(remote, Ct)).SingleOrDefault(f => f.Name == "from the old disk") is { } folder
                && (await service.ListDriveAsync(folder.Id, Ct)).Select(f => f.Name).SequenceEqual(["resume.txt"]),
            "the file beside it on the Drive, alone");

        // Renamed to a name that is text, it goes up as any file does, and there is nothing more to say.
        Shell("mv \"$1/from the old disk/$(printf 'r\\351sum\\351.txt')\" \"$1/from the old disk/résumé.txt\"", local);
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().NotSynced is null, "nothing left out");
        await _drive.WaitUntilAsync(
            async () => (await service.ListDriveAsync((await service.ListDriveAsync(remote, Ct)).Single().Id, Ct)).Any(f => f.Name == "résumé.txt"),
            "the renamed file on the Drive");
        Assert.Empty(_drive.Proton.Unexpected);

        static void Shell(string command, string argument)
        {
            using var process = System.Diagnostics.Process.Start("bash", ["-c", command, "_", argument]);
            Assert.True(process.WaitForExit(5000));
            Assert.Equal(0, process.ExitCode);
        }
    }

    [Fact]
    public async Task Without_a_keyring_it_says_why_in_plain_words_and_tries_again_only_when_asked()
    {
        // A sign-in made while the keyring worked, kept in the vault.
        await using (await _drive.StartServiceAsync())
        {
        }

        // The next start finds no keyring to use (seen on a real desktop that never had one, with its question about
        // making one closed): signed out, and told why and what goes without it, in words of DA Drive's own.
        _drive.Keyring.Unavailable = KeyringProblem.NoKeyringYet;
        await using var service = _drive.CreateService();
        await service.StartAsync(Ct);
        var state = service.GetState();
        Assert.False(state.Account.SignedIn);
        Assert.True(state.Account.KeyringUnavailable);
        Assert.Contains("no keyring to keep secrets in yet", state.Problem, StringComparison.Ordinal);
        Assert.Contains("DA Drive does not sign in without it", state.Problem, StringComparison.Ordinal);
        Assert.Contains("Try the keyring again", state.Problem, StringComparison.Ordinal);
        Assert.DoesNotContain("/org/freedesktop", state.Problem, StringComparison.Ordinal);

        // It is not tried again by itself: each try can put a question on the user's screen.
        var asks = _drive.Keyring.Asks;
        Assert.Throws<ServiceException>(() => service.ShowCode());
        Assert.Equal(asks, _drive.Keyring.Asks);

        // Asked while it still does not work: tried once more, and said again.
        await service.RetryKeyringAsync();
        await _drive.WaitUntilAsync(() => !service.GetState().Account.Starting, "tried again");
        Assert.True(service.GetState().Account.KeyringUnavailable);
        Assert.True(_drive.Keyring.Asks > asks);

        // The keyring is put right, and tried again: the vault opens, the sign-in kept there is resumed without the
        // browser, and nothing is said any more.
        _drive.Keyring.Unavailable = null;
        await service.RetryKeyringAsync();
        await _drive.WaitUntilAsync(() => service.GetState().Account.SignedIn, "the stored sign-in resumed");
        state = service.GetState();
        Assert.False(state.Account.KeyringUnavailable);
        Assert.Null(state.Problem);
        Assert.True((await service.CreateCodeAsync(Ct)).Length >= 32, "a code can be made again");
        Assert.Contains("in use already", (await Assert.ThrowsAsync<ServiceException>(() => service.RetryKeyringAsync())).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_keyring_without_the_key_for_what_is_kept_here_is_tried_again_or_what_was_kept_is_set_aside_on_the_users_word()
    {
        // A sign-in and a DA Drive code, kept in the vault under the key in the keyring.
        string code;
        await using (var first = await _drive.StartServiceAsync())
        {
            code = await first.CreateCodeAsync(Ct);
        }

        // Another keyring is in use in this session (or the keyring was reset): it answers, and has no key.
        var held = _drive.Keyring.TakeAway();
        await using var service = _drive.CreateService();
        await service.StartAsync(Ct);
        var state = service.GetState();
        Assert.False(state.Account.SignedIn);
        Assert.True(state.Account.StoredSecretsLocked);
        Assert.False(state.Account.KeyringUnavailable);
        Assert.Equal(DADriveService.VaultKeyMissingText, state.Problem);
        Assert.Contains("Try the keyring again", state.Problem, StringComparison.Ordinal);
        Assert.Contains("Start afresh on this computer", state.Problem, StringComparison.Ordinal);
        Assert.Equal(DADriveService.VaultKeyMissingText, (await Assert.ThrowsAsync<ServiceException>(() => service.BeginSignInAsync())).Message);
        var kept = Directory.GetFiles(_drive.Paths.VaultDirectory).Select(Path.GetFileName).Order().ToList();
        Assert.NotEmpty(kept);

        // Tried again while it still has none: nothing is lost by trying, and nothing is made anew.
        await service.RetryKeyringAsync();
        await _drive.WaitUntilAsync(() => !service.GetState().Account.Starting, "tried again");
        Assert.True(service.GetState().Account.StoredSecretsLocked);
        Assert.Equal(kept, Directory.GetFiles(_drive.Paths.VaultDirectory).Select(Path.GetFileName).Order());
        Assert.Empty(_drive.Keyring.TakeAway());

        // The keyring it was set up with is back: tried again, everything kept is in use again, the code too.
        _drive.Keyring.PutBack(held);
        await service.RetryKeyringAsync();
        // Signed in comes a moment before the start has ended, and until then starting afresh is refused as "still starting".
        await _drive.WaitUntilAsync(() => service.GetState().Account is { SignedIn: true, Starting: false }, "the stored sign-in resumed");
        Assert.False(service.GetState().Account.StoredSecretsLocked);
        Assert.Null(service.GetState().Problem);
        Assert.Equal(code, service.ShowCode());
        Assert.Contains("nothing to start afresh", (await Assert.ThrowsAsync<ServiceException>(() => service.StartAfreshAsync())).Message, StringComparison.Ordinal);
        await service.DisposeAsync();

        // Gone for good this time. Starting afresh is the user's choice: what was kept is set aside whole, not deleted,
        // a new key is made, and DA Drive is signed out with nothing wrong.
        _drive.Keyring.TakeAway();
        await using var again = _drive.CreateService();
        await again.StartAsync(Ct);
        Assert.True(again.GetState().Account.StoredSecretsLocked);
        await again.StartAfreshAsync();
        await _drive.WaitUntilAsync(() => !again.GetState().Account.Starting && !again.GetState().Account.StoredSecretsLocked, "started afresh");
        state = again.GetState();
        Assert.False(state.Account.SignedIn);
        Assert.Null(state.Problem);
        var aside = Assert.Single(Directory.GetDirectories(Path.GetDirectoryName(_drive.Paths.VaultDirectory)!, "vault.set-aside-*"));
        Assert.Equal(kept, Directory.GetFiles(aside).Select(Path.GetFileName).Order());

        // Signed in again in the browser, it works as on a new computer: no code is held, and one can be entered.
        await again.BeginSignInAsync();
        await _drive.WaitUntilAsync(() => again.GetState().Account.SignInUrl is not null, "the sign-in link");
        _drive.Proton.SignInInBrowser(again.GetState().Account.SignInUrl!);
        await _drive.WaitUntilAsync(() => again.GetState().Account.SignedIn, "signed in again");
        Assert.False(again.GetState().Code!.Held);
        await again.EnterCodeAsync(code, Ct);
        Assert.Equal(code, again.ShowCode());
    }

    [Fact]
    public async Task A_vault_folder_that_cannot_be_used_is_said_as_that_and_can_be_tried_again()
    {
        // Something is where the vault's folder would be, and is not a folder (as good as one this user cannot use).
        Directory.CreateDirectory(Path.GetDirectoryName(_drive.Paths.VaultDirectory)!);
        await File.WriteAllTextAsync(_drive.Paths.VaultDirectory, "not a folder", Ct);
        await using var service = _drive.CreateService();
        await service.StartAsync(Ct);

        // The start ends, and says what is wrong and where; signing in is refused with the same words, and the way on
        // that is offered is one that is there.
        var state = service.GetState();
        Assert.False(state.Account.Starting);
        Assert.True(state.Account.KeyringUnavailable);
        Assert.Contains("cannot use the folder it keeps its secrets in (" + _drive.Paths.VaultDirectory + ")", state.Problem, StringComparison.Ordinal);
        Assert.Equal(state.Problem, (await Assert.ThrowsAsync<ServiceException>(() => service.BeginSignInAsync())).Message);

        // Put right, and tried again: nothing is wrong, and signing in works.
        File.Delete(_drive.Paths.VaultDirectory);
        await service.RetryKeyringAsync();
        await _drive.WaitUntilAsync(() => !service.GetState().Account.Starting && !service.GetState().Account.KeyringUnavailable, "the vault in use");
        Assert.Null(service.GetState().Problem);
        await service.BeginSignInAsync();
        await _drive.WaitUntilAsync(() => service.GetState().Account.SignInUrl is not null, "the sign-in link");
    }

    [Fact]
    public async Task Without_the_keyring_nobody_is_signed_in()
    {
        // No keyring answers: DA Drive starts, says so, and does not sign anyone in. Nothing is asked of Proton, and no
        // sign-in page is made: a sign-in held in memory only is not a way DA Drive runs.
        _drive.Keyring.Unavailable = KeyringProblem.NoService;
        await using var service = _drive.CreateService();
        await service.StartAsync(Ct);
        Assert.Contains("No keyring answered in this desktop session", service.GetState().Problem, StringComparison.Ordinal);
        var requests = _drive.Proton.Requests.Count;
        var refused = await Assert.ThrowsAsync<ServiceException>(() => service.BeginSignInAsync());
        Assert.Contains("DA Drive does not sign in without it", refused.Message, StringComparison.Ordinal);
        var state = service.GetState();
        Assert.False(state.Account.SignInInProgress);
        Assert.Null(state.Account.SignInUrl);
        Assert.False(state.Account.SignedIn);
        Assert.Equal(requests, _drive.Proton.Requests.Count);

        // The keyring is put right and tried again: nothing is wrong any more.
        _drive.Keyring.Unavailable = null;
        await service.RetryKeyringAsync();
        await _drive.WaitUntilAsync(() => !service.GetState().Account.Starting && !service.GetState().Account.KeyringUnavailable, "the keyring in use");
        Assert.Null(service.GetState().Problem);

        // With the keyring in use, signing in works, and is kept.
        await service.BeginSignInAsync();
        await _drive.WaitUntilAsync(() => service.GetState().Account.SignInUrl is not null, "the sign-in link");
        _drive.Proton.SignInInBrowser(service.GetState().Account.SignInUrl!);
        await _drive.WaitUntilAsync(() => service.GetState().Account.SignedIn, "signed in");
        Assert.NotEmpty(Directory.GetFiles(_drive.Paths.VaultDirectory));
    }

    [Fact]
    public async Task A_sync_folder_goes_both_ways_through_Protons_engine()
    {
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);

        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "from here.txt"), "made here");
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "from here.txt"), "the local file uploaded");

        // Added on the Drive, as from another device: it reaches the folder through the change feed.
        var elsewhere = _drive.Folder.Combine("from there.txt");
        await ProtonDriveHarness.WriteOldAsync(elsewhere, "made elsewhere");
        service.StartUpload(elsewhere, remote);
        await _drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "from there.txt")), "the Drive's file downloaded");
        Assert.Equal("made elsewhere", await File.ReadAllTextAsync(Path.Combine(local, "from there.txt"), Ct));

        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        Assert.Empty(_drive.Proton.Unexpected);
        NothingWentToReports();
        OnlyTheHeadersTechnicalSays();
    }

    /// <summary>
    /// Nothing was sent to Proton's reports, statistics or metrics (/data/, /core/v4/reports/), and nothing asked to
    /// send anything there only to be refused (21 December 2026); nor was Sentry, the error reporting library Proton's
    /// engine is built with, loaded (it is not beside the tests, as it is not beside the service: anything that went
    /// into it would have failed).
    /// </summary>
    private void NothingWentToReports()
    {
        Assert.DoesNotContain(AppDomain.CurrentDomain.GetAssemblies(), a => a.GetName().Name?.StartsWith("Sentry", StringComparison.OrdinalIgnoreCase) == true);
        Assert.DoesNotContain(_drive.Proton.Requests, r => r.Uri.AbsolutePath.StartsWith("/data", StringComparison.OrdinalIgnoreCase)
            || r.Uri.AbsolutePath.Contains("/reports", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(_drive.Log.Lines, line => line.Contains("Refused a request to Proton's reports", StringComparison.Ordinal));
    }

    /// <summary>
    /// Every request carries what TECHNICAL.md ("What DA Drive sends") says, and nothing more (21 December 2026): DA
    /// Drive's own name and version, Proton's SDK's version on what goes through it, a fixed language whatever the
    /// computer's, the session and its token once signed in, a storage token on file blocks, and what a body needs. No
    /// operating system (the User-Agent is "DADrive/" and the version, since 22 December 2026 without "(Linux)"),
    /// architecture, runtime or user. (The network stack adds what it accepts compressed, and Proton's own cookies
    /// back; this stand-in sits in its place.)
    /// </summary>
    private void OnlyTheHeadersTechnicalSays()
    {
        var sdk = "dotnet-csharp@" + typeof(Proton.Drive.Sdk.ProtonDriveClient).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .Cast<System.Reflection.AssemblyInformationalVersionAttribute>().Single().InformationalVersion;
        Assert.Matches(@"^dotnet-csharp@0\.32\.1-rust\+[0-9a-f]{40}$", sdk);
        Assert.Equal("DADrive/" + ProtonApi.Version, ProtonApi.UserAgent);
        var fixedValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = ProtonApi.UserAgent,
            ["x-pm-appversion"] = ProtonApi.AppVersion,
            ["Accept-Language"] = "en-US, en",
            ["x-pm-locale"] = "en-US",
            ["Accept"] = "application/vnd.protonmail.api+json",
            ["x-pm-drive-sdk-version"] = sdk,
        };
        string[] others = ["x-pm-uid", "Authorization", "pm-storage-token", "Content-Type", "Content-Length"];

        Assert.NotEmpty(_drive.Proton.Requests);
        foreach (var request in _drive.Proton.Requests)
        {
            foreach (var (name, value) in request.Headers)
            {
                if (fixedValues.TryGetValue(name, out var expected))
                {
                    Assert.True(expected == value, $"{request.Method} {request.Uri.AbsolutePath}: {name}: {value}");
                }
                else
                {
                    Assert.True(others.Contains(name, StringComparer.OrdinalIgnoreCase), $"{request.Method} {request.Uri.AbsolutePath} carries {name}: {value}");
                }
            }

            Assert.Equal(ProtonApi.UserAgent, request.Headers.GetValueOrDefault("User-Agent"));
            Assert.Equal(ProtonApi.AppVersion, request.Headers.GetValueOrDefault("x-pm-appversion"));
        }

        Assert.Contains(_drive.Proton.Requests, request => request.Headers.ContainsKey("x-pm-drive-sdk-version"));
    }

    /// <summary>An upload's last request: the one that makes the new file the one on the Drive.</summary>
    private static bool IsLastOfAnUpload(HttpRequestMessage request) =>
        request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.Contains("/files/", StringComparison.Ordinal) && request.RequestUri.AbsolutePath.Contains("/revisions/", StringComparison.Ordinal);

    [Fact]
    public async Task A_stop_as_an_upload_reaches_the_Drive_waits_for_its_answer_and_the_file_is_not_there_twice_afterwards()
    {
        // The stop used to cancel the engine at once. Landing between Proton taking an upload's last request and the
        // engine having the answer, it left the file on the Drive without the engine knowing: at the next start the
        // engine found a file on each side, took them for two, and kept both, one as "… (# Name clash …)".
        var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        // Proton has taken the last request (the file is on the Drive) and its answer is on its way, for a moment.
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.Proton.HoldAnswer = request =>
        {
            if (!IsLastOfAnUpload(request))
            {
                return null;
            }

            taken.TrySetResult();

            return answer.Task;
        };
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "report.txt"), "written just before the stop");
        await taken.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);

        // The service is stopped at that very moment; the answer comes a little after the stop was asked for.
        var stop = service.DisposeAsync().AsTask();
        await Task.Delay(TimeSpan.FromMilliseconds(250), Ct);
        Assert.False(stop.IsCompleted, "the stop did not wait for the answer on its way");
        answer.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        _drive.Proton.HoldAnswer = null;

        await using var again = await _drive.StartServiceAsync(signIn: false);
        await _drive.WaitUntilAsync(() => again.GetState().Folders.SingleOrDefault()?.Status == FolderStatus.UpToDate, "up to date after the restart");
        Assert.Equal(["report.txt"], Directory.EnumerateFiles(local).Select(Path.GetFileName));
        Assert.Equal(["report.txt"], (await again.ListDriveAsync(remote, Ct)).Select(i => i.Name));
        Assert.Empty(_drive.Proton.Unexpected);
    }

    /// <summary>
    /// What a kill or a power cut at that moment does, as a stop that gives up waiting: the engine never learns that the
    /// upload was done. It kept the file twice after the next start, once under a "Name clash" name (or "Edit conflict",
    /// for a new version). The upload was noted before it was sent; the note left over has the two taken for one.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_whose_upload_gets_no_answer_in_time_goes_ahead_and_the_file_is_not_there_twice_after_the_next_start(bool newVersion)
    {
        var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        if (newVersion)
        {
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "report.txt"), "the first version");
        }

        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(async () => service.GetState().Status == OverallStatus.UpToDate && (await service.ListDriveAsync(remote, Ct)).Count == (newVersion ? 1 : 0), "up to date");

        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.Proton.HoldAnswer = request =>
        {
            if (!IsLastOfAnUpload(request))
            {
                return null;
            }

            taken.TrySetResult();

            return never.Task;
        };
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "report.txt"), "written just before the stop");
        await taken.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);

        // The stop still ends, within seconds.
        var stopped = System.Diagnostics.Stopwatch.StartNew();
        await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.InRange(stopped.Elapsed, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(12));
        _drive.Proton.HoldAnswer = null;
        never.TrySetCanceled(Ct);

        await using var again = await _drive.StartServiceAsync(signIn: false);
        await _drive.WaitUntilAsync(
            async () => again.GetState().Folders.SingleOrDefault()?.Status == FolderStatus.UpToDate && (await again.ListDriveAsync(remote, Ct)).Count == 1,
            () => $"up to date after the next start, with {string.Join(", ", Directory.EnumerateFiles(local).Select(Path.GetFileName))} here");
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);

        Assert.Equal(["report.txt"], Directory.EnumerateFiles(local).Select(Path.GetFileName));
        Assert.Equal(["report.txt"], (await again.ListDriveAsync(remote, Ct)).Select(i => i.Name));
        Assert.Equal("written just before the stop", await File.ReadAllTextAsync(Path.Combine(local, "report.txt"), Ct));
        Assert.Empty(_drive.Proton.Unexpected);
    }

    /// <summary>
    /// A note outlives its upload by a few seconds: a kill in that time leaves it, for an upload the engine did record.
    /// At the next start that changes nothing; and a file edited while DA Drive was not running goes up as its next
    /// version, not as an edit conflict.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_note_left_of_an_upload_the_engine_did_record_changes_nothing_at_the_next_start(bool editedMeanwhile)
    {
        var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "report.txt"), "uploaded and recorded");
        await _drive.WaitUntilAsync(async () => service.GetState().Status == OverallStatus.UpToDate && (await service.ListDriveAsync(remote, Ct)).Count == 1, "uploaded");
        var file = (await service.ListDriveAsync(remote, Ct)).Single().Id;
        await service.DisposeAsync();

        // A stop in order drops the notes of answered uploads; a kill a moment after the answer leaves its note, as here.
        var vault = await DADrive.Secrets.SecretVault.OpenAsync(_drive.Keyring, _drive.Paths.VaultDirectory, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Ct);
        Assert.Null(vault.ReadString("uploads-committing") is { } left && left != "[]" ? left : null);
        vault.WriteString("uploads-committing", System.Text.Json.JsonSerializer.Serialize(new[] { new[] { file, _drive.Proton.Drive.Find(file)!.ActiveRevisionId!, DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) } }));

        if (editedMeanwhile)
        {
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "report.txt"), "edited while DA Drive was not running");
        }

        var up = _drive.Proton.Requests.Count(r => r.Uri.AbsolutePath.StartsWith("/storage/blocks", StringComparison.Ordinal));
        await using var again = await _drive.StartServiceAsync(signIn: false);
        await _drive.WaitUntilAsync(
            () => again.GetState().Folders.SingleOrDefault()?.Status == FolderStatus.UpToDate && _drive.Proton.Drive.Find(file)!.Revisions.Count == (editedMeanwhile ? 2 : 1),
            () => $"up to date after the next start, with {string.Join(", ", Directory.EnumerateFiles(local).Select(Path.GetFileName))} here");
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);

        Assert.Equal(["report.txt"], Directory.EnumerateFiles(local).Select(Path.GetFileName));
        Assert.Equal(["report.txt"], (await again.ListDriveAsync(remote, Ct)).Select(i => i.Name));
        Assert.Equal(editedMeanwhile ? 2 : 1, _drive.Proton.Drive.Find(file)!.Revisions.Count);
        Assert.Equal(editedMeanwhile ? 1 : 0, _drive.Proton.Requests.Count(r => r.Uri.AbsolutePath.StartsWith("/storage/blocks", StringComparison.Ordinal)) - up);
        Assert.Empty(_drive.Proton.Unexpected);
    }

    [Fact]
    public async Task Uploading_many_files_does_not_ask_Proton_for_the_storage_use_for_each_of_them()
    {
        // The engine asks how much room is left before every upload, and again after it. Proton's own app answers
        // from what it keeps and refreshes every few minutes; asked of Proton each time, every file cost two more
        // requests (seen: a sync of a few thousand files spent most of its time there).
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        const int Files = 12;
        for (var i = 0; i < Files; i++)
        {
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, $"file {i:D2}.txt"), $"content {i}");
        }

        int Asked() => _drive.Proton.Requests.Count(r => r.Method == HttpMethod.Get && r.Uri.AbsolutePath == "/core/v4/users");
        var before = Asked();
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == Files, "all uploaded");
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        Assert.InRange(Asked() - before, 1, 3);
        Assert.Empty(_drive.Proton.Unexpected);
    }

    [Fact]
    public async Task A_change_made_on_the_Drive_page_reaches_the_sync_folder_without_waiting_for_the_change_feed_to_be_read()
    {
        // The change feed is read every ten minutes here (every minute and a half as shipped): only the look the
        // service asks for after its own change can bring these changes down in time.
        using var drive = new ProtonDriveHarness
        {
            Options = options => options with
            {
                EventsPollingInterval = TimeSpan.FromMinutes(10),
                EventsThrottleInterval = TimeSpan.FromSeconds(2),
                LookAfterOwnChange = TimeSpan.FromMilliseconds(200),
            },
        };
        await using var service = await drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(drive.Folder.Combine("Sync here")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "first name.txt"), "made here");
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "first name.txt"), "the local file uploaded");
        await drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        // Renamed on the Drive page; a folder made there; a file put there; the file trashed there.
        var file = (await service.ListDriveAsync(remote, Ct)).Single(i => i.Name == "first name.txt");
        await service.RenameDriveItemAsync(file.Id, "renamed on the page.txt", Ct);
        await drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "renamed on the page.txt")) && !File.Exists(Path.Combine(local, "first name.txt")), "the rename here");

        await service.CreateDriveFolderAsync(remote, "Made on the page", Ct);
        await drive.WaitUntilAsync(() => Directory.Exists(Path.Combine(local, "Made on the page")), "the new folder here");

        var elsewhere = drive.Folder.Combine("put there.txt");
        await ProtonDriveHarness.WriteOldAsync(elsewhere, "put on the Drive from its page");
        service.StartUpload(elsewhere, remote);
        await drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "put there.txt")), "the uploaded file here");

        await service.TrashDriveItemAsync(file.Id, Ct);
        await drive.WaitUntilAsync(() => !File.Exists(Path.Combine(local, "renamed on the page.txt")), "the removal here");
        Assert.Empty(drive.Proton.Unexpected);
    }

    [Fact]
    public async Task Transfers_from_the_drive_page_run_a_few_at_a_time_and_can_be_stopped_and_failures_stay_until_cleared()
    {
        await using var service = await _drive.StartServiceAsync();
        var root = service.DriveRoot()!;
        var sources = Directory.CreateDirectory(_drive.Folder.Combine("sources")).FullName;

        // Storage slow to answer: each upload takes a while.
        _drive.Proton.DelayFor = path => path.StartsWith("/storage/", StringComparison.Ordinal) ? TimeSpan.FromSeconds(3) : TimeSpan.Zero;
        var ids = new List<int>();
        for (var i = 0; i < 5; i++)
        {
            var source = Path.Combine(sources, $"file {i}.bin");
            await ProtonDriveHarness.WriteOldAsync(source, RandomNumberGenerator.GetBytes(1000));
            ids.Add(service.StartUpload(source, root));
        }

        TransferInfo Transfer(int id) => service.GetState().Transfers.Single(t => t.Id == id);
        await _drive.WaitUntilAsync(() => service.GetState().Transfers.Count(t => t.Status == ActivityStatus.InProgress) == 3, "three running");
        Assert.Equal(2, service.GetState().Transfers.Count(t => t.Status == ActivityStatus.Waiting));

        // One waiting and one running are stopped: at once, as far as the user can see, and neither reaches the Drive.
        var waiting = service.GetState().Transfers.First(t => t.Status == ActivityStatus.Waiting).Id;
        var running = service.GetState().Transfers.First(t => t.Status == ActivityStatus.InProgress).Id;
        service.CancelTransfer(waiting);
        service.CancelTransfer(running);
        Assert.Equal(ActivityStatus.Cancelled, Transfer(waiting).Status);
        Assert.Equal(ActivityStatus.Cancelled, Transfer(running).Status);

        await _drive.WaitUntilAsync(() => ids.All(id => Transfer(id).Status is ActivityStatus.Done or ActivityStatus.Cancelled), "the rest done");
        _drive.Proton.DelayFor = null;
        var names = (await service.ListDriveAsync(root, Ct)).Select(i => i.Name).ToList();
        Assert.Equal(3, names.Count(n => n.StartsWith("file ", StringComparison.Ordinal)));
        Assert.DoesNotContain(Transfer(waiting).Name, names);
        Assert.DoesNotContain(Transfer(running).Name, names);

        // A failure stays on the list until it is cleared.
        var failed = service.StartDownload("no-such-item", "x.bin", sources);
        await _drive.WaitUntilAsync(() => Transfer(failed).Status == ActivityStatus.Failed, "the failure");
        service.ClearTransfers();
        Assert.Empty(service.GetState().Transfers);
    }

    /// <summary>A long name in a script of three bytes a character syncs down: the engine's temporary name for it would not fit.</summary>
    [Fact]
    public async Task A_file_with_a_long_chinese_name_reaches_the_sync_folder()
    {
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);

        var name = new string('文', 80) + ".txt";
        var elsewhere = Path.Combine(Directory.CreateDirectory(_drive.Folder.Combine("elsewhere")).FullName, name);
        await ProtonDriveHarness.WriteOldAsync(elsewhere, "made elsewhere");
        service.StartUpload(elsewhere, remote);

        await _drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, name)), "the file downloaded");
        Assert.Equal("made elsewhere", await File.ReadAllTextAsync(Path.Combine(local, name), Ct));
    }

    /// <summary>
    /// Watching can fail in the moment the folder's engine is starting, before the service has taken the engine into
    /// use (a busy computer, a large folder). Taking it into use must not wipe that off the folder's card.
    /// </summary>
    [Fact]
    public async Task A_folder_whose_watching_fails_while_it_starts_still_says_so()
    {
        // Holds the service between "the engine has started" and "the engine is in use" until the failure is on the
        // folder's card: taking the engine into use must then leave it there.
        DADriveService? started = null;
        using var drive = new ProtonDriveHarness
        {
            Options = options => options with
            {
                AfterEngineStart = async _ =>
                {
                    for (var waited = System.Diagnostics.Stopwatch.StartNew(); waited.Elapsed < TimeSpan.FromSeconds(60) && !Shown();)
                    {
                        await Task.Delay(20, Ct);
                    }
                },
            },
        };
        bool Shown() => started?.GetState().Folders.SingleOrDefault()?.Problem?.Contains("limit on watched folders", StringComparison.Ordinal) == true;

        var local = Directory.CreateDirectory(drive.Folder.Combine("Sync here")).FullName;
        var failures = 0;
        var delays = DADrive.Sync.Linux.FileSystem.LinuxEventLogClient.RetryDelays;
        DADrive.Sync.Linux.FileSystem.Watcher.DirectoryTreeWatcher.FailAfterScan = root => root == local && Interlocked.Increment(ref failures) == 1 ? 28 /* ENOSPC */ : null;
        DADrive.Sync.Linux.FileSystem.LinuxEventLogClient.RetryDelays = [TimeSpan.FromSeconds(8)];
        try
        {
            await using var service = started = await drive.StartServiceAsync();
            var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
            await service.AddFolderAsync(local, remote, "Sync", Ct);

            // Adding returns once the engine is in use: the failure came before that, and is still on the card.
            Assert.Contains("limit on watched folders", service.GetState().Folders.Single().Problem, StringComparison.Ordinal);
            await drive.WaitUntilAsync(() => service.GetState().Folders.Single().Problem is null, "watching again");
        }
        finally
        {
            DADrive.Sync.Linux.FileSystem.Watcher.DirectoryTreeWatcher.FailAfterScan = null;
            DADrive.Sync.Linux.FileSystem.LinuxEventLogClient.RetryDelays = delays;
        }
    }

    /// <summary>
    /// Watching a folder can fail after it started, most often on the system's limit on watched folders. That is
    /// shown on the folder, watching is tried again, and what changed meanwhile still goes up.
    /// </summary>
    [Fact]
    public async Task A_folder_whose_watching_fails_says_so_and_is_watched_again()
    {
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        var failures = 0;
        var delays = DADrive.Sync.Linux.FileSystem.LinuxEventLogClient.RetryDelays;
        DADrive.Sync.Linux.FileSystem.Watcher.DirectoryTreeWatcher.FailAfterScan = root => root == local && Interlocked.Increment(ref failures) == 1 ? 28 /* ENOSPC */ : null;
        DADrive.Sync.Linux.FileSystem.LinuxEventLogClient.RetryDelays = [TimeSpan.FromSeconds(3)];
        try
        {
            await using var service = await _drive.StartServiceAsync();
            var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
            await service.AddFolderAsync(local, remote, "Sync", Ct);

            await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Problem?.Contains("limit on watched folders", StringComparison.Ordinal) == true, "the failure shown");
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "made meanwhile.txt"), "not missed");

            await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Problem is null, "watching again");
            await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "made meanwhile.txt"), "what changed meanwhile uploaded");
            Assert.Equal(2, failures);
        }
        finally
        {
            DADrive.Sync.Linux.FileSystem.Watcher.DirectoryTreeWatcher.FailAfterScan = null;
            DADrive.Sync.Linux.FileSystem.LinuxEventLogClient.RetryDelays = delays;
        }
    }

    /// <summary>
    /// Third review, S42: watching has failed (the limit on watched folders), a file is made deep in a folder, and the
    /// folder is removed on the Drive. The engine was never told of the file, and the folder's own time sees only what
    /// is directly in it: the folder went to the Trash with the file, unsaid. It now stays until changes are noticed.
    /// </summary>
    [Fact]
    public async Task A_folder_removed_on_the_Drive_while_watching_has_failed_stays_with_what_was_made_meanwhile()
    {
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        Directory.CreateDirectory(Path.Combine(local, "Projects", "a", "b"));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "Projects", "a", "b", "old.txt"), "synced");
        var delays = DADrive.Sync.Linux.FileSystem.LinuxEventLogClient.RetryDelays;
        DADrive.Sync.Linux.FileSystem.Watcher.DirectoryTreeWatcher.FailAfterScan = root => root == local ? 28 /* ENOSPC */ : null;
        DADrive.Sync.Linux.FileSystem.LinuxEventLogClient.RetryDelays = [TimeSpan.FromHours(1)];
        try
        {
            await using var service = await _drive.StartServiceAsync();
            var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
            await service.AddFolderAsync(local, remote, "Sync", Ct);
            // The whole tree up first: what is made here is then the one thing the engine was never told of.
            await _drive.WaitUntilAsync(
                async () => service.GetState().Folders.Single().Problem?.Contains("limit on watched folders", StringComparison.Ordinal) == true
                    && await OnDriveAsync(service, remote, "Projects", "a", "b", "old.txt"),
                () => $"the folder synced, and watching it failed ({service.GetState().Folders.Single()})");
            await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().ItemsLeft is null, "nothing left to sync");
            var projects = (await service.ListDriveAsync(remote, Ct)).Single(i => i.Name == "Projects");

            var made = Path.Combine(local, "Projects", "a", "b", "new.odt");
            await ProtonDriveHarness.WriteOldAsync(made, "never seen by the engine");
            await service.TrashDriveItemAsync(projects.Id, Ct);

            // The engine had its chance: the removal was refused, and the folder says so.
            await _drive.WaitUntilAsync(
                () => service.GetState().Folders.Single().NotSynced?.Contains("not being noticed", StringComparison.Ordinal) == true,
                () => $"the removal refused and said (not synced: {service.GetState().Folders.Single().NotSynced})");
            Assert.True(File.Exists(made), $"still here; here now: {string.Join(", ", Directory.GetFileSystemEntries(local, "*", SearchOption.AllDirectories).Select(e => Path.GetRelativePath(local, e)))}; in the Trash: {(Directory.Exists(_drive.TrashPath) ? string.Join(", ", Directory.GetFileSystemEntries(_drive.TrashPath, "*", SearchOption.AllDirectories).Select(e => Path.GetRelativePath(_drive.TrashPath, e))) : "nothing")}");
            Assert.Equal("never seen by the engine", await File.ReadAllTextAsync(made, Ct));
            Assert.False(Directory.Exists(Path.Combine(_drive.TrashPath, "files", "Projects")));
        }
        finally
        {
            DADrive.Sync.Linux.FileSystem.Watcher.DirectoryTreeWatcher.FailAfterScan = null;
            DADrive.Sync.Linux.FileSystem.LinuxEventLogClient.RetryDelays = delays;
        }
    }

    /// <summary>Whether the item at this path below a Drive folder is there.</summary>
    private static async Task<bool> OnDriveAsync(DADriveService service, string folderId, params string[] names)
    {
        var current = folderId;
        foreach (var name in names)
        {
            if ((await service.ListDriveAsync(current, Ct)).SingleOrDefault(i => i.Name == name) is not { } item)
            {
                return false;
            }

            current = item.Id;
        }

        return true;
    }

    /// <summary>
    /// The owner, 2026-12-05: what is in a sync folder is moved on the Drive page only within it. Moved one folder up,
    /// out of the sync folder, an item was removed from this computer (to the Trash) and kept on the Drive, which read
    /// as a bug. Refused; what is not in one moves anywhere, into one too.
    /// </summary>
    [Fact]
    public async Task An_item_in_a_sync_folder_is_moved_on_the_Drive_page_only_within_it()
    {
        await using var service = await _drive.StartServiceAsync();
        var above = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Projects", Ct);
        var remote = await service.CreateDriveFolderAsync(above, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        Directory.CreateDirectory(Path.Combine(local, "Sub"));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "Sub", "report.txt"), "report");
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(async () => await OnDriveAsync(service, remote, "Sub", "report.txt") && service.GetState().Status == OverallStatus.UpToDate, "synced");
        var sub = (await service.ListDriveAsync(remote, Ct)).Single(i => i.Name == "Sub").Id;
        var report = (await service.ListDriveAsync(sub, Ct)).Single(i => i.Name == "report.txt").Id;

        // Out of it, one folder up or anywhere else: refused, and nothing moves.
        foreach (var outside in new[] { above, service.DriveRoot()! })
        {
            var refused = await Assert.ThrowsAsync<ServiceException>(() => service.MoveDriveItemAsync(report, outside, Ct, isFolder: false));
            Assert.Contains("moved only within that folder", refused.Message, StringComparison.Ordinal);
        }

        Assert.Contains((await service.ListDriveAsync(sub, Ct)), i => i.Id == report);

        // Within it: moved, and here too.
        await service.MoveDriveItemAsync(report, remote, Ct, isFolder: false);
        await _drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "report.txt")) && !File.Exists(Path.Combine(local, "Sub", "report.txt")), "moved here too");

        // And the history says what happened, from where to where (it said "Done" beside the new folder).
        await _drive.WaitUntilAsync(() => service.GetState().Activity.Any(a => a.Name == "report.txt" && a.Direction == TransferDirection.MoveHere && a.Status == ActivityStatus.Done), "the move in the history");
        var line = service.GetState().Activity.First(a => a.Name == "report.txt" && a.Direction == TransferDirection.MoveHere);
        Assert.Equal(("Sub", "report.txt", ""), (line.OldFolder, line.OldName, line.Folder));

        // A move made here, too: said as made on the Drive.
        File.Move(Path.Combine(local, "report.txt"), Path.Combine(local, "Sub", "report.txt"));
        await _drive.WaitUntilAsync(() => service.GetState().Activity.Any(a => a.Name == "report.txt" && a.Direction == TransferDirection.MoveOnDrive && a.Status == ActivityStatus.Done), "the move here in the history");
        line = service.GetState().Activity.First(a => a.Name == "report.txt" && a.Direction == TransferDirection.MoveOnDrive);
        Assert.Equal(("", "Sub"), (line.OldFolder, line.Folder));

        // From outside into it: allowed, and it comes down.
        var source = _drive.Folder.Combine("from outside.txt");
        await File.WriteAllTextAsync(source, "outside", Ct);
        service.StartUpload(source, above);
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(above, Ct)).Any(i => i.Name == "from outside.txt"), "uploaded outside");
        var outsider = (await service.ListDriveAsync(above, Ct)).Single(i => i.Name == "from outside.txt").Id;
        await service.MoveDriveItemAsync(outsider, sub, Ct, isFolder: false);
        await _drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "Sub", "from outside.txt")), "brought into the sync folder");
    }

    [Fact]
    public async Task A_drive_folder_inside_or_around_a_synced_one_is_refused()
    {
        await using var service = await _drive.StartServiceAsync();
        var root = service.DriveRoot();
        var docs = await service.CreateDriveFolderAsync(root, "Docs", TestContext.Current.CancellationToken);
        var inside = await service.CreateDriveFolderAsync(docs, "Inside", TestContext.Current.CancellationToken);
        var beside = await service.CreateDriveFolderAsync(root, "Beside", TestContext.Current.CancellationToken);
        await service.AddFolderAsync(Directory.CreateDirectory(_drive.Folder.Combine("docs here")).FullName, docs, "Docs", TestContext.Current.CancellationToken);

        async Task<string> Refusal(string remote) => (await Assert.ThrowsAsync<ServiceException>(() =>
            service.AddFolderAsync(Directory.CreateDirectory(_drive.Folder.Combine("another")).FullName, remote, "x", TestContext.Current.CancellationToken))).Message;

        Assert.Contains("inside one that is already synced", await Refusal(inside));
        Assert.Contains("holds one that is already synced", await Refusal(root));

        // A folder beside it is fine.
        await service.AddFolderAsync(Directory.CreateDirectory(_drive.Folder.Combine("beside here")).FullName, beside, "Beside", TestContext.Current.CancellationToken);
        Assert.Equal(2, service.GetState().Folders.Count);
    }
}
