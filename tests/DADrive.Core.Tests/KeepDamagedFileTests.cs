// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// "Keep this version" of a file found damaged: the hold is lifted only once the file has its new time, which is what
/// sends it up. Review of 2e7d00a, finding 6: a file moved or renamed since was not given its new time, and the hold was
/// lifted all the same, so the damaged file stayed as it was, not held and not going up, with nothing to say so.
/// </summary>
public sealed class KeepDamagedFileTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new()
    {
        Options = options => options with { ContentRecordsSaveDelay = TimeSpan.FromMilliseconds(100) },
        Integrity = new()
        {
            StartDelay = TimeSpan.Zero,
            Interval = TimeSpan.FromMilliseconds(500),
            Recheck = TimeSpan.FromMilliseconds(100),
            BytesPerSecond = 0,
            OnBattery = () => false,
        },
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task A_damaged_file_moved_away_is_not_kept_and_stays_held_until_it_is_back()
    {
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        var thesis = Path.Combine(local, "Thesis.odt");
        await ProtonDriveHarness.WriteOldAsync(thesis, RandomNumberGenerator.GetBytes(300_000));
        var folderId = (await service.AddFolderAsync(local, remote, "Sync", Ct)).Id;
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == 1, "the file uploaded");
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        // Damaged as rot does it: a byte changed, the time put back.
        var time = File.GetLastWriteTimeUtc(thesis);
        using (var file = new FileStream(thesis, FileMode.Open, FileAccess.ReadWrite))
        {
            file.Position = 1_000;
            var flipped = (byte)~file.ReadByte();
            file.Position = 1_000;
            file.WriteByte(flipped);
            file.Flush();
            File.SetLastWriteTimeUtc(file.SafeFileHandle, time);
        }

        File.SetLastWriteTimeUtc(thesis, time);
        await _drive.WaitUntilAsync(() => service.GetState().DamagedFiles?.Any(d => d.Path == thesis) == true, "the damage reported");

        // Moved away while the folder is paused, so nothing else follows it there.
        await service.SetFolderPausedAsync(folderId, true, Ct);
        var away = Path.Combine(local, "Thesis (moved).odt");
        File.Move(thesis, away);

        var refused = await Assert.ThrowsAsync<ServiceException>(() => service.KeepDamagedFileAsync(folderId, thesis, Ct));
        Assert.Contains("left held", refused.Message, StringComparison.Ordinal);
        Assert.Contains(service.GetState().DamagedFiles ?? [], d => d.Path == thesis);
        Assert.Equal(time, File.GetLastWriteTimeUtc(away));

        // Back where it was found, it is kept: its new time sends it up.
        File.Move(away, thesis);
        await service.KeepDamagedFileAsync(folderId, thesis, Ct);
        Assert.Empty(service.GetState().DamagedFiles ?? []);
        Assert.True(File.GetLastWriteTimeUtc(thesis) > time);
    }
}
