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
        Assert.Equal(3, (await service.ListDriveVersionsAsync(edit.Id, Ct)).Versions.Count);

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

    /// <summary>
    /// Found by the public beta review of 7 December: putting back worked the plan out again and did that, so a file synced
    /// up after the look went to the trash with those shown. Now it is shown first, and done on the user's word again.
    /// </summary>
    [Fact]
    public async Task What_comes_after_the_look_is_shown_again_before_anything_is_done_with_it()
    {
        var (service, local, remote, folderId, moment) = await SyncedFolderAsync(new() { ["Docs"] = null, ["Docs/a.txt"] = "a" });
        await using var _ = service;
        var docs = (await service.ListDriveAsync(remote, Ct)).Single();
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "Docs", "made since.txt"), "new");
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(docs.Id, Ct)).Count == 2, "the new file up");
        var looked = await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.Text.Contains("1 item made since", StringComparison.Ordinal) && r.Details.All(d => !d.StartsWith("Left as it is", StringComparison.Ordinal)));

        // After the look, another file comes, and the history knows it as made since.
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "Docs", "later.txt"), "after the look");
        var later = await WaitForDriveItemAsync(service, docs.Id, "later.txt");
        await _drive.WaitUntilAsync(() => service.HistoryHasArrivedAsync(later, Ct), "the history to know the later file");

        service.StartRestore(folderId);
        var again = await RestoreSteps.RestoreReachesAsync(_drive, service, "ready", "done", "failed");
        var said = again.Text + " | " + string.Join("; ", again.Details) + " | looked: " + looked.Text;
        Assert.True(again.Stage == "ready", said);
        Assert.True(again.Text.Contains("changed since you looked", StringComparison.Ordinal) && again.Text.Contains("2 items made since", StringComparison.Ordinal), said);
        Assert.Equal(["a.txt", "later.txt", "made since.txt"], (await service.ListDriveAsync(docs.Id, Ct)).Select(i => i.Name).Order(StringComparer.Ordinal));

        // Put back on the user's word, as now shown.
        service.StartRestore(folderId);
        var done = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed");
        Assert.True(done.Stage == "done", done.Text + " | " + string.Join("; ", done.Details));
        Assert.Equal(["a.txt"], (await service.ListDriveAsync(docs.Id, Ct)).Select(i => i.Name));
    }

    /// <summary>
    /// The same, for what the look could not see: a file made in a folder that was then trashed comes back with the
    /// folder, and putting back would trash it. Only the bringing back, which was shown, is done before the user is asked.
    /// </summary>
    [Fact]
    public async Task What_a_folder_brought_back_from_the_trash_holds_unseen_is_shown_before_anything_is_done_with_it()
    {
        var (service, local, remote, folderId, moment) = await SyncedFolderAsync(new() { ["Album"] = null, ["Album/1.jpg"] = "photo one" });
        await using var _ = service;
        var album = (await service.ListDriveAsync(remote, Ct)).Single();
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "Album", "new.jpg"), "made since");
        var made = await WaitForDriveItemAsync(service, album.Id, "new.jpg");
        await _drive.WaitUntilAsync(() => service.HistoryHasArrivedAsync(made, Ct), "the history to know the new file");
        Directory.Delete(Path.Combine(local, "Album"), recursive: true);
        await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == 0 && service.GetState().Status == OverallStatus.UpToDate, "the folder trashed on the Drive");

        var looked = await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.Text.Contains("1 item brought back", StringComparison.Ordinal) && r.Details.All(d => !d.StartsWith("Left as it is", StringComparison.Ordinal)));
        Assert.DoesNotContain("made since", looked.Text, StringComparison.Ordinal);

        service.StartRestore(folderId);
        var again = await RestoreSteps.RestoreReachesAsync(_drive, service, "ready", "done", "failed");
        var said = again.Text + " | " + string.Join("; ", again.Details) + " | looked: " + looked.Text;
        Assert.True(again.Stage == "ready", said);
        Assert.True(again.Text.Contains("1 item was brought back", StringComparison.Ordinal) && again.Text.Contains("1 item made since", StringComparison.Ordinal), said);
        Assert.Equal(["1.jpg", "new.jpg"], (await service.ListDriveAsync(album.Id, Ct)).Select(i => i.Name).Order(StringComparer.Ordinal));

        service.StartRestore(folderId);
        var done = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed");
        Assert.True(done.Stage == "done", done.Text + " | " + string.Join("; ", done.Details));
        Assert.Equal(["1.jpg"], (await service.ListDriveAsync(album.Id, Ct)).Select(i => i.Name));
        await _drive.WaitUntilAsync(() => !File.Exists(Path.Combine(local, "Album", "new.jpg")) && File.Exists(Path.Combine(local, "Album", "1.jpg")), "the folder here as it was");
    }

    /// <summary>
    /// Public beta review of 7 December, second check: what the look said goes to the trash was taken by its ID alone. An
    /// empty folder made since that a file came into after the look, and a file made since that was renamed after the
    /// look, went to the trash without asking again. Each is now shown again first.
    /// </summary>
    [Theory]
    [InlineData("a file into the folder")]
    [InlineData("the file renamed")]
    public async Task What_the_look_said_goes_to_the_trash_and_changed_since_is_shown_again_first(string change)
    {
        var (service, local, remote, folderId, moment) = await SyncedFolderAsync(new() { ["keep.txt"] = "kept" });
        await using var _ = service;
        string made;
        if (change == "a file into the folder")
        {
            Directory.CreateDirectory(Path.Combine(local, "Scratch"));
            made = await WaitForDriveItemAsync(service, remote, "Scratch");
        }
        else
        {
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "draft.txt"), "a draft");
            made = await WaitForDriveItemAsync(service, remote, "draft.txt");
        }

        await _drive.WaitUntilAsync(() => service.HistoryHasArrivedAsync(made, Ct), "the history to know what was made since");
        var looked = await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.Text.Contains("1 item made since", StringComparison.Ordinal) && r.Details.All(d => !d.StartsWith("Left as it is", StringComparison.Ordinal)));

        // After the look: work goes into what was to go.
        if (change == "a file into the folder")
        {
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "Scratch", "later.txt"), "after the look");
            var later = await WaitForDriveItemAsync(service, made, "later.txt");
            await _drive.WaitUntilAsync(() => service.HistoryHasArrivedAsync(later, Ct), "the history to know the later file");
        }
        else
        {
            File.Move(Path.Combine(local, "draft.txt"), Path.Combine(local, "final.txt"));
            await WaitForDriveItemAsync(service, remote, "final.txt");
        }

        service.StartRestore(folderId);
        var again = await RestoreSteps.RestoreReachesAsync(_drive, service, "ready", "done", "failed");
        var said = again.Text + " | " + string.Join("; ", again.Details) + " | looked: " + looked.Text;
        Assert.True(again.Stage == "ready" && again.Text.Contains("changed since you looked", StringComparison.Ordinal), said);
        var names = (await service.ListDriveAsync(remote, Ct)).Select(i => i.Name).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(change == "a file into the folder" ? ["Scratch", "keep.txt"] : ["final.txt", "keep.txt"], names);
        if (change == "a file into the folder")
        {
            Assert.Equal(["later.txt"], (await service.ListDriveAsync(made, Ct)).Select(i => i.Name));
        }
    }

    /// <summary>
    /// Public beta review of 7 December, second check: a file's version from then was put back, and another computer saved
    /// a newer one before the upload's answer came. The history noted whichever version was newest afterwards as the
    /// one from then, and a fresh look said there was nothing to put back. It notes the version the upload made.
    /// </summary>
    [Fact]
    public async Task A_save_from_elsewhere_just_after_a_version_is_put_back_is_not_noted_as_the_version_from_then()
    {
        var (service, local, remote, folderId, moment) = await SyncedFolderAsync(new() { ["doc.txt"] = "original" });
        await using var _ = service;
        var doc = await WaitForDriveItemAsync(service, remote, "doc.txt");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "doc.txt"), "damaged");
        await _drive.WaitUntilAsync(async () => (await service.ListDriveVersionsAsync(doc, Ct)).Versions.Count == 2, "the damaged version on the Drive");
        await RestoreSteps.LookUntilAsync(_drive, service, folderId, moment, r => r.Text.Contains("1 file given back", StringComparison.Ordinal));

        // The version put back is taken by the Drive; before the answer reaches this computer, another one saves anew.
        var other = await _drive.SignInAsync();
        var newer = _drive.Folder.Combine("newer.txt");
        await File.WriteAllTextAsync(newer, "saved elsewhere meanwhile", Ct);
        var held = 0;
        _drive.Proton.HoldAnswer = request =>
            request.Method == HttpMethod.Put && request.RequestUri!.AbsolutePath.Contains($"/files/{doc}/revisions/", StringComparison.Ordinal) && Interlocked.Exchange(ref held, 1) == 0
                ? Task.Run(() => other.Browser.UploadNewVersionAsync(doc, newer, null, Ct))
                : null;

        service.StartRestore(folderId);
        var done = await RestoreSteps.RestoreReachesAsync(_drive, service, "done", "failed");
        _drive.Proton.HoldAnswer = null;
        Assert.True(done.Stage == "done", done.Text + " | " + string.Join("; ", done.Details));
        Assert.Equal(1, held);
        await _drive.WaitUntilAsync(() => File.ReadAllText(Path.Combine(local, "doc.txt")) == "saved elsewhere meanwhile", "the newer save here");

        // A fresh look still offers to put the file back as it was then.
        service.DismissRestore();
        service.LookForRestore(folderId, moment);
        var looked = await RestoreSteps.RestoreReachesAsync(_drive, service, "ready");
        Assert.True(looked.Text.Contains("1 file given back", StringComparison.Ordinal), looked.Text);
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

    /// <summary>A service with the history on and a sync folder holding <paramref name="tree"/>, synced; and a moment by which the history has seen it all.</summary>
    private async Task<(DADriveService Service, string Local, string Remote, int FolderId, DateTime Moment)> SyncedFolderAsync(SortedDictionary<string, string?> tree)
    {
        var service = await _drive.StartServiceAsync();
        try
        {
            await service.UpdateSettingsAsync(service.GetState().Settings with { JournalEnabled = true }, Ct);
            var local = Directory.CreateDirectory(_drive.Folder.Combine("Sync here")).FullName;
            await WriteAsync(local, tree);
            var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
            await service.AddFolderAsync(local, remote, "Sync", Ct);
            var folderId = service.GetState().Folders.Single().Id;
            await _drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Count == tree.Keys.Count(k => !k.Contains('/', StringComparison.Ordinal)) && service.GetState().Status == OverallStatus.UpToDate, "the folder synced");

            return (service, local, remote, folderId, await RestoreSteps.MomentAllSeenAsync(_drive, service, folderId));
        }
        catch
        {
            await service.DisposeAsync();
            throw;
        }
    }

    /// <summary>The ID of the item of that name in a folder on the Drive, once it is there.</summary>
    private async Task<string> WaitForDriveItemAsync(DADriveService service, string folderId, string name)
    {
        string? id = null;
        await _drive.WaitUntilAsync(async () => (id = (await service.ListDriveAsync(folderId, Ct)).FirstOrDefault(i => i.Name == name)?.Id) is not null, $"{name} on the Drive");

        return id!;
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

    /// <summary>Saves the full list that is on show now, as the page does: with the name the state gives it.</summary>
    public static Task<ReportSavedInfo> SaveListAsync(this DADriveService service, string path, CancellationToken cancellationToken) =>
        service.SaveRestoreReportAsync(path, service.GetState().Restore?.ReportId, cancellationToken);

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

/// <summary>Putting a folder back with change records on: a change waiting for the user's answer is not acted on.</summary>
public sealed class ChangeRecordsRestoreTests : ChangeRecordsSyncBase
{
    /// <summary>
    /// Public beta review of 7 December, second check: the restore read the Drive as it is, past the change records'
    /// holds, so a file edited on the web, held for the user's answer, was offered to be put back to its old version.
    /// </summary>
    [Fact]
    [Trait("Attack", "Records")]
    public async Task A_web_edit_held_by_change_records_is_left_as_it_is_by_a_restore()
    {
        var (a, local, remote) = await FirstComputerAsync();
        await using var _ = a;
        await a.UpdateSettingsAsync(a.GetState().Settings with { JournalEnabled = true }, Ct);
        await a.HistoryStartingPoint.WaitAsync(Ct);
        var folderId = a.GetState().Folders.Single().Id;
        var moment = await RestoreSteps.MomentAllSeenAsync(A, a, folderId);

        // Edited on the web: no DA Drive recorded it, so it is held for the user's answer.
        var before = (await a.ListDriveAsync(remote, Ct)).Single(i => i.Name == "before.txt");
        var web = await B.SignInAsync();
        await using var _web = web;
        var edited = B.Folder.Combine("edited.txt");
        await File.WriteAllTextAsync(edited, "edited on the web", Ct);
        await web.Browser.UploadNewVersionAsync(before.Id, edited, null, Ct);

        a.DismissRestore();
        a.LookForRestore(folderId, moment);
        var looked = await RestoreSteps.RestoreReachesAsync(A, a, "ready");
        Assert.DoesNotContain("given back", looked.Text, StringComparison.Ordinal);
        Assert.True(looked.Text.Contains("1 item held by DA Drive's checks", StringComparison.Ordinal), looked.Text);
        Assert.Equal("from before", await File.ReadAllTextAsync(Path.Combine(local, "before.txt"), Ct));
    }
}
