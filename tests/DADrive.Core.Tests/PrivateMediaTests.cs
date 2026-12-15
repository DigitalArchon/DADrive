// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

public sealed class PrivateMediaTests : HostileServerTestsBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Exif_offsets_and_endianness_are_checked(bool big)
    {
        var data = PhotosTests.Jpeg("2024:07:26 14:31:03", "-03:00", bigEndian: big);
        Assert.Contains("2024:07:26", PhotoCaptureTime.Describe(data));
        Assert.Contains("-03:00", PhotoCaptureTime.Describe(data));
        for (var n = 0; n < Math.Min(130, data.Length); ++n)
            Assert.NotEmpty(PhotoCaptureTime.Describe(data.AsSpan(0, n)));
    }

    [Fact]
    public async Task Exif_and_duplicate_verification_read_checked_originals()
    {
        await using var service = await Drive.StartServiceAsync();
        await service.UpdateSettingsAsync(service.GetState().Settings with { SealedCache = true }, Ct);
        var first = Drive.Folder.Combine("first.jpg");
        var second = Drive.Folder.Combine("second.jpg");
        await ProtonDriveHarness.WriteOldAsync(first, PhotosTests.Jpeg("2024:07:26 14:31:03"));
        await ProtonDriveHarness.WriteOldAsync(second, PhotosTests.Jpeg("2024:07:27 14:31:03"));
        var transfer = service.StartImportPhotos([first, second], null);
        await Drive.WaitUntilAsync(() => service.GetState().Transfers.Single(i => i.Id == transfer).Status == ActivityStatus.Done, "two photos");
        var items = await service.ListDriveAsync(PhotosIds.Timeline, Ct);
        var id = items.Single(i => i.Name == "first.jpg").Id;
        Assert.Contains("2024:07:26", await service.ReadExifAsync(id, Ct));
        Assert.Contains("2024:07:26", await service.ReadExifAsync(id, Ct));

        // The originals compared, as a transfer of its own: these two differ; one of them twice is refused.
        var comparing = service.StartComparePhotos([.. items.Select(i => i.Id)]);
        await Drive.WaitUntilAsync(() => service.GetState().Transfers.Single(t => t.Id == comparing).Status is ActivityStatus.Done or ActivityStatus.Failed, "the originals compared");
        var compared = service.GetState().Transfers.Single(t => t.Id == comparing);
        Assert.Equal((ActivityStatus.Done, DADriveService.OriginalsDiffer, TransferDirection.Other), (compared.Status, compared.Outcome, compared.Direction));
        Assert.Throws<ServiceException>(() => service.StartComparePhotos([id, id]));
        const string password = "on this computer";
        await service.PrivatePhotosAsync(new("create", password), Ct);
        var saved = await service.PrivatePhotosAsync(new("save", password, id, "Summer"), Ct);
        var local = Assert.Single(saved.Photos);
        Assert.Equal("first.jpg", local.Name);
        Assert.Contains("passphrase is incorrect", (await Assert.ThrowsAsync<ServiceException>(() => service.PrivatePhotosAsync(new("open", "a different password"), Ct))).Message, StringComparison.Ordinal);

        // After a passphrase that did not match, none is tried at once, the right one included.
        Assert.Equal("Wait a moment before trying again.", (await Assert.ThrowsAsync<ServiceException>(() => service.PrivatePhotosAsync(new("open", password), Ct))).Message);
        service.AlbumRetryAfter = TimeSpan.Zero;
        Assert.Contains("already in that private album", (await Assert.ThrowsAsync<ServiceException>(() => service.PrivatePhotosAsync(new("save", password, id, "Summer"), Ct))).Message, StringComparison.Ordinal);

        // That refused save left none of its parts behind: only the one photo's, and the catalog.
        var parts = Directory.GetFiles(Drive.Paths.VaultDirectory, "private-photo-*");
        Assert.Equal(3, parts.Length);
        var offline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Drive.Proton.HoldAnswer = _ => offline.Task;
        try
        {
            var preview = await service.PrivatePhotosAsync(new("preview", password, local.Id), Ct);
            Assert.Contains("2024:07:26", preview.Exif);
            var export = Drive.Folder.Combine("out.jpg");
            await service.PrivatePhotosAsync(new("export", password, local.Id, Path: export), Ct);
            Assert.Equal(await File.ReadAllBytesAsync(first, Ct), await File.ReadAllBytesAsync(export, Ct));
            await Assert.ThrowsAnyAsync<IOException>(() => service.PrivatePhotosAsync(new("export", password, local.Id, Path: export), Ct));
            Assert.Empty((await service.PrivatePhotosAsync(new("remove", password, local.Id), Ct)).Photos);
        }
        finally { Drive.Proton.HoldAnswer = null; offline.TrySetResult(); }
        Assert.Equal(2, (await service.ListDriveAsync(PhotosIds.Timeline, Ct)).Count);
    }
}
