// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Security.Cryptography;
using DADrive.Ipc;
using DADrive.Sync.Safety;
using Proton.Drive.Sdk.Sync.Shared.FileSystem;

namespace DADrive.Core.Tests;

public sealed class SyncControlsTests : HostileServerTestsBase
{
    [Fact]
    public async Task Initial_and_new_items_match_the_same_rules_on_both_sides()
    {
        await using var service = await Drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        await service.CreateDriveFolderAsync(remote, "cache", Ct);
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "omit.log"), "private");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "keep.txt"), "keep");
        var added = await service.AddFolderAsync(local, remote, "Sync", Ct, exclusions: "cache/\n*.log\n/drafts/");
        Assert.Equal("cache/\n*.log\n/drafts/", added.Exclusions);
        await Drive.WaitUntilAsync(async () => service.GetState().Status == OverallStatus.UpToDate &&
            (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "keep.txt"), "the included file");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "later.log"), "private");
        await service.CreateDriveFolderAsync(remote, "drafts", Ct);
        await service.CreateDriveFolderAsync(remote, "welcome", Ct);
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate &&
            Directory.Exists(Path.Combine(local, "welcome")), "another remote change");
        Assert.DoesNotContain(await service.ListDriveAsync(remote, Ct), item => item.Name.EndsWith(".log", StringComparison.Ordinal));
        Assert.False(Directory.Exists(Path.Combine(local, "cache")));
        Assert.False(Directory.Exists(Path.Combine(local, "drafts")));
        Assert.True(File.Exists(Path.Combine(local, "omit.log")));
    }

    [Fact]
    public async Task Removing_a_parent_cannot_take_a_remote_excluded_directory_with_it()
    {
        await using var service = await Drive.StartServiceAsync();
        var parent = await service.CreateDriveFolderAsync(service.DriveRoot(), "Parent", Ct);
        var nested = await service.CreateDriveFolderAsync(parent, "nested", Ct);
        var excluded = await service.CreateDriveFolderAsync(nested, "excluded", Ct);
        await using var device = await Drive.SignInAsync();
        var guarded = new GuardedRemoteFileSystemClientFactory(device.FileSystemClients, service.Gate, 1)
            { Exclude = FolderRules.Compile("excluded/") };
        var client = guarded.CreateClient(new FileSystemClientParameters(device.VolumeId, device.ShareId));
        var target = await client.GetInfoAsync(NodeInfo<string>.Directory().WithId(parent), Ct);
        var failure = await Assert.ThrowsAnyAsync<FileSystemClientException>(() => client.DeleteAsync(target, Ct));
        Assert.Contains("excluded", failure.Message);
        Assert.Equal(excluded, Assert.Single(await service.ListDriveAsync(nested, Ct)).Id);
    }

    [Fact]
    public void Patterns_are_case_sensitive_and_cannot_traverse()
    {
        Assert.Throws<ServiceException>(() => FolderRules.Normalize("../bad"));
        var exclude = FolderRules.Compile("/drafts/\n*.log\nt?st")!;
        Assert.True(exclude("drafts", true, true));
        Assert.False(exclude("drafts", false, true));
        Assert.False(exclude("drafts", true, false));
        Assert.True(exclude("test", false, false));
        Assert.False(exclude("x.LOG", false, false));
    }

    [Fact]
    public async Task Storage_limits_pace_actual_SDK_uploads_and_downloads()
    {
        await using var service = await Drive.StartServiceAsync();
        var root = service.DriveRoot()!;
        var data = RandomNumberGenerator.GetBytes(1024 * 1024);
        var path = Drive.Folder.Combine("source.bin");
        await ProtonDriveHarness.WriteOldAsync(path, data);
        await service.UpdateSettingsAsync(service.GetState().Settings with { UploadKiB = 768, DownloadKiB = 768 }, Ct);
        async Task Timed(Func<int> start)
        {
            var clock = Stopwatch.StartNew();
            var id = start();
            TransferInfo Line() => service.GetState().Transfers.Single(t => t.Id == id);
            await Drive.WaitUntilAsync(() => Line().Status is ActivityStatus.Done or ActivityStatus.Failed, "the transfer");
            Assert.True(Line().Status == ActivityStatus.Done, Line().Error);
            Assert.True(clock.Elapsed.TotalSeconds > 1, $"Completed too soon ({clock.Elapsed})");
        }
        await Timed(() => service.StartUpload(path, root));
        var item = Assert.Single(await service.ListDriveAsync(root, Ct));
        await Timed(() => service.StartDownload(item.Id, "copy.bin", Drive.Folder.Path));
        Assert.Equal(data, await File.ReadAllBytesAsync(Drive.Folder.Combine("copy.bin"), Ct));
    }
}
