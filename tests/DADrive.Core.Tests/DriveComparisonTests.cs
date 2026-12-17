// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A sync folder compared with the Drive: its engine lists the whole folder on the Drive again and syncs what the
/// Drive's change feed never told it of. (Change records took an accepted change for passed on that the engine was
/// never shown, 14 December 2026: the folder said it was up to date without it, and nothing would ever bring it.)
/// </summary>
public sealed class DriveComparisonTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task Changes_on_the_Drive_the_change_feed_never_told_of_are_synced_when_the_folder_is_compared_with_the_Drive()
    {
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "kept.txt"), "kept");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "removed on the Drive.txt"), "removed on the Drive");
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == 2 && service.GetState().Status == OverallStatus.UpToDate, "both files on the Drive");
        var folder = service.GetState().Folders.Single();
        Assert.False(folder.ComparingWithDrive);

        // The feed caught up first: the uploads' own entries come back through it, and each is read as the item is then.
        // One for the file taken off the Drive below, read after that, is a removal: the engine's pass ended, the folder
        // was up to date, and the feed was read a moment later (once in thirty runs side by side, and in the full run).
        // The feed is taken in order: once a file announced after them is here, they have been dealt with.
        using var key = _drive.Proton.UnlockedAddressKey();
        ServerCrypto.PlantFile(_drive.Proton.Drive, remote, "caught up.txt", Encoding.UTF8.GetBytes("caught up"), key, FakeProton.Email);
        await _drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "caught up.txt")) && service.GetState().Status == OverallStatus.UpToDate, "the feed caught up");

        // A file put on the Drive and one taken off it, neither in the change feed.
        _drive.Proton.Drive.PlantQuietly(ServerCrypto.MakeFile(_drive.Proton.Drive, remote, "unannounced.txt", Encoding.UTF8.GetBytes("never announced"), key, FakeProton.Email));
        var removed = (await service.ListDriveAsync(remote, Ct)).Single(i => i.Name == "removed on the Drive.txt");
        _drive.Proton.Drive.TrashQuietly(_drive.Proton.Drive.Find(removed.Id)!);

        // The engine goes by the feed: an announced file after them arrives, and they are as they were.
        ServerCrypto.PlantFile(_drive.Proton.Drive, remote, "announced.txt", Encoding.UTF8.GetBytes("announced"), key, FakeProton.Email);
        await _drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "announced.txt")) && service.GetState().Status == OverallStatus.UpToDate, "the announced file here");
        Assert.False(File.Exists(Path.Combine(local, "unannounced.txt")));
        Assert.True(File.Exists(Path.Combine(local, "removed on the Drive.txt")));

        // Compared with the Drive: both are synced, and the comparison ends.
        service.CompareWithDrive(folder.Id);
        await _drive.WaitUntilAsync(
            () => File.Exists(Path.Combine(local, "unannounced.txt")) && !File.Exists(Path.Combine(local, "removed on the Drive.txt"))
                && !service.GetState().Folders.Single().ComparingWithDrive && service.GetState().Status == OverallStatus.UpToDate,
            () => "both synced, the comparison over; here: " + string.Join(", ", Directory.EnumerateFiles(local).Select(Path.GetFileName).Order()));
        Assert.Equal("never announced", await File.ReadAllTextAsync(Path.Combine(local, "unannounced.txt"), Ct));
        Assert.Equal("kept", await File.ReadAllTextAsync(Path.Combine(local, "kept.txt"), Ct));
        Assert.Contains(_drive.Log.Lines, line => line.Contains("compared with the Drive in", StringComparison.Ordinal));
        Assert.Empty(_drive.Proton.Unexpected);
    }

    [Fact]
    public async Task A_folder_that_is_not_syncing_is_not_compared_and_says_why()
    {
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "syncing");
        var folder = service.GetState().Folders.Single();

        await service.SetFolderPausedAsync(folder.Id, true, Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Status == FolderStatus.Paused, "paused");
        var refused = Assert.Throws<ServiceException>(() => service.CompareWithDrive(folder.Id));
        Assert.Contains("not being synced now", refused.Message, StringComparison.Ordinal);
        Assert.False(service.GetState().Folders.Single().ComparingWithDrive);
    }
}

/// <summary>
/// A comparison is over only once the engine has listed the whole folder and has nothing left to read: not at the
/// first idle after it took the ask in (review of 1.2.0-beta.1: asked during a download, it said it was done 47 ms
/// later, as that download's pass ended, and listed the folder after; and done also when the listings failed).
/// </summary>
public sealed class DriveComparisonEndTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    private async Task<(DADriveService Service, string Remote, string Local)> SyncedFolderAsync()
    {
        var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "syncing");

        return (service, remote, local);
    }

    [Fact]
    public async Task A_comparison_interrupted_by_pause_never_completes_the_work_it_captured()
    {
        var (service, remote, _) = await SyncedFolderAsync();
        await using var lifetime = service;
        var id = service.GetState().Folders.Single().Id;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.EngineOf(id)!.BeginListing = () => () => first.TrySetResult();
        _drive.Proton.AnswerWith = request =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith($"/folders/{remote}/children", StringComparison.Ordinal)) return null;
            listing.TrySetResult();
            return new HttpResponseMessage(System.Net.HttpStatusCode.UnprocessableEntity)
            {
                Content = new StringContent("""{"Code":2000,"Error":"not now"}""", Encoding.UTF8, "application/json"),
            };
        };
        service.CompareWithDrive(id);
        await listing.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.True(service.GetState().Folders.Single().ComparingWithDrive);
        await service.SetFolderPausedAsync(id, true, Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Status == FolderStatus.Paused, "paused");

        _drive.Proton.AnswerWith = null;
        await service.SetFolderPausedAsync(id, false, Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "resumed");
        service.EngineOf(id)!.BeginListing = () => () => second.TrySetResult();
        service.CompareWithDrive(id);
        await second.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.False(first.Task.IsCompleted);
    }

    [Fact]
    public async Task Asked_for_during_a_download_it_is_not_said_to_be_over_before_what_it_finds_is_here()
    {
        var (service, remote, local) = await SyncedFolderAsync();
        await using var _ = service;
        using var key = _drive.Proton.UnlockedAddressKey();
        _drive.Proton.Drive.PlantQuietly(ServerCrypto.MakeFile(_drive.Proton.Drive, remote, "unannounced.txt", Encoding.UTF8.GetBytes("never announced"), key, FakeProton.Email));

        // A download under way, slowed, and listings of the folder slowed too: the comparison asked for meanwhile is
        // taken in while the download's pass runs, and its listing comes in the pass after.
        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.Proton.DelayFor = path =>
        {
            if (path.Contains("/blobs/", StringComparison.Ordinal))
            {
                downloading.TrySetResult();

                return TimeSpan.FromSeconds(1.5);
            }

            return path.EndsWith($"/folders/{remote}/children", StringComparison.Ordinal) ? TimeSpan.FromSeconds(1.5) : TimeSpan.Zero;
        };
        ServerCrypto.PlantFile(_drive.Proton.Drive, remote, "announced.txt", Encoding.UTF8.GetBytes("announced"), key, FakeProton.Email);
        await downloading.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        service.CompareWithDrive(service.GetState().Folders.Single().Id);

        // The moment the folder no longer says it is comparing, what the comparison found is here.
        await _drive.WaitUntilAsync(() => !service.GetState().Folders.Single().ComparingWithDrive, "the comparison over");
        Assert.True(File.Exists(Path.Combine(local, "unannounced.txt")), "said to be over before the folder was listed");
        Assert.True(File.Exists(Path.Combine(local, "announced.txt")));
    }

    [Fact]
    public async Task While_the_folders_listings_fail_it_goes_on_and_it_ends_once_they_are_answered()
    {
        var (service, remote, local) = await SyncedFolderAsync();
        await using var _ = service;
        using var key = _drive.Proton.UnlockedAddressKey();
        _drive.Proton.Drive.PlantQuietly(ServerCrypto.MakeFile(_drive.Proton.Drive, remote, "unannounced.txt", Encoding.UTF8.GetBytes("never announced"), key, FakeProton.Email));

        // The folder's listings fail for now (Proton's client tries each a few times itself first).
        var failing = true;
        var failed = 0;
        var logCountAtFirstFailure = -1;
        _drive.Proton.AnswerWith = request =>
        {
            if (!Volatile.Read(ref failing) || request.Method != HttpMethod.Get || !request.RequestUri!.AbsolutePath.EndsWith($"/folders/{remote}/children", StringComparison.Ordinal))
            {
                return null;
            }

            Interlocked.CompareExchange(ref logCountAtFirstFailure, _drive.Log.Lines.Count, -1);
            Interlocked.Increment(ref failed);

            return new HttpResponseMessage(System.Net.HttpStatusCode.UnprocessableEntity)
            {
                Content = new StringContent("""{"Code":2000,"Error":"not now"}""", Encoding.UTF8, "application/json"),
            };
        };
        service.CompareWithDrive(service.GetState().Folders.Single().Id);

        // The pass whose listing failed ends: still comparing, and nothing found yet. (It was said to be over here.)
        bool PassEndedSinceFailing()
        {
            var start = Volatile.Read(ref logCountAtFirstFailure);
            return start >= 0 && _drive.Log.Lines.Skip(start).Any(line => line.Contains("Synchronization pass finished", StringComparison.Ordinal));
        }

        await _drive.WaitUntilAsync(PassEndedSinceFailing, "a pass over since the listing failed");
        Assert.True(service.GetState().Folders.Single().ComparingWithDrive, "said to be over though the listing failed");
        Assert.False(File.Exists(Path.Combine(local, "unannounced.txt")));

        // And the engine is asked to list it again, by itself: it is tried again.
        var failedSoFar = Volatile.Read(ref failed);
        await _drive.WaitUntilAsync(() => Volatile.Read(ref failed) > failedSoFar, () => $"the listing tried again; failed {Volatile.Read(ref failed)} times");
        Assert.True(service.GetState().Folders.Single().ComparingWithDrive);

        // Answered: the comparison ends, with what it found here.
        Volatile.Write(ref failing, false);
        await _drive.WaitUntilAsync(
            () => !service.GetState().Folders.Single().ComparingWithDrive && File.Exists(Path.Combine(local, "unannounced.txt")),
            "the comparison over once the listing is answered");
    }
}

/// <summary>
/// A start does not compare a sync folder with the Drive: on the test account that took four and a half minutes for 499
/// folders, with syncing waiting meanwhile, and it would walk the whole tree at every start. Only the user's asking does.
/// A class of its own: the test starts the service twice.
/// </summary>
public sealed class DriveComparisonOnRequestTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task A_start_goes_by_the_change_feed_and_only_the_users_asking_compares_the_folder_with_the_Drive()
    {
        string remote, local;
        await using (var first = await _drive.StartServiceAsync())
        {
            remote = await first.CreateDriveFolderAsync(first.DriveRoot()!, "Sync", Ct);
            local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
            await first.AddFolderAsync(local, remote, "Sync", Ct);
            await _drive.WaitUntilAsync(() => first.GetState().Status == OverallStatus.UpToDate, "syncing");
        }

        // Put on the Drive while the service was not running, with no word of it in the change feed.
        using var key = _drive.Proton.UnlockedAddressKey();
        _drive.Proton.Drive.PlantQuietly(ServerCrypto.MakeFile(_drive.Proton.Drive, remote, "unannounced.txt", Encoding.UTF8.GetBytes("never announced"), key, FakeProton.Email));

        // Started again: the feed alone. An announced file arrives, the other does not, and nothing is compared.
        await using var service = await _drive.StartServiceAsync(signIn: false);
        ServerCrypto.PlantFile(_drive.Proton.Drive, remote, "announced.txt", Encoding.UTF8.GetBytes("announced"), key, FakeProton.Email);
        await _drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "announced.txt")) && service.GetState().Status == OverallStatus.UpToDate, "the announced file here");
        Assert.False(File.Exists(Path.Combine(local, "unannounced.txt")));
        Assert.DoesNotContain(_drive.Log.Lines, line => line.Contains("comparing with the Drive", StringComparison.Ordinal));

        // Asked for: the file arrives.
        service.CompareWithDrive(service.GetState().Folders.Single().Id);
        await _drive.WaitUntilAsync(
            () => File.Exists(Path.Combine(local, "unannounced.txt")) && !service.GetState().Folders.Single().ComparingWithDrive && service.GetState().Status == OverallStatus.UpToDate,
            "the unannounced file here once compared");
        Assert.Equal("never announced", await File.ReadAllTextAsync(Path.Combine(local, "unannounced.txt"), Ct));
        Assert.Empty(_drive.Proton.Unexpected);
    }
}

/// <summary>What a comparison with the Drive finds goes through the change records as any change the engine is told of.</summary>
public sealed class ChangeRecordsDriveComparisonTests : ChangeRecordsSyncBase
{
    [Fact]
    [Trait("Attack", "Records")]
    public async Task A_file_no_DA_Drive_recorded_found_by_a_comparison_with_the_Drive_is_held_not_synced()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _ = a;

        // Put on the Drive with no word in the change feed, and recorded by no DA Drive.
        using var key = A.Proton.UnlockedAddressKey();
        var planted = Server.PlantQuietly(ServerCrypto.MakeFile(Server, remote, "unrecorded.txt", Encoding.UTF8.GetBytes("unrecorded"), key, FakeProton.Email));

        a.CompareWithDrive(a.GetState().Folders.Single().Id);
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChanges.Any(h => h.Id == planted.Id), "the file found and held");
        await A.WaitUntilAsync(() => !a.GetState().Folders.Single().ComparingWithDrive, "the comparison over");
        Assert.False(File.Exists(Path.Combine(local, "unrecorded.txt")));
    }
}
