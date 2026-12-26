// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend.ProtonAccount;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

public sealed class PrivateMediaTests : HostileServerTestsBase
{
    [Fact]
    public async Task Reopening_after_an_interrupted_private_save_cleans_only_its_unpublished_parts()
    {
        await using var service = await Drive.StartServiceAsync();
        const string password = "on this computer";
        await service.PrivatePhotosAsync(new("create", password), Ct);
        var vault = await DADrive.Secrets.SecretVault.OpenAsync(Drive.Keyring, Drive.Paths.VaultDirectory,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Ct);
        var catalog = Assert.Single(Directory.GetFiles(Drive.Paths.VaultDirectory, "private-photo-*-catalog.bin"));
        var prefix = Path.GetFileName(catalog)[..^"catalog.bin".Length];
        var id = Guid.NewGuid();
        var part = $"{prefix}{id:N}-0";
        var other = $"{prefix}{Guid.NewGuid():N}-0";
        vault.Write(prefix + "pending", id.ToByteArray());
        vault.Write(part, [1]);
        vault.Write(other, [2]);

        await Assert.ThrowsAsync<ServiceException>(() => service.PrivatePhotosAsync(new("open", "another password"), Ct));
        Assert.NotNull(vault.Read(part));
        service.AlbumRetryAfter = TimeSpan.Zero;
        Assert.Empty((await service.PrivatePhotosAsync(new("open", password), Ct)).Photos);
        Assert.Null(vault.Read(part));
        Assert.Null(vault.Read(prefix + "pending"));
        Assert.NotNull(vault.Read(other));
    }

    [Fact]
    public async Task Clearing_the_cache_retires_pending_writes_even_if_enabled_again()
    {
        var vault = await DADrive.Secrets.SecretVault.OpenAsync(Drive.Keyring, Drive.Paths.VaultDirectory,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Ct);
        var once = false;
        var old = new SealedCache(vault, "account", "blocks", 1, () =>
        {
            if (!once)
            {
                once = true;
                SealedCache.Clear(vault);
            }
            return true;
        });
        old.Write("id", [1]);
        var fresh = new SealedCache(vault, "account", "blocks", 1);
        Assert.Null(fresh.Read("id", 1));
        fresh.Write("id", [2]);
        old.Write("id", [3]);
        Assert.Null(old.Read("id", 1));
        Assert.Equal(new byte[] { 2 }, fresh.Read("id", 1));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Private_saves_stop_when_cancelled_or_the_window_disappears(bool stop)
    {
        await using var service = await Drive.StartServiceAsync();
        var first = Drive.Folder.Combine("first.jpg");
        await ProtonDriveHarness.WriteOldAsync(first, PhotosTests.Jpeg("2024:07:26 14:31:03"));
        var transfer = service.StartImportPhotos([first], null);
        await Drive.WaitUntilAsync(() => service.GetState().Transfers.Single(i => i.Id == transfer).Status == ActivityStatus.Done, "one photo");
        var id = Assert.Single(await service.ListDriveAsync(PhotosIds.Timeline, Ct)).Id;
        const string password = "on this computer";
        await service.PrivatePhotosAsync(new("create", password), Ct);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Drive.Proton.HoldAnswer = request =>
        {
            if (!request.RequestUri!.AbsolutePath.StartsWith("/storage/blobs/", StringComparison.Ordinal)) return null;
            reading.TrySetResult();
            return release.Task;
        };
        try
        {
            if (!stop) service.PrivateSaveLease = TimeSpan.FromSeconds(2);
            var session = service.StartPrivateSave(new("save", password, id, "Summer"));
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            if (stop) Assert.Equal(ActivityStatus.Cancelled, service.PrivateSaveStatus(new(session, Stop: true)).Status);
            await Drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Status == ActivityStatus.Cancelled), "private transfer stopped");

            // Of private copies the activity list says nothing at all.
            Assert.DoesNotContain(service.GetState().Activity, line => line.Transfer is not null && line.Direction == TransferDirection.Other);
        }
        finally { Drive.Proton.HoldAnswer = null; release.TrySetResult(); }
        await Drive.WaitUntilAsync(async () =>
        {
            try { return (await service.PrivatePhotosAsync(new("open", password), Ct)).Photos.Length == 0; }
            catch (ServiceException ex) when (ex.Message.Contains("already running", StringComparison.Ordinal)) { return false; }
        }, "album released without publishing a partial copy");
        Assert.Single(Directory.GetFiles(Drive.Paths.VaultDirectory, "private-photo-*"));
    }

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
        var dispatcher = new RequestDispatcher(service, () => { });
        var save = new PrivatePhotoRequest("save", password, id, "Summer");
        var session = Protocol.FromNode<Guid>(await dispatcher.HandleAsync(Methods.StartPrivateSave, Protocol.ToNode(save), Ct));
        var request = new PrivateSaveRequest(session);
        Assert.Throws<ServiceException>(() => service.PrivateSaveStatus(new(Guid.NewGuid(), Stop: true)));
        await Drive.WaitUntilAsync(() => service.PrivateSaveStatus(request).Status is ActivityStatus.Done or ActivityStatus.Failed, "a private copy");
        var status = Protocol.FromNode<TransferInfo>(await dispatcher.HandleAsync(Methods.PrivateSaveStatus, Protocol.ToNode(request), Ct));
        Assert.NotNull(status);
        Assert.Equal(ActivityStatus.Done, status.Status);
        Assert.Equal(1, status.Progress);
        Assert.DoesNotContain("first.jpg", status.Name);
        Assert.DoesNotContain("Summer", status.Name);
        var saved = await service.PrivatePhotosAsync(new("open", password), Ct);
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
        // A crash after publication but before removing the pending marker must preserve the whole photo.
        var vault = await DADrive.Secrets.SecretVault.OpenAsync(Drive.Keyring, Drive.Paths.VaultDirectory,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Ct);
        var catalog = Assert.Single(parts, name => name.EndsWith("-catalog.bin", StringComparison.Ordinal));
        var pending = Path.GetFileName(catalog)[..^"catalog.bin".Length] + "pending";
        vault.Write(pending, Guid.ParseExact(local.Id, "N").ToByteArray());
        Assert.Equal(local.Id, Assert.Single((await service.PrivatePhotosAsync(new("open", password), Ct)).Photos).Id);
        Assert.Null(vault.Read(pending));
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
