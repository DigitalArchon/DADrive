// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;
using DADrive.Core.Backend;
using DADrive.Ipc;
using DADrive.Secrets;
using DADrive.Sync.Linux.FileSystem;
using Microsoft.Extensions.Logging.Abstractions;

namespace DADrive.Core.Tests;

/// <summary>
/// A folder upload that is not done when DA Drive ends (closed, updated, killed): it is on the list again afterwards, and
/// Resume goes on from there (the owner, 2026-12-26: closed for an update, everything was to be chosen and compared anew).
/// </summary>
public sealed class FolderUploadRestartTests : FolderUploadTestBase
{
    private const string Ended = "DA Drive ended before this was done.";

    private IReadOnlyList<string> Kept => Directory.Exists(A.Paths.VaultDirectory) ? Directory.GetFiles(A.Paths.VaultDirectory, UnfinishedUploads.ItemPrefix + "*") : [];

    /// <summary>Lets so many files be made on the Drive, and holds the next: what goes up is not done until it is let go.</summary>
    private (Func<int> Asked, Action LetGo) HeldAfter(int files)
    {
        var asked = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.Proton.HoldAnswer = request => MakesAFile(request) && Interlocked.Increment(ref asked) > files ? release.Task : null;

        return (() => Volatile.Read(ref asked), () =>
        {
            A.Proton.HoldAnswer = null;
            release.TrySetResult();
        });
    }

    /// <summary>An upload of four files, of which three are up and the last is on its way.</summary>
    private async Task<(string Source, int Transfer, Action LetGo)> NearlyDoneAsync(DADriveService service, string into, DrivePlace place)
    {
        var source = Source("Trip", ("one.txt", "1"), ("two.txt", "22"), ("Day 1/three.txt", "333"), ("film.mkv", new string('f', 5000)));
        var (asked, letGo) = HeldAfter(3);
        var transfer = service.StartUploadFolder(source, into, place);
        await A.WaitUntilAsync(() => asked() == 4 && service.GetState().Transfers.Single(t => t.Id == transfer).Folder is { Done: 3 }, "three files up, and the last on its way");

        return (source, transfer, letGo);
    }

    private int _fetched;

    private void CountWhatIsFetched() => A.Proton.HoldAnswer = request =>
    {
        if (request.Method == HttpMethod.Get && request.RequestUri!.Host == FakeDrive.StorageHost)
        {
            Interlocked.Increment(ref _fetched);
        }

        return null;
    };

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Closed_or_killed_as_it_goes_up_it_is_on_the_list_again_and_Resume_sends_the_rest(bool encrypted, bool killed)
    {
        string? privateFolder = null;
        DADriveService a;
        if (encrypted)
        {
            (a, _, var folder, _) = await FirstComputerAsync(("kept.txt", "kept"));
            privateFolder = folder.RemoteFolderId;

            // Synced, it would bring down here what is uploaded into it: what the upload fetches is counted below.
            await a.SetFolderPausedAsync(folder.Id, true, Ct);
            await a.DisposeAsync();
            a = await A.StartServiceAsync(signIn: false, before: s => s.KeepUploadsEvery = TimeSpan.FromMilliseconds(100));
        }
        else
        {
            a = await A.StartServiceAsync(before: s => s.KeepUploadsEvery = TimeSpan.FromMilliseconds(100));
        }

        var into = privateFolder ?? a.DriveRoot();
        var (source, _, letGo) = await NearlyDoneAsync(a, into, new DrivePlace(encrypted ? "Private" : "", encrypted ? [a.DriveRoot(), into] : [into]));
        var vault = await SecretVault.OpenAsync(A.Keyring, A.Paths.VaultDirectory, NullLogger.Instance, Ct);
        var item = "";
        await A.WaitUntilAsync(
            () =>
            {
                // What was sent is kept only where the Drive cannot say what a file holds.
                item = vault.Names(UnfinishedUploads.ItemPrefix) is [var one] ? one : "";
                using var record = item.Length == 0 ? null : JsonDocument.Parse(vault.Read(item)!);

                return record is not null && record.RootElement.GetProperty("Destination").GetString() is not null
                    && record.RootElement.GetProperty("Folders").EnumerateObject().Count() == 1
                    && record.RootElement.GetProperty("Sent").EnumerateObject().Count() == (encrypted ? 3 : 0);
            },
            "what is up written down");
        Assert.DoesNotContain("Trip", File.ReadAllText(Kept.Single(), System.Text.Encoding.Latin1), StringComparison.Ordinal);
        var asItWas = vault.Read(item)!;
        await a.DisposeAsync();
        letGo();
        if (killed)
        {
            // Nothing was written as it ended: there is what was written on the way.
            vault.Write(item, asItWas);
        }

        await using var b = await A.StartServiceAsync(signIn: false);
        var line = Assert.Single(b.GetState().Transfers);
        Assert.Equal(
            (ActivityStatus.Cancelled, "Trip", TransferDirection.Upload, true, Ended + " What went up is on your Drive, in \"Trip\". Resume goes on from there."),
            (line.Status, line.Name, line.Direction, line.CanResume, line.Error));
        var told = Assert.Single(b.GetState().Activity, l => l.Transfer is not null);
        Assert.Equal((line.Error, Path.GetDirectoryName(source), encrypted ? "Drive: Private" : "Drive"), (told.Error, told.Transfer!.Here, told.Transfer.There));

        CountWhatIsFetched();
        var done = await EndedAsync(A, b, b.ResumeTransfer(line.Id));
        Assert.Equal((ActivityStatus.Done, "Uploaded 1 file; 3 were there already (same name and content)"), (done.Status, done.Outcome ?? done.Error));
        Assert.Equal(0, _fetched);
        A.Proton.HoldAnswer = null;
        Assert.Equal(FolderContent.Of(source), await OnDriveAsync(b, (await NamedAsync(b, into, "Trip")).Id));

        // Done, there is nothing left of it, also after another start.
        await A.WaitUntilAsync(() => Kept.Count == 0, "its record gone");
        await b.DisposeAsync();
        await using var c = await A.StartServiceAsync(signIn: false);
        Assert.Empty(c.GetState().Transfers);
    }

    [Fact]
    public async Task One_that_waited_its_turn_is_there_too_and_starts_when_it_is_resumed()
    {
        var a = await A.StartServiceAsync();
        var (asked, letGo) = HeldAfter(0);
        foreach (var i in Enumerable.Range(0, 3))
        {
            var path = A.Folder.Combine($"busy {i}.txt");
            File.WriteAllText(path, "busy");
            a.StartUpload(path, a.DriveRoot());
        }

        await A.WaitUntilAsync(() => asked() == 3, "every place taken");
        var source = Source("Trip", ("one.txt", "1"));
        a.StartUploadFolder(source, a.DriveRoot(), new DrivePlace("", [a.DriveRoot()]));
        await A.WaitUntilAsync(() => Kept.Count == 1, "it is written down as it waits");
        await a.DisposeAsync();
        letGo();

        await using var b = await A.StartServiceAsync(signIn: false);
        var line = Assert.Single(b.GetState().Transfers);
        Assert.Equal((ActivityStatus.Cancelled, true, Ended + " Resume starts it again."), (line.Status, line.CanResume, line.Error));
        var done = await EndedAsync(A, b, b.ResumeTransfer(line.Id));
        Assert.Equal((ActivityStatus.Done, "Uploaded 1 file"), (done.Status, done.Outcome ?? done.Error));
        Assert.Equal(FolderContent.Of(source), await OnDriveAsync(b, (await NamedAsync(b, b.DriveRoot(), "Trip")).Id));
    }

    [Fact]
    public async Task Another_folder_at_its_place_by_then_is_not_sent_and_the_line_keeps_what_it_says()
    {
        var a = await A.StartServiceAsync();
        var (source, _, letGo) = await NearlyDoneAsync(a, a.DriveRoot(), new DrivePlace("", [a.DriveRoot()]));
        await a.DisposeAsync();
        letGo();
        var kept = A.Folder.Combine("kept");
        Directory.Move(source, kept);
        Source("Trip", ("not chosen.txt", "somebody else's"));

        var b = await A.StartServiceAsync(signIn: false);
        var refused = await EndedAsync(A, b, b.ResumeTransfer(b.GetState().Transfers.Single().Id));
        Assert.Equal((ActivityStatus.Failed, true), (refused.Status, refused.CanResume));
        Assert.StartsWith("The folder at that place on this computer is not the one this upload was started with.", refused.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(await b.ListDriveAsync((await NamedAsync(b, b.DriveRoot(), "Trip")).Id, Ct), i => i.Name == "not chosen.txt");
        await b.DisposeAsync();

        await using var c = await A.StartServiceAsync(signIn: false);
        var again = Assert.Single(c.GetState().Transfers);
        Assert.Equal((ActivityStatus.Failed, true, refused.Error), (again.Status, again.CanResume, again.Error));
        Directory.Delete(source, recursive: true);
        Directory.Move(kept, source);
        var done = await EndedAsync(A, c, c.ResumeTransfer(again.Id));
        Assert.Equal((ActivityStatus.Done, "Uploaded 1 file; 3 were there already (same name and content)"), (done.Status, done.Outcome ?? done.Error));
    }

    [Fact]
    public async Task Stopped_by_the_user_it_says_so_afterwards_and_cleared_it_is_not_there_again()
    {
        var a = await A.StartServiceAsync();
        var (_, transfer, letGo) = await NearlyDoneAsync(a, a.DriveRoot(), new DrivePlace("", [a.DriveRoot()]));
        a.CancelTransfer(transfer);
        letGo();
        await A.WaitUntilAsync(() => a.GetState().Transfers.Single() is { Status: ActivityStatus.Cancelled, CanResume: true }, "stopped, with Resume");
        var said = a.GetState().Transfers.Single().Error;
        await a.DisposeAsync();

        var b = await A.StartServiceAsync(signIn: false);
        var line = Assert.Single(b.GetState().Transfers);
        Assert.Equal((ActivityStatus.Cancelled, true, said), (line.Status, line.CanResume, line.Error));
        Assert.DoesNotContain(Ended, said, StringComparison.Ordinal);
        b.ClearTransfers();
        await A.WaitUntilAsync(() => Kept.Count == 0, "its record gone");
        await b.DisposeAsync();

        await using var c = await A.StartServiceAsync(signIn: false);
        Assert.Empty(c.GetState().Transfers);
        Assert.DoesNotContain(c.GetState().Activity, l => l.Transfer is not null);
    }

    /// <summary>What was just pressed counts, also where the run, or the deleting, is not over when DA Drive ends.</summary>
    [Fact]
    public async Task Stopped_and_cleared_right_before_DA_Drive_ends_it_is_as_the_user_left_it()
    {
        var a = await A.StartServiceAsync();
        var (_, transfer, letGo) = await NearlyDoneAsync(a, a.DriveRoot(), new DrivePlace("", [a.DriveRoot()]));
        a.CancelTransfer(transfer);
        await a.DisposeAsync();
        letGo();

        var b = await A.StartServiceAsync(signIn: false);
        var line = Assert.Single(b.GetState().Transfers);
        Assert.Equal((ActivityStatus.Cancelled, true), (line.Status, line.CanResume));
        Assert.DoesNotContain(Ended, line.Error ?? "", StringComparison.Ordinal);
        b.ClearTransfers();
        await b.DisposeAsync();
        Assert.Empty(Kept);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Signed_out_or_with_another_account_signed_in_nothing_is_kept_of_it(bool another)
    {
        var a = await A.StartServiceAsync();
        var (_, _, letGo) = await NearlyDoneAsync(a, a.DriveRoot(), new DrivePlace("", [a.DriveRoot()]));
        await A.WaitUntilAsync(() => Kept.Count == 1, "it is written down");
        await a.DisposeAsync();
        letGo();

        await using var b = await A.StartServiceAsync(signIn: false);
        Assert.Single(b.GetState().Transfers);
        if (!another)
        {
            // One that is not on the list goes too.
            File.Copy(Kept.Single(), Path.Combine(A.Paths.VaultDirectory, UnfinishedUploads.ItemPrefix + "other.bin"));
            await b.SignOutAsync(Ct);
            Assert.Empty(Kept);
        }
        else
        {
            A.Proton.SessionRevoked = true;
            await A.WaitUntilAsync(
                async () =>
                {
                    try
                    {
                        await b.ListDriveAsync(b.DriveRoot(), Ct);
                    }
                    catch (ServiceException)
                    {
                    }

                    return !b.GetState().Account.SignedIn;
                },
                "the session ended");
            Assert.Single(Kept);
            A.Proton.SessionRevoked = false;
            A.Proton.AnswersAsUser = "user-2";
            await b.BeginSignInAsync();
            await A.WaitUntilAsync(() => b.GetState().Account.SignInUrl is not null, "the sign-in link");
            A.Proton.SignInInBrowser(b.GetState().Account.SignInUrl!);
            await A.WaitUntilAsync(() => b.GetState().Account.SignedIn, "signed in");
            await A.WaitUntilAsync(() => Kept.Count == 0, "nothing kept of the other account's");
        }

        Assert.Empty(b.GetState().Transfers);
    }

    /// <summary>What is in an archive with a code of its own is not told of while its key is not here.</summary>
    /// <param name="byName">The archive was not the folder it was uploaded into, but the one of its name that was there.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task One_into_an_archive_with_its_own_code_is_told_of_only_when_that_is_open_again(bool byName)
    {
        var a = await A.StartServiceAsync();
        await a.CreateCodeAsync(Ct);
        var local = Directory.CreateDirectory(A.Folder.Combine("Tax")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "return.txt"), "a return");
        var code = DADrive.Encryption.DADriveCode.New().ToString();
        await a.ArchiveFolderAsync(new ArchiveRequest(local, "Tax papers", ArchiveEncryption.OwnCode, code, KeepKey: false), Ct);
        await A.WaitUntilAsync(() => a.GetState().Archives is [{ Archive: { DoneUtc: not null, KeyHere: false } }], "the archive done and its key forgotten");
        var archive = a.GetState().Archives![0];
        await a.UnlockArchiveAsync(archive.Id, code, passphrase: false, keep: false, Ct);
        Action letGo;
        if (byName)
        {
            var source = Source("Tax papers", ("one.txt", "1"), ("two.txt", "22"), ("Day 1/three.txt", "333"), ("film.mkv", new string('f', 5000)));
            var refused = await EndedAsync(A, a, a.StartUploadFolder(source, a.DriveRoot(), new DrivePlace("", [a.DriveRoot()])));
            Assert.Equal((ActivityStatus.Failed, true), (refused.Status, refused.CanResume));
            var (asked, release) = HeldAfter(3);
            letGo = release;
            var transfer = a.ResumeTransfer(refused.Id);
            await A.WaitUntilAsync(() => asked() == 4 && a.GetState().Transfers.Single(t => t.Id == transfer).Folder is { Done: 3 }, "three files up, and the last on its way");
        }
        else
        {
            (_, _, letGo) = await NearlyDoneAsync(a, archive.RemoteFolderId, new DrivePlace("Tax papers", [a.DriveRoot(), archive.RemoteFolderId]));
        }

        await a.DisposeAsync();
        letGo();

        await using var b = await A.StartServiceAsync(signIn: false);
        Assert.Single(Kept);
        Assert.Empty(b.GetState().Transfers);
        Assert.DoesNotContain(b.GetState().Activity, l => l.Transfer is not null);

        // Clearing the list takes off what it shows. And the transfers after it, however many, take neither it off the
        // list nor what is known of it away, which is that it is not to be shown.
        b.ClearTransfers();
        foreach (var i in Enumerable.Range(0, DADriveService.MaxTransferLines + 1))
        {
            b.StartTransfer($"small {i}", TransferDirection.Upload, (_, _) => Task.CompletedTask, activity: new(null, null));
        }

        await A.WaitUntilAsync(() => b.GetState().Transfers.All(t => t.Status == ActivityStatus.Done), "many others over");
        Assert.DoesNotContain(b.GetState().Transfers, t => t.CanResume);
        b.ClearTransfers();
        await b.UnlockArchiveAsync(archive.Id, code, passphrase: false, keep: false, Ct);
        var line = Assert.Single(b.GetState().Transfers);
        CountWhatIsFetched();
        var done = await EndedAsync(A, b, b.ResumeTransfer(line.Id));
        Assert.Equal((ActivityStatus.Done, "Uploaded 1 file; 3 were there already (same name and content)"), (done.Status, done.Outcome ?? done.Error));
        Assert.Equal(0, _fetched);
    }

    /// <summary>The list cleared as Resume is starting the next run (its folder is slow to open): that run is written down all the same.</summary>
    [Fact]
    public async Task Cleared_as_it_is_being_resumed_it_goes_on_and_is_written_down()
    {
        var a = await A.StartServiceAsync();
        var (_, transfer, letGo) = await NearlyDoneAsync(a, a.DriveRoot(), new DrivePlace("", [a.DriveRoot()]));
        a.CancelTransfer(transfer);
        await A.WaitUntilAsync(() => a.GetState().Transfers.Single() is { Status: ActivityStatus.Cancelled, CanResume: true }, "stopped, with Resume");
        letGo();
        using var opening = new ManualResetEventSlim();
        using var open = new ManualResetEventSlim();
        a.OpensUploadFolder = path =>
        {
            opening.Set();
            open.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);

            return FolderUpload.OpenFolder(path);
        };
        var (asked, letGoAgain) = HeldAfter(0);
        var resuming = Task.Run(() => a.ResumeTransfer(transfer), Ct);
        await A.WaitUntilAsync(() => opening.IsSet, "its folder being opened");
        a.ClearTransfers();
        open.Set();
        var resumed = await resuming;
        await A.WaitUntilAsync(() => asked() == 1, "the last file on its way again");
        Assert.Equal(resumed, Assert.Single(a.GetState().Transfers).Id);
        Assert.Single(Kept);
        await a.DisposeAsync();
        letGoAgain();

        await using var b = await A.StartServiceAsync(signIn: false);
        var line = Assert.Single(b.GetState().Transfers);
        Assert.Equal((ActivityStatus.Cancelled, true), (line.Status, line.CanResume));
    }

    [Fact]
    public async Task A_record_that_is_damaged_or_of_another_account_is_deleted_and_the_rest_are_taken_up()
    {
        var vault = await SecretVault.OpenAsync(new MemoryKeyring(), A.Folder.Combine("vault"), NullLogger.Instance, Ct);
        var uploads = new UnfinishedUploads(vault, NullLogger.Instance);
        FolderUpload.Asked Asked(string name) => new("/home/me/" + name, name, "the top");
        void Save(FolderUpload.Asked asked, string account) => uploads.Save(asked, () => UnfinishedUploads.Of(asked, account, null, null));
        var mine = Asked("mine");
        mine.Sent["file"] = ("revision", "sha1");
        mine.Folders["sub"] = "folder";
        mine.Unanswered["sub/other"] = "parent";
        mine.KeepsSent = true;
        Save(mine, "user-1");
        Save(Asked("theirs"), "user-2");
        vault.Write(UnfinishedUploads.ItemPrefix + "cut", "{\"V\":1,"u8);
        vault.Write(UnfinishedUploads.ItemPrefix + "empty", "{\"V\":1,\"Account\":\"user-1\"}"u8);
        await File.WriteAllBytesAsync(A.Folder.Combine("vault", UnfinishedUploads.ItemPrefix + "scrambled.bin"), new byte[100], Ct);

        // No item's name: somebody's copy. Read as one, it stopped the signing in.
        await File.WriteAllBytesAsync(A.Folder.Combine("vault", UnfinishedUploads.ItemPrefix + "one (copy).bin"), new byte[100], Ct);

        var (asked, record) = Assert.Single(uploads.TakeUp("user-1"));
        Assert.Equal((mine.Key, "mine", "/home/me/mine", (ActivityStatus?)null), (asked.Key, asked.Name, asked.LocalFolder, record.Ended));
        Assert.Equal((("revision", "sha1"), "folder", "parent"), (asked.Sent["file"], asked.Folders["sub"], asked.Unanswered["sub/other"]));
        Assert.Equal([UnfinishedUploads.ItemPrefix + mine.Key], vault.Names(UnfinishedUploads.ItemPrefix));

        // DA Drive has ended and written it down: a run that ends after that changes nothing, the next one may be reading it.
        var ending = Asked("ending");
        uploads.Save(ending, () => UnfinishedUploads.Of(ending, "user-1", null, null), last: true);
        uploads.Save(ending, () => UnfinishedUploads.Of(ending, "user-1", ActivityStatus.Failed, "too late"));
        uploads.Forget(ending);
        Assert.Null(uploads.TakeUp("user-1").Single(u => u.Asked.Key == ending.Key).Record.Ended);
        vault.Delete(UnfinishedUploads.ItemPrefix + ending.Key);

        // Written once more as it is forgotten, by a run that was still ending: nothing is left behind.
        uploads.Forget(mine);
        Save(mine, "user-1");
        Assert.Empty(vault.Names(UnfinishedUploads.ItemPrefix));
    }

    [Theory]
    [InlineData(0xEF53, 1, 2, 3, true)] // ext4: the very folder, on the very file system
    [InlineData(0xEF53, 9, 2, 3, false)]
    [InlineData(0xEF53, 1, 9, 3, false)]
    [InlineData(0xEF53, 1, 2, 9, true)]
    [InlineData(0x58465342, 9, 2, 3, true)] // XFS: its own number is the device's, which may change
    [InlineData(0x58465342, 1, 2, 9, false)]
    [InlineData(0x4D44, 9, 9, 9, true)] // FAT: nothing lasts
    public void A_folder_is_known_again_by_what_lasts_on_its_file_system(long type, ulong fileSystem, long id, ulong inode, bool same)
    {
        var before = new FolderIdentity(type, 1, 2, 3);
        Assert.Equal(same, before.CanBe(new FolderIdentity(type, fileSystem, id, inode)));
        Assert.False(before.CanBe(new FolderIdentity(0x9123683E, 1, 2, 3)));
    }
}
