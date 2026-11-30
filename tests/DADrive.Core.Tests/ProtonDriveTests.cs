// SPDX-License-Identifier: GPL-3.0-or-later

using System.Security.Cryptography;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// DA Drive on a stand-in Drive with real cryptography, through Proton's own client code (both its Windows sync
/// client and its SDK). The account is new, so the client makes the volume with keys of its own, and everything
/// after that is kept exactly as the client sent it. This is the ground the attack tests stand on.
/// </summary>
public sealed class ProtonDriveTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task A_file_uploaded_through_Protons_SDK_comes_back_exactly_as_it_was()
    {
        await using var backend = await _drive.SignInAsync();
        var browser = backend.Browser;
        Assert.True(_drive.Proton.Drive.HasVolume);
        Assert.Empty(await browser.ListAsync(backend.RootFolderId, Ct));

        var folder = await browser.CreateFolderAsync(backend.RootFolderId, "Documents ü", Ct);
        Assert.Equal("Documents ü", Assert.Single(await browser.ListAsync(backend.RootFolderId, Ct)).Name);

        // More than two of Proton's 4 MiB blocks.
        var original = RandomNumberGenerator.GetBytes((9 * 1024 * 1024) + 123);
        var source = _drive.Folder.Combine("Tax return 2025.bin");
        await File.WriteAllBytesAsync(source, original, Ct);
        await browser.UploadAsync(source, folder, null, Ct);

        var item = Assert.Single(await browser.ListAsync(folder, Ct));
        Assert.Equal("Tax return 2025.bin", item.Name);
        Assert.Equal(original.Length, item.Size);
        Assert.Equal(3, _drive.Proton.Drive.Find(item.Id)!.Active!.Blocks.Count);

        var copy = _drive.Folder.Combine("copy.bin");
        await browser.DownloadAsync(item.Id, copy, null, Ct);
        Assert.Equal(original, await File.ReadAllBytesAsync(copy, Ct));

        // Nothing the client asked for was missing from the stand-in, and the server never saw a name.
        Assert.Empty(_drive.Proton.Unexpected);
        Assert.DoesNotContain(_drive.Proton.Requests, r => r.Body?.Contains("Tax return", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task A_sync_folder_goes_both_ways_through_Protons_engine()
    {
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);

        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "from here.txt"), "made here");
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "from here.txt"), "the local file uploaded");

        // Added on the Drive, as from another device: it reaches the folder through the change feed.
        var elsewhere = _drive.Folder.Combine("from there.txt");
        await ProtonDriveHarness.WriteOldAsync(elsewhere, "made elsewhere");
        service.StartUpload(elsewhere, remote);
        await _drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "from there.txt")), "the Drive's file downloaded");
        Assert.Equal("made elsewhere", await File.ReadAllTextAsync(Path.Combine(local, "from there.txt"), Ct));

        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        Assert.Empty(_drive.Proton.Unexpected);
    }

    [Fact]
    public async Task A_drive_folder_inside_or_around_a_synced_one_is_refused()
    {
        await using var service = await _drive.StartServiceAsync();
        var root = service.DriveRoot();
        var docs = await service.CreateDriveFolderAsync(root, "Docs", TestContext.Current.CancellationToken);
        var inside = await service.CreateDriveFolderAsync(docs, "Inside", TestContext.Current.CancellationToken);
        var beside = await service.CreateDriveFolderAsync(root, "Beside", TestContext.Current.CancellationToken);
        await service.AddFolderAsync(Directory.CreateDirectory(_drive.Folder.Combine("docs here")).FullName, docs, "Docs", TestContext.Current.CancellationToken);

        async Task<string> Refusal(string remote) => (await Assert.ThrowsAsync<ServiceException>(() =>
            service.AddFolderAsync(Directory.CreateDirectory(_drive.Folder.Combine("another")).FullName, remote, "x", TestContext.Current.CancellationToken))).Message;

        Assert.Contains("inside one that is already synced", await Refusal(inside));
        Assert.Contains("holds one that is already synced", await Refusal(root));

        // A folder beside it is fine.
        await service.AddFolderAsync(Directory.CreateDirectory(_drive.Folder.Combine("beside here")).FullName, beside, "Beside", TestContext.Current.CancellationToken);
        Assert.Equal(2, service.GetState().Folders.Count);
    }
}
