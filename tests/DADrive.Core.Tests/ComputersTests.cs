// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

public sealed class ComputersTests : HostileServerTestsBase
{
    [Fact]
    public async Task Linux_device_has_its_own_root_and_sync_folder()
    {
        string remote;
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        await using (var service = await Drive.StartServiceAsync())
        {
            Assert.Empty(await service.ListDriveAsync(Methods.Computers, Ct));
            var device = await service.RegisterComputerAsync("Desk", Ct);
            var pc = Assert.Single(await service.ListDriveAsync(Methods.Computers, Ct));
            Assert.Equal("Desk", pc.Name);
            Assert.Equal(device, pc.Id);
            remote = await service.CreateDriveFolderAsync(device, "Projects", Ct);
            Assert.Equal(remote, Assert.Single(await service.ListDriveAsync(device, Ct)).Id);
            Assert.Empty(await service.ListDriveAsync(service.DriveRoot(), Ct));
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "example.txt"), "hello");
            await service.AddFolderAsync(local, remote, "Projects", Ct);
            await Drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "example.txt"), "a file on the device");
        }
        await using var resumed = await Drive.StartServiceAsync(signIn: false);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "resumed.txt"), "after restart");
        await Drive.WaitUntilAsync(async () => (await resumed.ListDriveAsync(remote, Ct)).Any(i => i.Name == "resumed.txt"), "device sync after restart");
        Assert.Empty(Drive.Proton.Unexpected);
    }
}
