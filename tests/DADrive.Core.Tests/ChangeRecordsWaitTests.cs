// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A sync folder is not synced while change records cannot check it: while its starting point is being read after they
/// are turned on or joined, and after a sign-out with them on, until they are joined again. Each time the user may say
/// to sync all the same (development-decisions review of 5 December, points 1 and 2).
/// </summary>
public sealed class ChangeRecordsWaitTests : ChangeRecordsSyncBase
{
    [Fact]
    [Trait("Attack", "Records")]
    public async Task A_folder_whose_starting_point_cannot_be_read_is_not_synced_meanwhile_and_one_that_was_read_is()
    {
        var a = await A.StartServiceAsync();
        await using var _ = a;
        var remoteX = await a.CreateDriveFolderAsync(a.DriveRoot(), "X", Ct);
        var remoteY = await a.CreateDriveFolderAsync(a.DriveRoot(), "Y", Ct);
        var localX = Directory.CreateDirectory(A.Folder.Combine("X here")).FullName;
        var localY = Directory.CreateDirectory(A.Folder.Combine("Y here")).FullName;
        await a.AddFolderAsync(localX, remoteX, "X", Ct);
        await a.AddFolderAsync(localY, remoteY, "Y", Ct);
        Directory.CreateDirectory(Path.Combine(localY, "Sub"));
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(remoteY, Ct)).Any(i => i.Name == "Sub"), "Sub uploaded");
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "up to date");
        var sub = (await a.ListDriveAsync(remoteY, Ct)).Single(i => i.Name == "Sub");

        // Y cannot be read through while the folders are read as found, for as long as the server likes.
        Server.SaidGone.Add(sub.Id);
        await a.CreateCodeAsync(Ct);
        await a.StartRecordsAsync(Ct);
        await A.WaitUntilAsync(() => a.GetState().Records!.Problem?.Contains("keeps trying", StringComparison.Ordinal) == true, "the failure said");

        // X was read: it syncs, as one that was read, whatever becomes of Y.
        await A.WaitUntilAsync(() => Folder(a, remoteX).Status == FolderStatus.UpToDate, "X syncing");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(localX, "in X.txt"), "made in X");
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(remoteX, Ct)).Any(i => i.Name == "in X.txt"), "a file made in X going up");

        // Y is not synced, and says why: a file the server puts there does not come down unchecked.
        Assert.Equal((FolderStatus.Starting, DADriveService.RecordsLearningText), (Folder(a, remoteY).Status, Folder(a, remoteY).Problem));
        Assert.StartsWith("One sync folder is not synced until", a.GetState().Records!.Waiting, StringComparison.Ordinal);
        Assert.False(a.GetState().Records!.WaitingForJoin);
        using var key = A.Proton.UnlockedAddressKey();
        ServerCrypto.PlantFile(Server, remoteY, "Invoice.pdf", Encoding.UTF8.GetBytes("planted"), key, FakeProton.Email);
        await FeedWentOnAsync();
        Assert.False(File.Exists(Path.Combine(localY, "Invoice.pdf")));

        // The user's word: Y syncs now, unchecked until it has been read through.
        await a.SyncWithoutRecordsCheckAsync(Ct);
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(localY, "Invoice.pdf")), "Y syncing, unchecked");
        Assert.Null(a.GetState().Records!.Waiting);

        // Read through once the server lets it: checked from then on.
        Server.SaidGone.Remove(sub.Id);
        await A.WaitUntilAsync(() => a.GetState().Records is { Busy: false, Problem: null }, "Y read through");
        ServerCrypto.PlantFile(Server, remoteY, "Second.pdf", Encoding.UTF8.GetBytes("planted again"), key, FakeProton.Email);
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 1, "the second planted file held");
        Assert.False(File.Exists(Path.Combine(localY, "Second.pdf")));
    }

    /// <summary>
    /// Lab run of 8 December: a folder whose starting point could not be read was taken off the list, and the records
    /// went on saying that not all folders could be read, though none waited any more.
    /// </summary>
    [Fact]
    [Trait("Attack", "Records")]
    public async Task A_folder_whose_starting_point_cannot_be_read_taken_off_the_list_leaves_nothing_said()
    {
        var a = await A.StartServiceAsync();
        await using var _ = a;
        var remoteX = await a.CreateDriveFolderAsync(a.DriveRoot(), "X", Ct);
        var remoteY = await a.CreateDriveFolderAsync(a.DriveRoot(), "Y", Ct);
        var localX = Directory.CreateDirectory(A.Folder.Combine("X here")).FullName;
        var localY = Directory.CreateDirectory(A.Folder.Combine("Y here")).FullName;
        await a.AddFolderAsync(localX, remoteX, "X", Ct);
        await a.AddFolderAsync(localY, remoteY, "Y", Ct);
        Directory.CreateDirectory(Path.Combine(localY, "Sub"));
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(remoteY, Ct)).Any(i => i.Name == "Sub"), "Sub uploaded");
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "up to date");
        Server.SaidGone.Add((await a.ListDriveAsync(remoteY, Ct)).Single(i => i.Name == "Sub").Id);
        await a.CreateCodeAsync(Ct);
        await a.StartRecordsAsync(Ct);
        await A.WaitUntilAsync(() => a.GetState().Records!.Problem?.Contains("keeps trying", StringComparison.Ordinal) == true, "the failure said");

        await a.RemoveFolderAsync(Folder(a, remoteY).Id, Ct);

        await A.WaitUntilAsync(() => a.GetState().Records is { Problem: null, Waiting: null }, () => "nothing said once Y is off the list; it says: " + a.GetState().Records!.Problem);
        Assert.True(Directory.Exists(localY));
    }

    [Fact]
    [Trait("Attack", "Records")]
    public async Task Signed_in_again_after_signing_out_with_records_on_the_folder_waits_until_the_code_is_pasted_and_a_web_edit_made_meanwhile_is_held()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _ = a;
        var code = a.ShowCode();

        // One file there before records were turned on (known to this computer alone), one made since (in its record
        // files on the Drive too).
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "recorded.txt"), "made with records on");
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(remote, Ct)).Any(i => i.Name == "recorded.txt"), "recorded.txt uploaded");
        var listed = await a.ListDriveAsync(remote, Ct);
        var before = listed.Single(i => i.Name == "before.txt");
        var recorded = listed.Single(i => i.Name == "recorded.txt");
        await a.SignOutAsync(Ct);

        // Both edited on the web while signed out.
        var web = await B.SignInAsync();
        await using var _web = web;
        var edited = B.Folder.Combine("edited.txt");
        await File.WriteAllTextAsync(edited, "edited on the web", Ct);
        await web.Browser.UploadNewVersionAsync(before.Id, edited, null, Ct);
        await web.Browser.UploadNewVersionAsync(recorded.Id, edited, null, Ct);

        // Signed in again: the folder is set up still, but waits, and says why; the edits do not come down.
        await SignInAgainAsync(a);
        await A.WaitUntilAsync(() => a.GetState().Folders.Single() is { Status: FolderStatus.Incomplete, Problem: DADriveService.RecordsMissingText }, "the folder waiting");
        Assert.True(a.GetState().Records!.WaitingForJoin);
        Assert.NotNull(a.GetState().Records!.Waiting);
        Assert.Equal(OverallStatus.NeedsAttention, a.GetState().Status);
        Assert.Equal("from before", await File.ReadAllTextAsync(Path.Combine(local, "before.txt"), Ct));

        // Still so after a restart.
        await a.DisposeAsync();
        a = await A.StartServiceAsync(signIn: false);
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().Problem == DADriveService.RecordsMissingText, "still waiting after a restart");

        // The code pasted again: the records go on where they were, the folder syncs held to them, and both web edits
        // are held, the copies here kept.
        await a.EnterCodeAsync(code, Ct);
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 2, "the web edits held");
        Assert.Equal(
            [("changed", before.Id), ("changed", recorded.Id)],
            a.GetState().Records!.HeldChanges.Select(h => (h.Change, h.Id)).OrderBy(h => h.Id == recorded.Id));
        Assert.True(a.GetState().Records!.On);
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().Problem is null && a.GetState().Records!.Waiting is null, "syncing again");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "after.txt"), "made after the code was pasted");
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(remote, Ct)).Any(i => i.Name == "after.txt"), "a file going up");
        Assert.Equal("from before", await File.ReadAllTextAsync(Path.Combine(local, "before.txt"), Ct));
        Assert.Equal("made with records on", await File.ReadAllTextAsync(Path.Combine(local, "recorded.txt"), Ct));
    }

    [Fact]
    [Trait("Attack", "Records")]
    public async Task Change_records_kept_over_a_sign_out_are_not_taken_up_with_another_code_and_the_folder_waits_for_them_to_be_joined()
    {
        var (a, _, _) = await FirstComputerAsync();
        await using var _a = a;
        await a.SignOutAsync(Ct);
        await SignInAgainAsync(a);
        await A.WaitUntilAsync(() => a.GetState().Records!.WaitingForJoin, "the folder waiting");

        // Another code: the records kept are of record files it does not open. Forgotten; the folder still waits.
        await a.CreateCodeAsync(Ct);
        Assert.False(a.GetState().Records!.On);
        Assert.True(a.GetState().Records!.WaitingForJoin);
        Assert.Equal(DADriveService.RecordsMissingText, a.GetState().Folders.Single().Problem);
        Assert.Null(a.GetState().Records!.Problem);
    }

    [Fact]
    [Trait("Attack", "Records")]
    public async Task Signed_in_again_after_signing_out_with_records_on_the_user_may_sync_without_them_and_is_not_asked_again()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _ = a;
        var before = (await a.ListDriveAsync(remote, Ct)).Single(i => i.Name == "before.txt");
        await a.SignOutAsync(Ct);
        var web = await B.SignInAsync();
        await using var _web = web;
        var edited = B.Folder.Combine("edited.txt");
        await File.WriteAllTextAsync(edited, "edited on the web", Ct);
        await web.Browser.UploadNewVersionAsync(before.Id, edited, null, Ct);

        await SignInAgainAsync(a);
        await A.WaitUntilAsync(() => a.GetState().Records!.WaitingForJoin, "the folder waiting");

        // The user's word: synced without the records, which are off here from now on.
        await a.SyncWithoutRecordsCheckAsync(Ct);
        await A.WaitUntilAsync(async () => await File.ReadAllTextAsync(Path.Combine(local, "before.txt"), Ct) == "edited on the web", "the web edit coming down");
        Assert.Null(a.GetState().Records!.Waiting);
        Assert.False(a.GetState().Records!.On);

        // Not asked again after a restart, nor after the next sign-out and sign-in.
        await a.DisposeAsync();
        a = await A.StartServiceAsync(signIn: false);
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "syncing after a restart");
        await a.SignOutAsync(Ct);
        await SignInAgainAsync(a);
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "syncing after signing in again");
        Assert.Null(a.GetState().Records!.Waiting);
    }

    [Fact]
    public async Task Signing_out_with_records_off_leaves_nothing_waiting()
    {
        var a = await A.StartServiceAsync();
        await using var _ = a;
        var remote = await a.CreateDriveFolderAsync(a.DriveRoot(), "Sync", Ct);
        var local = Directory.CreateDirectory(A.Folder.Combine("Sync on A")).FullName;
        await a.AddFolderAsync(local, remote, "Sync", Ct);
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "up to date");

        await a.SignOutAsync(Ct);
        await SignInAgainAsync(a);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "after.txt"), "made after signing in");
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(remote, Ct)).Any(i => i.Name == "after.txt"), "a file going up");
        Assert.Null(a.GetState().Records!.Waiting);
    }

    private static FolderInfo Folder(DADriveService service, string remoteId) => service.GetState().Folders.Single(f => f.RemoteFolderId == remoteId);

    private async Task SignInAgainAsync(DADriveService a)
    {
        await a.BeginSignInAsync();
        await A.WaitUntilAsync(() => a.GetState().Account.SignInUrl is not null, "the sign-in link");
        A.Proton.SignInInBrowser(a.GetState().Account.SignInUrl!);
        await A.WaitUntilAsync(() => a.GetState().Account.SignedIn, "signed in again");
    }
}
