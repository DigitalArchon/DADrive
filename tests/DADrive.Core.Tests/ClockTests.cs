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

    /// <summary>
    /// When an item went to the trash is Proton's word, by Proton's clock. Review of 15 December: the three days were
    /// counted by this computer's clock alone, so one running five minutes fast (which is allowed: ten are) deleted five
    /// minutes short of them. They are counted by the earlier of the two clocks.
    /// </summary>
    [Fact]
    [Trait("Attack", "Ransomware")]
    public async Task The_three_days_are_counted_by_the_earlier_of_this_computers_clock_and_Protons()
    {
        // This computer's clock five minutes fast, from the start: Proton's answers are dated five minutes earlier.
        FakeProton.DateOffset = TimeSpan.FromMinutes(-5);
        await using var service = await _drive.StartServiceAsync();
        var early = await service.CreateDriveFolderAsync(service.DriveRoot(), "Three days by this clock, not by Proton's", Ct);
        var due = await service.CreateDriveFolderAsync(service.DriveRoot(), "Three days by both", Ct);
        await service.TrashDriveItemAsync(early, Ct);
        await service.TrashDriveItemAsync(due, Ct);
        _drive.Proton.Drive.Find(early)!.TrashTime = DateTimeOffset.UtcNow.Subtract(TimeSpan.FromDays(3) + TimeSpan.FromMinutes(2)).ToUnixTimeSeconds();
        _drive.Proton.Drive.Find(due)!.TrashTime = DateTimeOffset.UtcNow.Subtract(TimeSpan.FromDays(3) + TimeSpan.FromMinutes(8)).ToUnixTimeSeconds();
        Assert.Equal(2, (await TrashListing.ReadAsync(service, Ct)).Count);
        Assert.DoesNotContain("clock", service.GetState().Problem ?? string.Empty, StringComparison.Ordinal);

        var result = await service.DeleteFromTrashAsync([early, due], Ct);
        Assert.Equal(1, result.Done);
        var kept = Assert.Single(result.Failed);
        Assert.Equal(early, kept.Id);
        Assert.Contains("less than three days ago", kept.Problem, StringComparison.Ordinal);

        // From when, by this computer's clock, which is the one the user reads: in about three minutes.
        Assert.InRange(kept.DeletableFromUtc!.Value, DateTime.UtcNow.AddMinutes(2), DateTime.UtcNow.AddMinutes(4));
        Assert.Equal([due], _drive.Proton.Drive.DeletedForGood);

        // Proton's clock the later one, by as much: this computer's is the earlier, and is gone by.
        FakeProton.DateOffset = TimeSpan.FromMinutes(5);
        _drive.Proton.Drive.Find(early)!.TrashTime = DateTimeOffset.UtcNow.Subtract(TimeSpan.FromDays(3) - TimeSpan.FromMinutes(2)).ToUnixTimeSeconds();
        Assert.Single(await TrashListing.ReadAsync(service, Ct));
        Assert.Equal(0, (await service.DeleteFromTrashAsync([early], Ct)).Done);
        Assert.Equal([due], _drive.Proton.Drive.DeletedForGood);
    }

    /// <summary>
    /// Review of 15 December: the clock was looked at once, before the requests a deletion makes. What one of them
    /// showed of it (this computer's clock found wrong by the answer) was not looked at again before deleting.
    /// </summary>
    [Fact]
    [Trait("Attack", "Ransomware")]
    public async Task A_clock_found_to_be_wrong_while_a_deletion_is_under_way_stops_it()
    {
        await using var service = await _drive.StartServiceAsync();
        var scratch = await service.CreateDriveFolderAsync(service.DriveRoot(), "Scratch", Ct);
        await service.TrashDriveItemAsync(scratch, Ct);
        _drive.Proton.Drive.Find(scratch)!.TrashTime = DateTimeOffset.UtcNow.AddDays(-4).ToUnixTimeSeconds();
        Assert.Equal(scratch, Assert.Single(await TrashListing.ReadAsync(service, Ct)).Id);

        // From the deletion's own look at the item as it is now, Proton's answers are two hours from this computer's
        // clock: found out by the deletion itself, after it began, and by nothing that goes on beside it.
        var looked = 0;
        _drive.Proton.DelayFor = path =>
        {
            if (path.EndsWith("/links", StringComparison.Ordinal) || path.Contains("/trash", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref looked);
                FakeProton.DateOffset = TimeSpan.FromHours(-2);
            }

            return TimeSpan.Zero;
        };
        var refused = await Assert.ThrowsAsync<ServiceException>(() => service.DeleteFromTrashAsync([scratch], Ct));
        _drive.Proton.DelayFor = null;
        Assert.Contains("clock", refused.Message, StringComparison.Ordinal);
        Assert.True(Volatile.Read(ref looked) > 0, "the deletion did not look at the item, so nothing was found out while it was under way");
        Assert.Empty(_drive.Proton.Drive.DeletedForGood);
        Assert.Contains("clock", Assert.Single(service.GetState().RefusedDeletions!).Why, StringComparison.Ordinal);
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
