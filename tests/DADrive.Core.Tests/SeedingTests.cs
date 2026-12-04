// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Encryption;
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
    public async Task An_encrypted_folder_seeded_by_hand_takes_for_the_same_only_files_whose_content_is_the_same_for_sure()
    {
        var (a, aLocal, folder, code) = await FirstComputerAsync(
            ("will.txt", Secret + "the will"),
            (Path.Combine("Papers", "tax.txt"), Secret + "the tax return"),
            ("edited since.txt", Secret + "as on the Drive"),
            ("same size and time.txt", Secret + "as it is on the Drive"),
            ("copied without its time.txt", Secret + "the same on both"));
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "the first computer up to date");

        // The first computer is switched off from here: what is asked of the Drive below is the second computer's
        // alone (left running, the first would fetch what the second sends, at a time of its own choosing).
        await a.DisposeAsync();

        // Copied to the second computer with their times kept (cp -a, rsync -a).
        var b = await B.StartServiceAsync();
        await using var _b = b;
        await b.EnterCodeAsync(code, Ct);
        var bLocal = Directory.CreateDirectory(B.Folder.Combine("Private copy")).FullName;
        Directory.CreateDirectory(Path.Combine(bLocal, "Papers"));
        foreach (var path in (string[])["will.txt", Path.Combine("Papers", "tax.txt"), "same size and time.txt", "copied without its time.txt"])
        {
            File.Copy(Path.Combine(aLocal, path), Path.Combine(bLocal, path));
            File.SetLastWriteTimeUtc(Path.Combine(bLocal, path), File.GetLastWriteTimeUtc(Path.Combine(aLocal, path)));
        }

        // One edited there since, in the ordinary way: another size, another time.
        await File.WriteAllTextAsync(Path.Combine(bLocal, "edited since.txt"), Secret + "edited on the second computer", Ct);
        File.SetLastWriteTimeUtc(Path.Combine(bLocal, "edited since.txt"), DateTime.UtcNow.AddMinutes(-5));

        // One whose content differs while its size and its time are those of the Drive's (a program that puts a file's
        // time back, a copy gone wrong, a disk gone bad). Size and time say "the same"; it is not, and must not be
        // taken for it: the two would stay different on the two sides for good, with nothing said.
        var differs = Path.Combine(bLocal, "same size and time.txt");
        await File.WriteAllTextAsync(differs, Secret + "AS IT IS NOT ANYWHERE", Ct);
        Assert.Equal(new FileInfo(Path.Combine(aLocal, "same size and time.txt")).Length, new FileInfo(differs).Length);
        File.SetLastWriteTimeUtc(differs, File.GetLastWriteTimeUtc(Path.Combine(aLocal, "same size and time.txt")));

        // And one that is the same, copied without its time (cp, a download): its time says "changed"; it is not.
        File.SetLastWriteTimeUtc(Path.Combine(bLocal, "copied without its time.txt"), DateTime.UtcNow.AddMinutes(-3));

        var (upBefore, requestsBefore) = (Transfers(B, "/storage/blocks"), B.Proton.Requests.Count);
        Assert.True((await b.AddExistingEncryptedFolderAsync(bLocal, folder.RemoteFolderId, "Private", Ct)).Encrypted);
        await B.WaitUntilAsync(
            () => b.GetState().Status == OverallStatus.UpToDate && Snapshot(bLocal) is { Count: 8 } now && now.Keys.Count(k => k.Contains("Name clash", StringComparison.Ordinal)) == 2,
            "the second computer in sync");
        var here = Snapshot(bLocal);
        Assert.Equal(
            ["Papers", Path.Combine("Papers", "tax.txt"), "copied without its time.txt", "edited since.txt", "same size and time.txt", "will.txt"],
            here.Keys.Where(k => !k.Contains("Name clash", StringComparison.Ordinal)).Order(StringComparer.Ordinal));

        // The two that differ are kept twice: the Drive's under the name, this computer's beside it.
        Assert.Equal(Secret + "as on the Drive", here["edited since.txt"]);
        Assert.Equal(Secret + "as it is on the Drive", here["same size and time.txt"]);
        Assert.Equal(
            [Secret + "AS IT IS NOT ANYWHERE", Secret + "edited on the second computer"],
            here.Where(k => k.Key.Contains("Name clash", StringComparison.Ordinal)).Select(k => k.Value).Order(StringComparer.Ordinal));

        // Sent: the copies of the two that differ. Come down: the folder's header (read to open the folder, and looked
        // at again and again by its upkeep); the start of each of the four files of one size on both sides, to
        // compare them (these are small, so all of each); and the Drive's version of the one edited since. The three
        // that are the same are not sent, and nothing of them is written here.
        Assert.Equal(2, Transfers(B, "/storage/blocks") - upBefore);
        Assert.Equal(6, B.Proton.Requests.Skip(requestsBefore).Select(r => r.Uri.AbsolutePath).Where(p => p.StartsWith("/storage/blobs", StringComparison.Ordinal)).Distinct().Count());
        Assert.Empty(B.Proton.Unexpected);
    }
}

/// <summary>
/// What the comparison of an encrypted folder rests on (<see cref="DADrive.Encryption.SealedDigest"/>): a file here
/// has the SHA-1 of the Drive's encrypted file exactly when its content is the Drive file's.
/// </summary>
public sealed class SealedDigestTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(70_000)]
    [InlineData(DADrive.Encryption.ContentFormat.FirstPlainSegmentSize)]
    [InlineData(DADrive.Encryption.ContentFormat.FirstPlainSegmentSize + 1)]
    [InlineData((3 * DADrive.Encryption.ContentFormat.PlainSegmentSize) + 77)]
    public async Task A_file_has_the_digest_of_what_was_uploaded_only_if_its_content_is_the_same(int size)
    {
        var key = DADrive.Encryption.FolderKey.New();
        var content = EncryptionVectors.Pattern(size);

        // What an upload puts on the Drive, and the SHA-1 Proton keeps of it.
        byte[] onDrive;
        await using (var upload = new DADrive.Encryption.EncryptingReadStream(new MemoryStream(content), key, content.Length))
        {
            var stored = new MemoryStream();
            await upload.CopyToAsync(stored, Ct);
            onDrive = stored.ToArray();
        }

#pragma warning disable CA5350
        var kept = System.Security.Cryptography.SHA1.HashData(onDrive);
#pragma warning restore CA5350
        var start = onDrive.AsMemory(0, DADrive.Encryption.ContentFormat.HeaderSize);

        // The same content, encrypted again under that upload's start: the same digest.
        Assert.Equal(kept, await DADrive.Encryption.SealedDigest.Sha1Async(new MemoryStream(content), key, content.Length, start, Ct));

        // Another upload of the same content is other bytes altogether (its own salt): only the start makes them comparable.
        await using (var again = new DADrive.Encryption.EncryptingReadStream(new MemoryStream(content), key, content.Length))
        {
            var other = new MemoryStream();
            await again.CopyToAsync(other, Ct);
            Assert.NotEqual(onDrive, other.ToArray());
        }

        // Content that differs in one bit, at the start, in the middle or at the end: another digest.
        if (size > 0)
        {
            foreach (var at in new[] { 0, size / 2, size - 1 }.Distinct())
            {
                var changed = (byte[])content.Clone();
                changed[at] ^= 0x01;
                Assert.NotEqual(kept, await DADrive.Encryption.SealedDigest.Sha1Async(new MemoryStream(changed), key, changed.Length, start, Ct));
            }
        }

        // Another folder's key: another digest. A content that is not as long as it was said to be: refused.
        Assert.NotEqual(kept, await DADrive.Encryption.SealedDigest.Sha1Async(new MemoryStream(content), DADrive.Encryption.FolderKey.New(), content.Length, start, Ct));
        await Assert.ThrowsAnyAsync<IOException>(() => DADrive.Encryption.SealedDigest.Sha1Async(new MemoryStream([.. content, 0]), key, content.Length, start, Ct));

        // A start that is not one an encrypted file has: refused, not compared.
        await Assert.ThrowsAsync<DADrive.Encryption.ContentNotOpenedException>(() => DADrive.Encryption.SealedDigest.Sha1Async(new MemoryStream(content), key, content.Length, new byte[DADrive.Encryption.ContentFormat.HeaderSize], Ct));
    }
}
