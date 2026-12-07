// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Putting a sync folder back as it was at a moment, from the Drive history, on a stand-in Proton: what it would do is
/// said first, it is done on the user's word, the Drive is then as it was, and the folder here follows.
/// </summary>
public sealed class RestoreTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task A_folder_damaged_here_and_synced_up_is_put_back_as_it_was_and_the_folder_here_follows()
    {
        var service = await _drive.StartServiceAsync();
        await using var _ = service;
        await service.UpdateSettingsAsync(service.GetState().Settings with { JournalEnabled = true }, Ct);
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        var before = new SortedDictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Album"] = null,
            ["Album/1.jpg"] = "photo one",
            ["Sub"] = null,
            ["Sub/s.txt"] = "in sub",
            ["edit.txt"] = "the good version",
            ["keep.txt"] = "untouched",
            ["move.txt"] = "moved later",
            ["rename.txt"] = "renamed later",
            ["trash.txt"] = "trashed later",
        };
        await WriteAsync(local, before);
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        var folderId = service.GetState().Folders.Single().Id;
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == 7 && service.GetState().Status == OverallStatus.UpToDate, "the folder synced");
        var moment = await RestoreSteps.MomentAllSeenAsync(_drive, service, folderId);

        // Damaged here, as ransomware or a mistake would: a file rewritten, one renamed, one moved, one and a folder
        // deleted, a note and a folder made. All of it goes up.
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "edit.txt"), "ENCRYPTED");
        File.Move(Path.Combine(local, "rename.txt"), Path.Combine(local, "rename.txt.locked"));
        File.Move(Path.Combine(local, "move.txt"), Path.Combine(local, "Sub", "move.txt"));
        File.Delete(Path.Combine(local, "trash.txt"));
        Directory.Delete(Path.Combine(local, "Album"), recursive: true);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "README_DECRYPT.txt"), "pay up");
        Directory.CreateDirectory(Path.Combine(local, "New folder"));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "New folder", "x.txt"), "made since");
        await _drive.WaitUntilAsync(
            async () => (await service.ListDriveAsync(remote, Ct)).Select(i => i.Name).Order(StringComparer.Ordinal).SequenceEqual(["New folder", "README_DECRYPT.txt", "Sub", "edit.txt", "keep.txt", "rename.txt.locked"])
                && service.GetState().Status == OverallStatus.UpToDate,
            "the damage synced up");

        // Looked at first (once the history has seen it all): nothing is changed, and what it would do is said.
        var ready = await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.Details.All(d => !d.StartsWith("Left as it is", StringComparison.Ordinal)));
        Assert.True(ready.Text.Contains("2 items brought back from the Drive's trash", StringComparison.Ordinal), ready.Text + " | " + string.Join("; ", ready.Details));
        Assert.Equal(["New folder", "README_DECRYPT.txt", "Sub", "edit.txt", "keep.txt", "rename.txt.locked"], (await service.ListDriveAsync(remote, Ct)).Select(i => i.Name).Order(StringComparer.Ordinal));

        // Done on the user's word: the Drive as it was, and the folder here with it.
        service.StartRestore(folderId);
        var done = await RestoreSteps.RestoreReachesAsync(_drive, service, "done");
        var said = done.Text + " | " + string.Join("; ", done.Details);
        Assert.True(done.Text.Contains("brought back from the trash", StringComparison.Ordinal), said);
        Assert.True(done.Text.Contains("1 file given back the version from then", StringComparison.Ordinal), said);
        Assert.True(done.Text.Contains("2 items made since moved to the Drive's trash", StringComparison.Ordinal), said);
        await _drive.WaitUntilAsync(() => Snapshot(local).SequenceEqual(before), () => "the folder here as it was: " + string.Join(", ", Snapshot(local).Select(p => $"{p.Key}={p.Value}")));
        await _drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");

        // Nothing was deleted for good: what was made since is in the Drive's trash, and the damaged version of the
        // file in its history.
        var trash = await TrashAsync(service);
        Assert.Contains("README_DECRYPT.txt", trash);
        Assert.Contains("New folder", trash);
        var edit = (await service.ListDriveAsync(remote, Ct)).Single(i => i.Name == "edit.txt");
        Assert.Equal(3, (await service.ListDriveVersionsAsync(edit.Id, Ct)).Count);

        // Put back again to the same moment: nothing left to do.
        service.DismissRestore();
        service.LookForRestore(folderId, moment);
        Assert.Contains("there is nothing to put back", (await RestoreSteps.RestoreReachesAsync(_drive, service, "ready")).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_the_history_turned_on_after_the_folder_synced_it_reads_the_folder_through_and_knows_what_was_made_since()
    {
        var service = await _drive.StartServiceAsync();
        await using var _ = service;
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        await WriteAsync(local, new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["Docs"] = null, ["Docs/a.txt"] = "a" });
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        var folderId = service.GetState().Folders.Single().Id;
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == 1 && service.GetState().Status == OverallStatus.UpToDate, "the folder synced");

        await service.UpdateSettingsAsync(service.GetState().Settings with { JournalEnabled = true }, Ct);
        await service.HistoryStartingPoint.WaitAsync(Ct);
        var moment = await RestoreSteps.MomentAllSeenAsync(_drive, service, folderId);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "Docs", "made since.txt"), "new");
        var docs = (await service.ListDriveAsync(remote, Ct)).Single();
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(docs.Id, Ct)).Count == 2, "the new file up");

        var looked = await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.Details.All(d => !d.StartsWith("Left as it is", StringComparison.Ordinal)));
        Assert.True(looked.Text.Contains("1 item made since moved to the Drive's trash", StringComparison.Ordinal), looked.Text + " | " + string.Join("; ", looked.Details));
        service.StartRestore(folderId);
        await RestoreSteps.RestoreReachesAsync(_drive, service, "done");
        await _drive.WaitUntilAsync(() => !File.Exists(Path.Combine(local, "Docs", "made since.txt")), "the file made since gone here too");
        Assert.True(File.Exists(Path.Combine(local, "Docs", "a.txt")));
    }

    [Fact]
    public async Task Without_the_history_or_before_it_began_nothing_is_looked_at()
    {
        var service = await _drive.StartServiceAsync();
        await using var _ = service;
        var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        var folderId = service.GetState().Folders.Single().Id;

        Assert.Contains("history is off", Assert.Throws<ServiceException>(() => service.LookForRestore(folderId, DateTime.UtcNow.AddMinutes(-1))).Message, StringComparison.Ordinal);

        await service.UpdateSettingsAsync(service.GetState().Settings with { JournalEnabled = true }, Ct);
        await service.HistoryStartingPoint.WaitAsync(Ct);
        Assert.Contains("not come yet", Assert.Throws<ServiceException>(() => service.LookForRestore(folderId, DateTime.UtcNow.AddHours(1))).Message, StringComparison.Ordinal);
        service.LookForRestore(folderId, DateTime.UtcNow.AddDays(-3));
        Assert.Contains("goes back to", (await RestoreSteps.RestoreReachesAsync(_drive, service, "failed")).Text, StringComparison.Ordinal);
        Assert.Throws<ServiceException>(() => service.StartRestore(folderId));
    }

    private static async Task<List<string>> TrashAsync(DADriveService service) => [.. (await TrashListing.ReadAsync(service, Ct)).Select(i => i.Name)];

    private static async Task WriteAsync(string root, SortedDictionary<string, string?> tree)
    {
        foreach (var (path, content) in tree)
        {
            if (content is null)
            {
                Directory.CreateDirectory(Path.Combine(root, path));
            }
            else
            {
                await ProtonDriveHarness.WriteOldAsync(Path.Combine(root, path), content);
            }
        }
    }

    private static SortedDictionary<string, string?> Snapshot(string folder)
    {
        var all = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(folder, path);
            if (Path.GetFileName(path).StartsWith(".~", StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                all[relative] = Directory.Exists(path) ? null : File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Moved or removed by the sync between listing it and reading it: the snapshot is taken again by the wait.
            }
        }

        return all;
    }
}

/// <summary>Looking at and waiting for a restore, as the tests of it do.</summary>
internal static class RestoreSteps
{
    /// <summary>A moment by which the history has seen everything in the folder: putting it back to then would do nothing.</summary>
    public static async Task<DateTime> MomentAllSeenAsync(ProtonDriveHarness drive, DADriveService service, int folderId)
    {
        var moment = DateTime.UtcNow;
        await drive.WaitUntilAsync(
            async () =>
            {
                moment = DateTime.UtcNow;
                service.DismissRestore();
                service.LookForRestore(folderId, moment);
                var looked = await RestoreReachesAsync(drive, service, "ready", "failed");

                // Nothing to do, nothing in the folder it has not seen, and the whole folder known (from which moment on what
                // is made is told apart from what was there all along).
                return looked.Text.Contains("there is nothing to put back", StringComparison.Ordinal) && looked.Details.Count == 0
                    && !looked.Text.Contains("did not know everything", StringComparison.Ordinal);
            },
            "the history to have seen the whole folder");
        service.DismissRestore();

        return moment;
    }

    /// <summary>Looks again until what the history has seen lets the look be what is wanted (it learns of changes a moment after they are made).</summary>
    public static async Task<RestoreInfo> LookUntilAsync(ProtonDriveHarness drive, DADriveService service, int folderId, DateTime moment, Func<RestoreInfo, bool> wanted)
    {
        RestoreInfo? looked = null;
        await drive.WaitUntilAsync(
            async () =>
            {
                service.DismissRestore();
                service.LookForRestore(folderId, moment);
                looked = await RestoreReachesAsync(drive, service, "ready");

                return wanted(looked);
            },
            () => $"the look to be as wanted; it is: {looked?.Text} | {string.Join("; ", looked?.Details ?? [])}");

        return looked!;
    }

    public static async Task<RestoreInfo> RestoreReachesAsync(ProtonDriveHarness drive, DADriveService service, params string[] stages)
    {
        await drive.WaitUntilAsync(() => service.GetState().Restore is { } r && stages.Contains(r.Stage), () => $"the restore {string.Join(" or ", stages)}; it is {service.GetState().Restore?.Stage}: {service.GetState().Restore?.Text} {string.Join("; ", service.GetState().Restore?.Details ?? [])}");

        return service.GetState().Restore!;
    }
}

/// <summary>Putting an encrypted folder back: every step goes through its encryption, and nothing reaches the Drive in plain.</summary>
public sealed class EncryptedRestoreTests : EncryptedFolderSyncBase
{
    [Fact]
    public async Task An_encrypted_folder_is_put_back_as_it_was_and_nothing_goes_to_the_Drive_in_plain()
    {
        var (a, local, folder, _) = await FirstComputerAsync(("Plans/plan.txt", Secret + "plan"), ("notes.txt", Secret + "notes"), ("gone.txt", Secret + "gone"));
        await using var _ = a;
        await a.UpdateSettingsAsync(a.GetState().Settings with { JournalEnabled = true }, Ct);
        await a.HistoryStartingPoint.WaitAsync(Ct);
        var before = Snapshot(local);
        var moment = await RestoreSteps.MomentAllSeenAsync(A, a, folder.Id);

        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "notes.txt"), Secret + "ENCRYPTED BY RANSOMWARE");
        File.Move(Path.Combine(local, "Plans", "plan.txt"), Path.Combine(local, "Plans", "plan.txt.locked"));
        File.Delete(Path.Combine(local, "gone.txt"));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "README_DECRYPT.txt"), Secret + "pay up");
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "the damage synced up");

        var looked = await RestoreSteps.LookUntilAsync(A, a, folder.Id, moment, r => r.Text.Contains("1 item made since", StringComparison.Ordinal) && r.Text.Contains("brought back", StringComparison.Ordinal));
        a.StartRestore(folder.Id);
        var done = await RestoreSteps.RestoreReachesAsync(A, a, "done", "failed");
        Assert.True(done.Stage == "done", done.Text + " | " + string.Join("; ", done.Details) + " | looked: " + looked.Text);
        await A.WaitUntilAsync(() => Snapshot(local).SequenceEqual(before), () => "the folder here as it was: " + string.Join(", ", Snapshot(local).Select(p => $"{p.Key}={p.Value}")));

        // On the Drive, as Proton has it: nothing in plain, the names put back included.
        var web = await Web.SignInAsync();
        await using var _web = web;
        var seen = await AsProtonSeesItAsync(web, folder.RemoteFolderId, Web.Folder.Combine("downloads"));
        Assert.DoesNotContain(seen.Keys, name => name.Contains("plan", StringComparison.Ordinal) || name.Contains("notes", StringComparison.Ordinal) || name.Contains("gone", StringComparison.Ordinal));
        Assert.DoesNotContain(seen.Values, content => content is not null && Encoding.UTF8.GetString(content).Contains("TOP SECRET", StringComparison.Ordinal));
    }
}
