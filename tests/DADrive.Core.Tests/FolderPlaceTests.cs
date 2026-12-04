// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Where a sync folder may be: not one of DA Drive's own folders, not inside one and not around one; and not a folder
/// that is already synced, under whatever path it is reached.
/// </summary>
public sealed class FolderPlaceTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    private async Task<string> RefusedAsync(DADriveService service, string local, string remote) =>
        (await Assert.ThrowsAsync<ServiceException>(() => service.AddFolderAsync(local, remote, "Sync", Ct))).Message;

    [Fact]
    public async Task A_folder_that_is_holds_or_is_inside_one_of_DA_Drives_own_is_not_made_a_sync_folder()
    {
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var paths = _drive.Paths;
        Directory.CreateDirectory(paths.LogDirectory);
        await File.WriteAllTextAsync(Path.Combine(paths.LogDirectory, "daemon.log"), "a log line with every sync", Ct);
        const string Own = "one of DA Drive's own folders";

        // The settings folder itself, a folder in it, and the folder that holds it ("~/.config", to carry dotfiles
        // from one computer to another): each computer's list of sync folders and its settings would be the other's.
        var settings = Directory.CreateDirectory(Path.Combine(paths.ConfigDirectory, "inside")).Parent!.FullName;
        Assert.Contains(Own, await RefusedAsync(service, settings, remote), StringComparison.Ordinal);
        Assert.Contains(Own, await RefusedAsync(service, Path.Combine(settings, "inside"), remote), StringComparison.Ordinal);
        Assert.Contains(Own, await RefusedAsync(service, Path.GetDirectoryName(settings)!, remote), StringComparison.Ordinal);

        // The same for its records, and for its log folder ("~/.local/state"): a log that changes with every sync.
        Assert.Contains(Own, await RefusedAsync(service, paths.DataDirectory, remote), StringComparison.Ordinal);
        Assert.Contains(Own, await RefusedAsync(service, paths.LogDirectory, remote), StringComparison.Ordinal);
        Assert.Contains(Own, await RefusedAsync(service, Path.GetDirectoryName(paths.LogDirectory)!, remote), StringComparison.Ordinal);

        // Reached through a link above it, it is the same folder: refused as well.
        var elsewhere = Directory.CreateDirectory(_drive.Folder.Combine("elsewhere")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(elsewhere, "dotfiles"), Path.GetDirectoryName(paths.LogDirectory)!);
        Assert.Contains(Own, await RefusedAsync(service, Path.Combine(elsewhere, "dotfiles", "dadrive"), remote), StringComparison.Ordinal);
        Assert.Empty(service.GetState().Folders);
    }

    [Fact]
    public async Task A_folder_already_synced_is_not_added_again_under_a_path_that_leads_to_it_through_a_link()
    {
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Documents", Ct);
        var other = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Other", Ct);

        // "~/Documents" is a link to where the documents really are, on the data disk.
        var data = Directory.CreateDirectory(_drive.Folder.Combine("data disk", "Documents", "Work")).Parent!.FullName;
        var home = Directory.CreateDirectory(_drive.Folder.Combine("home")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(home, "Documents"), data);
        Directory.CreateSymbolicLink(Path.Combine(home, "disk"), Path.GetDirectoryName(data)!);

        await service.AddFolderAsync(data, remote, "Documents", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "the folder syncing");

        // The same folder, a folder inside it, and a folder around it, each named by the path through a link: two
        // engines would sync the same files to two Drive folders, and what one removed the other would bring back.
        const string Overlaps = "overlaps one that is already synced";
        Assert.Contains(Overlaps, await RefusedAsync(service, Path.Combine(home, "disk", "Documents"), other), StringComparison.Ordinal);
        Assert.Contains(Overlaps, await RefusedAsync(service, Path.Combine(home, "Documents", "Work"), other), StringComparison.Ordinal);
        Directory.CreateSymbolicLink(Path.Combine(home, "everything"), _drive.Folder.Path);
        Assert.Contains(Overlaps, await RefusedAsync(service, Path.Combine(home, "everything", "data disk"), other), StringComparison.Ordinal);
        Assert.Contains("is a link to a folder", await RefusedAsync(service, Path.Combine(home, "disk"), other), StringComparison.Ordinal);
        Assert.Single(service.GetState().Folders);

        // A link that leads to a folder inside the synced one, and a folder below that link: none of the folders
        // above the path as it is written is the synced folder, yet the folder itself lies in it.
        var inside = Directory.CreateDirectory(Path.Combine(data, "Work", "Reports")).Parent!.FullName;
        Directory.CreateSymbolicLink(Path.Combine(home, "Work"), inside);
        Assert.Contains(Overlaps, await RefusedAsync(service, Path.Combine(home, "Work", "Reports"), other), StringComparison.Ordinal);
        Assert.Single(service.GetState().Folders);

        // A folder beside it is as free as ever, also when it is named through the link.
        Directory.CreateDirectory(_drive.Folder.Combine("data disk", "Photos"));
        var added = await service.AddFolderAsync(Path.Combine(home, "disk", "Photos"), other, "Other", Ct);
        Assert.EndsWith(Path.Combine("disk", "Photos"), added.LocalPath, StringComparison.Ordinal);
        Assert.Equal(2, service.GetState().Folders.Count);

        // Removing a folder that is none (a number that is no folder's) changes nothing: the list is as it was.
        Assert.Contains("No such sync folder", (await Assert.ThrowsAsync<ServiceException>(() => service.RemoveFolderAsync(999, Ct))).Message, StringComparison.Ordinal);
        Assert.Equal(2, service.GetState().Folders.Count);
        Assert.Equal(2, Configuration.JsonFile.Read<Configuration.SyncFolderList>(_drive.Paths.FoldersFile)!.Folders!.Count);
    }
}
