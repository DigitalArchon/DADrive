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

        // A file put on the Drive and one taken off it, neither in the change feed.
        using var key = _drive.Proton.UnlockedAddressKey();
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
/// At each start, a sync folder synced before is compared with the Drive, unless the options say not to. A class of
/// its own: each test starts the service three times.
/// </summary>
public sealed class DriveComparisonAtStartTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task A_file_put_on_the_Drive_with_no_word_in_the_change_feed_is_synced_at_the_next_start()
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

        // Started without the comparison, the feed alone: an announced file arrives, the other does not.
        _drive.Options = options => options with { CompareWithDriveAtStart = false };
        await using (var without = await _drive.StartServiceAsync(signIn: false))
        {
            ServerCrypto.PlantFile(_drive.Proton.Drive, remote, "announced.txt", Encoding.UTF8.GetBytes("announced"), key, FakeProton.Email);
            await _drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "announced.txt")) && without.GetState().Status == OverallStatus.UpToDate, "the announced file here");
            Assert.False(File.Exists(Path.Combine(local, "unannounced.txt")));
        }

        // Started as it ships: compared with the Drive at the start, and the file arrives with nothing asked.
        _drive.Options = null;
        await using var service = await _drive.StartServiceAsync(signIn: false);
        await _drive.WaitUntilAsync(
            () => File.Exists(Path.Combine(local, "unannounced.txt")) && !service.GetState().Folders.Single().ComparingWithDrive && service.GetState().Status == OverallStatus.UpToDate,
            "the unannounced file here after the start");
        Assert.Equal("never announced", await File.ReadAllTextAsync(Path.Combine(local, "unannounced.txt"), Ct));
        Assert.Contains(_drive.Log.Lines, line => line.Contains("comparing with the Drive (at start)", StringComparison.Ordinal));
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
