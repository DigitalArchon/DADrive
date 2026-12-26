// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A folder upload keeps to the two folders the user chose, here and on the Drive, whatever has their names later; takes
/// a file for one that is there by its content only; and can still be resumed after a run that got nowhere (review of
/// 26 December). What waits its turn, and what several do at once: <see cref="FolderUploadQueueTests"/>.
/// </summary>
public sealed class FolderUploadResumeTests : FolderUploadTestBase
{
    /// <summary>An upload whose folder is on the Drive, and whose files the Drive refused.</summary>
    private async Task<TransferInfo> WithoutItsFilesAsync(DADriveService service, Func<int> start)
    {
        A.Proton.AnswerWith = request => MakesAFile(request) ? Refusal() : null;
        var failed = await EndedAsync(A, service, start());
        A.Proton.AnswerWith = null;
        Assert.Equal((ActivityStatus.Failed, true), (failed.Status, failed.CanResume));

        return failed;
    }

    [Fact]
    public async Task Resume_goes_on_in_the_folder_it_made_and_in_no_other_of_its_name()
    {
        await using var a = await A.StartServiceAsync();
        var root = a.DriveRoot();
        var source = Source("Drafts", ("notes.txt", "text"));
        var failed = await WithoutItsFilesAsync(a, () => a.StartUploadFolder(source, root));
        var made = (await NamedAsync(a, root, "Drafts")).Id;

        // Renamed: nothing goes up, and no folder is made in its place.
        await a.RenameDriveItemAsync(made, "First drafts", Ct);
        var gone = await EndedAsync(A, a, a.ResumeTransfer(failed.Id));
        Assert.Equal((ActivityStatus.Failed, true), (gone.Status, gone.CanResume));
        Assert.Equal("The folder \"Drafts\" that this goes into is not where it was on your Drive: it was renamed, moved or deleted. Nothing more was uploaded. Put it back and press Resume, or upload the folder again.", gone.Error);
        Assert.Equal(made, Assert.Single(await a.ListDriveAsync(root, Ct)).Id);

        // Another has its name now: nothing goes into that one.
        var other = await a.CreateDriveFolderAsync(root, "Drafts", Ct);
        var replaced = await EndedAsync(A, a, a.ResumeTransfer(gone.Id));
        Assert.Equal((ActivityStatus.Failed, true), (replaced.Status, replaced.CanResume));
        Assert.Contains("and something else has its name now", replaced.Error, StringComparison.Ordinal);
        Assert.Empty(await a.ListDriveAsync(other, Ct));
        Assert.Empty(await a.ListDriveAsync(made, Ct));

        // Put back: it goes on where it was.
        await a.RenameDriveItemAsync(other, "Other drafts", Ct);
        await a.RenameDriveItemAsync(made, "Drafts", Ct);
        var done = await EndedAsync(A, a, a.ResumeTransfer(replaced.Id));
        Assert.Equal((ActivityStatus.Done, "Uploaded 1 file"), (done.Status, done.Outcome));
        Assert.Equal("notes.txt", Assert.Single(await a.ListDriveAsync(made, Ct)).Name);
        Assert.Empty(await a.ListDriveAsync(other, Ct));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task With_its_encrypted_folder_renamed_no_ordinary_one_is_made_in_its_place()
    {
        var (a, _, folder, _) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;
        var source = Source((await a.ListDriveAsync(a.DriveRoot(), Ct)).Single(i => i.Id == folder.RemoteFolderId).Name, ("will.txt", Secret + "will"));
        var there = await EndedAsync(A, a, a.StartUploadFolder(source, a.DriveRoot()));
        Assert.True(there.CanResume, there.Error);
        var failed = await WithoutItsFilesAsync(a, () => a.ResumeTransfer(there.Id));

        await a.RenameDriveItemAsync(folder.RemoteFolderId, "Renamed", Ct);
        var before = (await a.ListDriveAsync(a.DriveRoot(), Ct)).Select(i => i.Id).ToHashSet();
        var gone = await EndedAsync(A, a, a.ResumeTransfer(failed.Id));
        Assert.Equal((ActivityStatus.Failed, true), (gone.Status, gone.CanResume));
        Assert.Equal(before, (await a.ListDriveAsync(a.DriveRoot(), Ct)).Select(i => i.Id).ToHashSet());

        await a.RenameDriveItemAsync(folder.RemoteFolderId, Path.GetFileName(source), Ct);
        var done = await EndedAsync(A, a, a.ResumeTransfer(gone.Id));
        Assert.True(done.Status == ActivityStatus.Done, done.Error);
        Assert.Equal(Secret + "will", (await OnDriveAsync(a, folder.RemoteFolderId))["will.txt"]);
        Assert.DoesNotContain(A.Proton.Requests, r => r.Body?.Contains("TOP SECRET", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task What_takes_the_place_of_something_in_the_folder_or_of_the_folder_itself_leads_nowhere()
    {
        await using var a = await A.StartServiceAsync();
        var root = a.DriveRoot();
        var source = Source("Chosen", ("Sub/file.txt", "inside"), ("a file.txt", "inside too"), ("a pipe.txt", "a file still"), ("plain.txt", "plain"));
        var outside = Source("Outside", ("file.txt", "outside"), ("other.txt", "outside"));

        // As the first folder is made on the Drive: looked through by then, and nothing opened yet.
        var changed = false;
        A.Proton.HoldAnswer = request =>
        {
            if (!changed && request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/folders", StringComparison.Ordinal))
            {
                changed = true;
                Directory.Move(Path.Combine(source, "Sub"), A.Folder.Combine("was sub"));
                Directory.CreateSymbolicLink(Path.Combine(source, "Sub"), outside);
                File.Delete(Path.Combine(source, "a file.txt"));
                File.CreateSymbolicLink(Path.Combine(source, "a file.txt"), Path.Combine(outside, "file.txt"));
                File.Delete(Path.Combine(source, "a pipe.txt"));
                MakePipe(Path.Combine(source, "a pipe.txt"));
            }

            return null;
        };
        var failed = await EndedAsync(A, a, a.StartUploadFolder(source, root));
        A.Proton.HoldAnswer = null;
        Assert.True(changed);
        Assert.Equal((ActivityStatus.Failed, true), (failed.Status, failed.CanResume));
        Assert.StartsWith("3 of 4 files did not go up; the first: ", failed.Error, StringComparison.Ordinal);
        var chosen = await NamedAsync(a, root, "Chosen");
        Assert.Equal(new SortedDictionary<string, string>(StringComparer.Ordinal) { ["plain.txt"] = "plain" }, await OnDriveAsync(a, chosen.Id));

        // The folder itself, before Resume: a link to another, and then another in its place.
        var kept = A.Folder.Combine("kept");
        Directory.Move(source, kept);
        Directory.CreateSymbolicLink(source, outside);
        var linked = await EndedAsync(A, a, a.ResumeTransfer(failed.Id));
        Assert.Equal((ActivityStatus.Failed, true), (linked.Status, linked.CanResume));
        Assert.Equal("The folder at that place on this computer is not the one this upload was started with. Nothing more was uploaded. Put that one back and press Resume, or upload the folder again.", linked.Error);
        File.Delete(source);
        Directory.Move(outside, source);
        var another = await EndedAsync(A, a, a.ResumeTransfer(linked.Id));
        Assert.Equal((linked.Error, true), (another.Error, another.CanResume));
        Directory.Delete(source, recursive: true);
        var missing = await EndedAsync(A, a, a.ResumeTransfer(another.Id));
        Assert.Equal(("The folder to upload is not there. Nothing more was uploaded.", true), (missing.Error, missing.CanResume));

        // Put back, and what is in it: the rest goes up.
        Directory.Move(kept, source);
        File.Delete(Path.Combine(source, "Sub"));
        Directory.Move(A.Folder.Combine("was sub"), Path.Combine(source, "Sub"));
        File.Delete(Path.Combine(source, "a file.txt"));
        File.Delete(Path.Combine(source, "a pipe.txt"));
        var done = await EndedAsync(A, a, a.ResumeTransfer(missing.Id));
        Assert.Equal((ActivityStatus.Done, "Uploaded 1 file; 1 was there already (same name and content)"), (done.Status, done.Outcome));
        Assert.Equal(new SortedDictionary<string, string>(StringComparer.Ordinal) { ["Sub/file.txt"] = "inside", ["plain.txt"] = "plain" }, await OnDriveAsync(a, chosen.Id));
    }

    [Fact]
    public async Task The_folder_moved_away_while_it_goes_up_is_still_the_one_that_goes_up()
    {
        await using var a = await A.StartServiceAsync();
        var source = Source("Moving", ("one.txt", "one"), ("Sub/two.txt", "two"));
        var outside = Source("Outside", ("one.txt", "outside"), ("Sub/two.txt", "outside"));
        var changed = false;
        A.Proton.HoldAnswer = request =>
        {
            if (!changed && request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/folders", StringComparison.Ordinal))
            {
                changed = true;
                Directory.Move(source, A.Folder.Combine("moved"));
                Directory.CreateSymbolicLink(source, outside);
            }

            return null;
        };
        var done = await EndedAsync(A, a, a.StartUploadFolder(source, a.DriveRoot()));
        Assert.True(changed);
        Assert.True(done.Status == ActivityStatus.Done, done.Error);
        Assert.Equal(FolderContent.Of(A.Folder.Combine("moved")), await OnDriveAsync(a, (await NamedAsync(a, a.DriveRoot(), "Moving")).Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_edited_since_is_not_taken_for_the_one_there_whatever_its_size_and_time_say(bool encrypted)
    {
        DADriveService a;
        string into;
        if (encrypted)
        {
            (a, _, var folder, _) = await FirstComputerAsync(("kept.txt", "kept"));
            into = folder.RemoteFolderId;
        }
        else
        {
            a = await A.StartServiceAsync();
            into = a.DriveRoot();
        }

        await using var _a = a;
        var source = Source("Papers", ("draft.txt", "1234"), ("same.txt", "same"));
        Assert.Equal(ActivityStatus.Done, (await EndedAsync(A, a, a.StartUploadFolder(source, into))).Status);
        var papers = (await NamedAsync(a, into, "Papers")).Id;

        // Edited, with the time it had; and the other one with the content it had, and another time.
        var draft = Path.Combine(source, "draft.txt");
        var time = File.GetLastWriteTimeUtc(draft);
        await File.WriteAllTextAsync(draft, "5678", Ct);
        File.SetLastWriteTimeUtc(draft, time);
        File.SetLastWriteTimeUtc(Path.Combine(source, "same.txt"), time.AddDays(-3));

        var ended = await AddedToAsync(a, source, into);
        Assert.Equal((ActivityStatus.Failed, false), (ended.Status, ended.CanResume));
        Assert.Equal("1 of 2 files did not go up: \"draft.txt\" (another file of that name is there already, and nothing on your Drive is written over).", ended.Error);
        Assert.Equal(new SortedDictionary<string, string>(StringComparer.Ordinal) { ["draft.txt"] = "1234", ["same.txt"] = "same" }, await OnDriveAsync(a, papers));
    }

    [Fact]
    public async Task What_this_upload_sent_to_an_encrypted_folder_is_not_fetched_to_know_it_again()
    {
        var (a, _, folder, _) = await FirstComputerAsync(("kept.txt", "kept"));
        await using var _a = a;
        var source = Source("Films", [.. Enumerable.Range(0, 6).Select(i => ($"film {i}.mkv", $"film {i}"))]);
        var made = 0;
        A.Proton.AnswerWith = request => MakesAFile(request) && Interlocked.Increment(ref made) > 3 ? Refusal() : null;
        var failed = await EndedAsync(A, a, a.StartUploadFolder(source, folder.RemoteFolderId));
        A.Proton.AnswerWith = null;
        Assert.StartsWith("3 of 6 files did not go up", failed.Error, StringComparison.Ordinal);
        var films = (await NamedAsync(a, folder.RemoteFolderId, "Films")).Id;

        var fetched = 0;
        A.Proton.HoldAnswer = request =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.Host == FakeDrive.StorageHost)
            {
                Interlocked.Increment(ref fetched);
            }

            return null;
        };
        var done = await EndedAsync(A, a, a.ResumeTransfer(failed.Id));
        Assert.Equal((ActivityStatus.Done, "Uploaded 3 files; 3 were there already (same name and content)"), (done.Status, done.Outcome));
        Assert.Equal(0, fetched);

        // Chosen anew, there is nothing to know them by but what is there.
        Assert.Equal("Uploaded 0 files; 6 were there already (same name and content)", (await AddedToAsync(a, source, folder.RemoteFolderId)).Outcome);
        Assert.Equal(6, fetched);
        A.Proton.HoldAnswer = null;
        Assert.Equal(FolderContent.Of(source), await OnDriveAsync(a, films));
    }

    [Fact]
    public async Task A_run_that_gets_nowhere_does_not_take_Resume_away()
    {
        await using var a = await A.StartServiceAsync();
        var root = a.DriveRoot();
        var source = Source("Trip", ("file.txt", "text"));

        // From the first run on, where it was only that the Drive did not answer.
        A.Proton.AnswerWith = request => request.Method == HttpMethod.Get ? Refusal() : null;
        var first = await EndedAsync(A, a, a.StartUploadFolder(source, root));
        Assert.Equal((ActivityStatus.Failed, true), (first.Status, first.CanResume));
        A.Proton.AnswerWith = null;
        await a.CreateDriveFolderAsync(root, "Trip", Ct);

        // It had been told of no folder there: Resume does not go into the one there is now without saying so first.
        var told = await EndedAsync(A, a, a.ResumeTransfer(first.Id));
        Assert.StartsWith("There is already a folder called \"Trip\"", told.Error, StringComparison.Ordinal);
        A.Proton.AnswerWith = request => request.Method == HttpMethod.Get ? Refusal() : null;
        var failed = await EndedAsync(A, a, a.ResumeTransfer(told.Id));
        Assert.Equal((ActivityStatus.Failed, true), (failed.Status, failed.CanResume));
        A.Proton.AnswerWith = null;

        // Stopped before it had got anywhere, too.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.Proton.HoldAnswer = request =>
        {
            if (request.Method != HttpMethod.Get)
            {
                return null;
            }

            asked.TrySetResult();

            return release.Task;
        };
        var stopped = a.ResumeTransfer(failed.Id);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        a.CancelTransfer(stopped);
        await A.WaitUntilAsync(() => a.GetState().Transfers.Single(t => t.Id == stopped) is { Status: ActivityStatus.Cancelled, CanResume: true }, "the stopped upload offering to go on");
        A.Proton.HoldAnswer = null;
        release.SetResult();

        Assert.Equal((ActivityStatus.Done, "Uploaded 1 file"), (await EndedAsync(A, a, a.ResumeTransfer(stopped))) is var done ? (done.Status, done.Outcome) : default);
    }

    [Fact]
    public async Task Every_folder_that_is_missing_is_counted_those_never_tried_and_those_in_them_too()
    {
        await using var a = await A.StartServiceAsync();
        var source = Source("Empty");
        foreach (var n in Enumerable.Range(0, 16))
        {
            Directory.CreateDirectory(Path.Combine(source, $"folder {n}", "in it"));
        }

        var asked = 0;
        A.Proton.AnswerWith = request => request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/folders", StringComparison.Ordinal)
            && Interlocked.Increment(ref asked) > 1 ? Refusal() : null;
        var ended = await EndedAsync(A, a, a.StartUploadFolder(source, a.DriveRoot()));
        A.Proton.AnswerWith = null;
        Assert.Equal((ActivityStatus.Failed, true), (ended.Status, ended.CanResume));
        Assert.Contains("32 folders did not go up, or not whole; the first: ", ended.Error, StringComparison.Ordinal);
        Assert.InRange(asked, 11, 16);

        var done = await EndedAsync(A, a, a.ResumeTransfer(ended.Id));
        Assert.True(done.Status == ActivityStatus.Done, done.Error);
        var empty = await a.ListDriveAsync((await NamedAsync(a, a.DriveRoot(), "Empty")).Id, Ct);
        Assert.Equal(16, empty.Count);
        Assert.Equal("in it", Assert.Single(await a.ListDriveAsync(empty[0].Id, Ct)).Name);
    }

    [Fact]
    public async Task A_name_that_is_not_text_is_left_out_and_said()
    {
        await using var a = await A.StartServiceAsync();
        var source = Source("Old disk", ("readme.txt", "read me"));
        using (var made = Process.Start("bash", ["-c", "printf x > \"$1\"/$'caf\\xe9.txt'", "bash", source]))
        {
            Assert.True(made.WaitForExit(5_000) && made.ExitCode == 0);
        }

        var ended = await EndedAsync(A, a, a.StartUploadFolder(source, a.DriveRoot()));
        Assert.Equal((ActivityStatus.Failed, true), (ended.Status, ended.CanResume));
        Assert.StartsWith("1 of 2 files did not go up: \"…\" (its name is not text).", ended.Error, StringComparison.Ordinal);
        Assert.Equal("readme.txt", Assert.Single(await a.ListDriveAsync((await NamedAsync(a, a.DriveRoot(), "Old disk")).Id, Ct)).Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_folder_in_it_that_is_not_where_it_was_on_the_Drive_gets_nothing_more_nor_does_another_of_its_name(bool addedTo)
    {
        await using var a = await A.StartServiceAsync();
        var root = a.DriveRoot();
        var source = Source("Reports", ("Team/notes.txt", "for the team"), ("Team/Deep/more.txt", "more"), ("Other/other.txt", "other"));

        // Made by the first run; or there before, and added to on the user's word.
        TransferInfo failed;
        if (addedTo)
        {
            var there = await a.CreateDriveFolderAsync(root, "Reports", Ct);
            await a.CreateDriveFolderAsync(there, "Team", Ct);
            var told = await EndedAsync(A, a, a.StartUploadFolder(source, root));
            failed = await WithoutItsFilesAsync(a, () => a.ResumeTransfer(told.Id));
        }
        else
        {
            failed = await WithoutItsFilesAsync(a, () => a.StartUploadFolder(source, root));
        }

        var reports = (await NamedAsync(a, root, "Reports")).Id;
        var team = (await NamedAsync(a, reports, "Team")).Id;

        // Renamed: none is made in its place, and the rest goes up.
        await a.RenameDriveItemAsync(team, "Old team", Ct);
        var gone = await EndedAsync(A, a, a.ResumeTransfer(failed.Id));
        Assert.Equal((ActivityStatus.Failed, true), (gone.Status, gone.CanResume));
        Assert.Equal(
            "2 folders did not go up, or not whole; the first: \"Team\" (its folder on your Drive was renamed, moved or deleted). 2 of 3 files did not go up, or went into a folder that is no longer where it was; the first: \"Team/notes.txt\" (its folder on your Drive was renamed, moved or deleted). Put back what is not where it was and press Resume, or upload the folder again.",
            gone.Error);
        Assert.Equal(["Old team", "Other"], (await a.ListDriveAsync(reports, Ct)).Select(i => i.Name).Order(StringComparer.Ordinal));

        // Another has its name now: nothing goes into that one.
        var other = await a.CreateDriveFolderAsync(reports, "Team", Ct);
        var replaced = await EndedAsync(A, a, a.ResumeTransfer(gone.Id));
        Assert.Equal((ActivityStatus.Failed, true), (replaced.Status, replaced.CanResume));
        Assert.Contains("and something else has its name now", replaced.Error, StringComparison.Ordinal);
        Assert.Empty(await a.ListDriveAsync(other, Ct));
        Assert.DoesNotContain(await a.ListDriveAsync(team, Ct), i => !i.IsFolder);

        // Put back: it goes on where it was.
        await a.RenameDriveItemAsync(other, "New team", Ct);
        await a.RenameDriveItemAsync(team, "Team", Ct);
        var done = await EndedAsync(A, a, a.ResumeTransfer(replaced.Id));
        Assert.Equal((ActivityStatus.Done, "Uploaded 2 files; 1 was there already (same name and content)"), (done.Status, done.Outcome));
        Assert.Equal(new SortedDictionary<string, string>(StringComparer.Ordinal) { ["Deep/more.txt"] = "more", ["notes.txt"] = "for the team" }, await OnDriveAsync(a, team));
        Assert.Empty(await a.ListDriveAsync(other, Ct));
    }
}
