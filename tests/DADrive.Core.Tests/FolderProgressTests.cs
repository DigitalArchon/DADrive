// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using System.Text.Json.Nodes;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A folder's transfer says how far the large file in it is, and not only how many files are done: twenty files with one
/// of 20 GB among them stood at "19 of 20" for as long as that one took (the owner, 26 December 2026).
/// </summary>
public sealed class FolderProgressTests : FolderUploadTestBase
{
    private const int Block = 4 * 1024 * 1024;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_folder_going_up_and_coming_down_says_how_far_its_large_file_is(bool encrypted)
    {
        DADriveService a;
        string into;
        if (encrypted)
        {
            (a, _, var folder, _) = await FirstComputerAsync([("first.txt", "first")]);
            into = folder.RemoteFolderId;
        }
        else
        {
            a = await A.StartServiceAsync();
            into = a.DriveRoot();
        }

        await using var service = a;
        var source = Source("Holiday 2026", ("a.txt", "a"), ("b.txt", "b"), ("Day 1/c.txt", "c"));
        var film = RandomNumberGenerator.GetBytes(3 * Block + 100_000);
        await File.WriteAllBytesAsync(Path.Combine(source, "Day 1", "film.mkv"), film, Ct);

        // Its first block is taken, and the Drive says nothing of the others yet.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocks = 0;
        A.Proton.HoldAnswer = request => request.RequestUri!.AbsolutePath == "/storage/blocks" && request.Content?.Headers.ContentLength > Block / 2 && Interlocked.Increment(ref blocks) > 1 ? release.Task : null;
        var upload = a.StartUploadFolder(source, into);
        await UnderWayAsync(a, upload, film.Length);
        release.SetResult();
        var up = await EndedAsync(A, a, upload);
        Assert.Equal((ActivityStatus.Done, "Uploaded 4 files", null), (up.Status, up.Outcome, up.Folder));
        Assert.Null(a.GetState().Activity.First(line => line.Transfer is not null).Transfer!.Folder);

        // And down again.
        release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        blocks = 0;
        A.Proton.HoldMadeAnswer = (request, answer) => request.RequestUri!.AbsolutePath.StartsWith("/storage/blobs", StringComparison.Ordinal) && answer.Content.Headers.ContentLength > Block / 2 && Interlocked.Increment(ref blocks) > 1 ? release.Task : null;
        A.Proton.HoldAnswer = null;
        var down = Directory.CreateDirectory(A.Folder.Combine("down")).FullName;
        var download = a.StartDownloadFolder((await NamedAsync(a, into, "Holiday 2026")).Id, "Holiday 2026", down);
        await UnderWayAsync(a, download, film.Length);
        release.SetResult();
        var ended = await EndedAsync(A, a, download);
        Assert.Equal((ActivityStatus.Done, null), (ended.Status, ended.Folder));
        Assert.Equal(film, await File.ReadAllBytesAsync(Path.Combine(down, "Holiday 2026", "Day 1", "film.mkv"), Ct));
    }

    [Fact]
    public async Task A_folder_from_a_public_link_says_so_too()
    {
        await using var a = await A.StartServiceAsync();
        var source = Source("Holiday 2026", ("a.txt", "a"), ("b.txt", "b"), ("Day 1/c.txt", "c"));
        var film = RandomNumberGenerator.GetBytes(3 * Block + 100_000);
        await File.WriteAllBytesAsync(Path.Combine(source, "Day 1", "film.mkv"), film, Ct);
        Assert.Equal(ActivityStatus.Done, (await EndedAsync(A, a, a.StartUploadFolder(source, a.DriveRoot()))).Status);
        var link = await a.CreateDriveLinkAsync((await NamedAsync(a, a.DriveRoot(), "Holiday 2026")).Id, null, null, Ct);
        a.ClearTransfers();

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocks = 0;
        A.Proton.HoldMadeAnswer = (request, answer) => request.RequestUri!.AbsolutePath.StartsWith("/storage/blobs", StringComparison.Ordinal) && answer.Content.Headers.ContentLength > Block / 2 && Interlocked.Increment(ref blocks) > 1 ? release.Task : null;
        var download = await a.StartDownloadPublicLinkAsync(link.Url, null, Directory.CreateDirectory(A.Folder.Combine("down")).FullName, Ct);
        await UnderWayAsync(a, download, film.Length);
        release.SetResult();
        var ended = await EndedAsync(A, a, download);
        Assert.Equal((ActivityStatus.Done, null), (ended.Status, ended.Folder));
    }

    /// <summary>One below 256 KB is not said to be checked: it counts as on its way from when it is asked for, not only as it ends.</summary>
    [Fact]
    public async Task Small_files_have_a_speed_while_the_next_ones_are_on_their_way()
    {
        await using var a = await A.StartServiceAsync();
        var source = Source("Letters", [.. Enumerable.Range(0, 4).Select(i => ($"{i}.txt", new string((char)('a' + i), 200_000)))]);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocks = 0;
        A.Proton.HoldAnswer = request => request.RequestUri!.AbsolutePath == "/storage/blocks" && request.Content?.Headers.ContentLength > 100_000 && Interlocked.Increment(ref blocks) > 3 ? release.Task : null;
        var upload = a.StartUploadFolder(source, a.DriveRoot());
        await A.WaitUntilAsync(() => a.GetState().Transfers.Single(t => t.Id == upload).Folder is { Done: 3, BytesPerSecond: > 0 }, "a speed, with three there and one on its way");
        release.SetResult();
        Assert.Equal(ActivityStatus.Done, (await EndedAsync(A, a, upload)).Status);
    }

    /// <summary>
    /// Proton's client lets the files behind a large one in only when that one is nearly sent: whatever their names and
    /// folders, the small ones go first, so that they are there.
    /// </summary>
    [Fact]
    public async Task The_smallest_files_of_a_folder_go_up_first()
    {
        await using var a = await A.StartServiceAsync();
        var source = Source("Holiday 2026", [("a film.mkv", new string('f', 900_000)), ("b/another film.mkv", new string('g', 800_000)), .. Enumerable.Range(0, 10).Select(i => ($"z/{i}.txt", new string('s', 10 + i)))]);
        Assert.Equal(ActivityStatus.Done, (await EndedAsync(A, a, a.StartUploadFolder(source, a.DriveRoot()))).Status);

        var sizes = A.Proton.Requests.Where(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
            .Select(r => (long)JsonNode.Parse(r.Body!)!["IntendedUploadSize"]!).ToList();
        Assert.Equal(12, sizes.Count);

        // Three go at once, and may overtake each other: the two films are started only when at most two others are not.
        Assert.InRange(sizes.IndexOf(800_000), 8, 11);
        Assert.InRange(sizes.IndexOf(900_000), 9, 11);
    }

    /// <summary>
    /// The small files are done, and the large one is part of the way: said on its line and in the activity list. (Of an
    /// encrypted one coming down, what is decrypted counts: somewhat less than the block that came.)
    /// </summary>
    private async Task UnderWayAsync(DADriveService service, int transfer, long size)
    {
        FolderProgress? said = null;
        await A.WaitUntilAsync(
            () => (said = service.GetState().Transfers.Single(t => t.Id == transfer).Folder) is { Done: 3, File: { Checking: false, DoneBytes: >= Block / 2 } },
            () => $"the small files done and one block of the large one, not {said}");
        Assert.Equal((4, "film.mkv"), (said!.Files, said.File!.Name));
        Assert.InRange(said.File.TotalBytes, size, size + 100_000);
        Assert.InRange(said.File.DoneBytes, Block / 2, size - 1);
        Assert.Equal(said.File.TotalBytes + 3, said.TotalBytes, 100_000d);
        Assert.Equal(said.File.DoneBytes + 3, said.DoneBytes, 100_000d);
        var line = service.GetState().Activity.First(l => l.Transfer is not null);
        Assert.Equal((ActivityStatus.InProgress, "film.mkv"), (line.Status, line.Transfer!.Folder?.File?.Name));
        Assert.Null(line.Transfer.Said);
    }
}
