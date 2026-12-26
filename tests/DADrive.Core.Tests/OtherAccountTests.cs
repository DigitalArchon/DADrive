// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A computer set up for one Proton account, and a sign-in that turns out to be for another: the browser was signed
/// in to the user's other account, or the server says so (which account a sign-in is for is only ever the server's
/// word). The sync folders, the DA Drive code and the keys of encrypted folders used to be removed there and then,
/// and said afterwards. Now nothing is removed and nothing synced until the user says which account the computer is for.
/// </summary>
public sealed class OtherAccountTests : EncryptedFolderSyncBase
{
    private async Task<DADriveService> SignedInAgainAsync(DADriveService ended)
    {
        // The session ended (signed out elsewhere, or by the server), and the user signs in again with the browser.
        A.Proton.SessionRevoked = true;
        await A.WaitUntilAsync(
            async () =>
            {
                // Found out at the next request; with nothing synced there is none unless something is asked.
                try
                {
                    await ended.ListDriveAsync(ended.DriveRoot(), Ct);
                }
                catch (ServiceException)
                {
                }

                return !ended.GetState().Account.SignedIn;
            },
            "the session ended");
        A.Proton.SessionRevoked = false;
        await ended.BeginSignInAsync();
        await A.WaitUntilAsync(() => ended.GetState().Account.SignInUrl is not null, "the sign-in link");
        A.Proton.SignInInBrowser(ended.GetState().Account.SignInUrl!);
        await A.WaitUntilAsync(() => ended.GetState().Account.SignedIn, "signed in");

        return ended;
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task Signed_in_to_another_account_nothing_is_removed_or_synced_until_the_user_says_which_account_the_computer_is_for()
    {
        var (a, aLocal, folder, _) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;
        var check = a.GetState().Code!.Check;
        var folderCheck = a.GetState().Folders.Single().EncryptionCheck;
        var keys = Directory.EnumerateFiles(A.Paths.VaultDirectory, "encrypted-*").Select(Path.GetFileName).ToList();
        Assert.Single(keys);

        // The next sign-in is for another account.
        A.Proton.AnswersAsUser = "user-2";
        await SignedInAgainAsync(a);

        // Asked, and nothing done: the folder is on the list, the code and the folder's key are where they were,
        // nothing is synced, and nothing can be set up meanwhile.
        var asked = a.GetState().Account.OtherAccount;
        Assert.Equal(new OtherAccountInfo(FakeProton.Email, Folders: 1, EncryptedFolders: 1, HasCode: true), asked);
        Assert.Equal(folder.RemoteFolderId, a.GetState().Folders.Single().RemoteFolderId);
        Assert.Equal(keys, Directory.EnumerateFiles(A.Paths.VaultDirectory, "encrypted-*").Select(Path.GetFileName));
        Assert.NotEmpty(Directory.EnumerateFiles(A.Paths.VaultDirectory, "code-*"));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(aLocal, "made meanwhile.txt"), Secret + "meanwhile");
        var other = Directory.CreateDirectory(A.Folder.Combine("Other")).FullName;
        foreach (var refused in new Func<Task>[]
        {
            () => a.AddFolderAsync(other, a.GetState().Folders.Single().RemoteFolderId, "x", Ct),
            () => a.AddNewEncryptedFolderAsync(other, "New", Ct),
            () => a.CreateCodeAsync(Ct),
            () => a.EnterCodeAsync(Encryption.DADriveCode.New().ToString(), Ct),
            () => a.ForgetCodeAsync(Ct),
            () => a.RemoveFolderAsync(a.GetState().Folders.Single().Id, Ct),
            () => a.ListDriveAsync(folder.RemoteFolderId, Ct),
        })
        {
            Assert.Contains("set up for another Proton account", (await Assert.ThrowsAsync<ServiceException>(refused)).Message, StringComparison.Ordinal);
        }

        var before = A.Proton.Drive.Nodes.Count;
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        Assert.Equal(before, A.Proton.Drive.Nodes.Count);
        Assert.NotEqual(FolderStatus.UpToDate, a.GetState().Folders.Single().Status);

        // "Sign in as the account this computer is set up for": this session is ended, everything stays, and with the
        // right account it all goes on as before, the file made meanwhile included.
        await a.SignInAsSetUpAccountAsync(Ct);
        await A.WaitUntilAsync(() => !a.GetState().Account.SignedIn, "signed out again");
        Assert.Contains($"Sign in as {FakeProton.Email}", a.GetState().Problem ?? a.GetState().Account.SignInError, StringComparison.Ordinal);
        Assert.Single(a.GetState().Folders);
        Assert.Equal(keys, Directory.EnumerateFiles(A.Paths.VaultDirectory, "encrypted-*").Select(Path.GetFileName));
        A.Proton.AnswersAsUser = FakeProton.UserId;
        await a.BeginSignInAsync();
        await A.WaitUntilAsync(() => a.GetState().Account.SignInUrl is not null, "the sign-in link");
        A.Proton.SignInInBrowser(a.GetState().Account.SignInUrl!);
        await A.WaitUntilAsync(() => a.GetState().Account.SignedIn && a.GetState().Status == OverallStatus.UpToDate, "syncing again with the account it is set up for");
        Assert.Null(a.GetState().Account.OtherAccount);
        Assert.Equal((check, folderCheck), (a.GetState().Code!.Check, a.GetState().Folders.Single().EncryptionCheck));
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Any(i => i.Name == "made meanwhile.txt"), "the file made meanwhile up, encrypted");

        // The other account again, and this time "this computer is for this account": only now is what was set up for
        // the first removed from the computer. Its files stay where they are.
        A.Proton.AnswersAsUser = "user-2";
        await SignedInAgainAsync(a);
        Assert.NotNull(a.GetState().Account.OtherAccount);
        await a.UseThisAccountAsync(Ct);
        Assert.Null(a.GetState().Account.OtherAccount);
        Assert.Empty(a.GetState().Folders);
        Assert.False(a.GetState().Code!.Held);
        Assert.Empty(Directory.EnumerateFiles(A.Paths.VaultDirectory, "encrypted-*"));
        Assert.Empty(Directory.EnumerateFiles(A.Paths.VaultDirectory, "code-*"));
        Assert.Equal(Secret + "kept", await File.ReadAllTextAsync(Path.Combine(aLocal, "kept.txt"), Ct));
        Assert.Equal(Secret + "meanwhile", await File.ReadAllTextAsync(Path.Combine(aLocal, "made meanwhile.txt"), Ct));

        // And the computer is this account's: it can be set up afresh.
        await a.CreateCodeAsync(Ct);
        Assert.NotEqual(check, a.GetState().Code!.Check);
        await Assert.ThrowsAsync<ServiceException>(() => a.UseThisAccountAsync(Ct));
        await Assert.ThrowsAsync<ServiceException>(() => a.SignInAsSetUpAccountAsync(Ct));
    }

    /// <summary>
    /// What one account sent from and to the Drive page, its files' names and folders among it, was shown to the next that
    /// signed in, where a session had ended without a sign-out and nothing was set up (review of 26 December 2026).
    /// </summary>
    [Fact]
    public async Task What_an_account_uploaded_and_downloaded_is_not_shown_to_the_next_one_signed_in()
    {
        await using var a = await A.StartServiceAsync();
        a.StartUpload(A.Folder.Combine("letter to a doctor.odt"), a.DriveRoot());
        await A.WaitUntilAsync(() => a.GetState().Activity is [{ Name: "letter to a doctor.odt", Status: ActivityStatus.Failed }], "the upload over");

        // The same account again: they are its own.
        await SignedInAgainAsync(a);
        Assert.Single(a.GetState().Activity);
        Assert.Single(a.GetState().Transfers);

        A.Proton.AnswersAsUser = "user-2";
        await SignedInAgainAsync(a);
        Assert.Null(a.GetState().Account.OtherAccount);
        Assert.Empty(a.GetState().Activity);
        Assert.Empty(a.GetState().Transfers);
    }

    /// <summary>
    /// The other account's Drive has none of the archives set up here, and says so: that was taken for "deleted for good",
    /// and still said once signed in to the right account again (review of 26 December 2026).
    /// </summary>
    [Fact]
    public async Task Nothing_is_asked_or_said_of_an_archive_while_another_account_is_signed_in()
    {
        A.Options = options => options with { ArchiveCopyLookEvery = TimeSpan.FromMilliseconds(200) };
        var a = await A.StartServiceAsync();
        await using var _a = a;
        var local = Directory.CreateDirectory(A.Folder.Combine("Projects")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "plan.txt"), "the plan");
        await a.ArchiveFolderAsync(new ArchiveRequest(local, "Projects", ArchiveEncryption.None), Ct);
        await A.WaitUntilAsync(() => a.GetState().Archives is [{ Paused: true, Archive.DoneUtc: not null }], "archived");
        var archive = a.GetState().Archives!.Single();
        var asked = 0;
        await A.WaitUntilAsync(() => Asked(), "asked about, as it is regularly");

        A.Proton.AnswersAsUser = "user-2";
        await SignedInAgainAsync(a);
        Assert.NotNull(a.GetState().Account.OtherAccount);
        await Task.Delay(TimeSpan.FromMilliseconds(500), Ct);
        asked = 0;
        A.Proton.FailWith = request =>
        {
            if (Names(request))
            {
                Interlocked.Increment(ref asked);
            }

            return null;
        };
        var refused = await Record.ExceptionAsync(() => a.UpdateArchiveAsync(archive.Id, code: null, passphrase: false, Ct));
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        Assert.Equal(0, Volatile.Read(ref asked));
        Assert.NotEqual(DADriveService.ArchiveDeletedText, refused?.Message);
        Assert.Equal((ArchiveCopy.There, null), (a.GetState().Archives!.Single().Archive!.Copy, a.GetState().Archives!.Single().Problem));

        bool Asked()
        {
            A.Proton.FailWith ??= request =>
            {
                if (Names(request))
                {
                    Interlocked.Increment(ref asked);
                }

                return null;
            };

            return Volatile.Read(ref asked) > 0;
        }

        bool Names(HttpRequestMessage request) => request.RequestUri!.AbsolutePath.Contains(archive.RemoteFolderId, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_nothing_set_up_another_account_is_simply_signed_in()
    {
        var a = await A.StartServiceAsync();
        await using var _a = a;
        A.Proton.AnswersAsUser = "user-2";
        await SignedInAgainAsync(a);
        Assert.Null(a.GetState().Account.OtherAccount);
        Assert.Null(a.GetState().Problem);
        await a.CreateCodeAsync(Ct);
    }
}
