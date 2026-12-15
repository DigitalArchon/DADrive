// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

public sealed class AppLockTests : HostileServerTestsBase
{
    [Fact]
    public async Task Locked_service_redacts_events_and_rejects_browsing_across_restarts()
    {
        const string password = "ten or more";
        await using (var service = await Drive.StartServiceAsync())
        {
            var ipc = new RequestDispatcher(service, () => { });
            await ipc.HandleAsync(Methods.EnableAppLock, Protocol.ToNode(password), Ct);
            Assert.True(service.GetState().HasAppLock);
            await ipc.HandleAsync(Methods.LockApp, null, Ct);
            Assert.True(service.GetState().AppLocked);
            Assert.Null(service.GetState().Account.Name);
            Assert.Empty(service.GetState().Folders);
            await Assert.ThrowsAsync<ServiceException>(() => ipc.HandleAsync(Methods.DriveRoot, null, Ct));
            await Assert.ThrowsAsync<ServiceException>(() => ipc.HandleAsync(Methods.UnlockApp, Protocol.ToNode("no access for me"), Ct));
            Assert.True(service.GetState().AppLocked);
        }

        await using var resumed = Drive.CreateService();
        await resumed.StartAsync(Ct);
        Assert.True(resumed.GetState().AppLocked);
        var next = new RequestDispatcher(resumed, () => { });
        await Assert.ThrowsAsync<ServiceException>(() => next.HandleAsync(Methods.DisableAppLock, Protocol.ToNode(password), Ct));
        await next.HandleAsync(Methods.UnlockApp, Protocol.ToNode(password), Ct);
        Assert.False(resumed.GetState().AppLocked);
        await Drive.WaitUntilAsync(() => resumed.GetState().Account.SignedIn, "resumed");
        await next.HandleAsync(Methods.DisableAppLock, Protocol.ToNode(password), Ct);
        Assert.False(resumed.GetState().HasAppLock);
    }
}
