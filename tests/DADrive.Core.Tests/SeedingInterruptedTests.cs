// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// The comparison made before a sync folder's first sync, when it cannot be finished: the Drive stops answering in the
/// middle of it. The engine is not started without it (it would take every file that is on both sides for two), the
/// folder says why it is not syncing yet, and the comparison goes on by itself from where it had got to.
/// </summary>
public sealed class SeedingInterruptedTests : EncryptedFolderSyncBase
{
    private const string Waiting = "The files here could not all be compared with those already on your Drive";

    private static int Transfers(ProtonDriveHarness drive, string what) =>
        drive.Proton.Requests.Count(r => r.Uri.AbsolutePath.StartsWith(what, StringComparison.Ordinal));

    private static bool Doubled(string root) =>
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Any(p => p.Contains("Name clash", StringComparison.Ordinal));

    [Fact]
    public async Task A_folder_that_cannot_be_listed_during_the_first_comparison_keeps_the_folder_from_syncing_until_it_can_and_nothing_is_doubled()
    {
        var a = await A.StartServiceAsync();
        var remote = await a.CreateDriveFolderAsync(a.DriveRoot()!, "Archive", Ct);
        var first = Directory.CreateDirectory(A.Folder.Combine("Archive")).FullName;
        var files = new List<string>();
        foreach (var folder in (string[])[string.Empty, "Papers", "Photos", Path.Combine("Photos", "2025")])
        {
            Directory.CreateDirectory(Path.Combine(first, folder));
            for (var i = 0; i < 6; i++)
            {
                files.Add(Path.Combine(folder, $"file {i}.txt"));
                await ProtonDriveHarness.WriteOldAsync(Path.Combine(first, files[^1]), $"{folder} {i} " + new string('x', 2_000));
            }
        }

        await a.AddFolderAsync(first, remote, "Archive", Ct);
        await A.WaitUntilAsync(async () => a.GetState().Status == OverallStatus.UpToDate && (await a.ListDriveAsync(remote, Ct)).Count == 8, "the archive on the Drive");
        var photos = (await a.ListDriveAsync(remote, Ct)).Single(i => i.Name == "Photos").Id;
        await a.DisposeAsync();

        // The second computer has the same files already, copied over by hand.
        await using var b = await B.StartServiceAsync();
        var second = Directory.CreateDirectory(B.Folder.Combine("Archive copy")).FullName;
        foreach (var file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(second, file))!);
            File.Copy(Path.Combine(first, file), Path.Combine(second, file));
            File.SetLastWriteTimeUtc(Path.Combine(second, file), DateTime.UtcNow.AddHours(-2));
        }

        // The Drive will not list one of the folders (a server that fails, a network that dropped).
        var failing = true;
        B.Proton.AnswerWith = request => Volatile.Read(ref failing) && request.RequestUri!.AbsolutePath.Contains($"/folders/{photos}/children", StringComparison.Ordinal) ? Refusal() : null;
        var (upBefore, downBefore) = (Transfers(B, "/storage/blocks"), Transfers(B, "/storage/blobs"));
        var adding = b.AddFolderAsync(second, remote, "Archive", Ct);

        // The folder says so, and is not syncing: nothing is renamed, sent or fetched, however long it lasts.
        await B.WaitUntilAsync(() => b.GetState().Folders.SingleOrDefault()?.Problem?.StartsWith(Waiting, StringComparison.Ordinal) == true, "the folder saying that the comparison waits");
        var listedSoFar = B.Proton.Requests.Count(r => r.Uri.AbsolutePath.Contains($"/folders/{photos}/children", StringComparison.Ordinal));
        await B.WaitUntilAsync(
            () => B.Proton.Requests.Count(r => r.Uri.AbsolutePath.Contains($"/folders/{photos}/children", StringComparison.Ordinal)) >= listedSoFar + 2,
            "the comparison tried again, twice more");
        Assert.NotEqual(OverallStatus.UpToDate, b.GetState().Status);
        Assert.False(Doubled(second));
        Assert.Equal((0, 0), (Transfers(B, "/storage/blocks") - upBefore, Transfers(B, "/storage/blobs") - downBefore));
        Assert.Empty(Directory.EnumerateFiles(B.Paths.EngineStateDirectory, "*.sqlite", SearchOption.AllDirectories));

        // The Drive answers again: the comparison goes on by itself, the folder syncs, and every file is there once.
        Volatile.Write(ref failing, false);
        await adding;
        await B.WaitUntilAsync(() => b.GetState() is { Status: OverallStatus.UpToDate } state && state.Folders.Single().Problem is null, "the second computer in sync");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(second, "made after.txt"), "made after");
        await B.WaitUntilAsync(async () => b.GetState().Status == OverallStatus.UpToDate && (await b.ListDriveAsync(remote, Ct)).Count == 9, "a new file up");
        Assert.False(Doubled(second));
        Assert.Equal(files.Count + 1, Directory.EnumerateFiles(second, "*", SearchOption.AllDirectories).Count());
        Assert.Equal((1, 0), (Transfers(B, "/storage/blocks") - upBefore, Transfers(B, "/storage/blobs") - downBefore));
    }

    /// <summary>An archive on the Drive, and the same files copied by hand to a second computer that has not been linked to it.</summary>
    private async Task<(string Remote, string Photos, string First, string Second, List<string> Files)> SeededAsync()
    {
        var a = await A.StartServiceAsync();
        var remote = await a.CreateDriveFolderAsync(a.DriveRoot()!, "Archive", Ct);
        var first = Directory.CreateDirectory(A.Folder.Combine("Archive")).FullName;
        var files = new List<string>();
        foreach (var folder in (string[])[string.Empty, "Papers", "Photos"])
        {
            Directory.CreateDirectory(Path.Combine(first, folder));
            for (var i = 0; i < 5; i++)
            {
                files.Add(Path.Combine(folder, $"file {i}.txt"));
                await ProtonDriveHarness.WriteOldAsync(Path.Combine(first, files[^1]), $"{folder} {i} " + new string('x', 1_000));
            }
        }

        await a.AddFolderAsync(first, remote, "Archive", Ct);
        await A.WaitUntilAsync(async () => a.GetState().Status == OverallStatus.UpToDate && (await a.ListDriveAsync(remote, Ct)).Count == 7, "the archive on the Drive");
        var photos = (await a.ListDriveAsync(remote, Ct)).Single(i => i.Name == "Photos").Id;
        await a.DisposeAsync();

        var second = Directory.CreateDirectory(B.Folder.Combine("Archive copy")).FullName;
        foreach (var file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(second, file))!);
            File.Copy(Path.Combine(first, file), Path.Combine(second, file));
            File.SetLastWriteTimeUtc(Path.Combine(second, file), DateTime.UtcNow.AddHours(-2));
        }

        return (remote, photos, first, second, files);
    }

    private int Listings(string folderId) => B.Proton.Requests.Count(r => r.Uri.AbsolutePath.Contains($"/folders/{folderId}/children", StringComparison.Ordinal));

    [Fact]
    public async Task Pausing_or_removing_a_folder_ends_a_first_comparison_that_is_still_out_and_no_engine_comes_of_it()
    {
        var (remote, photos, _, second, files) = await SeededAsync();

        // A start is let go of after a second here (half a minute otherwise): the comparison is then out by itself.
        using var computer = new ProtonDriveHarness(A.Proton) { Options = options => Quick(options) with { StartLimit = TimeSpan.FromSeconds(1) } };
        await using var b = await computer.StartServiceAsync();
        var failing = true;
        B.Proton.AnswerWith = request => Volatile.Read(ref failing) && request.RequestUri!.AbsolutePath.Contains($"/folders/{photos}/children", StringComparison.Ordinal) ? Refusal() : null;
        bool Comparing() => b.GetState().Folders.SingleOrDefault()?.Problem?.StartsWith(Waiting, StringComparison.Ordinal) == true;
        bool EngineFiles() => Directory.EnumerateFiles(computer.Paths.EngineStateDirectory, "*.sqlite", SearchOption.AllDirectories).Any();

        var folder = await b.AddFolderAsync(second, remote, "Archive", Ct);
        await computer.WaitUntilAsync(Comparing, "the comparison waiting, with the start let go of");

        // Paused: the comparison ends (it asked the Drive again and again until now), and nothing is asked while paused.
        await b.SetFolderPausedAsync(folder.Id, true, Ct);
        await computer.WaitUntilAsync(() => !Comparing(), "the comparison ended by the pause");
        var asked = Listings(photos);
        Volatile.Write(ref failing, false);
        Assert.False(EngineFiles());

        // Resumed: started anew, compared, synced; every file there once and nothing sent. Not one request was made
        // for the folder while it was paused.
        Assert.Equal(asked, Listings(photos));
        await b.SetFolderPausedAsync(folder.Id, false, Ct);
        await computer.WaitUntilAsync(() => b.GetState() is { Status: OverallStatus.UpToDate } state && state.Folders.Single() is { Problem: null, Paused: false }, "in sync after resuming");
        Assert.False(Doubled(second));
        Assert.Equal(files.Count, Directory.EnumerateFiles(second, "*", SearchOption.AllDirectories).Count());

        // Removed while a first comparison is out (added again over the same files, the Drive failing again): the
        // comparison ends, what was kept for the folder goes, and no engine is ever started for it.
        await b.RemoveFolderAsync(folder.Id, Ct);
        Volatile.Write(ref failing, true);
        var again = await b.AddFolderAsync(second, remote, "Archive", Ct);
        await computer.WaitUntilAsync(Comparing, "the comparison waiting again");
        await b.RemoveFolderAsync(again.Id, Ct);
        var records = Path.Combine(computer.Paths.EngineStateDirectory, again.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await computer.WaitUntilAsync(() => !Directory.Exists(records), "the removed folder's records gone, once its start had come back");
        Volatile.Write(ref failing, false);
        Assert.Empty(b.GetState().Folders);
        Assert.False(EngineFiles());
        Assert.False(Doubled(second));
    }

    [Fact]
    public async Task Adding_a_folder_given_up_while_it_starts_leaves_no_folder_and_changes_nothing()
    {
        var (remote, photos, _, second, files) = await SeededAsync();
        await using var b = await B.StartServiceAsync();
        var failing = true;
        B.Proton.AnswerWith = request => Volatile.Read(ref failing) && request.RequestUri!.AbsolutePath.Contains($"/folders/{photos}/children", StringComparison.Ordinal) ? Refusal() : null;
        var (upBefore, downBefore) = (Transfers(B, "/storage/blocks"), Transfers(B, "/storage/blobs"));

        // "Start syncing" in the wizard, and then Cancel while the dots run (the wrong folder was chosen): the app
        // gives the request up.
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var adding = b.AddFolderAsync(second, remote, "Archive", request.Token);
        await B.WaitUntilAsync(() => b.GetState().Folders.SingleOrDefault()?.Problem?.StartsWith(Waiting, StringComparison.Ordinal) == true, "the folder starting");
        await request.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adding);

        // The folder is not on the list, nothing is kept for it, and nothing was or will be synced.
        Assert.Empty(b.GetState().Folders);
        await B.WaitUntilAsync(() => !Directory.EnumerateFileSystemEntries(B.Paths.EngineStateDirectory).Any(), "nothing kept for the folder");
        Volatile.Write(ref failing, false);
        Assert.False(Doubled(second));
        Assert.Equal((0, 0), (Transfers(B, "/storage/blocks") - upBefore, Transfers(B, "/storage/blobs") - downBefore));

        // Given up before the folder was saved (while the Drive is asked about it): nothing is saved at all.
        using var early = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await early.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b.AddFolderAsync(second, remote, "Archive", early.Token));
        Assert.Empty(b.GetState().Folders);

        // Added in earnest afterwards, it is a folder like any other.
        await b.AddFolderAsync(second, remote, "Archive", Ct);
        await B.WaitUntilAsync(() => b.GetState() is { Status: OverallStatus.UpToDate } state && state.Folders.Single().Problem is null, "in sync");
        Assert.False(Doubled(second));
        Assert.Equal(files.Count, Directory.EnumerateFiles(second, "*", SearchOption.AllDirectories).Count());
    }

    [Fact]
    public async Task An_encrypted_folder_whose_files_the_Drive_does_not_answer_for_is_not_synced_until_it_does_and_nothing_is_doubled()
    {
        var names = Enumerable.Range(0, 12).Select(i => $"paper {i:00}.txt").ToArray();
        var (a, aLocal, folder, code) = await FirstComputerAsync([.. names.Select(n => (n, Secret + n + new string('p', 500)))]);
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "the first computer up to date");

        // The blocks of the folder's own files, as the Drive hands them out (the header's are not among them).
        var ofFiles = (await a.ListDriveAsync(folder.RemoteFolderId, Ct))
            .SelectMany(item => A.Proton.Drive.Find(item.Id)!.Active!.Blocks.Values.Select(block => $"/storage/blobs/{block.BlobId}"))
            .ToHashSet(StringComparer.Ordinal);
        Assert.Equal(12, ofFiles.Count);
        await a.DisposeAsync();

        await using var b = await B.StartServiceAsync();
        await b.EnterCodeAsync(code, Ct);
        var bLocal = Directory.CreateDirectory(B.Folder.Combine("Private copy")).FullName;
        foreach (var name in names)
        {
            File.Copy(Path.Combine(aLocal, name), Path.Combine(bLocal, name));
            File.SetLastWriteTimeUtc(Path.Combine(bLocal, name), DateTime.UtcNow.AddHours(-2));
        }

        // The Drive hands out the start of four of the files, and then no more.
        var failing = true;
        var handedOut = 0;
        B.Proton.AnswerWith = request =>
            ofFiles.Contains(request.RequestUri!.AbsolutePath) && Volatile.Read(ref failing) && Interlocked.Increment(ref handedOut) > 4 ? Refusal() : null;
        var upBefore = Transfers(B, "/storage/blocks");
        var adding = b.AddExistingEncryptedFolderAsync(bLocal, folder.RemoteFolderId, "Private", Ct);

        await B.WaitUntilAsync(() => b.GetState().Folders.SingleOrDefault()?.Problem?.StartsWith(Waiting, StringComparison.Ordinal) == true, "the folder saying that the comparison waits");
        Assert.NotEqual(OverallStatus.UpToDate, b.GetState().Status);
        Assert.False(Doubled(bLocal));
        Assert.Equal(0, Transfers(B, "/storage/blocks") - upBefore);
        Assert.Empty(Directory.EnumerateFiles(B.Paths.EngineStateDirectory, "*.sqlite", SearchOption.AllDirectories));

        // It answers again: what was compared before is not asked for a second time, the rest is, and the folder
        // syncs with every file there once and nothing sent.
        var askedWhileFailing = B.Proton.Requests.Select(r => r.Uri.AbsolutePath).Where(ofFiles.Contains).ToList();
        Volatile.Write(ref failing, false);
        Assert.True((await adding).Encrypted);
        await B.WaitUntilAsync(() => b.GetState() is { Status: OverallStatus.UpToDate } state && state.Folders.Single().Problem is null, "the second computer in sync");
        Assert.False(Doubled(bLocal));
        Assert.Equal(names.Order(StringComparer.Ordinal), Directory.EnumerateFiles(bLocal).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(0, Transfers(B, "/storage/blocks") - upBefore);
        var askedAfter = B.Proton.Requests.Select(r => r.Uri.AbsolutePath).Where(ofFiles.Contains).Skip(askedWhileFailing.Count).ToList();
        Assert.InRange(askedAfter.Count, 8, 8 + 4);
    }

    [Fact]
    public async Task On_a_slow_line_every_file_is_waited_for_as_long_as_content_keeps_arriving_and_none_is_doubled()
    {
        // Four files whose content the Drive brings slowly, and two that come at once.
        var slow = Enumerable.Range(0, 4).Select(i => $"film {i}.mkv").ToArray();
        var quick = new[] { "note a.txt", "note b.txt" };
        var (a, aLocal, folder, code) = await FirstComputerAsync([.. slow.Concat(quick).Select(n => (n, Secret + n + new string('f', 300)))]);
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "the first computer up to date");
        var listed = await a.ListDriveAsync(folder.RemoteFolderId, Ct);
        var slowBlobs = listed.Where(item => slow.Contains(item.Name))
            .SelectMany(item => A.Proton.Drive.Find(item.Id)!.Active!.Blocks.Values.Select(block => $"/storage/blobs/{block.BlobId}"))
            .ToHashSet(StringComparer.Ordinal);
        Assert.Equal(4, slowBlobs.Count);
        await a.DisposeAsync();

        // The second computer gives a file up, for a go, when the Drive has sent nothing for half a second. Each slow
        // file's block takes three seconds to arrive, a piece every 150 ms: six times that limit, and never silent.
        // (The limit was a deadline for each file's start: none of the four ever met it, go after go, beside the two
        // that did, and after five goes all four were taken for different and kept twice.)
        using var computer = new ProtonDriveHarness(A.Proton)
        {
            Options = options => Quick(options) with { CompareSilenceLimit = TimeSpan.FromMilliseconds(500), CompareAgainAfter = TimeSpan.FromMilliseconds(100) },
        };
        await using var b = await computer.StartServiceAsync();
        await b.EnterCodeAsync(code, Ct);
        var bLocal = Directory.CreateDirectory(computer.Folder.Combine("Private copy")).FullName;
        foreach (var name in slow.Concat(quick))
        {
            File.Copy(Path.Combine(aLocal, name), Path.Combine(bLocal, name));
            File.SetLastWriteTimeUtc(Path.Combine(bLocal, name), DateTime.UtcNow.AddHours(-2));
        }

        computer.Proton.SentSlowlyFor = path => slowBlobs.Contains(path) ? TimeSpan.FromSeconds(3) : null;
        var upBefore = Transfers(computer, "/storage/blocks");
        Assert.True((await b.AddExistingEncryptedFolderAsync(bLocal, folder.RemoteFolderId, "Private", Ct)).Encrypted);
        await computer.WaitUntilAsync(() => b.GetState() is { Status: OverallStatus.UpToDate } state && state.Folders.Single().Problem is null, "the second computer in sync");

        // Every file is there once, nothing was sent, and each slow file was asked for once: its one request was
        // waited for to its end, not given up and made again from nothing.
        Assert.False(Doubled(bLocal));
        Assert.Equal(slow.Concat(quick).Order(StringComparer.Ordinal), Directory.EnumerateFiles(bLocal).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(0, Transfers(computer, "/storage/blocks") - upBefore);
        Assert.Equal(4, computer.Proton.Requests.Count(r => slowBlobs.Contains(r.Uri.AbsolutePath)));
    }

    [Fact]
    public void A_wait_for_a_file_is_in_vain_only_for_as_long_as_no_content_has_arrived_for_the_comparison()
    {
        var side = new Sync.EncryptedSide(null!, null!);
        var askedFiveMinutesAgo = System.Diagnostics.Stopwatch.GetTimestamp() - (5 * 60 * System.Diagnostics.Stopwatch.Frequency);

        // Asked for five minutes ago, and content came for the comparison just now: not waited for in vain for five minutes.
        side.Arrivals.Note();
        Assert.InRange(side.WaitedInVain(askedFiveMinutesAgo), TimeSpan.Zero, TimeSpan.FromSeconds(5));

        // Asked for just now: in vain since then, whenever content last came.
        Assert.InRange(side.WaitedInVain(System.Diagnostics.Stopwatch.GetTimestamp()), TimeSpan.Zero, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void A_pair_with_nothing_to_compare_by_is_decided_without_asking_the_Drive()
    {
        // (Each made afresh: Proton's NodeInfo is changed in place by its "With".)
        static Proton.Drive.Sdk.Sync.Shared.FileSystem.NodeInfo<long> Mine(long size) => Proton.Drive.Sdk.Sync.Shared.FileSystem.NodeInfo<long>.File().WithSize(size);
        static Proton.Drive.Sdk.Sync.Shared.FileSystem.NodeInfo<string> Stored(string? digest) =>
            Proton.Drive.Sdk.Sync.Shared.FileSystem.NodeInfo<string>.File().WithSize(DADrive.Encryption.ContentFormat.EncryptedSize(100)).WithSha1Digest(digest);

        // So it does not count as the Drive answering: such pairs made every go count as one in which the Drive
        // answered, while it sent nothing, and a silent file was taken for different sooner.
        Assert.True(Sync.EncryptedSide.Comparable(Stored(new string('a', 40)), Mine(100)));
        Assert.False(Sync.EncryptedSide.Comparable(Stored(null), Mine(100)));
        Assert.False(Sync.EncryptedSide.Comparable(Stored(new string('z', 40)), Mine(100)));
        Assert.False(Sync.EncryptedSide.Comparable(Stored(new string('a', 40)), Mine(101)));
    }

    [Fact]
    public async Task Content_is_noted_for_the_work_that_watches_for_it_and_for_no_other()
    {
        using var client = new HttpMessageInvoker(new Backend.ArrivalHandler { InnerHandler = new Blocks() });
        var watch = new Backend.ArrivalWatch();
        var quiet = TimeSpan.FromMilliseconds(50);
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Since < quiet)
        {
            Assert.True(waiting.Elapsed < TimeSpan.FromSeconds(10));
            await Task.Delay(10, Ct);
        }

        // A block that came for other work (another folder's engine, say) is not this work's.
        await ReadAsync();
        Assert.True(watch.Since >= quiet);

        using (watch.Watching())
        {
            await ReadAsync();
        }

        Assert.True(watch.Since < quiet);

        async Task ReadAsync()
        {
            using var answer = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://fra-storage.proton.me/storage/blocks/b"), Ct);
            Assert.Equal(1024, (await answer.Content.ReadAsByteArrayAsync(Ct)).Length);
        }
    }

    private sealed class Blocks : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new ByteArrayContent(new byte[1024]);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");

            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content });
        }
    }

    [Fact]
    public async Task A_file_the_Drive_never_answers_for_while_it_answers_for_the_others_is_left_to_the_sync_after_a_number_of_goes()
    {
        var names = Enumerable.Range(0, 5).Select(i => $"paper {i}.txt").ToArray();
        var (a, aLocal, folder, code) = await FirstComputerAsync([.. names.Select(n => (n, Secret + n))]);
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "the first computer up to date");
        var listed = await a.ListDriveAsync(folder.RemoteFolderId, Ct);
        var stuck = A.Proton.Drive.Find(listed.Single(i => i.Name == "paper 3.txt").Id)!;
        var stuckBlobs = stuck.Active!.Blocks.Values.Select(block => $"/storage/blobs/{block.BlobId}").ToHashSet(StringComparer.Ordinal);
        await a.DisposeAsync();

        await using var b = await B.StartServiceAsync();
        await b.EnterCodeAsync(code, Ct);
        var bLocal = Directory.CreateDirectory(B.Folder.Combine("Private copy")).FullName;
        foreach (var name in names)
        {
            File.Copy(Path.Combine(aLocal, name), Path.Combine(bLocal, name));
            File.SetLastWriteTimeUtc(Path.Combine(bLocal, name), DateTime.UtcNow.AddHours(-2));
        }

        // One file's content is never handed out; everything else is.
        var failing = true;
        var asked = 0;
        B.Proton.AnswerWith = request =>
        {
            if (!stuckBlobs.Contains(request.RequestUri!.AbsolutePath) || !Volatile.Read(ref failing))
            {
                return null;
            }

            Interlocked.Increment(ref asked);

            return Refusal();
        };
        var adding = b.AddExistingEncryptedFolderAsync(bLocal, folder.RemoteFolderId, "Private", Ct);

        // Asked about go after go, and then no longer: the folder is not held up for good by one file. The engine
        // then asks for it as for any file that differs (and is refused too, for as long as the Drive refuses).
        await B.WaitUntilAsync(() => Directory.EnumerateFiles(B.Paths.EngineStateDirectory, "*.sqlite", SearchOption.AllDirectories).Any(), "the engine started after all");
        Assert.InRange(Volatile.Read(ref asked), Sync.FolderSync.UnansweredGoes, int.MaxValue);
        Volatile.Write(ref failing, false);
        Assert.True((await adding).Encrypted);

        // (Waited for by what comes of it: between two tries at the file the engine says "up to date" too.)
        await B.WaitUntilAsync(
            () => Directory.EnumerateFiles(bLocal).Count() == 6 && b.GetState() is { Status: OverallStatus.UpToDate } state && state.Folders.Single().Problem is null,
            () => "the second computer in sync, with the one file kept twice; there is: " + string.Join(", ", Directory.EnumerateFiles(bLocal).Select(Path.GetFileName)));

        // The four the Drive answered for are there once; the one it did not is kept twice, as a file that may differ is.
        var here = Directory.EnumerateFiles(bLocal).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(6, here.Count);
        Assert.StartsWith("paper 3 (# Name clash", Assert.Single(here, n => n!.Contains("Name clash", StringComparison.Ordinal)), StringComparison.Ordinal);
    }
}
