// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Encryption;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// The activity list tells of what was started on the Drive page too (the owner, 2026-12-26: nothing in it of a folder
/// uploaded there): one line for each transfer, which stays when the Drive page's own list is cleared.
/// </summary>
public sealed class TransferActivityTests : FolderUploadTestBase
{
    private static List<ActivityInfo> Lines(DADriveService service) => [.. service.GetState().Activity.Where(line => line.Transfer is not null)];

    [Fact]
    public async Task A_folder_uploaded_and_what_is_downloaded_are_in_the_activity_list_and_stay_when_the_transfers_are_cleared()
    {
        await using var a = await A.StartServiceAsync();
        var root = a.DriveRoot();
        var work = await a.CreateDriveFolderAsync(root, "Work", Ct);
        var source = Source("Holiday 2026", ("route.gpx", "<gpx/>"), ("Day 1/beach.jpg", "a beach"));

        // As the app asks for it: where the page is goes with the request.
        var dispatcher = new RequestDispatcher(a, () => { });
        var request = Protocol.ToNode(new UploadRequest(source + "/", work, new DrivePlace("Work", [root, work])));
        await EndedAsync(A, a, Protocol.FromNode<int>(await dispatcher.HandleAsync(Methods.UploadFolder, request, Ct)));

        var up = Assert.Single(Lines(a));
        Assert.Equal((0, "Holiday 2026", TransferDirection.Upload, ActivityStatus.Done, null), (up.FolderId, up.Name, up.Direction, up.Status, up.Error));
        Assert.Equal(new ActivityTransferInfo(Path.GetDirectoryName(source), "Drive: Work", "Uploaded 2 files"), up.Transfer);
        Assert.InRange(up.UpdatedUtc, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);

        // One that cannot be done is said too, and so is one of no known place.
        var into = Directory.CreateDirectory(A.Folder.Combine("down")).FullName;
        await EndedAsync(A, a, a.StartDownloadFolder(work, "Work", into, new DrivePlace(string.Empty, [root, work])));
        await EndedAsync(A, a, a.StartUpload(A.Folder.Combine("not there.txt"), root));
        a.ClearTransfers();
        Assert.Empty(a.GetState().Transfers);
        var lines = Lines(a);
        Assert.Equal(
            [("not there.txt", ActivityStatus.Failed, "Drive"), ("Work", ActivityStatus.Done, "Drive"), ("Holiday 2026", ActivityStatus.Done, "Drive: Work")],
            lines.Select(line => (line.Name, line.Status, line.Transfer!.There)));
        Assert.Equal(into, lines[1].Transfer!.Here);
        Assert.NotNull(lines[0].Error);

        await a.SignOutAsync(false, Ct);
        Assert.Empty(a.GetState().Activity);
    }

    [Fact]
    public async Task An_upload_under_way_is_shown_one_stopped_says_so_and_one_resumed_has_one_line()
    {
        await using var a = await A.StartServiceAsync();
        var root = a.DriveRoot();
        var source = Source("Trip", ("file.txt", "text"));

        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.Proton.HoldAnswer = request =>
        {
            if (!MakesAFile(request))
            {
                return null;
            }

            asked.TrySetResult();

            return release.Task;
        };
        var first = a.StartUploadFolder(source, root);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        Assert.Contains(Lines(a), line => line is { Name: "Trip", Status: ActivityStatus.InProgress });

        // Work of the user's, not of a sync folder: no folder is syncing for it.
        Assert.NotEqual(OverallStatus.Syncing, a.GetState().Status);
        a.CancelTransfer(first);
        A.Proton.HoldAnswer = null;
        release.SetResult();

        // What there is to say of it comes a moment after Stop, when it has ended.
        const string note = "What went up is on your Drive, in \"Trip\"";
        await A.WaitUntilAsync(() => Lines(a) is [{ Status: ActivityStatus.Cancelled, Error: { } said }] && said.StartsWith(note, StringComparison.Ordinal), "the stopped upload's line");
        await A.WaitUntilAsync(() => a.GetState().Transfers.Single(t => t.Id == first).CanResume, "Resume offered");

        // Resumed, its line is taken by the new one's: one line for one upload.
        await EndedAsync(A, a, a.ResumeTransfer(first));
        Assert.Equal((ActivityStatus.Done, "Uploaded 1 file"), Assert.Single(Lines(a)) is var line ? (line.Status, line.Transfer!.Said) : default);
    }

    /// <summary>
    /// Stopped, a transfer is said to be so at once, and may take a while to end. Cleared from the Drive page's list by
    /// then, it is not there again; its line in the activity list still says what came of it, not that it was stopped.
    /// </summary>
    [Theory]
    [InlineData(false, ActivityStatus.Cancelled)]
    [InlineData(true, ActivityStatus.Done)]
    public async Task One_cleared_before_it_has_ended_still_says_how_it_ended(bool tooLateToStop, ActivityStatus ends)
    {
        await using var a = await A.StartServiceAsync();
        var begun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transfer = a.StartTransfer(
            "slow.bin",
            TransferDirection.Download,
            (_, _) =>
            {
                begun.SetResult();

                return end.Task;
            },
            stoppedNote: () => "What came is kept.",
            pastStopping: () =>
            {
                stopping.TrySetResult();

                return tooLateToStop;
            },
            activity: new(null, null, Done: "All of it came"));
        await begun.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        a.CancelTransfer(transfer);
        a.ClearTransfers();
        Assert.Empty(a.GetState().Transfers);
        Assert.Equal((ActivityStatus.Cancelled, null), Assert.Single(Lines(a)) is var stopped ? (stopped.Status, stopped.Error) : default);

        // Ended only once the stop has got through to it. Before that it did go through, stopped or not, and says so.
        await stopping.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        end.SetResult();
        await A.WaitUntilAsync(() => Lines(a) is [{ } line] && line.Status == ends && (line.Error ?? line.Transfer!.Said) is { } said && said == (tooLateToStop ? "All of it came" : "What came is kept."), "the line saying how it ended");
        Assert.Empty(a.GetState().Transfers);
    }

    [Fact]
    public async Task Of_many_transfers_the_newest_lines_are_kept()
    {
        await using var a = await A.StartServiceAsync();
        var root = a.DriveRoot();
        var last = 0;
        for (var i = 0; i < DADriveService.MaxTransferLines + 5; i++)
        {
            last = a.StartUpload(A.Folder.Combine($"not there {i}.txt"), root);
        }

        await A.WaitUntilAsync(() => a.GetState().Transfers.All(t => t.Status == ActivityStatus.Failed) && Lines(a).Count == DADriveService.MaxTransferLines, "all of them over");
        Assert.Contains(Lines(a), line => line.Name == $"not there {DADriveService.MaxTransferLines + 4}.txt");
        Assert.DoesNotContain(Lines(a), line => line.Name == "not there 0.txt");
        Assert.True(last > 0);
    }

    /// <summary>What is in an archive with a code of its own is not told of here once its key is not: as none of its sync is.</summary>
    [Fact]
    public async Task A_line_about_an_archive_with_its_own_code_is_shown_only_while_its_key_is_here()
    {
        await using var a = await A.StartServiceAsync();
        await a.CreateCodeAsync(Ct);
        var root = a.DriveRoot();
        var local = Directory.CreateDirectory(A.Folder.Combine("Tax papers")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "return.txt"), Secret);
        var code = DADriveCode.New().ToString();
        await a.ArchiveFolderAsync(new ArchiveRequest(local, "Tax papers", ArchiveEncryption.OwnCode, code, KeepKey: false), Ct);
        await A.WaitUntilAsync(() => a.GetState().Archives is [{ Archive: { DoneUtc: not null, KeyHere: false } }], "the archive done and its key forgotten");
        var archive = a.GetState().Archives![0];

        await a.UnlockArchiveAsync(archive.Id, code, passphrase: false, keep: false, Ct);
        var file = await NamedAsync(a, archive.RemoteFolderId, "return.txt");
        var into = Directory.CreateDirectory(A.Folder.Combine("down")).FullName;
        var ended = await EndedAsync(A, a, a.StartDownload(file.Id, "return.txt", into, new DrivePlace("Tax papers", [root, archive.RemoteFolderId])));
        Assert.True(ended.Status == ActivityStatus.Done, ended.Error);
        Assert.Equal("Drive: Tax papers", Assert.Single(Lines(a)).Transfer!.There);

        a.LockArchive(archive.Id);
        Assert.Empty(Lines(a));
        await a.UnlockArchiveAsync(archive.Id, code, passphrase: false, keep: false, Ct);
        Assert.Single(Lines(a));

        // The same for what is encrypted into it, asked for as the app does.
        var dispatcher = new RequestDispatcher(a, () => { });
        var request = Protocol.ToNode(new NotEncryptedRequest("not-there", "letter.odt", null, new DrivePlace("Tax papers", [root, archive.RemoteFolderId])));
        await EndedAsync(A, a, Protocol.FromNode<int>(await dispatcher.HandleAsync(Methods.EncryptIntoFolder, request, Ct)));
        Assert.Equal(("letter.odt", "Drive: Tax papers"), (Lines(a)[0].Name, Lines(a)[0].Transfer!.There));

        // And for a folder of its name uploaded beside it, which on Resume goes into it: what cannot go is named in the line.
        var source = Source("Tax papers", ("return.txt", "another return"));
        var refused = await EndedAsync(A, a, a.StartUploadFolder(source, root, new DrivePlace(string.Empty, [root])));
        Assert.StartsWith("There is already a folder called \"Tax papers\"", refused.Error, StringComparison.Ordinal);
        await EndedAsync(A, a, a.ResumeTransfer(refused.Id));
        Assert.Equal(("Tax papers", "Drive"), (Lines(a)[0].Name, Lines(a)[0].Transfer!.There));
        Assert.Contains("\"return.txt\"", Lines(a)[0].Error, StringComparison.Ordinal);
        a.LockArchive(archive.Id);
        Assert.Empty(Lines(a));
    }

    /// <summary>By when they were last heard of, two under way changed places with every report of either.</summary>
    [Fact]
    public async Task Those_under_way_are_on_top_and_keep_their_places()
    {
        await using var a = await A.StartServiceAsync();
        await EndedAsync(A, a, a.StartUpload(A.Folder.Combine("over before.txt"), a.DriveRoot()));
        var ends = new Dictionary<string, TaskCompletionSource>();
        var reports = new Dictionary<string, IProgress<double>>();
        foreach (var name in new[] { "first", "second" })
        {
            var end = ends[name] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var begun = new TaskCompletionSource<IProgress<double>>(TaskCreationOptions.RunContinuationsAsynchronously);
            a.StartTransfer(
                name,
                TransferDirection.Upload,
                (progress, _) =>
                {
                    begun.SetResult(progress);

                    return end.Task;
                },
                activity: new(null, null));
            reports[name] = await begun.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        }

        await EndedAsync(A, a, a.StartUpload(A.Folder.Combine("over since.txt"), a.DriveRoot()));
        for (var i = 1; i <= 6; i++)
        {
            var name = i % 2 == 0 ? "first" : "second";
            var value = i / 10d;
            reports[name].Report(value);
            await A.WaitUntilAsync(() => Lines(a).Single(line => line.Name == name).Progress >= value, "the report taken");
            Assert.Equal(["second", "first", "over since.txt", "over before.txt"], Lines(a).Select(line => line.Name));
        }

        // Over, they go where their time puts them: the last to end first.
        ends["second"].SetResult();
        await A.WaitUntilAsync(() => Lines(a).Select(line => line.Name).SequenceEqual(["first", "second", "over since.txt", "over before.txt"]), "the one over below the one under way");
        ends["first"].SetResult();
        await A.WaitUntilAsync(() => Lines(a) is [{ Name: "first", Status: ActivityStatus.Done }, { Name: "second" }, ..], "both over");
    }
}
