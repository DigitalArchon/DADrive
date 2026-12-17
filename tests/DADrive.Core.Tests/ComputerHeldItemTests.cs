// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// An item held in a Computer's sync folder is read again through the Computer's own share: Proton reads an item only
/// through the share it is in (the stand-in too), and after a restart what is known here of a Computer is its sync
/// folders' tops. Read through My files' share, a held file deeper in was answered "not there" and never synced, accepted
/// or not (showstopper review of 17 December, item 3).
/// </summary>
public sealed class ComputerHeldItemTests : HostileServerTestsBase
{
    [Fact]
    public async Task A_held_file_deep_in_a_Computer_folder_syncs_once_accepted_after_a_restart()
    {
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        string nested;
        await using (var service = await Drive.StartServiceAsync())
        {
            var device = await service.RegisterComputerAsync("Desk", Ct);
            var remote = await service.CreateDriveFolderAsync(device, "Projects", Ct);
            Directory.CreateDirectory(Path.Combine(local, "nested"));
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "nested", "entry.txt"), "hello");
            await service.AddFolderAsync(local, remote, "Projects", Ct);
            await Drive.WaitUntilAsync(async () => service.GetState().Status == OverallStatus.UpToDate
                && (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "nested"), "the Computer's folder synced");
            nested = (await service.DriveItemOfPathAsync(Path.Combine(local, "nested", "entry.txt"), Ct)).FolderId;
        }

        await using var resumed = await Drive.StartServiceAsync(signIn: false);
        await Drive.WaitUntilAsync(() => resumed.GetState().Status == OverallStatus.UpToDate, "up to date after the restart");

        // Signed "by you", with a key of yours this account no longer has: held, and the user may take it as it is.
        using var oldKey = ServerCrypto.NewKey(FakeProton.Email);
        var content = RandomNumberGenerator.GetBytes(3000);
        var file = ServerCrypto.PlantFile(Server, nested, "Old invoice.pdf", content, oldKey, FakeProton.Email);
        var copy = Path.Combine(local, "nested", "Old invoice.pdf");
        await Drive.WaitUntilAsync(() => resumed.GetState().HeldDriveItems?.Any(i => i.Id == file.Id && i.CanAccept) == true, "the file held");
        Assert.False(File.Exists(copy));

        resumed.AcceptHeldDriveItem(file.Id);
        await Drive.WaitUntilAsync(
            async () => File.Exists(copy) && (await File.ReadAllBytesAsync(copy, Ct)).AsSpan().SequenceEqual(content) && resumed.GetState().HeldDriveItems is not { Count: > 0 },
            "the accepted file downloaded");
        Assert.Empty(Drive.Proton.Unexpected);
    }
}
