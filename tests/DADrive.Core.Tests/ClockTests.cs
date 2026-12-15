// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;
using DADrive.Ipc;
using Proton.Sdk.Serialization;

namespace DADrive.Core.Tests;

/// <summary>Tests that set the time Proton's answers give: it is the clock of the whole process, so they run alone.</summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class ClockCollection;

[Collection(typeof(ClockCollection))]
public sealed class ClockTests : IDisposable
{
    /// <summary>With the wait before deleting for good as it ships: how long an item has been in the trash is told by the clock.</summary>
    private readonly ProtonDriveHarness _drive = new() { Options = options => options with { DeleteForGoodAfter = null } };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        FakeProton.DateOffset = TimeSpan.Zero;
        DADriveService.ClockProbeInterval = TimeSpan.FromMinutes(1);
        _drive.Dispose();
    }

    [Fact]
    public void The_sdk_round_trips_epoch_seconds_in_a_non_utc_time_zone()
    {
        var zone = Environment.GetEnvironmentVariable("TZ");
        try
        {
            SetTimeZone("America/Los_Angeles");
            var options = new JsonSerializerOptions { Converters = { new EpochSecondsJsonConverter() } };
            var read = JsonSerializer.Deserialize<DateTime>("0", options);
            Assert.Equal(DateTime.UnixEpoch, read);
            Assert.Equal(DateTimeKind.Utc, read.Kind);
            Assert.Equal("0", JsonSerializer.Serialize(read, options));
            Assert.Equal("0", JsonSerializer.Serialize(read.ToLocalTime(), options));
            Assert.Equal("0", JsonSerializer.Serialize(DateTime.SpecifyKind(read, DateTimeKind.Unspecified), options));
        }
        finally
        {
            SetTimeZone(zone);
        }
    }

    [Fact]
    public async Task Nothing_is_synced_while_this_computers_clock_is_far_from_Protons_and_syncing_resumes_once_they_agree()
    {
        DADriveService.ClockProbeInterval = TimeSpan.FromSeconds(1);
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot(), "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        // In the trash for four days, and shown there: it could be deleted for good.
        var scratch = await service.CreateDriveFolderAsync(service.DriveRoot(), "Scratch", Ct);
        await service.TrashDriveItemAsync(scratch, Ct);
        _drive.Proton.Drive.Find(scratch)!.TrashTime = DateTimeOffset.UtcNow.AddDays(-4).ToUnixTimeSeconds();
        Assert.Equal(scratch, Assert.Single(await TrashListing.ReadAsync(service, Ct)).Id);

        // This computer's clock two hours fast, as after a virtual machine resumes, say: what it signed now would be
        // dated wrong, and come back held for good.
        FakeProton.DateOffset = TimeSpan.FromHours(-2);
        await _drive.WaitUntilAsync(() => service.GetState().Problem?.Contains("clock", StringComparison.Ordinal) == true, "the clocks found to differ");
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().Status == FolderStatus.Paused, "syncing held");

        // (Seen on the stand-in Drive itself: with Proton's time moved instead of this computer's, as here, what is
        // there is dated ahead of the clock, and does not list.)
        await File.WriteAllTextAsync(Path.Combine(local, "while wrong.txt"), "x", Ct);
        await Task.Delay(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(0, Files());
        await Assert.ThrowsAsync<ServiceException>(() => service.CreateDriveFolderAsync(remote, "Not now", Ct));

        // Nor is anything deleted for good: how long it has been in the trash is not known with a clock that is wrong.
        Assert.Contains("clock", (await Assert.ThrowsAsync<ServiceException>(() => service.DeleteFromTrashAsync([scratch], Ct))).Message, StringComparison.Ordinal);
        Assert.Empty(_drive.Proton.Drive.DeletedForGood);

        // Set right: syncing starts again by itself.
        FakeProton.DateOffset = TimeSpan.Zero;
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "while wrong.txt"), "the file uploaded once the clocks agree");
        Assert.DoesNotContain("clock", service.GetState().Problem ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(1, Files());
    }

    [Fact]
    public async Task A_time_written_with_an_offset_is_the_same_file_time_in_any_time_zone_and_moving_zones_changes_nothing()
    {
        var zone = Environment.GetEnvironmentVariable("TZ");
        try
        {
            // Synced on the west coast of America...
            SetTimeZone("America/Los_Angeles");
            var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
            var copy = Path.Combine(local, "Plan.txt");
            await using (var service = await _drive.StartServiceAsync())
            {
                var remote = await service.CreateDriveFolderAsync(service.DriveRoot(), "Sync", Ct);

                // Another app wrote the file's time with its own offset (India), as an app may.
                using var addressKey = _drive.Proton.UnlockedAddressKey();
                ServerCrypto.PlantFile(_drive.Proton.Drive, remote, "Plan.txt", "the plan"u8.ToArray(), addressKey, FakeProton.Email, modificationTime: "2026-07-01T12:00:00+05:30");

                await service.AddFolderAsync(local, remote, "Sync", Ct);
                await _drive.WaitUntilAsync(() => File.Exists(copy), "the file synced");
                await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
                Assert.Equal(new DateTime(2026, 7, 1, 6, 30, 0, DateTimeKind.Utc), File.GetLastWriteTimeUtc(copy));
            }

            // ...then the computer moves a day's worth of zones away (daylight saving is the same, smaller): nothing
            // changes, on either side.
            SetTimeZone("Pacific/Kiritimati");
            var revisions = Revisions();
            await using (var restarted = await _drive.StartServiceAsync(signIn: false))
            {
                await _drive.WaitUntilAsync(() => restarted.GetState().Status == OverallStatus.UpToDate, "up to date in the new zone");
                await Task.Delay(TimeSpan.FromSeconds(5), Ct);

                Assert.Equal(new DateTime(2026, 7, 1, 6, 30, 0, DateTimeKind.Utc), File.GetLastWriteTimeUtc(copy));
                Assert.Equal("the plan", await File.ReadAllTextAsync(copy, Ct));
                Assert.Equal(revisions, Revisions());
                Assert.False(Directory.Exists(Path.Combine(_drive.TrashPath, "files")) && Directory.EnumerateFileSystemEntries(Path.Combine(_drive.TrashPath, "files")).Any());
            }
        }
        finally
        {
            SetTimeZone(zone);
        }
    }

    /// <summary>This computer's time zone, as if changed in its settings (the process reads TZ when it next needs the zone).</summary>
    private static void SetTimeZone(string? zone)
    {
        Environment.SetEnvironmentVariable("TZ", zone);
        TimeZoneInfo.ClearCachedData();
    }

    private int Revisions() => _drive.Proton.Drive.Nodes.Where(n => n.Type == FakeDrive.LinkType.File).Sum(n => n.Revisions.Count);

    private int Files() => _drive.Proton.Drive.Nodes.Count(n => n.Type == FakeDrive.LinkType.File && n.State == FakeDrive.LinkState.Active);
}
