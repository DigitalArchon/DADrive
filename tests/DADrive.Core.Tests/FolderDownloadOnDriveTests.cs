// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A folder downloaded from the Drive page with everything in it, through the service and Proton's own client code,
/// on the stand-in Drive: a folder like any other, and an encrypted folder with and without its code.
/// </summary>
public sealed class FolderDownloadOnDriveTests : EncryptedFolderSyncBase
{
    private static SortedDictionary<string, string> Files(string root) => FolderContent.Of(root);

    private static async Task<TransferInfo> EndedAsync(ProtonDriveHarness computer, DADriveService service, int transfer)
    {
        await computer.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == transfer && t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting)), "the transfer over");

        return service.GetState().Transfers.Single(t => t.Id == transfer);
    }

    [Fact]
    public async Task A_folder_of_the_Drive_is_downloaded_with_everything_in_it_as_one_transfer_and_never_over_what_is_there()
    {
        await using var a = await A.StartServiceAsync();
        var top = await a.CreateDriveFolderAsync(a.DriveRoot()!, "Holiday 2026", Ct);
        var day = await a.CreateDriveFolderAsync(top, "Day 1", Ct);
        await a.CreateDriveFolderAsync(top, "Nothing yet", Ct);
        var sources = Directory.CreateDirectory(A.Folder.Combine("sources")).FullName;
        var uploads = new List<int>();
        // One with a name as long as a name may be (255 bytes): what is added to a name on the way must not be the end of it.
        var longest = new string('n', 247) + " 写.txt";
        Assert.Equal(255, System.Text.Encoding.UTF8.GetByteCount(longest));
        foreach (var (name, parent, text) in new[] { ("route.gpx", top, "<gpx>the route</gpx>"), ("notes ü.txt", top, "notes"), ("beach.jpg", day, new string('b', 70_000)), ("empty.txt", day, string.Empty), (longest, day, "the longest name") })
        {
            await File.WriteAllTextAsync(Path.Combine(sources, name), text, Ct);
            uploads.Add(a.StartUpload(Path.Combine(sources, name), parent));
        }

        foreach (var upload in uploads)
        {
            Assert.Equal(ActivityStatus.Done, (await EndedAsync(A, a, upload)).Status);
        }

        var downloads = Directory.CreateDirectory(A.Folder.Combine("downloads")).FullName;
        var blobsBefore = A.Proton.Requests.Count(r => r.Uri.AbsolutePath.StartsWith("/storage/blobs", StringComparison.Ordinal));
        var done = await EndedAsync(A, a, a.StartDownloadFolder(top, "Holiday 2026", downloads));

        // One transfer, named after the folder; the folder under its name, with all of it and nothing else.
        Assert.Equal((ActivityStatus.Done, "Holiday 2026", TransferDirection.Download, 1d, null), (done.Status, done.Name, done.Direction, done.Progress, done.Error));
        Assert.Equal(["Holiday 2026"], Directory.EnumerateFileSystemEntries(downloads).Select(Path.GetFileName));
        var here = Path.Combine(downloads, "Holiday 2026");
        Assert.Equal(
            new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                [Path.Combine("Day 1", "beach.jpg")] = new string('b', 70_000),
                [Path.Combine("Day 1", "empty.txt")] = string.Empty,
                [Path.Combine("Day 1", longest)] = "the longest name",
                ["notes ü.txt"] = "notes",
                ["route.gpx"] = "<gpx>the route</gpx>",
            },
            Files(here));
        Assert.True(Directory.Exists(Path.Combine(here, "Nothing yet")));
        Assert.Empty(Directory.EnumerateFiles(here, ".~*", SearchOption.AllDirectories));

        // Each file's content fetched once (the empty one has none).
        Assert.Equal(4, A.Proton.Requests.Count(r => r.Uri.AbsolutePath.StartsWith("/storage/blobs", StringComparison.Ordinal)) - blobsBefore);

        // A second time into the same place: refused, with what is there left as it is.
        await File.WriteAllTextAsync(Path.Combine(here, "route.gpx"), "edited since", Ct);
        var again = await EndedAsync(A, a, a.StartDownloadFolder(top, "Holiday 2026", downloads));
        Assert.Equal(ActivityStatus.Failed, again.Status);
        Assert.Contains("already something called \"Holiday 2026\"", again.Error, StringComparison.Ordinal);
        Assert.Equal("edited since", await File.ReadAllTextAsync(Path.Combine(here, "route.gpx"), Ct));

        // Under another name beside it, as a download of one file can be; and a name that is no name is not taken.
        Assert.Equal(ActivityStatus.Done, (await EndedAsync(A, a, a.StartDownloadFolder(day, "Day 1, a copy", downloads))).Status);
        Assert.Equal(["beach.jpg", "empty.txt", longest], Directory.EnumerateFiles(Path.Combine(downloads, "Day 1, a copy")).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // And that file by itself, as a download of one file.
        var longNamed = (await a.ListDriveAsync(day, Ct)).Single(i => i.Name == longest);
        Assert.Equal(ActivityStatus.Done, (await EndedAsync(A, a, a.StartDownload(longNamed.Id, longest, downloads))).Status);
        Assert.Equal("the longest name", await File.ReadAllTextAsync(Path.Combine(downloads, longest), Ct));
        Assert.Empty(Directory.EnumerateFiles(downloads, ".~*", SearchOption.AllDirectories));
        Assert.Throws<ServiceException>(() => a.StartDownloadFolder(day, "../outside", downloads));

        // A file is not a folder: nothing is made for it.
        var file = (await a.ListDriveAsync(top, Ct)).Single(i => i.Name == "route.gpx");
        Assert.Equal(ActivityStatus.Failed, (await EndedAsync(A, a, a.StartDownloadFolder(file.Id, "route as a folder", downloads))).Status);
        Assert.Equal(["Day 1, a copy", "Holiday 2026", longest], Directory.EnumerateFileSystemEntries(downloads).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Empty(A.Proton.Unexpected);
    }

    [Fact]
    public async Task A_folder_download_stopped_from_the_Drive_page_says_where_what_had_arrived_is_and_fetches_no_more()
    {
        await using var a = await A.StartServiceAsync();
        var top = await a.CreateDriveFolderAsync(a.DriveRoot()!, "Films", Ct);
        var sources = Directory.CreateDirectory(A.Folder.Combine("sources")).FullName;
        var uploads = new List<int>();
        for (var i = 0; i < 6; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(sources, $"film {i}.mkv"), $"film {i}", Ct);
            uploads.Add(a.StartUpload(Path.Combine(sources, $"film {i}.mkv"), top));
        }

        foreach (var upload in uploads)
        {
            Assert.Equal(ActivityStatus.Done, (await EndedAsync(A, a, upload)).Status);
        }

        // The Drive sends the content of two files, and keeps the others waiting.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = 0;
        A.Proton.HoldAnswer = request => request.RequestUri!.AbsolutePath.StartsWith("/storage/blobs", StringComparison.Ordinal) && Interlocked.Increment(ref sent) > 2 ? release.Task : null;
        var downloads = Directory.CreateDirectory(A.Folder.Combine("downloads")).FullName;
        var part = Path.Combine(downloads, "Films.part");
        var download = a.StartDownloadFolder(top, "Films", downloads);
        await A.WaitUntilAsync(() => Directory.Exists(part) && Directory.GetFiles(part, "film *").Length == 2 && Volatile.Read(ref sent) > 2, "two files arrived, and a third asked for");

        // Stopped, as "Cancel" on its line does: it shows as stopped at once, and then says where what had arrived is.
        a.CancelTransfer(download);
        Assert.Equal(ActivityStatus.Cancelled, a.GetState().Transfers.Single(t => t.Id == download).Status);
        await A.WaitUntilAsync(() => a.GetState().Transfers.Single(t => t.Id == download).Error is not null, "the stopped download saying where what had arrived is");
        var stopped = a.GetState().Transfers.Single(t => t.Id == download);
        Assert.Equal((ActivityStatus.Cancelled, "What had arrived is in \"Films.part\", in the folder you chose. Resume, or a download of it into the same folder again, goes on from there.", true), (stopped.Status, stopped.Error, stopped.CanResume));

        // Whatever the Drive sends after that is not written: the two that arrived, whole, and no half file.
        var askedFor = Volatile.Read(ref sent);
        A.Proton.HoldAnswer = null;
        release.SetResult();
        await A.WaitUntilAsync(() => Directory.GetFiles(part, ".~*").Length == 0, "no half file left");
        Assert.Equal(2, Directory.GetFiles(part).Length);
        Assert.All(Directory.GetFiles(part), file => Assert.Equal(Path.GetFileNameWithoutExtension(file), File.ReadAllText(file)));
        Assert.False(Directory.Exists(Path.Combine(downloads, "Films")));
        Assert.InRange(askedFor, 3, 2 + Backend.FolderDownload.FilesAtOnce);
        Assert.Equal(askedFor, Volatile.Read(ref sent));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stopped_folder_download_is_resumed_from_its_line_and_fetches_only_what_had_not_arrived(bool encrypted)
    {
        DADriveService a;
        string top;
        if (encrypted)
        {
            (a, _, var folder, _) = await FirstComputerAsync([.. Enumerable.Range(0, 6).Select(i => ($"film {i}.mkv", $"film {i}"))]);
            top = folder.RemoteFolderId;
        }
        else
        {
            a = await A.StartServiceAsync();
            top = await a.CreateDriveFolderAsync(a.DriveRoot()!, "Films", Ct);
            var sources = Directory.CreateDirectory(A.Folder.Combine("sources")).FullName;
            var uploads = new List<int>();
            for (var i = 0; i < 6; i++)
            {
                await File.WriteAllTextAsync(Path.Combine(sources, $"film {i}.mkv"), $"film {i}", Ct);
                uploads.Add(a.StartUpload(Path.Combine(sources, $"film {i}.mkv"), top));
            }

            foreach (var upload in uploads)
            {
                Assert.Equal(ActivityStatus.Done, (await EndedAsync(A, a, upload)).Status);
            }
        }

        await using var _a = a;

        // Wait for this transfer’s six source files, then identify their blocks. The encrypted
        // folder’s header can be read independently while these files are downloaded.
        List<DriveItemInfo> films = [];
        await A.WaitUntilAsync(async () =>
        {
            films = [.. (await a.ListDriveAsync(top, Ct)).Where(item => item.Name.StartsWith("film ", StringComparison.Ordinal))];
            return films.Count == 6;
        }, "all six films ready on the Drive");
        var filmBlobs = films.SelectMany(item => A.Proton.Drive.Find(item.Id)!.Active!.Blocks.Values)
            .Select(block => $"/storage/blobs/{block.BlobId}").ToHashSet(StringComparer.Ordinal);
        Assert.Equal(6, filmBlobs.Count);

        // Two files arrive, and the download is stopped.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = 0;
        A.Proton.HoldAnswer = request => request.Method == HttpMethod.Get && filmBlobs.Contains(request.RequestUri!.AbsolutePath) && Interlocked.Increment(ref sent) > 2 ? release.Task : null;
        var downloads = Directory.CreateDirectory(A.Folder.Combine("downloads")).FullName;
        var part = Path.Combine(downloads, "Films.part");
        var download = a.StartDownloadFolder(top, "Films", downloads);
        await A.WaitUntilAsync(() => Directory.Exists(part) && Directory.GetFiles(part, "film *").Length == 2 && Volatile.Read(ref sent) > 2, "two files arrived, and a third asked for");
        a.CancelTransfer(download);
        await A.WaitUntilAsync(() => a.GetState().Transfers.Single(t => t.Id == download) is { Status: ActivityStatus.Cancelled, CanResume: true }, "the stopped download offering to resume");
        A.Proton.HoldAnswer = null;
        release.SetResult();
        await A.WaitUntilAsync(() => Directory.GetFiles(part, ".~*").Length == 0, "no half file left");
        var arrived = Directory.GetFiles(part).ToDictionary(file => Path.GetFileName(file)!, DADrive.Sync.Linux.Tests.TestFolder.IdOf);
        Assert.Equal(2, arrived.Count);

        // Resumed from its line: its line goes, the new one is the download's, and only the other four are fetched.
        var blobsBefore = A.Proton.Requests.Count(r => filmBlobs.Contains(r.Uri.AbsolutePath));
        var resumed = a.ResumeTransfer(download);
        Assert.DoesNotContain(a.GetState().Transfers, t => t.Id == download);
        var done = await EndedAsync(A, a, resumed);
        Assert.Equal((ActivityStatus.Done, null, false), (done.Status, done.Error, done.CanResume));

        // The two completed files keep their inodes; no content blocks from either are fetched again.
        Assert.All(arrived, file => Assert.Equal(file.Value, DADrive.Sync.Linux.Tests.TestFolder.IdOf(Path.Combine(downloads, "Films", file.Key))));
        Assert.Equal(4, A.Proton.Requests.Count(r => filmBlobs.Contains(r.Uri.AbsolutePath)) - blobsBefore);

        Assert.Equal(
            Enumerable.Range(0, 6).ToDictionary(i => $"film {i}.mkv", i => $"film {i}"),
            Files(Path.Combine(downloads, "Films")));
        Assert.False(Directory.Exists(part));

        // Done, it is not resumed again; nor is a line that is no folder download's.
        Assert.Throws<ServiceException>(() => a.ResumeTransfer(resumed));
        Assert.Empty(A.Proton.Unexpected);
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task An_encrypted_folder_is_downloaded_in_plain_where_its_code_is_and_not_at_all_where_it_is_not()
    {
        var (a, aLocal, folder, _) = await FirstComputerAsync(
            ("ledger.txt", Secret + "the ledger"),
            (Path.Combine("Taxes", "2025.txt"), Secret + "the tax return"),
            (Path.Combine("Taxes", "Receipts", "train.txt"), Secret + "a receipt"));
        await using var _a = a;
        var downloads = Directory.CreateDirectory(A.Folder.Combine("downloads")).FullName;

        // Where the code is: the user's own files and names, and nothing of how the folder is kept on the Drive.
        var done = await EndedAsync(A, a, a.StartDownloadFolder(folder.RemoteFolderId, "Private", downloads));
        Assert.Equal((ActivityStatus.Done, null), (done.Status, done.Error));
        Assert.Equal(Files(aLocal), Files(Path.Combine(downloads, "Private")));
        Assert.Equal(3, Files(aLocal).Count);

        // A folder inside it, by itself.
        var taxes = (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Single(i => i.Name == "Taxes");
        Assert.Equal(ActivityStatus.Done, (await EndedAsync(A, a, a.StartDownloadFolder(taxes.Id, "Taxes", downloads))).Status);
        Assert.Equal(Files(Path.Combine(aLocal, "Taxes")), Files(Path.Combine(downloads, "Taxes")));

        // Where the code is not: nothing comes of it, neither in plain nor as the Drive keeps it.
        await using var b = await B.StartServiceAsync();
        var elsewhere = Directory.CreateDirectory(B.Folder.Combine("downloads")).FullName;
        var refused = await EndedAsync(B, b, b.StartDownloadFolder(folder.RemoteFolderId, "Private", elsewhere));
        Assert.Equal(ActivityStatus.Failed, refused.Status);
        Assert.Equal(
            "2 items in it cannot be read here and were left out: held, or in an encrypted folder that this computer does not have the code for. Nothing arrived, and nothing was left on this computer.",
            refused.Error);
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
        refused = await EndedAsync(B, b, b.StartDownloadFolder(taxes.Id, "Taxes", elsewhere));
        Assert.Equal(ActivityStatus.Failed, refused.Status);
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
        Assert.Empty(A.Proton.Unexpected);
    }
}
