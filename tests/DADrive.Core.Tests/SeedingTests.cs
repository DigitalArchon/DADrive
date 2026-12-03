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
    public async Task An_encrypted_folder_seeded_by_hand_takes_files_of_one_size_and_time_for_the_same()
    {
        var (a, aLocal, folder, code) = await FirstComputerAsync(("will.txt", Secret + "the will"), (Path.Combine("Papers", "tax.txt"), Secret + "the tax return"), ("edited since.txt", Secret + "as on the Drive"));
        await using var _a = a;
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "the first computer up to date");

        // Copied to the second computer with their times kept (cp -a, rsync -a); one of them edited there since.
        var b = await B.StartServiceAsync();
        await using var _b = b;
        await b.EnterCodeAsync(code, Ct);
        var bLocal = Directory.CreateDirectory(B.Folder.Combine("Private copy")).FullName;
        Directory.CreateDirectory(Path.Combine(bLocal, "Papers"));
        foreach (var path in (string[])["will.txt", Path.Combine("Papers", "tax.txt")])
        {
            File.Copy(Path.Combine(aLocal, path), Path.Combine(bLocal, path));
            File.SetLastWriteTimeUtc(Path.Combine(bLocal, path), File.GetLastWriteTimeUtc(Path.Combine(aLocal, path)));
        }

        await File.WriteAllTextAsync(Path.Combine(bLocal, "edited since.txt"), Secret + "edited on the second computer", Ct);
        File.SetLastWriteTimeUtc(Path.Combine(bLocal, "edited since.txt"), DateTime.UtcNow.AddMinutes(-5));

        var (upBefore, requestsBefore) = (Transfers(B, "/storage/blocks"), B.Proton.Requests.Count);
        Assert.True((await b.AddExistingEncryptedFolderAsync(bLocal, folder.RemoteFolderId, "Private", Ct)).Encrypted);
        await B.WaitUntilAsync(
            () => b.GetState().Status == OverallStatus.UpToDate && Snapshot(bLocal) is { Count: 5 } now && now.Keys.Count(k => k.Contains("Name clash", StringComparison.Ordinal)) == 1,
            "the second computer in sync");
        var here = Snapshot(bLocal);
        Assert.Equal(["Papers", Path.Combine("Papers", "tax.txt"), "edited since.txt", "will.txt"], here.Keys.Where(k => !k.Contains("Name clash", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.Equal(Secret + "as on the Drive", here["edited since.txt"]);

        // Sent: the copy of the edited one. Come down: the Drive's version of it, and the folder's header (read to open
        // the folder, and looked at again and again by its upkeep). Nothing of the two that were copied over.
        Assert.Equal(1, Transfers(B, "/storage/blocks") - upBefore);
        Assert.Equal(2, B.Proton.Requests.Skip(requestsBefore).Select(r => r.Uri.AbsolutePath).Where(p => p.StartsWith("/storage/blobs", StringComparison.Ordinal)).Distinct().Count());
        Assert.Empty(B.Proton.Unexpected);
    }
}
