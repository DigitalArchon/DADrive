// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

public sealed class MovedExclusionTests : HostileServerTestsBase
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Moving_a_parent_syncs_newly_included_children_and_keeps_both_copies_of_newly_excluded_ones(bool locally, bool move)
    {
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        var before = Path.Combine(local, "before");
        var destination = move ? "group/before" : "after";
        var after = Path.Combine(local, destination);
        var rules = $"/before/sub/notes.txt\n/{destination}/sub/keep.txt\n/{destination}/private/";
        string sub;
        string original;
        string nested;
        await using (var service = await Drive.StartServiceAsync())
        {
            var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
            var parent = await service.CreateDriveFolderAsync(remote, "before", Ct);
            var group = await service.CreateDriveFolderAsync(remote, "group", Ct);
            sub = await service.CreateDriveFolderAsync(parent, "sub", Ct);
            nested = await service.CreateDriveFolderAsync(parent, "private", Ct);
            await UploadAsync(service, sub, "keep.txt", "original");
            await UploadAsync(service, nested, "child.txt", "also kept");
            original = Assert.Single(await service.ListDriveAsync(sub, Ct)).Id;
            if (locally)
            {
                Directory.CreateDirectory(Path.Combine(before, "sub"));
                await ProtonDriveHarness.WriteOldAsync(Path.Combine(before, "sub", "notes.txt"), "newly included");
            }
            else
            {
                await UploadAsync(service, sub, "notes.txt", "newly included");
            }

            await service.AddFolderAsync(local, remote, "Sync", Ct, exclusions: rules);
            bool Idle() => service.GetState().Status == OverallStatus.UpToDate;
            await Drive.WaitUntilAsync(() => Idle() && Directory.Exists(Path.Combine(local, "group")) &&
                File.Exists(Path.Combine(before, "sub", "keep.txt")) && File.Exists(Path.Combine(before, "private", "child.txt")), "initial sync");
            Assert.Null(service.GetState().Folders.Single().MovedExclusion);
            Assert.Equal(locally, File.Exists(Path.Combine(before, "sub", "notes.txt")));
            Assert.Equal(!locally, (await service.ListDriveAsync(sub, Ct)).Any(i => i.Name == "notes.txt"));

            if (locally) Directory.Move(before, after);
            else if (move) await service.MoveDriveItemAsync(parent, group, Ct, isFolder: true);
            else await service.RenameDriveItemAsync(parent, "after", Ct);

            await Drive.WaitUntilAsync(async () => Idle() && Directory.Exists(after) &&
                (await service.ListDriveAsync(move ? group : remote, Ct)).Any(i => i.Id == parent && i.Name == Path.GetFileName(after)),
                "parent moved on both sides");
            var notice = Assert.IsType<MovedExclusionInfo>(service.GetState().Folders.Single().MovedExclusion);
            Assert.Contains(notice.Example, new[] { destination + "/sub/keep.txt", destination + "/private" });
            Assert.Equal("newly included", await File.ReadAllTextAsync(Path.Combine(after, "sub", "notes.txt"), Ct));
            Assert.Contains(await service.ListDriveAsync(sub, Ct), item => item.Name == "notes.txt");
            Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(after, "sub", "keep.txt"), Ct));
            Assert.Equal("also kept", await File.ReadAllTextAsync(Path.Combine(after, "private", "child.txt"), Ct));
            Assert.Equal(ItemState.NotSynced, (await service.ItemStatesAsync(Path.Combine(after, "sub"), Ct)).Items["keep.txt"].State);

            // A later edit to an excluded file stays local while an included sibling keeps syncing.
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(after, "sub", "keep.txt"), "edited after exclusion");
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(after, "sub", "later.txt"), "still synced");
            await Drive.WaitUntilAsync(async () => Idle() && (await service.ListDriveAsync(sub, Ct)).Any(i => i.Name == "later.txt"), "next edit");
            Assert.Equal(notice, service.GetState().Folders.Single().MovedExclusion);
        }

        await using var resumed = await Drive.StartServiceAsync(signIn: false);
        await Drive.WaitUntilAsync(() => resumed.GetState().Status == OverallStatus.UpToDate, "up to date after restart");
        Assert.Null(resumed.GetState().Folders.Single().MovedExclusion);
        Assert.Equal("edited after exclusion", await File.ReadAllTextAsync(Path.Combine(after, "sub", "keep.txt"), Ct));
        var kept = Assert.Single(await resumed.ListDriveAsync(sub, Ct), item => item.Name == "keep.txt");
        Assert.Equal(original, kept.Id);
        Assert.Equal("original".Length, kept.Size);
        Assert.Equal("child.txt", Assert.Single(await resumed.ListDriveAsync(nested, Ct)).Name);
        Assert.Empty(await TrashListing.ReadAsync(resumed, Ct));
        Assert.Empty(Drive.Proton.Unexpected);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_parent_rename_and_an_edit_on_the_other_side_keep_both_versions(bool locally)
    {
        await using var service = await Drive.StartServiceAsync();
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        var before = Path.Combine(local, "before");
        var after = Path.Combine(local, "after", "keep.txt");
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var parent = await service.CreateDriveFolderAsync(remote, "before", Ct);
        await UploadAsync(service, parent, "keep.txt", "original");
        var original = Assert.Single(await service.ListDriveAsync(parent, Ct));
        var folder = await service.AddFolderAsync(local, remote, "Sync", Ct, exclusions: "/after/keep.txt");
        bool Idle() => service.GetState().Status == OverallStatus.UpToDate;
        await Drive.WaitUntilAsync(() => Idle() && File.Exists(Path.Combine(before, "keep.txt")), "initial sync");
        await service.SetFolderPausedAsync(folder.Id, true, Ct);
        if (locally)
        {
            Directory.Move(before, Path.GetDirectoryName(after)!);
            await using var web = await Drive.SignInAsync();
            var source = Drive.Folder.Combine("edit.txt");
            await ProtonDriveHarness.WriteOldAsync(source, "edited on Drive");
            await web.Browser.UploadNewVersionAsync(original.Id, source, null, Ct);
        }
        else
        {
            await service.RenameDriveItemAsync(parent, "after", Ct);
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(before, "keep.txt"), "edited here");
        }

        await service.SetFolderPausedAsync(folder.Id, false, Ct);
        await Drive.WaitUntilAsync(async () => Idle() && File.Exists(after) &&
            (await service.ListDriveAsync(remote, Ct)).Any(i => i.Id == parent && i.Name == "after"), "parent renamed");
        Assert.Equal(locally ? "original" : "edited here", await File.ReadAllTextAsync(after, Ct));
        var kept = Assert.Single(await service.ListDriveAsync(parent, Ct));
        Assert.Equal(original.Id, kept.Id);
        Assert.Equal((locally ? "edited on Drive" : "original").Length, kept.Size);
        Assert.Equal("after/keep.txt", service.GetState().Folders.Single().MovedExclusion?.Example);
        Assert.Empty(await TrashListing.ReadAsync(service, Ct));
    }

    private async Task UploadAsync(DADriveService service, string folder, string name, string text)
    {
        var source = Drive.Folder.Combine(name);
        await ProtonDriveHarness.WriteOldAsync(source, text);
        var transfer = service.StartUpload(source, folder);
        await Drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == transfer && t.Status == ActivityStatus.Done), "file uploaded");
    }
}
