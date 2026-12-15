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

    /// <summary>
    /// The rules are written as a .gitignore is, and read as git reads one (the owner's word, 15 December: a format people
    /// know). A rule with a slash at its beginning or in its middle is a path from the folder's top; any other matches a
    /// name at any depth; one that ends in a slash is for folders; "!" takes back; the last rule that matches decides.
    /// </summary>
    [Theory]
    [InlineData("*.log", "app.log", false, true)]
    [InlineData("*.log", "deep/down/app.log", false, true)]
    [InlineData("*.log", "x.LOG", false, false)]
    [InlineData("t?st", "test", false, true)]
    [InlineData("t?st", "tst", false, false)]
    [InlineData("[ab]*.txt", "a1.txt", false, true)]
    [InlineData("[ab]*.txt", "c1.txt", false, false)]
    [InlineData("[!ab]*.txt", "c1.txt", false, true)]
    [InlineData("[0-9].txt", "7.txt", false, true)]
    [InlineData("build/", "build", true, true)]
    [InlineData("build/", "build", false, false)]
    [InlineData("build/", "src/build", true, true)]
    [InlineData("/drafts/", "drafts", true, true)]
    [InlineData("/drafts/", "old/drafts", true, false)]
    [InlineData("/notes.txt", "notes.txt", false, true)]
    [InlineData("/notes.txt", "sub/notes.txt", false, false)]
    [InlineData("docs/*.pdf", "docs/a.pdf", false, true)]
    [InlineData("docs/*.pdf", "docs/sub/a.pdf", false, false)]
    [InlineData("docs/*.pdf", "other/docs/a.pdf", false, false)]
    [InlineData("**/cache", "cache", true, true)]
    [InlineData("**/cache", "a/b/cache", true, true)]
    [InlineData("a/**/z", "a/z", true, true)]
    [InlineData("a/**/z", "a/b/c/z", true, true)]
    [InlineData("a/**", "a/b/c", false, true)]
    [InlineData("a/**", "a", true, false)]
    [InlineData("\\#keep", "#keep", false, true)]
    [InlineData("\\!important", "!important", false, true)]
    public void Rules_match_as_a_gitignore_does(string rule, string path, bool isFolder, bool leftOut)
    {
        var rules = FolderRules.Parse(rule)!;
        Assert.Equal(leftOut, rules.Of(path, isFolder) is not null);
    }

    [Fact]
    public void The_last_rule_that_matches_decides_and_comments_and_blank_lines_say_nothing()
    {
        var rules = FolderRules.Parse("# what is left out\n\n*.log\n!keep.log\n/build/\n")!;
        Assert.Equal("*.log", rules.Of("app.log", false));
        Assert.Null(rules.Of("keep.log", false));
        Assert.Null(rules.Of("sub/keep.log", false));

        // What is in a folder that is left out is left out with it, whatever a later rule says, as in git.
        Assert.Equal("/build/", rules.Excluding("build/keep.log", false));
        Assert.Equal("/build/", rules.Excluding("build/out/x", false));
        Assert.Null(rules.Excluding("src/build.txt", false));

        // Kept as written; nothing but comments and blank lines is no rules at all.
        Assert.Equal("# what is left out\n*.log\n!keep.log\n/build/", FolderRules.Normalize("# what is left out\n\n*.log\n!keep.log\n/build/\n"));
        Assert.Null(FolderRules.Normalize("# nothing\n\n"));
        Assert.Null(FolderRules.Parse("# nothing"));
    }

    [Theory]
    [InlineData("../bad")]
    [InlineData("a/../b")]
    [InlineData("./a")]
    [InlineData("a//b")]
    [InlineData("/")]
    [InlineData("!")]
    public void A_rule_that_is_no_pattern_is_refused_with_the_line_named(string rule)
    {
        var refused = Assert.Throws<ServiceException>(() => FolderRules.Normalize(rule));
        Assert.Contains(rule, refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Too_many_rules_or_characters_are_refused()
    {
        Assert.Throws<ServiceException>(() => FolderRules.Normalize(string.Join('\n', Enumerable.Range(0, FolderRules.MostRules + 1).Select(i => $"f{i}"))));
        Assert.NotNull(FolderRules.Normalize(string.Join('\n', Enumerable.Range(0, FolderRules.MostRules).Select(i => $"f{i}")) + "\n# a comment"));
        Assert.Throws<ServiceException>(() => FolderRules.Normalize(new string('a', FolderRules.MostCharacters + 1)));
    }

    /// <summary>
    /// Review of 15 December: what the rules left out had no mark in the file manager, and the folder said "Up to date"
    /// with those files on this computer only. They are marked as not synced, with the rule that leaves them out; what
    /// is in a folder that is left out too.
    /// </summary>
    [Fact]
    public async Task What_the_rules_leave_out_is_marked_not_synced_with_the_rule()
    {
        await using var service = await Drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        Directory.CreateDirectory(Path.Combine(local, "build", "out"));
        Directory.CreateDirectory(Path.Combine(local, "src"));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "app.log"), "private");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "keep.log"), "kept");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "build", "out", "x.bin"), "built");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "src", "main.c"), "code");
        await service.AddFolderAsync(local, remote, "Sync", Ct, exclusions: "*.log\n!keep.log\n/build/");
        await Drive.WaitUntilAsync(async () => service.GetState().Status == OverallStatus.UpToDate && (await service.ListDriveAsync(remote, Ct)).Count == 2, "the included items");
        Assert.Equal(["keep.log", "src"], (await service.ListDriveAsync(remote, Ct)).Select(i => i.Name).Order(StringComparer.Ordinal));

        var top = await service.ItemStatesAsync(local, Ct);
        Assert.Equal((ItemState.NotSynced, "Not synced: this folder's rule \"*.log\" leaves it out."), (top.Items["app.log"].State, top.Items["app.log"].Why));
        Assert.Equal((ItemState.NotSynced, "Not synced: this folder's rule \"/build/\" leaves it out."), (top.Items["build"].State, top.Items["build"].Why));
        Assert.Equal(ItemState.Synced, top.Items["keep.log"].State);
        await Drive.WaitUntilAsync(async () => (await service.ItemStatesAsync(local, Ct)).Items["src"].State == ItemState.Synced, "the included folder marked synced");
        var inside = await service.ItemStatesAsync(Path.Combine(local, "build", "out"), Ct);
        Assert.Equal((ItemState.NotSynced, "Not synced: this folder's rule \"/build/\" leaves it out."), (inside.Items["x.bin"].State, inside.Items["x.bin"].Why));
        Assert.Empty(Drive.Proton.Unexpected);
    }

    /// <summary>
    /// A rule with a path is from the folder's top, on the Drive's side as here: a folder of that name deeper down syncs.
    /// </summary>
    [Fact]
    public async Task A_rule_with_a_path_leaves_out_only_that_place_on_both_sides()
    {
        await using var service = await Drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var deep = await service.CreateDriveFolderAsync(remote, "work", Ct);
        await service.CreateDriveFolderAsync(remote, "drafts", Ct);
        await service.CreateDriveFolderAsync(deep, "drafts", Ct);
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        Directory.CreateDirectory(Path.Combine(local, "notes", "drafts"));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "notes", "drafts", "idea.txt"), "idea");
        await service.AddFolderAsync(local, remote, "Sync", Ct, exclusions: "/drafts/\nnotes/drafts/");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate && Directory.Exists(Path.Combine(local, "work", "drafts")), "the deeper folder synced");
        Assert.False(Directory.Exists(Path.Combine(local, "drafts")));
        var notes = Assert.Single(await service.ListDriveAsync(remote, Ct), i => i.Name == "notes");
        Assert.Empty(await service.ListDriveAsync(notes.Id, Ct));
        Assert.Empty(Drive.Proton.Unexpected);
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
