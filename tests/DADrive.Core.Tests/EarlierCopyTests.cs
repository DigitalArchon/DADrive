// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.Core.Backend;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A btrfs snapshot of a sync folder brought back over it while DA Drive was not running, as snapper or Timeshift roll
/// back (sync failure-modes review of 6 December, the owner's question). The folder at the path has the sync folder's
/// file ID on another subvolume: it said "Missing" until the right one came back, which it never does, and the only
/// way on was to remove the folder and add it again. Now it is told for an earlier copy of the folder, and the user
/// chooses: bring it up to date from the Drive, put the Drive back as it is, or keep both.
/// </summary>
/// <remarks>Needs the test folder on btrfs, with the btrfs tool: elsewhere it says it was skipped.</remarks>
public sealed class EarlierCopyTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    /// <param name="Web">Signed in as the user on the web: what is on the Drive, as Proton has it.</param>
    private sealed record Rolled(DADriveService Service, string Local, string Remote, int FolderId, IDriveBackend Web);

    /// <summary>
    /// A sync folder that is a subvolume of its own, synced with a, b, c and d; a snapshot of it; then a edited and b
    /// removed here, e made here, c edited and f made on the Drive; all synced. Then, with DA Drive stopped, the
    /// snapshot is put in the folder's place, and DA Drive started again: it waits for the user's choice.
    /// </summary>
    private async Task<Rolled> RolledBackAsync()
    {
        var local = _drive.Folder.Combine("Sync here");
        Assert.SkipUnless(Btrfs("subvolume", "create", local), "The sync folder could not be made a btrfs subvolume here: the test needs btrfs and its tool.");
        var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        foreach (var name in new[] { "a", "b", "c", "d" })
        {
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, name + ".txt"), name + " as in the snapshot");
        }

        var folder = await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(
            async () => service.GetState().Status == OverallStatus.UpToDate && (await service.ListDriveAsync(remote, Ct)).Count == 4 && service.ContentRecordsOf(folder.Id)?.Count >= 4,
            "the four files up, and their content recorded");

        var snapshot = _drive.Folder.Combine("snapshot");
        Assert.True(Btrfs("subvolume", "snapshot", local, snapshot));

        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "a.txt"), "a, edited here after the snapshot");
        File.Delete(Path.Combine(local, "b.txt"));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "e.txt"), "e, made here after the snapshot");
        var web = await _drive.SignInAsync();
        var c = (await web.Browser.ListAsync(remote, Ct)).Single(i => i.Name == "c.txt");
        var sources = Directory.CreateDirectory(_drive.Folder.Combine("web")).FullName;
        await File.WriteAllTextAsync(Path.Combine(sources, "c.txt"), "c, edited on the web after the snapshot", Ct);
        await File.WriteAllTextAsync(Path.Combine(sources, "f.txt"), "f, made on the web after the snapshot", Ct);
        await web.Browser.UploadNewVersionAsync(c.Id, Path.Combine(sources, "c.txt"), null, Ct);
        await web.Browser.UploadAsync(Path.Combine(sources, "f.txt"), remote, null, Ct);

        await _drive.WaitUntilAsync(
            async () => service.GetState().Status == OverallStatus.UpToDate && File.Exists(Path.Combine(local, "f.txt"))
                && File.ReadAllText(Path.Combine(local, "c.txt")).Contains("web", StringComparison.Ordinal)
                && Names(await service.ListDriveAsync(remote, Ct)).SequenceEqual(["a.txt", "c.txt", "d.txt", "e.txt", "f.txt"]),
            "all of it synced");
        await service.DisposeAsync();

        // Rolled back while DA Drive was not running.
        Directory.Move(local, local + ".before rollback");
        Directory.Move(snapshot, local);

        service = await _drive.StartServiceAsync(signIn: false);
        await _drive.WaitUntilAsync(
            () => service.GetState().Folders.Single() is { Status: FolderStatus.Missing, EarlierCopy: { Working: false } },
            () => "the earlier copy told apart: " + System.Text.Json.JsonSerializer.Serialize(service.GetState().Folders));
        Assert.Contains("earlier copy", service.GetState().Folders.Single().Problem, StringComparison.Ordinal);

        return new Rolled(service, local, remote, folder.Id, web);
    }

    private static IEnumerable<string> Names(IEnumerable<DriveItemInfo> items) => items.Select(i => i.Name).Order(StringComparer.Ordinal);

    private static SortedDictionary<string, string> Here(string local) => new(
        Directory.GetFiles(local).ToDictionary(path => Path.GetFileName(path), File.ReadAllText), StringComparer.Ordinal);

    private Task SyncingAgainAsync(DADriveService service) => _drive.WaitUntilAsync(
        () => service.GetState() is { Status: OverallStatus.UpToDate } state && state.Folders.Single() is { Problem: null, EarlierCopy: null },
        () => "syncing again: " + System.Text.Json.JsonSerializer.Serialize(service.GetState().Folders));

    [Fact]
    public async Task Brought_up_to_date_from_the_Drive_what_differs_here_goes_to_the_Trash_and_the_Drives_comes_down()
    {
        var (service, local, remote, folderId, web) = await RolledBackAsync();
        await using var _ = service;
        await using var _web = web;

        // Three files here are not as on the Drive (a and c older, b gone there): more than the limit of two, so asked.
        await service.UpdateSettingsAsync(service.GetState().Settings with { MassRemovalThreshold = 2 }, Ct);
        await service.AnswerEarlierCopyAsync(folderId, EarlierCopyChoice.FromDrive, null, Ct);
        await _drive.WaitUntilAsync(
            () => service.GetState().Folders.Single().EarlierCopy is { FilesToTrash: 3, Working: false },
            () => "asked to go ahead with three files: " + System.Text.Json.JsonSerializer.Serialize(service.GetState().Folders.Single()) + " in " + string.Join(", ", Directory.EnumerateFileSystemEntries(local, "*", SearchOption.AllDirectories)));
        Assert.Equal("a as in the snapshot", await File.ReadAllTextAsync(Path.Combine(local, "a.txt"), Ct));

        // A number that is not the one shown is not taken for it.
        await service.AnswerEarlierCopyAsync(folderId, EarlierCopyChoice.FromDrive, 2, Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Folders.Single().EarlierCopy is { FilesToTrash: 3, Working: false }, "asked again");
        Assert.True(File.Exists(Path.Combine(local, "b.txt")));

        await service.AnswerEarlierCopyAsync(folderId, EarlierCopyChoice.FromDrive, 3, Ct);
        await SyncingAgainAsync(service);
        await _drive.WaitUntilAsync(() => File.Exists(Path.Combine(local, "e.txt")), "the Drive's files down");
        Assert.Equal(
            new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["a.txt"] = "a, edited here after the snapshot",
                ["c.txt"] = "c, edited on the web after the snapshot",
                ["d.txt"] = "d as in the snapshot",
                ["e.txt"] = "e, made here after the snapshot",
                ["f.txt"] = "f, made on the web after the snapshot",
            },
            Here(local));

        // Nothing changed on the Drive; what was here went to the Trash.
        Assert.Equal(["a.txt", "c.txt", "d.txt", "e.txt", "f.txt"], Names(await service.ListDriveAsync(remote, Ct)));
        // (c's version from before the web's edit is there already: the edit replaced it here before the rollback.)
        var trashed = Directory.GetFiles(Path.Combine(_drive.TrashPath, "files")).Select(File.ReadAllText).ToList();
        Assert.Contains("a as in the snapshot", trashed);
        Assert.Contains("b as in the snapshot", trashed);
        Assert.Equal(2, trashed.Count(text => text == "c as in the snapshot"));
        Assert.DoesNotContain("d as in the snapshot", trashed);
    }

    [Fact]
    public async Task Putting_the_Drive_back_as_the_folder_is_sends_its_versions_up_and_takes_what_came_since_off_the_Drive()
    {
        var (service, local, remote, folderId, web) = await RolledBackAsync();
        await using var _ = service;
        await using var _web = web;

        await service.AnswerEarlierCopyAsync(folderId, EarlierCopyChoice.ToDrive, null, Ct);
        await SyncingAgainAsync(service);
        await _drive.WaitUntilAsync(
            async () => Names(await service.ListDriveAsync(remote, Ct)).SequenceEqual(["a.txt", "b.txt", "c.txt", "d.txt"]),
            "the Drive as the folder is");

        // The folder is as it was in the snapshot, and so is the Drive: each file as it was there.
        var expected = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["a.txt"] = "a as in the snapshot",
            ["b.txt"] = "b as in the snapshot",
            ["c.txt"] = "c as in the snapshot",
            ["d.txt"] = "d as in the snapshot",
        };
        Assert.Equal(expected, Here(local));
        var downloads = Directory.CreateDirectory(_drive.Folder.Combine("check")).FullName;
        foreach (var item in await web.Browser.ListAsync(remote, Ct))
        {
            await web.Browser.DownloadAsync(item.Id, Path.Combine(downloads, item.Name), null, Ct);
        }

        Assert.Equal(expected, Here(downloads));
    }

    [Fact]
    public async Task Keeping_both_keeps_every_file_that_differs_twice_and_removes_nothing_anywhere()
    {
        var (service, local, remote, folderId, web) = await RolledBackAsync();
        await using var _ = service;
        await using var _web = web;

        await service.AnswerEarlierCopyAsync(folderId, EarlierCopyChoice.KeepBoth, null, Ct);
        await SyncingAgainAsync(service);
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == Here(local).Count && Here(local).Count == 8, "both sides alike");

        // d is the same on both sides: once. b, e and f are on one side only: once. a and c differ: twice each.
        var here = Here(local);
        Assert.Equal("d as in the snapshot", here["d.txt"]);
        Assert.Equal(2, here.Count(f => f.Key.StartsWith("a", StringComparison.Ordinal)));
        Assert.Equal(2, here.Count(f => f.Key.StartsWith("c", StringComparison.Ordinal)));
        Assert.Contains("a as in the snapshot", here.Values);
        Assert.Contains("a, edited here after the snapshot", here.Values);
        Assert.Contains("b.txt", here.Keys);
        Assert.Contains("e.txt", here.Keys);
        Assert.Contains("f.txt", here.Keys);
        Assert.Equal(here.Keys, Names(await service.ListDriveAsync(remote, Ct)));
    }

    [Fact]
    public async Task Another_subvolume_at_the_path_is_not_taken_for_an_earlier_copy()
    {
        var local = _drive.Folder.Combine("Sync here");
        Assert.SkipUnless(Btrfs("subvolume", "create", local), "The sync folder could not be made a btrfs subvolume here: the test needs btrfs and its tool.");
        await using (var service = await _drive.StartServiceAsync())
        {
            var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "a.txt"), "a");
            var folder = await service.AddFolderAsync(local, remote, "Sync", Ct);
            await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate && service.ContentRecordsOf(folder.Id)?.Count >= 1, "synced");
        }

        // Another subvolume (a top of 256, as every one), with a file of the same name and content made anew.
        Directory.Move(local, local + ".aside");
        Assert.True(Btrfs("subvolume", "create", local));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "a.txt"), "a");

        await using var again = await _drive.StartServiceAsync(signIn: false);
        await _drive.WaitUntilAsync(() => again.GetState().Folders.Single().Status == FolderStatus.Missing, "missing");
        await Task.Delay(TimeSpan.FromSeconds(1), Ct);
        Assert.Null(again.GetState().Folders.Single().EarlierCopy);
        await Assert.ThrowsAsync<ServiceException>(() => again.AnswerEarlierCopyAsync(again.GetState().Folders.Single().Id, EarlierCopyChoice.ToDrive, null, Ct));
    }

    private static bool Btrfs(params string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo("btrfs") { RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start)!;
            if (!process.WaitForExit(TimeSpan.FromSeconds(10)))
            {
                process.Kill();

                return false;
            }

            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
