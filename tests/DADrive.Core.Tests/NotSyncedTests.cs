// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// What a sync folder says of the items in it that are not synced. In a class of its own: the engine tries a failing
/// item again only every minute, so these wait on it, beside the other classes and not in line with their tests.
/// </summary>
public sealed class NotSyncedTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task A_file_this_computer_does_not_let_it_read_is_said_on_the_folder_until_it_can_be_synced()
    {
        Assert.SkipWhen(Environment.UserName == "root", "root reads every file");
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        Directory.CreateDirectory(Path.Combine(local, "Papers"));
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        // Seen on a real account: the activity list said "Failed", and the folder beside it "up to date" and no more.
        var path = Path.Combine(local, "Papers", "sealed.pdf");
        await File.WriteAllTextAsync(path, "copied from elsewhere, with nobody allowed to read it", Ct);
        File.SetUnixFileMode(path, UnixFileMode.None);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
        await _drive.WaitUntilAsync(
            () => service.GetState().Folders.Single().NotSynced == "An item here is not synced: Papers/sealed.pdf (this computer does not allow it to be read or changed). It is tried again every minute or so.",
            "the file that may not be read said on the folder");
        Assert.Contains(service.GetState().Activity, a => a.Name == "sealed.pdf" && a.Status == ActivityStatus.Failed);

        // Allowed, it goes up when the engine next tries it (within its minute: a change to the file does not bring
        // that forward), and there is nothing more to say.
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().NotSynced is null, "nothing left out");
        await _drive.WaitUntilAsync(
            async () => (await service.ListDriveAsync((await service.ListDriveAsync(remote, Ct)).Single().Id, Ct)).Any(f => f.Name == "sealed.pdf"),
            "the file on the Drive");
        Assert.Empty(_drive.Proton.Unexpected);
    }
}
