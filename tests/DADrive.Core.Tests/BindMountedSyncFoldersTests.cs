// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A folder shown at a second place by a bind mount (<c>mount --bind</c>), added as a sync folder beside the one it is
/// really in (development-decisions review of 5 December, point 5). Going up from the second place never reaches the
/// other sync folder, and its file ID is its own: it was taken, and the same files were synced by two sync folders, so
/// that a removal arriving through one looked like the user's own removal to the other. Where each lies on its disk
/// tells it, at setup and at every start.
/// </summary>
/// <remarks>
/// Needs to make bind mounts: run inside a user namespace (<c>unshare -rm dotnet test ...</c>), where the test may
/// mount, or as root. Elsewhere it says it was skipped.
/// </remarks>
public sealed class BindMountedSyncFoldersTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();
    private readonly List<string> _mounts = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        // Unmounted before anything removes the test's folders, so no folder is reached twice, or through another.
        foreach (var mountPoint in Enumerable.Reverse(_mounts))
        {
            Run("umount", "-l", mountPoint);
        }

        _drive.Dispose();
    }

    private void BindOrSkip(string folder, string at)
    {
        Directory.CreateDirectory(at);
        Assert.SkipUnless(Run("mount", "--bind", folder, at), "A bind mount could not be made here: run inside a user namespace (unshare -rm) or as root.");
        _mounts.Add(at);
    }

    private async Task<string> RefusedAsync(DADriveService service, string local, string remote) =>
        (await Assert.ThrowsAsync<ServiceException>(() => service.AddFolderAsync(local, remote, "Sync", Ct))).Message;

    [Fact]
    public async Task A_folder_bind_mounted_from_inside_a_sync_folder_or_holding_one_is_not_added_and_an_unrelated_mount_is()
    {
        await using var service = await _drive.StartServiceAsync();
        var documents = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Documents", Ct);
        var other = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Other", Ct);
        var data = Directory.CreateDirectory(_drive.Folder.Combine("disk")).FullName;
        var synced = Directory.CreateDirectory(Path.Combine(data, "Documents", "Work", "Reports")).Parent!.Parent!.FullName;
        Directory.CreateDirectory(Path.Combine(data, "Photos"));
        await service.AddFolderAsync(synced, documents, "Documents", Ct);
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "the folder syncing");

        // A folder from inside the synced one, shown elsewhere; and the folder that holds the synced one, shown elsewhere.
        var mounts = Directory.CreateDirectory(_drive.Folder.Combine("mnt")).FullName;
        BindOrSkip(Path.Combine(synced, "Work"), Path.Combine(mounts, "work"));
        BindOrSkip(data, Path.Combine(mounts, "all"));
        const string Said = "mount --bind";
        Assert.Contains(Said, await RefusedAsync(service, Path.Combine(mounts, "work"), other), StringComparison.Ordinal);
        Assert.Contains(Said, await RefusedAsync(service, Path.Combine(mounts, "work", "Reports"), other), StringComparison.Ordinal);

        // The other way round, the folder that holds it and the synced folder itself through that mount: going up from
        // the synced folder reaches a folder of the same ID as the mount, so these were refused already.
        Assert.Contains("overlaps one that is already synced", await RefusedAsync(service, Path.Combine(mounts, "all"), other), StringComparison.Ordinal);
        Assert.Contains("overlaps one that is already synced", await RefusedAsync(service, Path.Combine(mounts, "all", "Documents"), other), StringComparison.Ordinal);
        Assert.Single(service.GetState().Folders);

        // A mount of a folder beside it is as free as any folder: what it shows is in no sync folder.
        BindOrSkip(Path.Combine(data, "Photos"), Path.Combine(mounts, "photos"));
        await service.AddFolderAsync(Path.Combine(mounts, "photos"), other, "Other", Ct);
        await _drive.WaitUntilAsync(
            () => service.GetState() is { Status: OverallStatus.UpToDate } state && state.Folders.Count == 2 && state.Folders.All(f => f.Problem is null),
            () => "both syncing: " + System.Text.Json.JsonSerializer.Serialize(service.GetState().Folders));
    }

    [Fact]
    public async Task Two_sync_folders_that_come_to_share_files_stop_at_the_next_start_and_sync_again_once_apart()
    {
        var service = await _drive.StartServiceAsync();
        try
        {
            var documents = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Documents", Ct);
            var projects = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Projects", Ct);
            var data = Directory.CreateDirectory(_drive.Folder.Combine("disk")).FullName;
            var documentsHere = Directory.CreateDirectory(Path.Combine(data, "Documents")).FullName;
            var projectsOnDisk = Directory.CreateDirectory(Path.Combine(data, "Projects")).FullName;
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(projectsOnDisk, "plan.txt"), "plan");

            // The projects are synced where a bind mount shows them ("/srv/projects", say): apart from the documents.
            var projectsHere = _drive.Folder.Combine("srv", "projects");
            BindOrSkip(projectsOnDisk, projectsHere);
            await service.AddFolderAsync(documentsHere, documents, "Documents", Ct);
            await service.AddFolderAsync(projectsHere, projects, "Projects", Ct);
            await _drive.WaitUntilAsync(
                async () => service.GetState().Status == OverallStatus.UpToDate && (await service.ListDriveAsync(projects, Ct)).Any(i => i.Name == "plan.txt"),
                "both synced");

            // While DA Drive is not running, the projects' folder is moved into the documents on the disk: the mount
            // shows it where it is now, so the projects' sync folder is still the folder that was set up.
            await service.DisposeAsync();
            Directory.Move(projectsOnDisk, Path.Combine(documentsHere, "Projects"));
            Assert.True(File.Exists(Path.Combine(projectsHere, "plan.txt")));
            service = await _drive.StartServiceAsync(signIn: false);

            // Both stop at their start and say why; nothing of the projects goes up into the documents.
            await _drive.WaitUntilAsync(
                () => service.GetState().Folders is { Count: 2 } folders && folders.All(f => f.Problem?.Contains("share files on the disk", StringComparison.Ordinal) == true),
                () => "both saying why: " + System.Text.Json.JsonSerializer.Serialize(service.GetState().Folders));
            Assert.All(service.GetState().Folders, f => Assert.NotEqual(FolderStatus.Missing, f.Status));
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(projectsHere, "later.txt"), "later");
            Assert.DoesNotContain((await service.ListDriveAsync(documents, Ct)).Select(i => i.Name), name => name == "Projects");

            // Moved back: both sync again by themselves, each with its own.
            Directory.Move(Path.Combine(documentsHere, "Projects"), projectsOnDisk);
            await _drive.WaitUntilAsync(
                async () => service.GetState() is { Status: OverallStatus.UpToDate } state && state.Folders.All(f => f.Problem is null)
                    && (await service.ListDriveAsync(projects, Ct)).Any(i => i.Name == "later.txt"),
                () => "both syncing again: " + System.Text.Json.JsonSerializer.Serialize(service.GetState().Folders));
            Assert.Empty(await service.ListDriveAsync(documents, Ct));
            Assert.Empty(_drive.Proton.Unexpected);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    private static bool Run(string program, params string[] arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardError = true, RedirectStandardOutput = true })!;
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
