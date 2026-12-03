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
        await B.WaitUntilAsync(() => b.GetState() is { Status: OverallStatus.UpToDate } state && state.Folders.Single().Problem is null, "the second computer in sync");

        // The four the Drive answered for are there once; the one it did not is kept twice, as a file that may differ is.
        var here = Directory.EnumerateFiles(bLocal).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(6, here.Count);
        Assert.StartsWith("paper 3 (# Name clash", Assert.Single(here, n => n!.Contains("Name clash", StringComparison.Ordinal)), StringComparison.Ordinal);
    }
}
