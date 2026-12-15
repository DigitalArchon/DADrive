// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Encryption;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A copy of a Drive folder as it was at a moment, made from the versions and the trash the Drive keeps and nothing
/// else: no Drive history, no sync folder, from a computer that never saw the folder before. On a stand-in Proton,
/// whose items are given the times they were made. It is a copy on this computer, with nothing on the Drive changed and
/// what is not known said.
/// </summary>
public sealed class DriveCopyTests : IDisposable
{
    /// <summary>The computer that syncs the folder, and is hit.</summary>
    private readonly ProtonDriveHarness _drive = new() { Name = "A" };

    /// <summary>Another computer, set up afterwards: signed in to the same account, with nothing else.</summary>
    private readonly ProtonDriveHarness _other;

    public DriveCopyTests()
    {
        _other = new ProtonDriveHarness(_drive.Proton) { Name = "B" };
        _drive.Others.Add(_other);
        _other.Others.Add(_drive);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _other.Dispose();
        _drive.Dispose();
    }

    /// <summary>A sync folder on the first computer holding the tree, synced; and a moment after all of it was made, before anything that follows.</summary>
    private async Task<(DADriveService Service, string Local, string Remote, DateTime Moment)> SyncedBeforeAsync(SortedDictionary<string, string?> tree)
    {
        var service = await _drive.StartServiceAsync();
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        foreach (var (path, content) in tree)
        {
            if (content is null)
            {
                Directory.CreateDirectory(Path.Combine(local, path));
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(local, path))!);
                await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, path), content);
            }
        }

        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Papers", Ct);
        await service.AddFolderAsync(local, remote, "Papers", Ct);
        await _drive.WaitUntilAsync(
            async () => service.GetState().Status == OverallStatus.UpToDate && (await RestoreCopySteps.DriveTreeAsync(service, remote)).Count == tree.Count,
            "the folder synced up");

        return (service, local, remote, await DriveCopySteps.MomentBetweenAsync(_drive));
    }

    [Fact]
    [Trait("Attack", "Ransomware")]
    public async Task A_folder_scrambled_and_emptied_is_copied_as_it_was_by_a_computer_that_never_saw_it_and_the_Drive_is_not_changed()
    {
        var before = new SortedDictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Album"] = null,
            ["Album/1.jpg"] = "photo one",
            ["Sub"] = null,
            ["Sub/deep.txt"] = "deep, the good version",
            ["Sub/s.txt"] = "in sub",
            ["edit.txt"] = "the good version",
            ["gone.txt"] = "deleted later",
            ["keep.txt"] = "untouched",
            ["rename.txt"] = "renamed later",
        };
        var (a, local, remote, moment) = await SyncedBeforeAsync(before);
        await using var _a = a;
        var timesThen = before.Where(p => p.Value is not null).ToDictionary(p => p.Key, p => File.GetLastWriteTimeUtc(Path.Combine(local, p.Key)));
        var atFirst = await a.ListDriveAsync(remote, Ct);
        string[] toTrash = [atFirst.Single(i => i.Name == "gone.txt").Id, atFirst.Single(i => i.Name == "Album").Id];

        // Hit, as ransomware does it: files written over, files replaced by scrambled ones and deleted, a folder
        // removed, a note left. All of it synced up, and on from there to wherever else the folder is synced.
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "edit.txt"), "ENCRYPTED");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "Sub", "deep.txt"), "ENCRYPTED TOO");
        File.Move(Path.Combine(local, "rename.txt"), Path.Combine(local, "rename.txt.locked"));
        File.Delete(Path.Combine(local, "gone.txt"));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "gone.txt.locked"), "scrambled");
        Directory.Delete(Path.Combine(local, "Album"), recursive: true);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "README_DECRYPT.txt"), "pay up");
        await _drive.WaitUntilAsync(
            async () => a.GetState().Status == OverallStatus.UpToDate
                && (await RestoreCopySteps.DriveTreeAsync(a, remote)).Keys.Order(StringComparer.Ordinal).SequenceEqual(["README_DECRYPT.txt", "Sub", "Sub/deep.txt", "Sub/s.txt", "edit.txt", "gone.txt.locked", "keep.txt", "rename.txt.locked"])
                && toTrash.All(id => _drive.Proton.Drive.Find(id)!.State == FakeDrive.LinkState.Trashed),
            "the damage synced up");
        var onDrive = DriveCopySteps.AsTheDriveHasIt(_drive.Proton.Drive);

        // Another computer, signed in afterwards: no sync folder, no Drive history.
        await using var b = await _other.StartServiceAsync();
        Assert.Empty(b.GetState().Folders);
        Assert.False(b.GetState().Settings.JournalEnabled);
        var copies = Directory.CreateDirectory(_other.Folder.Combine("Copies")).FullName;
        await new RequestDispatcher(b, () => { }).HandleAsync(Methods.LookForDriveCopy, Protocol.ToNode(new DriveCopyRequest(remote, moment, copies)), Ct);
        var looked = await RestoreSteps.RestoreReachesAsync(_other, b, "ready", "failed");
        var saidAtLook = looked.Text + " | " + string.Join("; ", looked.Details);
        Assert.True(looked.Stage == "ready", saidAtLook);
        Assert.True(looked is { FromDrive: true, FolderId: RestoreInfo.DriveFolder, FolderName: "Papers", NothingToPutBack: false, VersionsUnforeseen: 2 }, saidAtLook);
        Assert.Equal(copies, looked.CopyTo);
        string[] said =
        [
            "A copy of \"Papers\" as it was on ",
            "6 files in 1 folder",
            "Nothing on your Drive is changed.",
            "3 files have not changed since then",
            "2 files were changed after then",
            "1 file that went to the Drive's trash after then is copied from there",
            "2 files made after then are not in it",
            "1 item could not be taken",
            "what was moved or renamed since is copied where it is and as it is named now",
        ];
        Assert.All(said, part => Assert.True(looked.Text.Contains(part, StringComparison.Ordinal), $"\"{part}\" in: {saidAtLook}"));
        Assert.Contains(looked.Details, d => d.StartsWith("Not in the copy: Album: this folder went to the Drive's trash after then", StringComparison.Ordinal) && d.Contains("Restore it from the trash", StringComparison.Ordinal));
        Assert.Contains("Made after then, so not in the copy: README_DECRYPT.txt", looked.Details);
        Assert.Empty(Directory.EnumerateFileSystemEntries(copies));

        // Only a confirmation of this copy starts it.
        Assert.Throws<ServiceException>(() => b.StartCopy(RestoreInfo.DriveFolder, moment.AddMinutes(1), copies));
        Assert.Throws<ServiceException>(() => b.StartCopy(RestoreInfo.DriveFolder, moment, _other.Folder.Combine("Elsewhere")));
        Assert.Throws<ServiceException>(() => b.StartRestore(RestoreInfo.DriveFolder));

        // Proton does not answer for one file's versions the first time: not all arrives, what did is kept, and the
        // copy is taken up again from there. (Not "its version is gone": a refusal is not that.)
        var edit = _drive.Proton.Drive.All.Single(n => n.State == FakeDrive.LinkState.Active && n.ParentId == remote && DriveCopySteps.Holds(n, 2));
        _drive.Proton.AnswerWith = r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.EndsWith($"/files/{edit.Id}/revisions", StringComparison.Ordinal)
            ? new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden)
            : null;
        await new RequestDispatcher(b, () => { }).HandleAsync(Methods.StartCopy, Protocol.ToNode(new CopyStartRequest(RestoreInfo.DriveFolder, moment, copies)), Ct);
        var interrupted = await RestoreSteps.RestoreReachesAsync(_other, b, "failed", "done", "stopped");
        Assert.True(interrupted is { Stage: "failed", CanResume: true, CopyPath: null }, interrupted.Stage + ": " + interrupted.Text + " | " + string.Join("; ", interrupted.Details));
        _drive.Proton.AnswerWith = null;
        b.StartCopy(RestoreInfo.DriveFolder, moment, copies);
        var done = await RestoreSteps.RestoreReachesAsync(_other, b, "done", "failed", "stopped");
        var saidAtEnd = done.Text + " | " + string.Join("; ", done.Details);
        Assert.True(done.Stage == "done", saidAtEnd);
        Assert.True(done.Text.Contains("6 files in 1 folder", StringComparison.Ordinal) && done.Text.Contains("Nothing on your Drive was changed", StringComparison.Ordinal), saidAtEnd);
        Assert.Contains(done.Details, d => d.StartsWith("Album: this folder went to the Drive's trash after then", StringComparison.Ordinal));
        Assert.Equal(1, done.Reported);
        Assert.Equal([Path.GetFileName(done.CopyPath)!], Directory.EnumerateFileSystemEntries(copies).Select(Path.GetFileName));

        // The folder as it was, byte for byte: but for the folder that is in the trash (said, with what to do), and
        // with the renamed file under the name it has now.
        var expected = new SortedDictionary<string, string?>(before, StringComparer.Ordinal);
        expected.Remove("Album");
        expected.Remove("Album/1.jpg");
        expected.Remove("rename.txt");
        expected["rename.txt.locked"] = "renamed later";
        Assert.Equal(expected, RestoreCopySteps.Snapshot(done.CopyPath!));

        // A file that was not changed, or came from the trash, has the time it had; one whose version from then was
        // fetched has the time that version was made on the Drive (when it first went up, here).
        foreach (var path in (string[])["keep.txt", "Sub/s.txt", "gone.txt"])
        {
            Assert.InRange(File.GetLastWriteTimeUtc(Path.Combine(done.CopyPath!, path)), timesThen[path].AddSeconds(-1), timesThen[path].AddSeconds(1));
        }

        Assert.InRange(File.GetLastWriteTimeUtc(Path.Combine(done.CopyPath!, "edit.txt")), moment.AddMinutes(-10), moment);
        Assert.NotInRange(File.GetLastWriteTimeUtc(Path.Combine(done.CopyPath!, "edit.txt")), timesThen["edit.txt"].AddSeconds(-1), timesThen["edit.txt"].AddSeconds(1));

        // Nothing on the Drive is other than it was, and nothing was deleted from it.
        Assert.Equal(onDrive, DriveCopySteps.AsTheDriveHasIt(_drive.Proton.Drive));
        Assert.Empty(_drive.Proton.Drive.DeletedForGood);

        // What the list said to do works: the folder restored from the trash, a new look has what was in it.
        var album = (await TrashListing.ReadAsync(b, Ct)).Single(i => i.Name == "Album");
        Assert.Equal(1, (await b.RestoreFromTrashAsync([album.Id], Ct)).Done);
        b.DismissRestore();
        var again = Directory.CreateDirectory(_other.Folder.Combine("Copies again")).FullName;
        b.LookForDriveCopy(remote, moment, again);
        var second = await RestoreSteps.RestoreReachesAsync(_other, b, "ready", "failed");
        Assert.True(second.Stage == "ready" && second.Text.Contains("7 files in 2 folders", StringComparison.Ordinal) && !second.Text.Contains("could not be taken", StringComparison.Ordinal), second.Text + " | " + string.Join("; ", second.Details));
        Assert.Empty(_drive.Proton.Unexpected);
        Assert.Empty(_other.Proton.Unexpected);
    }

    /// <summary>
    /// Review of 14 December: a file that was there, was changed since, and whose versions from before Proton no longer
    /// keeps, is not a new file. It is not in the copy and is said so, with the oldest version it could be given; given
    /// that on the user's word, it is listed as given. On the Drive it stays as it is either way.
    /// </summary>
    [Fact]
    [Trait("Attack", "Ransomware")]
    public async Task A_file_whose_versions_from_before_are_no_longer_kept_is_listed_and_given_the_oldest_only_on_the_users_word()
    {
        var (a, local, remote, moment) = await SyncedBeforeAsync(new(StringComparer.Ordinal) { ["kept.txt"] = "kept", ["report.txt"] = "the version from then" });
        await using var _a = a;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "report.txt"), "a later version, the oldest still kept");
        var report = (await a.ListDriveAsync(remote, Ct)).Single(i => i.Name == "report.txt");
        await _drive.WaitUntilAsync(() => _drive.Proton.Drive.Find(report.Id)!.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft) == 2 && a.GetState().Status == OverallStatus.UpToDate, "the later version on the Drive");

        // Proton's limits have taken the version from then.
        var file = _drive.Proton.Drive.Find(report.Id)!;
        file.Revisions.RemoveAll(r => r.Id != file.ActiveRevisionId);
        var onDrive = DriveCopySteps.AsTheDriveHasIt(_drive.Proton.Drive);

        var copies = Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName;
        a.LookForDriveCopy(remote, moment, copies);
        var looked = await RestoreSteps.RestoreReachesAsync(_drive, a, "ready", "failed");
        Assert.True(looked is { Stage: "ready", VersionsUnforeseen: 1 } && looked.Text.Contains("1 file was changed after then", StringComparison.Ordinal) && !looked.Text.Contains("made after then", StringComparison.Ordinal), looked.Text);

        a.StartCopy(RestoreInfo.DriveFolder, moment, copies);
        var done = await RestoreSteps.RestoreReachesAsync(_drive, a, "done", "failed", "stopped");
        Assert.True(done.Stage == "done" && done.Text.Contains("1 file could not be had and is not in it", StringComparison.Ordinal), done.Text);
        var listed = Assert.Single(done.Details);
        Assert.StartsWith("report.txt: it was changed after then, and no version from before is kept by the Drive (the oldest kept is of ", listed, StringComparison.Ordinal);
        Assert.Equal(new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["kept.txt"] = "kept" }, RestoreCopySteps.Snapshot(done.CopyPath!));

        // On the user's word, the oldest kept: in the copy, and listed as what it is.
        a.DismissRestore();
        var withOldest = Directory.CreateDirectory(_drive.Folder.Combine("Copies with the oldest")).FullName;
        a.LookForDriveCopy(remote, moment, withOldest);
        await RestoreSteps.RestoreReachesAsync(_drive, a, "ready", "failed");
        a.StartCopy(RestoreInfo.DriveFolder, moment, withOldest, oldestIfGone: true);
        var given = await RestoreSteps.RestoreReachesAsync(_drive, a, "done", "failed", "stopped");
        Assert.True(given.Stage == "done" && given.Text.Contains("1 file was given the oldest version Proton still keeps", StringComparison.Ordinal), given.Text);
        Assert.Contains("given the oldest it keeps", Assert.Single(given.Details), StringComparison.Ordinal);
        Assert.Equal("a later version, the oldest still kept", await File.ReadAllTextAsync(Path.Combine(given.CopyPath!, "report.txt"), Ct));

        // The file on the Drive is as it was: nothing was put back, moved to the trash or deleted on any of this.
        Assert.Equal(onDrive, DriveCopySteps.AsTheDriveHasIt(_drive.Proton.Drive));
        Assert.Empty(_drive.Proton.Unexpected);
    }

    /// <summary>
    /// A file written over and then thrown away cannot be had: Proton lists no versions of a file in its trash. It is
    /// said, with what to do. And a file saved again after the folder was looked at comes as it was looked at: the copy
    /// is of versions by their names, not of files "as they are".
    /// </summary>
    [Fact]
    [Trait("Attack", "Ransomware")]
    public async Task A_file_written_over_and_trashed_is_listed_and_one_saved_again_while_the_copy_is_made_comes_as_it_was_looked_at()
    {
        var (a, _, remote, moment) = await SyncedBeforeAsync(new(StringComparer.Ordinal) { ["steady.txt"] = "as it was", ["over.txt"] = "the version from then", ["odd.txt"] = "not to be read later" });
        await using var _a = a;
        var web = await _drive.SignInAsync();
        await using var _web = web;
        var items = await a.ListDriveAsync(remote, Ct);
        var later = _drive.Folder.Combine("later.txt");
        await File.WriteAllTextAsync(later, "SCRAMBLED", Ct);
        await web.Browser.UploadNewVersionAsync(items.Single(i => i.Name == "over.txt").Id, later, null, Ct);
        await web.Browser.TrashAsync(items.Single(i => i.Name == "over.txt").Id, Ct);
        await web.Browser.TrashAsync(items.Single(i => i.Name == "odd.txt").Id, Ct);
        _drive.Proton.Drive.Find(items.Single(i => i.Name == "odd.txt").Id)!.NameSignatureEmail = "someone-else@example.com";

        var copies = Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName;
        a.LookForDriveCopy(remote, moment, copies);
        var looked = await RestoreSteps.RestoreReachesAsync(_drive, a, "ready", "failed");
        Assert.True(looked.Stage == "ready" && looked.Text.Contains("1 file has not changed since then", StringComparison.Ordinal), looked.Text);
        Assert.Contains(looked.Details, d => d == "Not in the copy: over.txt: " + DADrive.Core.Restore.VersionsCopyPlanner.ChangedThenTrashed);

        // An item in the trash that cannot be read here (its name is not signed by the account): said, and not passed
        // over. The folder it was in is what Proton gives of it in plain, so it is said as one of this folder's. (Until
        // the second review of 15 December that was not taken, and it was said as "1 item in the Drive's trash" that
        // may have been in this folder, which is still said of one whose folder Proton does not give.)
        Assert.Contains(looked.Details, d => d == "Not in the copy: (an item in the trash whose name cannot be read): it went to the Drive's trash after then, and its name cannot be read on this computer or cannot be a file's name here");

        // Written over as the copy is being made, after the copy has read the folder again (whatever damaged the
        // folder is still at work): the file comes as it was read, by its version's name, not as it is by then.
        var steady = _drive.Proton.Drive.Find(items.Single(i => i.Name == "steady.txt").Id)!;
        var asRead = steady.ActiveRevisionId!;
        var writtenOver = 0;
        _drive.Proton.AnswerWith = request =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith($"/files/{steady.Id}/revisions/{asRead}", StringComparison.Ordinal) && Interlocked.Exchange(ref writtenOver, 1) == 0)
            {
                // On the stand-in itself: a newer version becomes the file's own, and the one asked for an old one.
                var was = steady.Revisions.Single(r => r.Id == asRead);
                was.State = FakeDrive.RevisionState.Obsolete;
                steady.Revisions.Add(new FakeDrive.Revision { Id = "written-over-meanwhile", State = FakeDrive.RevisionState.Active, CreateTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), VerificationCode = was.VerificationCode });
                steady.ActiveRevisionId = "written-over-meanwhile";
            }

            return null;
        };
        a.StartCopy(RestoreInfo.DriveFolder, moment, copies);
        var done = await RestoreSteps.RestoreReachesAsync(_drive, a, "done", "failed", "stopped");
        _drive.Proton.AnswerWith = null;
        Assert.True(done.Stage == "done", done.Text + " | " + string.Join("; ", done.Details));
        Assert.Equal(1, writtenOver);
        Assert.Equal("written-over-meanwhile", steady.ActiveRevisionId);
        Assert.Equal(new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["steady.txt"] = "as it was" }, RestoreCopySteps.Snapshot(done.CopyPath!));
        Assert.Contains(done.Details, d => d.StartsWith("over.txt: it was changed after then and is in the Drive's trash now", StringComparison.Ordinal));
    }

    /// <summary>
    /// Review of 15 December: with every file of the folder written over and then trashed, none can be copied by itself
    /// (each is to be restored first, and its earlier version taken then). The look said "nothing from before is in the
    /// Drive's trash", listed the first twenty, and left nothing to start and so no list of the rest. It says what is
    /// there, and ends with the whole list.
    /// </summary>
    [Fact]
    [Trait("Attack", "Ransomware")]
    public async Task A_folder_of_which_nothing_can_be_copied_by_itself_says_so_and_gives_the_whole_list_of_what_is_there()
    {
        var tree = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        for (var i = 1; i <= 25; i++)
        {
            tree[$"paper {i:00}.txt"] = $"paper {i} as it was";
        }

        var (a, _, remote, moment) = await SyncedBeforeAsync(tree);
        await using var _a = a;
        var web = await _drive.SignInAsync();
        await using var _web = web;
        var later = _drive.Folder.Combine("later.txt");
        await File.WriteAllTextAsync(later, "SCRAMBLED", Ct);
        foreach (var item in await a.ListDriveAsync(remote, Ct))
        {
            await web.Browser.UploadNewVersionAsync(item.Id, later, null, Ct);
            await web.Browser.TrashAsync(item.Id, Ct);
        }

        var copies = Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName;
        a.LookForDriveCopy(remote, moment, copies);
        var looked = await RestoreSteps.RestoreReachesAsync(_drive, a, "ready", "done", "failed");
        Assert.True(looked.Stage == "done", looked.Stage + ": " + looked.Text);
        Assert.StartsWith("Nothing of \"Papers\" as it was on ", looked.Text, StringComparison.Ordinal);
        Assert.Contains("can be copied by itself. 25 items from then are there", looked.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("nothing from before is in the Drive's trash", looked.Text, StringComparison.Ordinal);
        Assert.Equal(25, looked.Reported);
        Assert.Null(looked.CopyPath);

        // The whole list, each with what to do: saved as any list of a copy is.
        var saved = _drive.Folder.Combine("left out.csv");
        await a.SaveRestoreReportAsync(saved, looked.ReportId, Ct);
        var list = await File.ReadAllTextAsync(saved, Ct);
        for (var i = 1; i <= 25; i++)
        {
            Assert.Contains($"paper {i:00}.txt", list, StringComparison.Ordinal);
        }

        Assert.Contains("restore it", list, StringComparison.OrdinalIgnoreCase);

        // Nothing was made, and there is nothing to start.
        Assert.Throws<ServiceException>(() => a.StartCopy(RestoreInfo.DriveFolder, moment, copies));
        Assert.Empty(Directory.EnumerateFileSystemEntries(copies));
    }

    /// <summary>
    /// When each item and version was made is read many at a time; one that does not check out fails the answer it is
    /// in, and the rest are then asked for one by one. Nothing is said of the one, and what is said of a file names the
    /// version the folder's own listing gives for it.
    /// </summary>
    [Fact]
    public async Task When_items_were_made_is_read_for_all_that_check_out_and_names_the_version_the_listing_does()
    {
        var (a, _, remote, _) = await SyncedBeforeAsync(new(StringComparer.Ordinal) { ["one.txt"] = "one", ["two.txt"] = "two", ["bad.txt"] = "bad", ["Sub"] = null });
        await using var _a = a;
        var web = await _drive.SignInAsync();
        await using var _web = web;
        var listed = await web.Browser.ListAsync(remote, Ct);
        var bad = listed.Single(i => i.Name == "bad.txt");
        _drive.Proton.Drive.Find(bad.Id)!.NameSignatureEmail = "someone-else@example.com";

        var times = await web.Browser.ItemTimesAsync([.. listed.Select(i => i.Id), "no-such-item"], Ct);
        Assert.NotNull(times);
        Assert.Equal(listed.Where(i => i.Id != bad.Id).Select(i => i.Id).Order(StringComparer.Ordinal), times.Keys.Order(StringComparer.Ordinal));
        foreach (var item in listed.Where(i => i.Id != bad.Id))
        {
            var known = times[item.Id];
            Assert.InRange(known.CreatedUtc!.Value, DateTime.UtcNow.AddMinutes(-10), DateTime.UtcNow.AddSeconds(1));
            Assert.Equal(item.IsFolder ? null : item.RevisionId, known.RevisionId);
            Assert.Equal(item.IsFolder, known.RevisionCreatedUtc is null);
        }
    }

    [Fact]
    public async Task What_cannot_be_copied_this_way_is_refused_with_why_and_a_folder_with_nothing_from_then_says_so()
    {
        var a = await _drive.StartServiceAsync();
        await using var _a = a;
        var root = a.DriveRoot()!;
        var fresh = await a.CreateDriveFolderAsync(root, "Made today", Ct);
        var source = _drive.Folder.Combine("new.txt");
        await File.WriteAllTextAsync(source, "new", Ct);
        var upload = a.StartUpload(source, fresh);
        await _drive.WaitUntilAsync(() => a.GetState().Transfers.Any(t => t.Id == upload && t.Status == ActivityStatus.Done), "uploaded");
        var file = (await a.ListDriveAsync(fresh, Ct)).Single();
        var copies = Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName;
        var yesterday = DateTime.UtcNow.AddDays(-1);

        Assert.Contains("has not come yet", Assert.Throws<ServiceException>(() => a.LookForDriveCopy(fresh, DateTime.UtcNow.AddHours(1), copies)).Message, StringComparison.Ordinal);
        Assert.Contains("Choose the folder on this computer", Assert.Throws<ServiceException>(() => a.LookForDriveCopy(fresh, yesterday, "Copies")).Message, StringComparison.Ordinal);
        Assert.Contains("Choose the folder on your Drive", Assert.Throws<ServiceException>(() => a.LookForDriveCopy(string.Empty, yesterday, copies)).Message, StringComparison.Ordinal);
        Assert.Contains("not of Photos", Assert.Throws<ServiceException>(() => a.LookForDriveCopy(Backend.ProtonAccount.ProtonPhotos.TimelineId, yesterday, copies)).Message, StringComparison.Ordinal);
        Assert.Null(a.GetState().Restore);

        // A file, not a folder: said, and its versions are elsewhere.
        a.LookForDriveCopy(file.Id, yesterday, copies);
        var notAFolder = await RestoreSteps.RestoreReachesAsync(_drive, a, "ready", "failed");
        Assert.True(notAFolder.Stage == "failed" && notAFolder.Text.Contains("That is a file", StringComparison.Ordinal), notAFolder.Text);

        // A folder made after the moment: nothing of it was there, and there is nothing to start.
        a.DismissRestore();
        a.LookForDriveCopy(fresh, yesterday, copies);
        var nothing = await RestoreSteps.RestoreReachesAsync(_drive, a, "ready", "failed");
        Assert.True(nothing is { Stage: "ready", NothingToPutBack: true } && nothing.Text.Contains("There is nothing to copy of \"Made today\"", StringComparison.Ordinal) && nothing.Text.Contains("Everything in it now (1 file) was made after then", StringComparison.Ordinal), nothing.Text);
        Assert.Throws<ServiceException>(() => a.StartCopy(RestoreInfo.DriveFolder, yesterday, copies));
        Assert.Empty(Directory.EnumerateFileSystemEntries(copies));

        // One at a time, as for any put-back or copy; and it is taken away like any other.
        a.DismissRestore();
        Assert.Null(a.GetState().Restore);
        Assert.Empty(_drive.Proton.Unexpected);
    }
}

/// <summary>The same for an encrypted folder: read with the folder's key, which the second computer has from the code alone.</summary>
public sealed class EncryptedDriveCopyTests : EncryptedFolderSyncBase
{
    [Fact]
    [Trait("Attack", "Ransomware")]
    public async Task An_encrypted_folder_is_copied_as_it_was_in_plain_by_a_computer_that_has_only_the_code()
    {
        var (a, local, folder, code) = await FirstComputerAsync(("Plans/plan.txt", Secret + "plan"), ("notes.txt", Secret + "notes"), ("gone.txt", Secret + "gone"));
        await using var _a = a;

        // All of it on the Drive first (not only "up to date", which the folder also says before its first upload
        // begins): what went up after the moment was taken would be made after it.
        await A.WaitUntilAsync(
            async () => a.GetState().Status == OverallStatus.UpToDate
                && (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Select(i => i.Name).Order(StringComparer.Ordinal).SequenceEqual(["Plans", "gone.txt", "notes.txt"])
                && (await a.ListDriveAsync((await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Single(i => i.Name == "Plans").Id, Ct)).Select(i => i.Name).SequenceEqual(["plan.txt"]),
            "the folder on the Drive, all of it");
        var moment = await DriveCopySteps.MomentBetweenAsync(A);

        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "notes.txt"), "ENCRYPTED BY SOMEONE ELSE");
        File.Delete(Path.Combine(local, "gone.txt"));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "README_DECRYPT.txt"), "pay up");
        await A.WaitUntilAsync(
            async () => a.GetState().Status == OverallStatus.UpToDate
                && (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Select(i => i.Name).Order(StringComparer.Ordinal).SequenceEqual(["Plans", "README_DECRYPT.txt", "notes.txt"])
                && A.Proton.Drive.All.Any(n => n.State == FakeDrive.LinkState.Trashed),
            "the damage synced up");

        // The second computer: signed in, and nothing else. Without the code the folder cannot be read, and is said so.
        // (This is the first thing asked of its Drive page. Where that page's client had not been made yet, the look
        // took the folder for one that is not encrypted, and found "1 file" to copy: the encrypted bytes of the file
        // in the trash, under its encrypted name. Seen in four of nine full runs, never alone: 15 December.)
        await using var b = await B.StartServiceAsync();
        var copies = Directory.CreateDirectory(B.Folder.Combine("Copies")).FullName;
        b.LookForDriveCopy(folder.RemoteFolderId, moment, copies);
        var locked = await RestoreSteps.RestoreReachesAsync(B, b, "ready", "failed");
        Assert.True(locked.Stage == "failed" && locked.Text.Contains("encrypted folder that this computer cannot open yet", StringComparison.Ordinal), locked.Text);

        // With the code, pasted: the folder as it was, in plain, the file from the trash under its own name.
        await b.EnterCodeAsync(code, Ct);
        b.DismissRestore();
        b.LookForDriveCopy(folder.RemoteFolderId, moment, copies);
        var looked = await RestoreSteps.RestoreReachesAsync(B, b, "ready", "failed");
        var said = looked.Text + " | " + string.Join("; ", looked.Details);
        Assert.True(looked.Stage == "ready" && looked.Text.Contains("3 files in 1 folder", StringComparison.Ordinal) && looked.Text.Contains("1 file that went to the Drive's trash after then is copied from there", StringComparison.Ordinal), said);
        Assert.DoesNotContain("could not be taken", looked.Text, StringComparison.Ordinal);
        b.StartCopy(RestoreInfo.DriveFolder, moment, copies);
        var done = await RestoreSteps.RestoreReachesAsync(B, b, "done", "failed", "stopped");
        Assert.True(done.Stage == "done", done.Text + " | " + string.Join("; ", done.Details));
        Assert.Equal(
            new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["Plans"] = null, ["Plans/plan.txt"] = Secret + "plan", ["gone.txt"] = Secret + "gone", ["notes.txt"] = Secret + "notes" },
            RestoreCopySteps.Snapshot(done.CopyPath!));
        Assert.Empty(A.Proton.Drive.DeletedForGood);
        Assert.Empty(A.Proton.Unexpected);
    }
}

internal static class DriveCopySteps
{
    /// <summary>
    /// A moment after everything that is on the Drive so far and before anything made from now on, by the Drive's
    /// own count of time, which is in whole seconds: it lies in a second of its own. The stand-in's items are left
    /// with the times they have. (They were first set back by days, as the sync engine watched them: no server changes
    /// an item's times without a new version of it, and the engine at times took that for the files having been
    /// edited on the Drive, and then would not upload what the test changed here: one test in a full run.)
    /// </summary>
    public static async Task<DateTime> MomentBetweenAsync(ProtonDriveHarness drive)
    {
        var made = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await drive.WaitUntilAsync(() => DateTimeOffset.UtcNow.ToUnixTimeSeconds() > made + 1, "a second of its own for the moment");
        var moment = DateTimeOffset.FromUnixTimeSeconds(made + 1).UtcDateTime.AddMilliseconds(500);
        await drive.WaitUntilAsync(() => DateTimeOffset.UtcNow.ToUnixTimeSeconds() > made + 2, "the second after the moment");

        return moment;
    }

    /// <summary>Whether a file has that many versions (not counting one still being uploaded).</summary>
    public static bool Holds(FakeDrive.Node node, int versions) => node.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft) == versions;

    /// <summary>Every item the stand-in holds: where it is, in use or in the trash, under which name, at which version, with how many versions.</summary>
    public static SortedDictionary<string, string> AsTheDriveHasIt(FakeDrive drive)
    {
        var all = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var node in drive.All)
        {
            all[node.Id] = $"{node.ParentId}|{node.State}|{node.Name.GetHashCode(StringComparison.Ordinal)}|{node.ActiveRevisionId}|{node.Revisions.Count}|{node.TrashTime}";
        }

        return all;
    }
}
