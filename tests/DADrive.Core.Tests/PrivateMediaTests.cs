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
        Assert.False(await service.ComparePhotosAsync(items.Select(i => i.Id).ToArray(), Ct));
    }
}
