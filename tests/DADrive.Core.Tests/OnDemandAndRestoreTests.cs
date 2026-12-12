// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.OnDemand;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// A folder with files on demand is in two places: its store, which is DA Drive's own, and the place it is shown at,
/// where what is written goes up to the Drive. What a copy of a folder as it was and its list are kept out of looked at
/// the first only (review of the changes since 1.0.0-beta.3, integration note 1). Through the whole service, with the
/// real mount: skipped where FUSE cannot be mounted by a user.
/// </summary>
public sealed class EncryptedRestoreAndOnDemandTests : EncryptedFolderSyncBase
{
    internal static bool CanMount => File.Exists("/dev/fuse") && MountTable.FindFuse3() is not null && File.Exists(Path.Combine(AppContext.BaseDirectory, "dadrive-mount"));

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task Neither_a_copy_of_an_encrypted_folder_nor_its_list_goes_where_a_folder_with_files_on_demand_is_shown()
    {
        Assert.SkipUnless(CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        var (a, local, folder, _) = await FirstComputerAsync(("Plans/plan.txt", Secret + "plan"), ("notes.txt", Secret + "notes"));
        await using var lifetime = a;
        await a.UpdateSettingsAsync(a.GetState().Settings with { JournalEnabled = true }, Ct);
        await a.HistoryStartingPoint.WaitAsync(Ct);
        var moment = await RestoreSteps.MomentAllSeenAsync(A, a, folder.Id);

        // A file deleted since: the copy fetches it from the trash, and its list names it, in plain.
        File.Delete(Path.Combine(local, "Plans", "plan.txt"));
        var plans = (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Single(i => i.Name == "Plans");
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(plans.Id, Ct)).Count == 0 && a.GetState().Status == OverallStatus.UpToDate, "the deletion synced up");

        // A Drive folder that is not encrypted, shown with files on demand, with a folder in it.
        var remote = await a.CreateDriveFolderAsync(a.DriveRoot()!, "On demand", Ct);
        var sub = await a.CreateDriveFolderAsync(remote, "Sub", Ct);
        var shown = A.Folder.Combine("Shown");
        var added = await a.AddOnDemandFolderAsync(shown, remote, "On demand", Ct);
        await A.WaitUntilAsync(
            () => a.GetState().Folders.Single(f => f.Id == added.Id).OnDemand?.Mount == MountState.Mounted && Directory.Exists(Path.Combine(shown, "Sub")),
            "the folder mounted, with the Drive's folder");

        // The place itself, a folder in it, and a link elsewhere that leads into it.
        var link = A.Folder.Combine("Leads into it");
        Directory.CreateSymbolicLink(link, Path.Combine(shown, "Sub"));
        string[] places = [shown, Path.Combine(shown, "Sub"), link];

        // A copy is not made there: it would go up in plain.
        foreach (var place in places)
        {
            a.LookForRestore(folder.Id, moment, place);
            var refused = await RestoreSteps.RestoreReachesAsync(A, a, "failed", "ready");
            Assert.True(refused.Stage == "failed", $"{place}: {refused.Stage}: {refused.Text}");
            Assert.Contains($"inside a sync folder ({shown})", refused.Text, StringComparison.Ordinal);
            Assert.Throws<ServiceException>(() => a.StartRestore(folder.Id));
            a.DismissRestore();
        }

        // Made elsewhere, its list is not saved there either.
        var copies = Directory.CreateDirectory(A.Folder.Combine("Copies")).FullName;
        await RestoreCopySteps.LookUntilAsync(A, a, folder.Id, moment, copies, r => r.Text.Contains("2 files", StringComparison.Ordinal));
        a.StartCopy(folder.Id, moment, copies);
        var done = await RestoreSteps.RestoreReachesAsync(A, a, "done", "failed", "stopped");
        Assert.True(done.Stage == "done", done.Text + " | " + string.Join("; ", done.Details));
        foreach (var place in places)
        {
            var refused = await Assert.ThrowsAsync<ServiceException>(() => a.SaveListAsync(Path.Combine(place, "list.csv"), Ct));
            Assert.Contains("names the files of an encrypted folder in plain", refused.Message, StringComparison.Ordinal);
            Assert.Contains($"({shown})", refused.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(place, "list.csv")));
        }

        await a.SaveListAsync(Path.Combine(copies, "list.csv"), Ct);
        Assert.NotEmpty(RestoreReportTests.ReadCsv(Path.Combine(copies, "list.csv")));

        // Nothing was written where the folder is shown, nor into its store, and nothing went up.
        Assert.Equal(["Sub"], Directory.EnumerateFileSystemEntries(shown).Select(Path.GetFileName));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(shown, "Sub")));
        Assert.Equal(["Sub"], Directory.EnumerateFileSystemEntries(A.Paths.OnDemandStoreOf(added.Id), "*", SearchOption.AllDirectories).Select(Path.GetFileName).Where(n => !n!.StartsWith('.')));
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "up to date");
        Assert.Equal(["Sub"], (await a.ListDriveAsync(remote, Ct)).Select(i => i.Name));
        Assert.Empty(await a.ListDriveAsync(sub, Ct));
    }
}

/// <summary>While a copy of a folder as it was is being made, nothing of it becomes part of a sync.</summary>
public sealed class OnDemandWhereACopyIsMadeTests : IDisposable
{
    private readonly ProtonDriveHarness _drive = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _drive.Dispose();

    [Fact]
    public async Task No_folder_is_synced_or_shown_where_a_copy_is_being_made()
    {
        Assert.SkipUnless(EncryptedRestoreAndOnDemandTests.CanMount, "Needs /dev/fuse, fusermount3 and the built mount program");
        var (service, _, _, folderId, moment) = await RestoreCopySteps.SyncedFolderAsync(_drive, new() { ["a.txt"] = "a", ["Sub"] = null, ["Sub/b.txt"] = "b" });
        await using var lifetime = service;
        var other = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Other", Ct);
        var copies = Directory.CreateDirectory(_drive.Folder.Combine("Copies")).FullName;
        await RestoreCopySteps.LookUntilAsync(_drive, service, folderId, moment, copies, r => r.Text.Contains("2 files", StringComparison.Ordinal));

        // The copy is held while its files' content is on its way.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _drive.Proton.HoldAnswer = request => request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.StartsWith("/storage/blobs/", StringComparison.Ordinal) ? release.Task : null;
        try
        {
            service.StartCopy(folderId, moment, copies);
            string? part = null;
            await _drive.WaitUntilAsync(
                () => (part = Directory.EnumerateDirectories(copies).SingleOrDefault()) is not null && Directory.Exists(Path.Combine(part, "Sub")),
                "the copy's folder made");
            Assert.EndsWith(".part", part, StringComparison.Ordinal);

            // The folder it will be named as is not there yet, and a new folder in the one being made is not either:
            // each would do as a place to show a folder at.
            foreach (var place in (string[])[part![..^".part".Length], Path.Combine(part, "Sub", "New")])
            {
                var refused = await Assert.ThrowsAsync<ServiceException>(() => service.AddOnDemandFolderAsync(place, other, "Other", Ct));
                Assert.Contains("A copy of a folder as it was is being made there", refused.Message, StringComparison.Ordinal);
                Assert.False(Directory.Exists(place));
            }

            // Nor is the folder being made synced in full.
            var plain = await Assert.ThrowsAsync<ServiceException>(() => service.AddFolderAsync(part, other, "Other", Ct));
            Assert.Contains("A copy of a folder as it was is being made there", plain.Message, StringComparison.Ordinal);
            Assert.Single(service.GetState().Folders);
        }
        finally
        {
            _drive.Proton.HoldAnswer = null;
            release.TrySetResult();
        }

        var done = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed", "stopped");
        Assert.True(done.Stage == "done", done.Text + " | " + string.Join("; ", done.Details));
        Assert.Equal(new SortedDictionary<string, string?>(StringComparer.Ordinal) { ["Sub"] = null, ["Sub/b.txt"] = "b", ["a.txt"] = "a" }, RestoreCopySteps.Snapshot(done.CopyPath!));
    }
}
