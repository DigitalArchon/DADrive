// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>What the tests of a folder uploaded from the Drive page share.</summary>
public abstract class FolderUploadTestBase : EncryptedFolderSyncBase
{
    private protected static async Task<TransferInfo> EndedAsync(ProtonDriveHarness computer, DADriveService service, int transfer)
    {
        await computer.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == transfer && t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting)), "the transfer over");

        return service.GetState().Transfers.Single(t => t.Id == transfer);
    }

    private protected string Source(string name, params (string Path, string Content)[] files)
    {
        var folder = Directory.CreateDirectory(Path.Combine(A.Folder.Combine("sources"), name)).FullName;
        foreach (var (path, content) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, path))!);
            File.WriteAllText(Path.Combine(folder, path), content);
        }

        return folder;
    }

    private protected static void MakePipe(string path)
    {
        using var made = Process.Start("mkfifo", [path]);
        Assert.True(made.WaitForExit(5_000) && made.ExitCode == 0);
    }

    /// <summary>A folder of the Drive as it comes down again: what is really there, content and all.</summary>
    private protected async Task<SortedDictionary<string, string>> OnDriveAsync(DADriveService service, string id)
    {
        var into = Directory.CreateDirectory(A.Folder.Combine("down-" + Guid.NewGuid().ToString("N"))).FullName;
        var ended = await EndedAsync(A, service, service.StartDownloadFolder(id, "it", into));
        Assert.True(ended.Status == ActivityStatus.Done, ended.Error);

        return FolderContent.Of(Path.Combine(into, "it"));
    }

    private protected static async Task<DriveItemInfo> NamedAsync(DADriveService service, string folderId, string name) =>
        (await service.ListDriveAsync(folderId, Ct)).Single(i => i.Name == name);

    /// <summary>Uploads a folder into a place where one of its name is, and says to add to it.</summary>
    private protected async Task<TransferInfo> AddedToAsync(DADriveService service, string source, string parentId)
    {
        var refused = await EndedAsync(A, service, service.StartUploadFolder(source, parentId));
        Assert.True(refused.CanResume, refused.Error);

        return await EndedAsync(A, service, service.ResumeTransfer(refused.Id));
    }
}

/// <summary>
/// A folder of this computer uploaded from the Drive page with everything in it, through the service and Proton's own
/// client code, on the stand-in Drive. Nothing on the Drive is written over, nothing goes into a folder that was there
/// without the user saying so, and what did not go up is said.
/// </summary>
public sealed class FolderUploadTests : FolderUploadTestBase
{
    [Fact]
    public async Task A_folder_goes_up_with_everything_in_it_as_one_transfer_links_and_special_files_left_out_and_said()
    {
        await using var a = await A.StartServiceAsync();
        var secret = A.Folder.Combine("elsewhere.txt");
        await File.WriteAllTextAsync(secret, "not in the folder", Ct);
        var source = Source("Holiday 2026", ("route.gpx", "<gpx/>"), (".hidden", "kept too"), ("Day 1/beach.jpg", new string('b', 300_000)), ("Day 1/Фото 🙂/empty.txt", string.Empty));
        Directory.CreateDirectory(Path.Combine(source, "Nothing yet"));
        File.CreateSymbolicLink(Path.Combine(source, "a link.txt"), secret);
        Directory.CreateSymbolicLink(Path.Combine(source, "Day 1", "round and round"), source);
        MakePipe(Path.Combine(source, "a pipe"));

        var done = await EndedAsync(A, a, a.StartUploadFolder(source, a.DriveRoot()));
        Assert.Equal(
            (ActivityStatus.Done, "Holiday 2026", TransferDirection.Upload, 1d, null, "Uploaded 4 files. 3 links or special files were left out"),
            (done.Status, done.Name, done.Direction, done.Progress, done.Error, done.Outcome));
        Assert.Null(done.Doing);
        Assert.Null(done.Folder);

        var up = await NamedAsync(a, a.DriveRoot(), "Holiday 2026");
        Assert.True(up.IsFolder);
        Assert.Equal(["Day 1", "Nothing yet", ".hidden", "route.gpx"], (await a.ListDriveAsync(up.Id, Ct)).Select(i => i.Name));
        Assert.Equal(
            new SortedDictionary<string, string>(StringComparer.Ordinal) { [".hidden"] = "kept too", ["Day 1/beach.jpg"] = new string('b', 300_000), ["Day 1/Фото 🙂/empty.txt"] = string.Empty, ["route.gpx"] = "<gpx/>" },
            await OnDriveAsync(a, up.Id));
        Assert.Empty(A.Proton.Unexpected);
    }

    [Fact]
    public async Task Nothing_goes_into_a_folder_that_was_there_until_the_user_says_so_and_nothing_in_it_is_written_over()
    {
        await using var a = await A.StartServiceAsync();
        var source = Source("Papers", ("same.txt", "the same"), ("mine.txt", "mine"), ("Old/letter.txt", "a letter"));
        var root = a.DriveRoot();
        Assert.Equal(ActivityStatus.Done, (await EndedAsync(A, a, a.StartUploadFolder(source, root))).Status);
        var papers = await NamedAsync(a, root, "Papers");

        // Since then, here: a new file, a new folder, one file changed.
        await File.WriteAllTextAsync(Path.Combine(source, "new.txt"), "new", Ct);
        Directory.CreateDirectory(Path.Combine(source, "New"));
        await File.WriteAllTextAsync(Path.Combine(source, "New", "note.txt"), "a note", Ct);
        await File.WriteAllTextAsync(Path.Combine(source, "mine.txt"), "changed since", Ct);

        // Chosen again: it says the folder is there, and has put nothing into it.
        var refused = await EndedAsync(A, a, a.StartUploadFolder(source, root));
        Assert.Equal((ActivityStatus.Failed, true), (refused.Status, refused.CanResume));
        Assert.Equal("There is already a folder called \"Papers\" there on your Drive, so nothing was uploaded. Resume adds to it what it does not have; what is in it stays as it is.", refused.Error);
        Assert.Equal(3, (await a.ListDriveAsync(papers.Id, Ct)).Count);

        // Resume: what it does not have goes in, what is the same is not sent again, and the changed one is said, not written over.
        var resumed = await EndedAsync(A, a, a.ResumeTransfer(refused.Id));
        Assert.DoesNotContain(a.GetState().Transfers, t => t.Id == refused.Id);
        Assert.Equal((ActivityStatus.Failed, false), (resumed.Status, resumed.CanResume));
        Assert.Equal("1 of 5 files did not go up: \"mine.txt\" (something else of that name is there already, and nothing on your Drive is written over).", resumed.Error);
        Assert.Equal(papers.Id, (await NamedAsync(a, root, "Papers")).Id);
        Assert.Equal(
            new SortedDictionary<string, string>(StringComparer.Ordinal) { ["New/note.txt"] = "a note", ["Old/letter.txt"] = "a letter", ["mine.txt"] = "mine", ["new.txt"] = "new", ["same.txt"] = "the same" },
            await OnDriveAsync(a, papers.Id));

        // All of it there, whatever its times say: a run with nothing to send says so, and is done.
        await File.WriteAllTextAsync(Path.Combine(source, "mine.txt"), "mine", Ct);
        var again = await EndedAsync(A, a, a.ResumeTransfer((await EndedAsync(A, a, a.StartUploadFolder(source, root))).Id));
        Assert.Equal((ActivityStatus.Done, "Uploaded 0 files; 5 were there already (same name and content)"), (again.Status, again.Outcome));

        // A file in its place is not a folder to add to.
        await File.WriteAllTextAsync(A.Folder.Combine("Plans"), "a file", Ct);
        Assert.Equal(ActivityStatus.Done, (await EndedAsync(A, a, a.StartUpload(A.Folder.Combine("Plans"), root))).Status);
        var taken = await EndedAsync(A, a, a.StartUploadFolder(Source("Plans", ("x.txt", "x")), root));
        Assert.Equal((ActivityStatus.Failed, false), (taken.Status, taken.CanResume));
        Assert.Contains("already something else called \"Plans\"", taken.Error, StringComparison.Ordinal);
        Assert.Empty(A.Proton.Unexpected);
    }

    [Fact]
    public async Task Stopped_part_way_it_says_where_what_went_up_is_and_Resume_sends_only_the_rest()
    {
        await using var a = await A.StartServiceAsync();
        var source = Source("Films", [.. Enumerable.Range(0, 8).Select(i => ($"film {i}.mkv", $"film {i}"))]);
        var made = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.Proton.HoldAnswer = request => MakesAFile(request) && Interlocked.Increment(ref made) > 3 ? release.Task : null;
        var upload = a.StartUploadFolder(source, a.DriveRoot());
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(a.DriveRoot(), Ct)).FirstOrDefault(i => i.Name == "Films") is { } films && (await a.ListDriveAsync(films.Id, Ct)).Count == 3 && Volatile.Read(ref made) > 3, "three files up, and more on their way");
        await A.WaitUntilAsync(() => a.GetState().Transfers.Single(t => t.Id == upload).Folder is { Done: 3, Files: 8 }, "the line saying how far it is");

        a.CancelTransfer(upload);
        Assert.Equal(ActivityStatus.Cancelled, a.GetState().Transfers.Single(t => t.Id == upload).Status);
        await A.WaitUntilAsync(() => a.GetState().Transfers.Single(t => t.Id == upload).CanResume, "the stopped upload offering to go on");
        Assert.Equal("What went up is on your Drive, in \"Films\". Resume goes on from there.", a.GetState().Transfers.Single(t => t.Id == upload).Error);
        A.Proton.HoldAnswer = null;
        release.SetResult();

        var films = await NamedAsync(a, a.DriveRoot(), "Films");
        var done = await EndedAsync(A, a, a.ResumeTransfer(upload));
        Assert.True(done.Status == ActivityStatus.Done, done.Error);
        Assert.EndsWith("there already (same name and content)", done.Outcome, StringComparison.Ordinal);
        Assert.Equal(films.Id, (await NamedAsync(a, a.DriveRoot(), "Films")).Id);
        Assert.Equal(FolderContent.Of(source), await OnDriveAsync(a, films.Id));
    }

    [Fact]
    public async Task What_cannot_go_up_is_said_and_the_rest_goes_up_however_many_there_are_in_a_row()
    {
        Assert.SkipWhen(Environment.UserName == "root", "The administrator reads every file");
        await using var a = await A.StartServiceAsync();

        // More unreadable files in a row than a Drive that does not answer is given: they say nothing of the Drive.
        var source = Source("Mixed", [.. Enumerable.Range(0, 15).Select(i => ($"a locked {i:00}.txt", "locked")), ("z last.txt", "last"), ("Open/Shut/in it.txt", "in it")]);
        foreach (var locked in Directory.GetFiles(source, "a locked *"))
        {
            File.SetUnixFileMode(locked, UnixFileMode.None);
        }

        File.WriteAllText(Path.Combine(source, DADrive.Encryption.FolderHeader.FileName), "not a header");
        File.SetUnixFileMode(Path.Combine(source, "Open", "Shut"), UnixFileMode.None);
        try
        {
            var ended = await EndedAsync(A, a, a.StartUploadFolder(source, a.DriveRoot()));
            Assert.Equal((ActivityStatus.Failed, true), (ended.Status, ended.CanResume));
            Assert.StartsWith("1 folder did not go up, or not whole: \"Open/Shut\" (it could not be read on this computer). 16 of 17 files did not go up; the first: ", ended.Error, StringComparison.Ordinal);
            Assert.EndsWith("Resume tries again, and does not send again what is there.", ended.Error, StringComparison.Ordinal);
            var mixed = await NamedAsync(a, a.DriveRoot(), "Mixed");
            Assert.False(mixed.Encrypted);
            Assert.Equal(["Open", "z last.txt"], (await a.ListDriveAsync(mixed.Id, Ct)).Select(i => i.Name));
        }
        finally
        {
            File.SetUnixFileMode(Path.Combine(source, "Open", "Shut"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task A_full_folder_is_not_asked_for_every_file_and_the_other_folders_still_get_theirs()
    {
        A.Proton.Drive.MostChildren = 6;
        await using var a = await A.StartServiceAsync();
        var source = Source("Many", [.. Enumerable.Range(0, 60).Select(i => ($"Full/{i:00}.txt", $"{i}")), ("Other/one.txt", "1"), ("Other/two.txt", "2")]);
        var asked = 0;
        A.Proton.HoldAnswer = request =>
        {
            if (MakesAFile(request))
            {
                Interlocked.Increment(ref asked);
            }

            return null;
        };
        var ended = await EndedAsync(A, a, a.StartUploadFolder(source, a.DriveRoot()));
        Assert.Equal((ActivityStatus.Failed, true), (ended.Status, ended.CanResume));
        Assert.StartsWith("54 of 62 files did not go up; the first: \"Full/", ended.Error, StringComparison.Ordinal);
        Assert.Contains("Proton takes no more items in this folder", ended.Error, StringComparison.Ordinal);
        var many = await a.ListDriveAsync((await NamedAsync(a, a.DriveRoot(), "Many")).Id, Ct);
        Assert.Equal(6, (await a.ListDriveAsync(many.Single(i => i.Name == "Full").Id, Ct)).Count);
        Assert.Equal(["one.txt", "two.txt"], (await a.ListDriveAsync(many.Single(i => i.Name == "Other").Id, Ct)).Select(i => i.Name));
        Assert.InRange(asked, 8, 20);
    }

    [Fact]
    public async Task A_Drive_that_refuses_everything_is_not_asked_for_every_file_and_what_is_missing_is_counted()
    {
        await using var a = await A.StartServiceAsync();
        var source = Source("Refused", [.. Enumerable.Range(0, 60).Select(i => ($"{i:00}.txt", $"{i}"))]);
        A.Proton.AnswerWith = request => MakesAFile(request) ? Refusal() : null;
        var ended = await EndedAsync(A, a, a.StartUploadFolder(source, a.DriveRoot()));
        Assert.Equal((ActivityStatus.Failed, true), (ended.Status, ended.CanResume));
        Assert.StartsWith("The upload was given up: ", ended.Error, StringComparison.Ordinal);
        Assert.Contains("60 of 60 files did not go up; the first: ", ended.Error, StringComparison.Ordinal);

        // Taken again: all of it goes up, into the folder made before.
        A.Proton.AnswerWith = null;
        var done = await EndedAsync(A, a, a.ResumeTransfer(ended.Id));
        Assert.Equal((ActivityStatus.Done, "Uploaded 60 files"), (done.Status, done.Outcome));
    }

    [Fact]
    public async Task An_upload_that_gets_nowhere_is_given_up_at_the_limit()
    {
        await using var a = await A.StartServiceAsync();
        a.UploadStallLimit = TimeSpan.FromSeconds(1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.Proton.HoldAnswer = request => MakesAFile(request) ? release.Task : null;
        try
        {
            var ended = await EndedAsync(A, a, a.StartUploadFolder(Source("Stuck", ("one.txt", "1"), ("two.txt", "2")), a.DriveRoot()));
            Assert.Equal((ActivityStatus.Failed, true), (ended.Status, ended.CanResume));
            Assert.StartsWith("The upload was given up: it made no progress for some minutes", ended.Error, StringComparison.Ordinal);
            Assert.Contains("2 of 2 files did not go up", ended.Error, StringComparison.Ordinal);
        }
        finally
        {
            A.Proton.HoldAnswer = null;
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task What_is_not_a_folder_with_a_name_is_refused()
    {
        await using var a = await A.StartServiceAsync();
        Assert.Throws<ServiceException>(() => a.StartUploadFolder("/", a.DriveRoot()));
        Assert.Throws<ServiceException>(() => a.StartUploadFolder("relative", a.DriveRoot()));
        var gone = await EndedAsync(A, a, a.StartUploadFolder(A.Folder.Combine("no such folder"), a.DriveRoot()));
        Assert.Equal((ActivityStatus.Failed, "The folder to upload is not there. Nothing was uploaded.", false), (gone.Status, gone.Error, gone.CanResume));
        Assert.Empty(await a.ListDriveAsync(a.DriveRoot(), Ct));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task Into_an_encrypted_folder_everything_goes_up_encrypted_names_included_and_not_at_all_without_its_code()
    {
        var (a, _, folder, _) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;
        var web = await Web.SignInAsync();
        await using var _web = web;
        var source = Source("Papers", ("will.txt", Secret + "will"), ("Deep/diary.txt", Secret + "diary"));

        var b = await B.StartServiceAsync();
        await using var _b = b;
        var locked = await EndedAsync(B, b, b.StartUploadFolder(source, folder.RemoteFolderId));
        Assert.Equal(ActivityStatus.Failed, locked.Status);
        Assert.Contains("this computer cannot open", locked.Error, StringComparison.Ordinal);
        Assert.Equal(2, (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Count);

        var done = await EndedAsync(A, a, a.StartUploadFolder(source, folder.RemoteFolderId));
        Assert.True(done.Status == ActivityStatus.Done, done.Error);
        var papers = await NamedAsync(a, folder.RemoteFolderId, "Papers");
        Assert.Equal(FolderContent.Of(source), await OnDriveAsync(a, papers.Id));

        // As Proton has it: none of the names, and none of the content.
        var there = new Queue<string>([folder.RemoteFolderId]);
        while (there.TryDequeue(out var id))
        {
            foreach (var item in await web.Browser.ListAsync(id, Ct))
            {
                Assert.DoesNotContain(item.Name, (string[])["Papers", "will.txt", "Deep", "diary.txt"]);
                if (item.IsFolder)
                {
                    there.Enqueue(item.Id);
                }
            }
        }

        Assert.DoesNotContain(A.Proton.Requests, r => r.Body?.Contains("TOP SECRET", StringComparison.Ordinal) == true);

        // A second time, added to: what is there is known by its plain name and content.
        var again = await EndedAsync(A, a, a.ResumeTransfer((await EndedAsync(A, a, a.StartUploadFolder(source, folder.RemoteFolderId))).Id));
        Assert.Equal("Uploaded 0 files; 2 were there already (same name and content)", again.Outcome);
    }
}
