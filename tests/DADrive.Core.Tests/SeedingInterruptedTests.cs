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
}
