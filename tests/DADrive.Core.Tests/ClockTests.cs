// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>Tests that set the time Proton's answers give: it is the clock of the whole process, so they run alone.</summary>
[CollectionDefinition(DisableParallelization = true)]
public sealed class ClockCollection;

[Collection(typeof(ClockCollection))]
public sealed class ClockTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        FakeProton.DateOffset = TimeSpan.Zero;
        DADriveService.ClockProbeInterval = TimeSpan.FromMinutes(1);
        _drive.Dispose();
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

        // Set right: syncing starts again by itself.
        FakeProton.DateOffset = TimeSpan.Zero;
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "while wrong.txt"), "the file uploaded once the clocks agree");
        Assert.DoesNotContain("clock", service.GetState().Problem ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(1, Files());
    }

    private int Files() => _drive.Proton.Drive.Nodes.Count(n => n.Type == FakeDrive.LinkType.File && n.State == FakeDrive.LinkState.Active);
}
