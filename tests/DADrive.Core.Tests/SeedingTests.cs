// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A sync folder set up over files that are on both sides already (added again, or "seeded" by copying the files to a
/// second computer by hand): files that are the same are taken for one, with nothing sent either way and no copy made.
/// </summary>
public sealed class SeedingTests : EncryptedFolderSyncBase
{
    private static int Transfers(ProtonDriveHarness drive, string what) =>
        drive.Proton.Requests.Count(r => r.Uri.AbsolutePath.StartsWith(what, StringComparison.Ordinal));

    [Fact]
    public async Task Files_already_on_both_sides_and_the_same_are_not_sent_again_or_doubled_and_only_those_that_differ_are_kept_twice()
    {
        var a = await A.StartServiceAsync();
        await using var _a = a;
        var remote = await a.CreateDriveFolderAsync(a.DriveRoot()!, "Archive", Ct);
        var first = Directory.CreateDirectory(A.Folder.Combine("Archive")).FullName;
        Directory.CreateDirectory(Path.Combine(first, "Papers", "deep"));
        (string Path, string Content)[] files =
        [
            ("will.txt", "the will"),
            (Path.Combine("Papers", "tax 2025.txt"), "the tax return"),
            (Path.Combine("Papers", "deep", "scan.bin"), new string('s', 300_000)),
            ("empty.txt", string.Empty),
            ("changed since.txt", "as it is on the Drive"),
            ("same size.txt", "one content"),
            ("only on the Drive.txt", "never copied over"),
        ];
        foreach (var (path, content) in files)
        {
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(first, path), content);
        }

        await a.AddFolderAsync(first, remote, "Archive", Ct);
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate && Snapshot(first).Count == 9, "the archive on the Drive");
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(remote, Ct)).Count == 6, "the archive on the Drive");

        // The second computer is "seeded": the files are copied over by hand (a USB disk, rsync), most of them as they
        // are; one has been edited since, one is another file of the same size, one is not on the Drive at all.
        var b = await B.StartServiceAsync();
        await using var _b = b;
        var second = Directory.CreateDirectory(B.Folder.Combine("Archive copy")).FullName;
        Directory.CreateDirectory(Path.Combine(second, "Papers", "deep"));
        foreach (var (path, content) in files.Where(f => f.Path != "only on the Drive.txt"))
        {
            await File.WriteAllTextAsync(
                Path.Combine(second, path),
                path switch { "changed since.txt" => "edited on the second computer, and longer", "same size.txt" => "two content", _ => content },
                Ct);
            File.SetLastWriteTimeUtc(Path.Combine(second, path), DateTime.UtcNow.AddHours(-3));
        }

        await File.WriteAllTextAsync(Path.Combine(second, "only here.txt"), "made on the second computer", Ct);
        File.SetLastWriteTimeUtc(Path.Combine(second, "only here.txt"), DateTime.UtcNow.AddHours(-3));

        var (upBefore, downBefore) = (Transfers(B, "/storage/blocks"), Transfers(B, "/storage/blobs"));
        await b.AddFolderAsync(second, remote, "Archive", Ct);
        await B.WaitUntilAsync(
            () => b.GetState().Status == OverallStatus.UpToDate && Snapshot(second) is { Count: 12 } now && now.Keys.Count(k => k.Contains("Name clash", StringComparison.Ordinal)) == 2,
            "the second computer in sync");
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate && Snapshot(first).Count == 12, "the first computer with what the second had");

        // The four that are the same are there once, as they were, and none of them went up or came down.
        var here = Snapshot(second);
        Assert.Equal(12, here.Count);
        foreach (var same in (string[])["will.txt", "empty.txt", Path.Combine("Papers", "tax 2025.txt"), Path.Combine("Papers", "deep", "scan.bin")])
        {
            Assert.Single(here.Keys, k => Path.GetFileNameWithoutExtension(k).StartsWith(Path.GetFileNameWithoutExtension(same), StringComparison.Ordinal) && Path.GetDirectoryName(k) == Path.GetDirectoryName(same));
        }

        Assert.DoesNotContain(b.GetState().Activity, x => x.Name is "will.txt" or "tax 2025.txt" or "scan.bin" or "empty.txt");

        // The two that differ are kept twice, as before: the one here under a "Name clash" name, the Drive's under its own.
        Assert.Equal("as it is on the Drive", here["changed since.txt"]);
        Assert.Equal("one content", here["same size.txt"]);
        Assert.Equal(
            ["edited on the second computer, and longer", "two content"],
            here.Where(f => f.Key.Contains("Name clash", StringComparison.Ordinal)).Select(f => f.Value).Order());
        Assert.Equal("made on the second computer", Snapshot(first)["only here.txt"]);

        // And listed as kept, from what the engine did (review of 16 December, B4): where each is, and why.
        await B.WaitUntilAsync(() => b.GetState().KeptCopies?.Count == 2, "the two copies listed as kept");
        Assert.Equal(
            here.Keys.Where(k => k.Contains("Name clash", StringComparison.Ordinal)).Order(StringComparer.Ordinal),
            b.GetState().KeptCopies!.Select(k => k.Path).Order(StringComparer.Ordinal));
        Assert.All(b.GetState().KeptCopies!, k => Assert.Equal(("name clash", b.GetState().Folders.Single().Id), (k.Why, k.FolderId)));
        Assert.Null(a.GetState().KeptCopies);

        // What was sent: the file that was only here and the two copies; what came down: the one only on the Drive and
        // the Drive's two. Not the 300 kB scan, nor anything else of the archive. (The two computers' requests are
        // counted together: the first one fetched the three that the second sent.)
        Assert.Equal(3, Transfers(B, "/storage/blocks") - upBefore);
        Assert.Equal(3 + 3, Transfers(B, "/storage/blobs") - downBefore);
        Assert.Equal(
            ["changed since.txt", "only on the Drive.txt", "same size.txt"],
            b.GetState().Activity.Where(x => x.Direction == TransferDirection.Download && x.Status == ActivityStatus.Done).Select(x => x.Name).Distinct().Order(StringComparer.Ordinal));
        Assert.Empty(A.Proton.Unexpected);
    }

    [Fact]
    public async Task A_folder_taken_off_the_list_and_added_again_over_its_own_files_doubles_nothing()
    {
        var a = await A.StartServiceAsync();
        await using var _a = a;
        var remote = await a.CreateDriveFolderAsync(a.DriveRoot()!, "Papers", Ct);
        var local = Directory.CreateDirectory(A.Folder.Combine("Papers")).FullName;
        Directory.CreateDirectory(Path.Combine(local, "sub"));
        for (var i = 0; i < 30; i++)
        {
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, i % 3 == 0 ? "sub" : string.Empty, $"paper {i}.txt"), $"paper {i}");
        }

        var folder = await a.AddFolderAsync(local, remote, "Papers", Ct);
        await A.WaitUntilAsync(async () => a.GetState().Status == OverallStatus.UpToDate && (await a.ListDriveAsync(remote, Ct)).Count == 21, "all of it up");
        var before = Snapshot(local);

        await a.RemoveFolderAsync(folder.Id, Ct);
        var (upBefore, downBefore) = (Transfers(A, "/storage/blocks"), Transfers(A, "/storage/blobs"));
        await a.AddFolderAsync(local, remote, "Papers", Ct);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "made after.txt"), "made after it was added again");
        await A.WaitUntilAsync(async () => a.GetState().Status == OverallStatus.UpToDate && (await a.ListDriveAsync(remote, Ct)).Count == 22, "in sync again, and the new file up");

        Assert.Equal(before.Keys.Append("made after.txt").Order(StringComparer.Ordinal), Snapshot(local).Keys.Order(StringComparer.Ordinal));
        Assert.Equal(1, Transfers(A, "/storage/blocks") - upBefore);
        Assert.Equal(0, Transfers(A, "/storage/blobs") - downBefore);
        Assert.Empty(A.Proton.Unexpected);
    }

    /// <summary>
    /// Stopping the engine during its first pass (a pause, a quit) makes it idle. That is not the engine having had
    /// nothing left: the folder must not be marked as having been in sync, or the next start leaves the comparison out
    /// and keeps every file twice (S53 of the fifth review).
    /// </summary>
    [Fact]
    public async Task A_folder_paused_during_its_first_pass_is_not_marked_in_sync_and_doubles_nothing_when_it_goes_on()
    {
        var a = await A.StartServiceAsync();
        await using var _a = a;
        var remote = await a.CreateDriveFolderAsync(a.DriveRoot()!, "Papers", Ct);
        var local = Directory.CreateDirectory(A.Folder.Combine("Papers")).FullName;
        for (var i = 0; i < 12; i++)
        {
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, $"paper {i}.txt"), $"paper {i}");
        }

        var first = await a.AddFolderAsync(local, remote, "Papers", Ct);
        await A.WaitUntilAsync(async () => a.GetState().Status == OverallStatus.UpToDate && (await a.ListDriveAsync(remote, Ct)).Count == 12, "all of it up");
        await a.RemoveFolderAsync(first.Id, Ct);
        var before = Snapshot(local);

        // Added again over the same files: compared, and then the engine's first pass is held at the Drive.
        string[] Compared() => Directory.GetFiles(A.Paths.EngineStateDirectory, "same-on-both-sides.json", SearchOption.AllDirectories);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.Proton.HoldAnswer = request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method != HttpMethod.Get || !path.StartsWith("/drive/", StringComparison.Ordinal) || path.Contains("/events/", StringComparison.Ordinal) || Compared().Length == 0)
            {
                return null;
            }

            held.TrySetResult();

            return release.Task;
        };
        var (upBefore, downBefore) = (Transfers(A, "/storage/blocks"), Transfers(A, "/storage/blobs"));
        var folder = await a.AddFolderAsync(local, remote, "Papers", Ct);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);

        // Paused in the middle of it: the engine stops, and is idle on the way out.
        await a.SetFolderPausedAsync(folder.Id, true, Ct);
        await A.WaitUntilAsync(() => a.GetState().Folders.Single() is { Paused: true, Status: FolderStatus.Paused }, "paused");
        Assert.Empty(Directory.GetFiles(A.Paths.EngineStateDirectory, "in-sync-once", SearchOption.AllDirectories));

        // Gone on with, after a restart too: each pair is still taken for one file.
        A.Proton.HoldAnswer = null;
        release.SetResult();
        await a.DisposeAsync();
        await using var again = await A.StartServiceAsync(signIn: false);
        await again.SetFolderPausedAsync(folder.Id, false, Ct);
        await A.WaitUntilAsync(() => again.GetState().Status == OverallStatus.UpToDate && Directory.GetFiles(A.Paths.EngineStateDirectory, "in-sync-once", SearchOption.AllDirectories).Length == 1, "in sync");
        Assert.Equal(before, Snapshot(local));
        Assert.Equal(12, (await again.ListDriveAsync(remote, Ct)).Count);
        Assert.Equal((upBefore, downBefore), (Transfers(A, "/storage/blocks"), Transfers(A, "/storage/blobs")));
    }

    [Fact]
    public async Task A_folder_that_has_been_in_sync_is_not_compared_again_because_its_comparisons_result_can_no_longer_be_read()
    {
        var a = await A.StartServiceAsync();
        var remote = await a.CreateDriveFolderAsync(a.DriveRoot()!, "Papers", Ct);
        var local = Directory.CreateDirectory(A.Folder.Combine("Papers")).FullName;
        for (var i = 0; i < 6; i++)
        {
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, $"paper {i}.txt"), $"paper {i}");
        }

        // Added, synced, taken off the list and added again over the same files: the second time a comparison is made,
        // and its result kept. The folder is then in sync.
        var folder = await a.AddFolderAsync(local, remote, "Papers", Ct);
        await A.WaitUntilAsync(async () => a.GetState().Status == OverallStatus.UpToDate && (await a.ListDriveAsync(remote, Ct)).Count == 6, "all of it up");
        await a.RemoveFolderAsync(folder.Id, Ct);
        await a.AddFolderAsync(local, remote, "Papers", Ct);
        string[] Results() => Directory.GetFiles(A.Paths.EngineStateDirectory, "same-on-both-sides.json", SearchOption.AllDirectories);
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate && Results().Length == 1, "in sync again");
        await A.WaitUntilAsync(() => Directory.GetFiles(Path.GetDirectoryName(Results()[0])!, "in-sync-once").Length == 1, "the folder marked as having been in sync");
        const string Compared = "files are on both sides already and the same";
        var comparisons = A.Log.Lines.Count(line => line.Contains(Compared, StringComparison.Ordinal));
        await a.DisposeAsync();

        // The result is empty on the disk (a power cut, after a build that did not make sure it was written).
        await File.WriteAllBytesAsync(Results()[0], [], Ct);

        // Started again: the folder syncs as before, a new file goes up, and no comparison was made. (It compared the
        // whole folder again first, with nothing synced meanwhile: hours, for a large folder.)
        await using var again = await A.StartServiceAsync(signIn: false);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "made after.txt"), "made after the restart");
        await A.WaitUntilAsync(async () => again.GetState().Status == OverallStatus.UpToDate && (await again.ListDriveAsync(remote, Ct)).Count == 7, "the new file up");
        Assert.Equal(comparisons, A.Log.Lines.Count(line => line.Contains(Compared, StringComparison.Ordinal)));
        Assert.DoesNotContain(Directory.EnumerateFiles(local), path => path.Contains("Name clash", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_encrypted_folder_with_files_is_not_added_over_a_local_folder_with_files_and_comes_down_whole_into_an_empty_one()
    {
        var (a, aLocal, folder, code) = await FirstComputerAsync(
            ("will.txt", Secret + "the will"),
            (Path.Combine("Papers", "tax.txt"), Secret + "the tax return"));
        await using var _a = a;

        var b = await B.StartServiceAsync();
        await using var _b = b;
        await b.EnterCodeAsync(code, Ct);

        // Copied to the second computer by hand, with their times (cp -a): files on both sides. The two are never
        // compared, so it is not added, and the window says so before it is tried.
        var copy = Directory.CreateDirectory(B.Folder.Combine("Private copy")).FullName;
        File.Copy(Path.Combine(aLocal, "will.txt"), Path.Combine(copy, "will.txt"));
        File.SetLastWriteTimeUtc(Path.Combine(copy, "will.txt"), File.GetLastWriteTimeUtc(Path.Combine(aLocal, "will.txt")));
        var before = Snapshot(copy);
        var upBefore = Transfers(B, "/storage/blocks");
        Assert.Equal(new EncryptedFolderPreview(null, DADriveService.BothSidesHoldFiles), await b.PreviewEncryptedFolderAsync(folder.RemoteFolderId, copy, Ct));
        var refused = await Assert.ThrowsAsync<ServiceException>(() => b.AddExistingEncryptedFolderAsync(copy, folder.RemoteFolderId, "Private", Ct));
        Assert.StartsWith(DADriveService.BothSidesHoldFiles, refused.Message, StringComparison.Ordinal);

        // Nothing is set up, kept or sent, and the copy is as it was.
        Assert.Empty(b.GetState().Folders);
        Assert.Empty(b.ShowRecoverySheet().Folders);
        Assert.Equal(before, Snapshot(copy));
        Assert.Equal(upBefore, Transfers(B, "/storage/blocks"));

        // Into an empty folder it is added, and all of it comes down, once.
        var empty = Directory.CreateDirectory(B.Folder.Combine("Private")).FullName;
        Assert.Equal(folder.EncryptionCheck, (await b.PreviewEncryptedFolderAsync(folder.RemoteFolderId, empty, Ct)).Check);
        Assert.True((await b.AddExistingEncryptedFolderAsync(empty, folder.RemoteFolderId, "Private", Ct)).Encrypted);
        await B.WaitUntilAsync(() => b.GetState().Status == OverallStatus.UpToDate && Snapshot(empty).Count == 3, "the second computer in sync");
        Assert.Equal(Snapshot(aLocal), Snapshot(empty));
        Assert.Equal(upBefore, Transfers(B, "/storage/blocks"));
    }

    /// <summary>
    /// An earlier build added encrypted folders over a copy of their files, comparing the two sides first. One whose first
    /// sync was not done yet when this build came, and whose comparison is lost (or was not finished), cannot be
    /// compared again: it does not start (the engine would take every file for two), and its card says what to do.
    /// </summary>
    [Theory]
    [InlineData("same-on-both-sides.json")]
    [InlineData("same-on-both-sides.json.so-far")]
    public async Task An_encrypted_folder_whose_comparison_by_an_earlier_build_is_lost_does_not_start_and_says_why(string left)
    {
        var (a, _, folder, code) = await FirstComputerAsync(("will.txt", Secret + "the will"));
        await using var _a = a;
        var local = Directory.CreateDirectory(B.Folder.Combine("Private")).FullName;
        string[] Marked() => Directory.GetFiles(B.Paths.EngineStateDirectory, "in-sync-once", SearchOption.AllDirectories);
        string state;
        await using (var b = await B.StartServiceAsync())
        {
            await b.EnterCodeAsync(code, Ct);
            await b.AddExistingEncryptedFolderAsync(local, folder.RemoteFolderId, "Private", Ct);
            await B.WaitUntilAsync(() => b.GetState().Status == OverallStatus.UpToDate && File.Exists(Path.Combine(local, "will.txt")) && Marked().Length == 1, "in sync on the second computer");
            state = Path.GetDirectoryName(Marked()[0])!;
        }

        // As the earlier build left it before its first sync was done: no record of the engine's yet, and the
        // comparison's file there but unreadable, or one under way.
        foreach (var file in Directory.GetFiles(state))
        {
            File.Delete(file);
        }

        await File.WriteAllTextAsync(Path.Combine(state, left), "{ damaged", Ct);
        var before = Snapshot(local);

        await using var again = await B.StartServiceAsync(signIn: false);
        await B.WaitUntilAsync(() => again.GetState().Folders is [{ Problem: Sync.FolderSync.EncryptedComparisonLost }], "the folder says why it is not synced");
        Assert.NotEqual(FolderStatus.UpToDate, again.GetState().Folders[0].Status);
        Assert.Equal(before, Snapshot(local));
    }

    /// <summary>
    /// One side was empty when the encrypted folder was added here, but by its engine's very first start both sides hold
    /// files (another computer filled the Drive folder meanwhile, over its own copy). Nothing would compare them: it
    /// does not start, and says why (S54 of the fifth review).
    /// </summary>
    [Fact]
    public async Task An_encrypted_folder_whose_two_sides_both_hold_files_at_its_first_start_does_not_start_and_says_why()
    {
        var (a, _, folder, code) = await FirstComputerAsync(("will.txt", Secret + "the will"));
        await using var _a = a;
        var local = Directory.CreateDirectory(B.Folder.Combine("Private")).FullName;
        string state;
        await using (var b = await B.StartServiceAsync())
        {
            await b.EnterCodeAsync(code, Ct);
            await b.AddExistingEncryptedFolderAsync(local, folder.RemoteFolderId, "Private", Ct);
            await B.WaitUntilAsync(() => b.GetState().Status == OverallStatus.UpToDate && File.Exists(Path.Combine(local, "will.txt")), "in sync on the second computer");
            state = Path.GetDirectoryName(Directory.GetFiles(B.Paths.EngineStateDirectory, "*.sqlite", SearchOption.AllDirectories)[0])!;
        }

        // As before its first start: no engine records, nothing compared; and files on both sides.
        foreach (var file in Directory.GetFiles(state))
        {
            File.Delete(file);
        }

        var before = Snapshot(local);
        await using var again = await B.StartServiceAsync(signIn: false);
        await B.WaitUntilAsync(() => again.GetState().Folders is [{ Problem: Sync.FolderSync.EncryptedBothSidesAtStart }], "the folder says why it is not synced");
        Assert.Equal(before, Snapshot(local));
    }

    [Fact]
    public async Task An_encrypted_folder_that_holds_nothing_yet_is_added_over_a_local_folder_with_files_which_go_up()
    {
        var (a, aLocal, folder, code) = await FirstComputerAsync();
        await using var _a = a;

        var b = await B.StartServiceAsync();
        await using var _b = b;
        await b.EnterCodeAsync(code, Ct);
        var bLocal = Directory.CreateDirectory(B.Folder.Combine("Private on B")).FullName;
        Directory.CreateDirectory(Path.Combine(bLocal, "Papers"));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(bLocal, "will.txt"), Secret + "the will");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(bLocal, "Papers", "tax.txt"), Secret + "the tax return");

        // Only its header is on the Drive: one side is empty, so there is nothing to compare.
        Assert.Equal(new EncryptedFolderPreview(folder.EncryptionCheck, null), await b.PreviewEncryptedFolderAsync(folder.RemoteFolderId, bLocal, Ct));
        Assert.True((await b.AddExistingEncryptedFolderAsync(bLocal, folder.RemoteFolderId, "Private", Ct)).Encrypted);

        // They go up encrypted, and come down on the first computer as they are here.
        await A.WaitUntilAsync(() => b.GetState().Status == OverallStatus.UpToDate && Snapshot(aLocal).Count == 3, "the first computer has them");
        Assert.Equal(Snapshot(bLocal), Snapshot(aLocal));
    }
}

/// <summary>
/// Files that turn up here after a folder was set up, the same as the Drive's of their names in their places: taken for
/// those, as Seafile takes them, with nothing sent either way and no copy made; one that differs is kept twice as before.
/// </summary>
public sealed class LateSeedingTests : EncryptedFolderSyncBase
{
    private static int Transfers(ProtonDriveHarness drive, string what) =>
        drive.Proton.Requests.Count(r => r.Uri.AbsolutePath.StartsWith(what, StringComparison.Ordinal));

    private static readonly (string Path, string Content)[] Files =
    [
        .. Enumerable.Range(0, 12).Select(i => ($"paper {i}.txt", $"paper {i}, " + new string('p', 1000 * i))),
        .. Enumerable.Range(0, 6).Select(i => (Path.Combine("sub", $"scan {i}.bin"), new string((char)('a' + i), 200_000))),
        (Path.Combine("sub", "deep", "will.txt"), "the will"),
        ("differs.txt", "as it is on the Drive"),
    ];

    /// <summary>The archive on the Drive, put there by A, whose folder is then taken off its list: only the Drive has it.</summary>
    private async Task<(DADriveService A, string Remote)> ArchiveOnTheDriveAsync()
    {
        var a = await A.StartServiceAsync();
        var remote = await a.CreateDriveFolderAsync(a.DriveRoot()!, "Archive", Ct);
        var source = Directory.CreateDirectory(A.Folder.Combine("Archive")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "sub", "deep"));
        foreach (var (path, content) in Files)
        {
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(source, path), content);
        }

        var folder = await a.AddFolderAsync(source, remote, "Archive", Ct);
        await A.WaitUntilAsync(async () => a.GetState().Status == OverallStatus.UpToDate && (await a.ListDriveAsync(remote, Ct)).Count == 14, "the archive on the Drive");
        await a.RemoveFolderAsync(folder.Id, Ct);

        return (a, remote);
    }

    /// <summary>What B has, all of it the same as the Drive's but for one, which is kept twice.</summary>
    private static void AssertTakenForTheDrives(string local)
    {
        var here = Snapshot(local);
        foreach (var (path, content) in Files.Where(f => f.Path != "differs.txt"))
        {
            Assert.Equal(content, here[path]);
        }

        Assert.Equal("as it is on the Drive", here["differs.txt"]);
        Assert.Equal(["copied in, and not the same"], here.Where(f => f.Key.Contains("Name clash", StringComparison.Ordinal)).Select(f => f.Value));
        Assert.Equal(Files.Length + 1 + 2, here.Count);
    }

    /// <summary>
    /// The same in an encrypted folder: the Drive's SHA-1 is of the encrypted content, so the Drive's file is fetched
    /// to be compared (it would have come down in any case). Nothing goes up but the copy of the one that differs.
    /// </summary>
    [Fact]
    public async Task Files_copied_in_by_hand_while_an_encrypted_folders_first_download_is_paused_are_taken_for_the_Drives()
    {
        var (a, aLocal, folder, code) = await FirstComputerAsync([.. Files]);
        await using var _a = a;

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.Proton.HoldAnswer = request =>
        {
            if (!request.RequestUri!.AbsolutePath.StartsWith("/storage/blobs", StringComparison.Ordinal) || !holding
                || !Directory.EnumerateFiles(B.Paths.EngineStateDirectory, "*.sqlite", SearchOption.AllDirectories).Any())
            {
                return null;
            }

            held.TrySetResult();

            return release.Task;
        };
        var b = await B.StartServiceAsync();
        await using var _b = b;
        await b.EnterCodeAsync(code, Ct);
        var local = Directory.CreateDirectory(B.Folder.Combine("Private on B")).FullName;

        // Held once the folder's engine has started (adding the folder fetches its header first), so that its files are not.
        holding = true;
        var added = await b.AddExistingEncryptedFolderAsync(local, folder.RemoteFolderId, "Private", Ct);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        await b.SetFolderPausedAsync(added.Id, true, Ct);
        await B.WaitUntilAsync(() => b.GetState().Folders.Single() is { Status: FolderStatus.Paused }, "paused");
        holding = false;
        release.SetResult();

        foreach (var (path, content) in Files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(local, path))!);
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, path), path == "differs.txt" ? "copied in, and not the same" : content);
        }

        var up = Transfers(B, "/storage/blocks");
        await b.SetFolderPausedAsync(added.Id, false, Ct);
        await B.WaitUntilAsync(
            () => b.GetState().Status == OverallStatus.UpToDate && Snapshot(local).Count == Files.Length + 3,
            () => $"B in sync; it has {string.Join(", ", Snapshot(local).Keys)}");

        AssertTakenForTheDrives(local);
        await A.WaitUntilAsync(() => Snapshot(aLocal).Count == Files.Length + 3, "the copy of the one that differs on A");
        Assert.Equal(1, Transfers(B, "/storage/blocks") - up);
        Assert.Empty(A.Proton.Unexpected);
    }

    private bool holding;

    /// <summary>Found on a real account (2026-12-05): every file copied in during the pause was kept twice.</summary>
    [Fact]
    public async Task Files_copied_in_by_hand_while_the_first_download_is_paused_are_taken_for_the_Drives()
    {
        var (a, remote) = await ArchiveOnTheDriveAsync();
        await using var _a = a;

        // B adds the folder empty; its first download is under way (held at the Drive) when it is paused.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.Proton.HoldAnswer = request =>
        {
            if (!request.RequestUri!.AbsolutePath.StartsWith("/storage/blobs", StringComparison.Ordinal))
            {
                return null;
            }

            held.TrySetResult();

            return release.Task;
        };
        var b = await B.StartServiceAsync();
        await using var _b = b;
        var local = Directory.CreateDirectory(B.Folder.Combine("Archive copy")).FullName;
        var folder = await b.AddFolderAsync(local, remote, "Archive", Ct);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        await b.SetFolderPausedAsync(folder.Id, true, Ct);
        await B.WaitUntilAsync(() => b.GetState().Folders.Single() is { Status: FolderStatus.Paused }, "paused");
        A.Proton.HoldAnswer = null;
        release.SetResult();

        // The same files copied in by hand meanwhile, but one that is not the same.
        Directory.CreateDirectory(Path.Combine(local, "sub", "deep"));
        foreach (var (path, content) in Files)
        {
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, path), path == "differs.txt" ? "copied in, and not the same" : content);
        }

        var up = Transfers(B, "/storage/blocks");
        await b.SetFolderPausedAsync(folder.Id, false, Ct);
        await B.WaitUntilAsync(
            () => b.GetState().Status == OverallStatus.UpToDate && Snapshot(local).Count == Files.Length + 3,
            () => $"B in sync; it has {string.Join(", ", Snapshot(local).Keys)}");

        AssertTakenForTheDrives(local);
        Assert.Equal(15, (await b.ListDriveAsync(remote, Ct)).Count);
        Assert.Equal(1, Transfers(B, "/storage/blocks") - up);
        Assert.Empty(A.Proton.Unexpected);
    }

    [Fact]
    public async Task Files_that_come_down_are_not_read_again_to_be_compared_and_a_file_saved_over_with_the_same_content_is_kept_once()
    {
        var (a, remote) = await ArchiveOnTheDriveAsync();
        await using var _a = a;
        var b = await B.StartServiceAsync();
        await using var _b = b;
        var local = Directory.CreateDirectory(B.Folder.Combine("Archive copy")).FullName;
        await b.AddFolderAsync(local, remote, "Archive", Ct);
        await B.WaitUntilAsync(() => b.GetState().Status == OverallStatus.UpToDate && Snapshot(local).Count == Files.Length + 2, "all of it down");

        // What this computer fetched itself it knows: none of it was judged against the Drive's.
        Assert.DoesNotContain(B.Log.Lines, l => l.Contains("is the same as the Drive's file", StringComparison.Ordinal));

        // An editor's save with nothing changed: the same content written under another name, then put over the file.
        var up = Transfers(B, "/storage/blocks");
        var will = Path.Combine(local, "sub", "deep", "will.txt");
        await ProtonDriveHarness.WriteOldAsync(will + ".saving", "the will");
        File.Move(will + ".saving", will, overwrite: true);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "after.txt"), "made after the save");
        await B.WaitUntilAsync(async () => b.GetState().Status == OverallStatus.UpToDate && (await b.ListDriveAsync(remote, Ct)).Count == 15, "the file made after it on the Drive");
        Assert.Equal("the will", await File.ReadAllTextAsync(will, Ct));
        Assert.DoesNotContain(Snapshot(local).Keys, k => k.Contains("Name clash", StringComparison.Ordinal));
        var deep = (await b.ListDriveAsync((await b.ListDriveAsync((await b.ListDriveAsync(remote, Ct)).Single(i => i.Name == "sub").Id, Ct)).Single(i => i.Name == "deep").Id, Ct));
        Assert.Equal(["will.txt"], deep.Select(i => i.Name));
        Assert.InRange(Transfers(B, "/storage/blocks") - up, 1, 2);
        Assert.Empty(A.Proton.Unexpected);
    }

    /// <summary>
    /// An editor's save of a smaller file: the new content under another name, put in the old one's place. Kept back as a
    /// file still being written (it is smaller than the Drive's file of its name), it let the old file's removal go on
    /// alone, and the Drive's file went to its trash instead of having a new version (2026-12-05).
    /// </summary>
    [Fact]
    public async Task A_synced_file_saved_over_with_less_content_goes_up_as_its_next_version_at_once()
    {
        var (a, remote) = await ArchiveOnTheDriveAsync();
        await using var _a = a;
        var b = await B.StartServiceAsync();
        await using var _b = b;
        var local = Directory.CreateDirectory(B.Folder.Combine("Archive copy")).FullName;
        await b.AddFolderAsync(local, remote, "Archive", Ct);
        await B.WaitUntilAsync(() => b.GetState().Status == OverallStatus.UpToDate && Snapshot(local).Count == Files.Length + 2, "all of it down");
        var paper = Path.Combine(local, "paper 11.txt");
        var id = (await b.ListDriveAsync(remote, Ct)).Single(i => i.Name == "paper 11.txt").Id;

        // Written beside it, as an editor writes it (held as a new file until it is quiet), then put in its place. Written
        // elsewhere and moved in, it was told of as a new file of its own name whenever the watcher came to the move before
        // the rename, and the engine pairs a removal only with a file made in its place: the test then failed now and then
        // (a race of the test's, not of an editor's save; seen 2026-12-06).
        await File.WriteAllTextAsync(paper + ".saving", "a short new version", Ct);
        File.SetLastWriteTimeUtc(paper + ".saving", DateTime.UtcNow.AddMinutes(-1));
        File.Move(paper + ".saving", paper, overwrite: true);

        await B.WaitUntilAsync(() => A.Proton.Drive.Find(id)!.Revisions.Count == 2 && b.GetState().Status == OverallStatus.UpToDate, "the new version on the Drive");
        Assert.Equal(FakeDrive.LinkState.Active, A.Proton.Drive.Find(id)!.State);
        Assert.DoesNotContain(Snapshot(local).Keys, k => k.Contains("Name clash", StringComparison.Ordinal));
        Assert.Equal(14, (await b.ListDriveAsync(remote, Ct)).Count);
    }

    /// <summary>
    /// Live, 2026-12-07 (1.0.0-rc.5): the originals copied in the Dolphin way over files already downloaded (written beside,
    /// then moved into place, with their own times) went up again as new versions of them, a hundred in a row, until the
    /// guard against mass changes stopped the rest. A synced file replaced by the same bytes is no edit: no new version,
    /// nothing sent, shown as unchanged; and a file replaced by other bytes after it still goes up.
    /// </summary>
    [Fact]
    public async Task A_synced_file_replaced_by_a_copy_of_the_same_file_gets_no_new_version_and_one_replaced_by_other_bytes_does()
    {
        var (a, remote) = await ArchiveOnTheDriveAsync();
        await using var _a = a;
        var b = await B.StartServiceAsync();
        await using var _b = b;
        var local = Directory.CreateDirectory(B.Folder.Combine("Archive copy")).FullName;
        await b.AddFolderAsync(local, remote, "Archive", Ct);
        await B.WaitUntilAsync(() => b.GetState().Status == OverallStatus.UpToDate && Snapshot(local).Count == Files.Length + 2, "all of it down");
        var listed = await b.ListDriveAsync(remote, Ct);
        var sameId = listed.Single(i => i.Name == "paper 11.txt").Id;
        var otherId = listed.Single(i => i.Name == "paper 10.txt").Id;
        var up = Transfers(B, "/storage/blocks");

        // A copy of the very same file, with the time the original has, moved over the downloaded one.
        var same = Path.Combine(local, "paper 11.txt");
        var content = await File.ReadAllBytesAsync(same, Ct);
        var time = File.GetLastWriteTimeUtc(same);
        var inode = Stat(same);
        await File.WriteAllBytesAsync(same + ".part", content, Ct);
        File.SetLastWriteTimeUtc(same + ".part", time.AddDays(-3));
        File.Move(same + ".part", same, overwrite: true);
        Assert.NotEqual(inode, Stat(same));
        await B.WaitUntilAsync(
            () => b.GetState().Activity.Any(x => x is { Name: "paper 11.txt", Direction: TransferDirection.Unchanged }) && b.GetState().Status == OverallStatus.UpToDate,
            "the copy found unchanged");

        // Then one of other bytes, the same size, the same way: the engine has had its chance at the first by then.
        var other = Path.Combine(local, "paper 10.txt");
        var otherContent = await File.ReadAllBytesAsync(other, Ct);
        Array.Reverse(otherContent);
        otherContent[0] ^= 0x20;
        await File.WriteAllBytesAsync(other + ".part", otherContent, Ct);
        File.SetLastWriteTimeUtc(other + ".part", File.GetLastWriteTimeUtc(other));
        File.Move(other + ".part", other, overwrite: true);
        await B.WaitUntilAsync(() => A.Proton.Drive.Find(otherId)!.Revisions.Count == 2 && b.GetState().Status == OverallStatus.UpToDate, "the other bytes up as a new version");

        Assert.Single(A.Proton.Drive.Find(sameId)!.Revisions);
        Assert.Equal(FakeDrive.LinkState.Active, A.Proton.Drive.Find(sameId)!.State);
        Assert.Equal(content, await File.ReadAllBytesAsync(same, Ct));
        Assert.DoesNotContain(b.GetState().Activity, x => x is { Name: "paper 11.txt", Direction: TransferDirection.Upload });
        Assert.Equal(1, Transfers(B, "/storage/blocks") - up);
        Assert.DoesNotContain(Snapshot(local).Keys, k => k.Contains("Name clash", StringComparison.Ordinal));
        Assert.Equal(14, (await b.ListDriveAsync(remote, Ct)).Count);
        Assert.Empty(A.Proton.Unexpected);

        static long Stat(string path)
        {
            using var fd = DADrive.Sync.Linux.FileSystem.LinuxFs.OpenPath(DADrive.Sync.Linux.Interop.Libc.AT_FDCWD, path);

            return DADrive.Sync.Linux.FileSystem.LinuxFs.Describe(fd).Id;
        }
    }

    /// <summary>
    /// As above, but the Drive does not wait: its files keep coming down while the same files are copied in, so the engine
    /// finishes downloading a file into a place where a copy is being written, or has just been, and not yet judged. Live,
    /// 2026-12-06 (1.0.0-rc.1): 229 files said "Something of the same name is already there" and were shown failing.
    /// </summary>
    [Fact]
    public async Task Files_copied_in_while_the_first_download_keeps_coming_down_are_taken_for_the_Drives_and_nothing_fails()
    {
        var (a, remote) = await ArchiveOnTheDriveAsync();
        await using var _a = a;

        // Each file's content comes down a little slowly, so that the copy and the downloads overlap all the way through.
        A.Proton.DelayFor = path => path.StartsWith("/storage/blobs", StringComparison.Ordinal) ? TimeSpan.FromMilliseconds(150) : TimeSpan.Zero;
        var b = await B.StartServiceAsync();
        await using var _b = b;
        var local = Directory.CreateDirectory(B.Folder.Combine("Archive copy")).FullName;
        await b.AddFolderAsync(local, remote, "Archive", Ct);
        await B.WaitUntilAsync(() => A.Proton.Requests.Any(r => r.Uri.AbsolutePath.StartsWith("/storage/blobs", StringComparison.Ordinal)), "the first download begun");

        // Whatever is shown failing at any time, not only at the end: the user saw these while the copy went on.
        var shownFailing = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
        using var watching = new CancellationTokenSource();
        var watch = Task.Run(
            async () =>
        {
            while (!watching.IsCancellationRequested)
            {
                var state = b.GetState();
                foreach (var failed in state.Activity.Where(x => x.Status == ActivityStatus.Failed))
                {
                    shownFailing.TryAdd(failed.Name, failed.Error ?? string.Empty);
                }

                foreach (var folder in state.Folders.Where(f => f.Status == FolderStatus.Incomplete))
                {
                    shownFailing.TryAdd("folder: " + folder.Problem, string.Empty);
                }

                await Task.Delay(50, CancellationToken.None);
            }
        },
            Ct);

        var up = Transfers(B, "/storage/blocks");
        foreach (var (path, content) in Files)
        {
            // As cp -p does it: the file written (over one already downloaded, if it came first), then given its time.
            var full = Path.Combine(local, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            var text = path == "differs.txt" ? "copied in, and not the same" : content;
            await using (var file = new FileStream(full, FileMode.Create, FileAccess.Write))
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(text);
                await file.WriteAsync(bytes.AsMemory(0, bytes.Length / 2), Ct);
                await file.FlushAsync(Ct);
                await Task.Delay(TimeSpan.FromMilliseconds(100), Ct);
                await file.WriteAsync(bytes.AsMemory(bytes.Length / 2), Ct);
            }

            File.SetLastWriteTimeUtc(full, DateTime.UtcNow.AddHours(-5));
        }

        A.Proton.DelayFor = null;
        await B.WaitUntilAsync(
            () => b.GetState().Status == OverallStatus.UpToDate && Snapshot(local).Count >= Files.Length + 2,
            () => $"B in sync; it has {string.Join(", ", Snapshot(local).Keys)}; status {b.GetState().Status}");

        await watching.CancelAsync();
        await watch;

        // Nothing copied twice but what differs; nothing shown failing; nothing the same sent up.
        Assert.True(shownFailing.IsEmpty, "shown failing: " + string.Join("; ", shownFailing.Select(f => $"{f.Key}: {f.Value}")));
        var here = Snapshot(local);
        foreach (var (path, content) in Files.Where(f => f.Path != "differs.txt"))
        {
            Assert.Equal(content, here[path]);
        }

        Assert.DoesNotContain(here.Keys, k => k.Contains("Name clash", StringComparison.Ordinal) && here[k]?.Contains("not the same", StringComparison.Ordinal) != true);
        Assert.DoesNotContain(b.GetState().Activity, x => x.Status == ActivityStatus.Failed);

        // What was taken for the Drive's, or found unchanged, is shown, with nothing sent (the owner, 2026-12-07: the list
        // showed nothing for 304 photos taken for the Drive's).
        var matched = b.GetState().Activity.Where(x => x.Direction is TransferDirection.Matched or TransferDirection.Unchanged).ToList();
        Assert.NotEmpty(matched);
        Assert.All(matched, x => Assert.Equal(ActivityStatus.Done, x.Status));

        // Up to date, nothing is shown still on its way: the downloads dropped for files found the same are not "waiting".
        Assert.DoesNotContain(b.GetState().Activity, x => x.Status is ActivityStatus.Waiting or ActivityStatus.InProgress);
        var versioned = new List<string>();
        foreach (var item in await b.ListDriveAsync(remote, Ct))
        {
            if (A.Proton.Drive.Find(item.Id) is { } node && node.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft) > 1)
            {
                versioned.Add(item.Name);
            }
        }

        var subId = (await b.ListDriveAsync(remote, Ct)).Single(i => i.Name == "sub").Id;
        foreach (var item in await b.ListDriveAsync(subId, Ct))
        {
            if (A.Proton.Drive.Find(item.Id) is { } node && node.Revisions.Count(r => r.State != FakeDrive.RevisionState.Draft) > 1)
            {
                versioned.Add(item.Name);
            }
        }

        Assert.True(Transfers(B, "/storage/blocks") - up <= 1, $"{Transfers(B, "/storage/blocks") - up} uploads; new versions of: {string.Join(", ", versioned)}");
        // differs.txt goes up as a new version (its download came first) or beside the Drive's (the copy came first).
        Assert.InRange((await b.ListDriveAsync(remote, Ct)).Count, 14, 15);
        Assert.Empty(A.Proton.Unexpected);
    }

    [Fact]
    public async Task Files_copied_in_while_the_first_download_runs_are_taken_for_the_Drives_once_they_are_whole()
    {
        var (a, remote) = await ArchiveOnTheDriveAsync();
        await using var _a = a;

        // B adds the folder empty; the Drive is slow to give its files (held), and meanwhile they are copied in, written
        // as a copy writes them: made, half written, then the rest, then given their time. Judged as soon as each was
        // whole, one went on as the Drive's, and its time set a moment later made it a changed file (live, 2026-12-05).
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.Proton.HoldAnswer = request =>
        {
            if (!request.RequestUri!.AbsolutePath.StartsWith("/storage/blobs", StringComparison.Ordinal))
            {
                return null;
            }

            held.TrySetResult();

            return release.Task;
        };
        var b = await B.StartServiceAsync();
        await using var _b = b;
        var local = Directory.CreateDirectory(B.Folder.Combine("Archive copy")).FullName;
        await b.AddFolderAsync(local, remote, "Archive", Ct);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);

        var up = Transfers(B, "/storage/blocks");
        foreach (var (path, content) in Files)
        {
            // Each folder made as the copy comes to it: the engine reads a new folder at once, and finds the files being
            // written in it (live, 2026-12-05: one judged that way, half written, was kept twice). In "sub", slowly.
            var full = Path.Combine(local, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            var slow = path.StartsWith("sub", StringComparison.Ordinal);
            var text = path == "differs.txt" ? "copied in, and not the same" : content;
            await using (var file = new FileStream(full, FileMode.CreateNew, FileAccess.Write))
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(text);
                await file.WriteAsync(bytes.AsMemory(0, bytes.Length / 2), Ct);
                await file.FlushAsync(Ct);
                await Task.Delay(slow ? TimeSpan.FromSeconds(1) : TimeSpan.FromMilliseconds(50), Ct);
                await file.WriteAsync(bytes.AsMemory(bytes.Length / 2), Ct);
            }

            // Then given the time it had, as a copy that keeps times does (cp -p, rsync -t, a file manager): for some a
            // moment later, as a busy one does.
            if (slow || path.StartsWith("paper 1", StringComparison.Ordinal))
            {
                await Task.Delay(TimeSpan.FromSeconds(1), Ct);
            }

            File.SetLastWriteTimeUtc(full, DateTime.UtcNow.AddHours(-5));
        }

        A.Proton.HoldAnswer = null;
        release.SetResult();
        await B.WaitUntilAsync(
            () => b.GetState().Status == OverallStatus.UpToDate && Snapshot(local).Count == Files.Length + 3,
            () => $"B in sync; it has {string.Join(", ", Snapshot(local).Keys)}");

        AssertTakenForTheDrives(local);

        // The engine's tries to put the Drive's files in the places of those being judged are not shown as failures.
        Assert.DoesNotContain(b.GetState().Activity, x => x.Status == ActivityStatus.Failed);
        Assert.Equal(15, (await b.ListDriveAsync(remote, Ct)).Count);
        Assert.Equal(1, Transfers(B, "/storage/blocks") - up);
        Assert.Empty(A.Proton.Unexpected);
    }
}
