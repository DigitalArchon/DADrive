// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;

namespace DADrive.Core;

public sealed partial class DADriveService
{
    private string? ComputerRoot(string id) => (Browser() as ProtonDriveBrowser)?.ComputerRoot(id);
    private string? ComputerShare(string id) => (Browser() as ProtonDriveBrowser)?.ComputerShare(id);

    public Task<string> RegisterComputerAsync(string name, CancellationToken token)
    {
        ThrowIfBadName(name);
        ThrowIfHeaderName(name);
        ThrowIfClockHeld();
        return Changing(b => b is ProtonDriveBrowser proton ? proton.RegisterAsync(name, token)
            : throw new ServiceException("Computers needs a Proton Drive account."), token);
    }
}
