// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A folder moved into a folder made a moment before ("mkdir new &amp;&amp; mv old new/", a file manager's "new folder
/// with selection"): it is moved on the Drive, and what is written in it afterwards is synced. The watcher took the
/// moved folder for one that had left the sync folder, and nothing in it was reported again until a restart.
/// </summary>
public sealed class MovedFolderSyncTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task What_is_written_in_a_folder_after_it_was_moved_into_a_new_folder_is_synced()
    {
        HashSet<string>? seen = null;
        await using var service = await _drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        Directory.CreateDirectory(Path.Combine(local, "Project", "notes"));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "Project", "plan.txt"), "the plan");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "Project", "notes", "first.txt"), "first");
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await _drive.WaitUntilAsync(async () => service.GetState().Status == OverallStatus.UpToDate && (await OnDriveAsync()).Count == 4, "the project on the Drive");
        var project = (await service.ListDriveAsync(remote, Ct)).Single(i => i.Name == "Project").Id;

        // Made and moved into with nothing in between, as a file manager does it.
        Directory.CreateDirectory(Path.Combine(local, "2026"));
        Directory.Move(Path.Combine(local, "Project"), Path.Combine(local, "2026", "Project"));
        await _drive.WaitUntilAsync(
            async () => service.GetState().Status == OverallStatus.UpToDate && (await OnDriveAsync()).SetEquals(["2026", "2026/Project", "2026/Project/plan.txt", "2026/Project/notes", "2026/Project/notes/first.txt"]),
            () => "the move on the Drive; it holds: " + string.Join(", ", (seen ?? []).Order(StringComparer.Ordinal)));

        // The same folder on the Drive as before, moved: not removed and made anew.
        var year = (await service.ListDriveAsync(remote, Ct)).Single(i => i.Name == "2026").Id;
        Assert.Equal(project, (await service.ListDriveAsync(year, Ct)).Single(i => i.Name == "Project").Id);

        // What is written in it from now on reaches the Drive: in the folder itself and in one inside it.
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "2026", "Project", "written after.txt"), "after the move");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "2026", "Project", "notes", "second.txt"), "second");
        await _drive.WaitUntilAsync(
            async () => (await OnDriveAsync()).IsSupersetOf(["2026/Project/written after.txt", "2026/Project/notes/second.txt"]),
            () => "what was written after the move on the Drive; it holds: " + string.Join(", ", (seen ?? []).Order(StringComparer.Ordinal)));
        Assert.Empty(_drive.Proton.Unexpected);

        async Task<HashSet<string>> OnDriveAsync()
        {
            var found = seen = new HashSet<string>(StringComparer.Ordinal);
            var folders = new Queue<(string Id, string Path)>([(remote, string.Empty)]);
            while (folders.TryDequeue(out var folder))
            {
                foreach (var item in await service.ListDriveAsync(folder.Id, Ct))
                {
                    var path = folder.Path.Length == 0 ? item.Name : $"{folder.Path}/{item.Name}";
                    found.Add(path);
                    if (item.IsFolder)
                    {
                        folders.Enqueue((item.Id, path));
                    }
                }
            }

            return found;
        }
    }
}
