// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Configuration;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Live-readiness review of 16 December, finding 3: a sync folder with rules of what to leave out was kept in the list
/// of sync folders every version reads. The public beta, started again on the same profile (its login entry still named
/// it), read it there without the rules and uploaded what they left out. Such a folder is kept where no earlier version
/// reads: a list of its own, and its engine records where no earlier version tidies.
/// </summary>
public sealed class LaterFoldersTests : HostileServerTestsBase
{
    /// <summary>What an earlier version reads: the list of sync folders, of those with files on demand, of archives.</summary>
    private IEnumerable<SyncFolder> EarlierVersionSees() =>
        new[] { Drive.Paths.FoldersFile, Drive.Paths.OnDemandFoldersFile, Drive.Paths.ArchivesFile }
            .Where(File.Exists)
            .SelectMany(list => System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(list))!["Folders"]!.AsArray())
            .Select(folder => System.Text.Json.JsonSerializer.Deserialize<SyncFolder>(folder)!);

    /// <summary>Blocks sent to the stand-in's storage: what any upload sends.</summary>
    private int Uploads() => Drive.Proton.Requests.Count(r => r.Uri.AbsolutePath.StartsWith("/storage/blocks", StringComparison.Ordinal));

    private string EngineRecordsOf(int id) => Path.Combine(Drive.Paths.EngineStateDirectory, id.ToString(System.Globalization.CultureInfo.InvariantCulture));

    [Fact]
    public async Task A_folder_with_rules_is_kept_where_no_earlier_version_reads_and_syncs_by_them_after_a_restart()
    {
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "visible.txt"), "visible");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "private.log"), "do not send");
        string remote;
        int id;
        await using (var service = await Drive.StartServiceAsync())
        {
            remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
            id = (await service.AddFolderAsync(local, remote, "Sync", Ct, exclusions: "*.log")).Id;
            await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
            Assert.Equal(["visible.txt"], (await service.ListDriveAsync(remote, Ct)).Select(i => i.Name));
        }

        // Nowhere an earlier version reads; the next number stays where it does read, so that it never gives this one out.
        Assert.DoesNotContain(EarlierVersionSees(), f => f.Id == id || f.RemoteFolderId == remote);
        Assert.True(JsonFile.Read<SyncFolderList>(Drive.Paths.FoldersFile)!.NextId > id);
        Assert.Equal("*.log", Assert.Single(JsonFile.Read<SyncFolderList>(Drive.Paths.LaterFoldersFile)!.Folders).Exclusions);
        Assert.True(Directory.Exists(Drive.Paths.LaterEngineOf(id)));
        Assert.False(Directory.Exists(EngineRecordsOf(id)));

        // Started again: the same folder, with its rules, which still leave out what they did.
        await using (var service = await Drive.StartServiceAsync(signIn: false))
        {
            await Drive.WaitUntilAsync(() => service.GetState().Folders.Count == 1, "the folder back");
            var folder = Assert.Single(service.GetState().Folders);
            Assert.Equal((id, "*.log"), (folder.Id, folder.Exclusions));
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "later.txt"), "later");
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "later.log"), "still private");
            await Drive.WaitUntilAsync(
                async () => service.GetState().Status == OverallStatus.UpToDate && (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "later.txt"),
                "the new file up");
            Assert.Equal(["later.txt", "visible.txt"], (await service.ListDriveAsync(remote, Ct)).Select(i => i.Name).Order(StringComparer.Ordinal));
        }
    }

    /// <summary>
    /// A profile of a build before the list: the folder with rules in the list of sync folders, its records where every
    /// version keeps them. Both are moved, at the next start, and the folder syncs on from its records.
    /// </summary>
    [Fact]
    public async Task A_folder_with_rules_in_the_list_every_version_reads_is_moved_out_of_it_with_its_records()
    {
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "visible.txt"), "visible");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "private.log"), "do not send");
        string remote;
        int id;
        await using (var service = await Drive.StartServiceAsync())
        {
            remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
            id = (await service.AddFolderAsync(local, remote, "Sync", Ct, exclusions: "*.log")).Id;
            await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        }

        // As a build before the list left it.
        var later = JsonFile.Read<SyncFolderList>(Drive.Paths.LaterFoldersFile)!;
        var main = JsonFile.Read<SyncFolderList>(Drive.Paths.FoldersFile)!;
        JsonFile.Write(Drive.Paths.FoldersFile, main with { Folders = [.. main.Folders, .. later.Folders] });
        File.Delete(Drive.Paths.LaterFoldersFile);
        Directory.Move(Drive.Paths.LaterEngineOf(id), EngineRecordsOf(id));
        var uploads = Uploads();

        await using (var service = await Drive.StartServiceAsync(signIn: false))
        {
            await Drive.WaitUntilAsync(() => service.GetState().Folders.Count == 1, "the folder back");
            Assert.Equal((id, "*.log"), (Assert.Single(service.GetState().Folders).Id, Assert.Single(service.GetState().Folders).Exclusions));
            Assert.DoesNotContain(EarlierVersionSees(), f => f.Id == id);
            Assert.Equal(id, Assert.Single(JsonFile.Read<SyncFolderList>(Drive.Paths.LaterFoldersFile)!.Folders).Id);
            Assert.True(Directory.Exists(Drive.Paths.LaterEngineOf(id)));
            Assert.False(Directory.Exists(EngineRecordsOf(id)));

            // On from its records: up to date, nothing sent again, nothing left out sent.
            await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
            Assert.Equal(["visible.txt"], (await service.ListDriveAsync(remote, Ct)).Select(i => i.Name));
            Assert.Equal(uploads, Uploads());
        }
    }

    [Fact]
    public async Task An_unreadable_list_blocks_relinking_and_new_pairs_until_a_restart_reads_the_original_rules()
    {
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Work")).FullName;
        var other = Directory.CreateDirectory(Drive.Folder.Combine("New")).FullName;
        string remote;
        string next;
        await using (var first = await Drive.StartServiceAsync())
        {
            remote = await first.CreateDriveFolderAsync(first.DriveRoot()!, "Work", Ct);
            next = await first.CreateDriveFolderAsync(first.DriveRoot()!, "New", Ct);
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "private.log"), "private");
            await first.AddFolderAsync(local, remote, "Work", Ct, exclusions: "*.log");
            await Drive.WaitUntilAsync(() => first.GetState().Status == OverallStatus.UpToDate, "original ready");
        }

        var path = Drive.Paths.LaterFoldersFile;
        var original = File.GetUnixFileMode(path);
        var saved = File.ReadAllBytes(path);
        File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            await using var service = await Drive.StartServiceAsync(signIn: false);
            var warning = service.GetState().Problem;
            Assert.NotNull(warning);
            Assert.Empty(service.GetState().Folders);
            await Assert.ThrowsAsync<ServiceException>(() => service.AddFolderAsync(local, remote, "Work", Ct, exclusions: "*.log\nprivate.txt"));
            await Assert.ThrowsAsync<ServiceException>(() => service.AddFolderAsync(other, next, "New", Ct));
            await Assert.ThrowsAsync<ServiceException>(() => service.AddFolderAsync(other, next, "New", Ct, exclusions: "*.log"));
            await Assert.ThrowsAsync<ServiceException>(() => service.AddOnDemandFolderAsync(other, next, "New", Ct));
            await Assert.ThrowsAsync<ServiceException>(() => service.ArchiveFolderAsync(new ArchiveRequest(other, "Box", ArchiveEncryption.None), Ct));
            Assert.Empty(service.GetState().Folders);
            Assert.Equal(warning, service.GetState().Problem);
        }
        finally
        {
            File.SetUnixFileMode(path, original);
        }

        Assert.Equal(saved, File.ReadAllBytes(path));
        await using var resumed = await Drive.StartServiceAsync(signIn: false);
        Assert.Equal("*.log", Assert.Single(resumed.GetState().Folders).Exclusions);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "check.txt"), "check");
        await Drive.WaitUntilAsync(async () => resumed.GetState().Status == OverallStatus.UpToDate && (await resumed.ListDriveAsync(remote, Ct)).Any(i => i.Name == "check.txt"), "caught up again");
        Assert.DoesNotContain(await resumed.ListDriveAsync(remote, Ct), item => item.Name == "private.log");
        await resumed.AddFolderAsync(other, next, "New", Ct);
    }
}
