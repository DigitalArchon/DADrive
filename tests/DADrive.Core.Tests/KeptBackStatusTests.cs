// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Review of 01a6a8d, finding 4: a synced file being written on is kept back from the engine until it has been left
/// alone (and compared with what it held), and the engine's own counts know nothing of it: it went idle, and the folder
/// said "Up to date" for as long as the file was written, up to ten minutes. An archive's update then ended, and was
/// dated, without the change. A change kept back is a change not yet synced.
/// </summary>
public sealed class KeptBackStatusTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task A_folder_with_a_change_kept_back_from_the_engine_is_not_said_to_be_up_to_date()
    {
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        var notes = Path.Combine(local, "notes.txt");
        await ProtonDriveHarness.WriteOldAsync(notes, "first");
        var folderId = (await service.AddFolderAsync(local, remote, "Sync", Ct)).Id;
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        var engine = service.EngineOf(folderId)!;

        // Written on again and again, as a program saving often: each write keeps it back a while longer.
        using var stop = new CancellationTokenSource();
        var writing = Task.Run(async () =>
        {
            for (var i = 0; !stop.IsCancellationRequested; i++)
            {
                await File.WriteAllTextAsync(notes, $"written {i} times", CancellationToken.None);
                await Task.Delay(150, CancellationToken.None);
            }
        }, CancellationToken.None);

        try
        {
            await _drive.WaitUntilAsync(() => engine.HoldsChangesBack, "the write kept back from the engine");

            // While it is kept back, the folder is not up to date, however idle the engine is.
            for (var look = 0; look < 10 && engine.HoldsChangesBack; look++)
            {
                Assert.NotEqual(FolderStatus.UpToDate, service.GetState().Folders.Single().Status);
                await Task.Delay(100, Ct);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await writing;
        }

        // Left alone, it goes up, and then the folder is up to date.
        var last = await File.ReadAllTextAsync(notes, Ct);
        await _drive.WaitUntilAsync(
            async () => service.GetState().Status == OverallStatus.UpToDate && (await service.ListDriveAsync(remote, Ct)).Single().Size == last.Length,
            "the last write synced");
    }
}
