// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Renames, moves and hard links in a folder with files on demand that would take an item out of sync: to a name the
/// rules leave out, or one that is not valid text. As in a folder synced in full, what is on this computer goes (its
/// Drive copy leaves the Drive folder); what is on the Drive only is refused, as out of sync it could no longer be
/// downloaded, and the user is told why.
/// </summary>
public sealed class MountedRenameTests : OnDemandAttackTestsBase
{
    private const string Rules = "*.log\n/private/\n/after/inner/note.txt";

    private const string Fix = ": out of sync, it could no longer be downloaded. Download it first (open it, or choose Keep on this computer), or change your rules.";

    private sealed record Shown(string Top, string Store);

    /// <summary>The Drive's file.txt ("data") shown with files on demand, on the Drive only.</summary>
    private async Task<Shown> MountAsync(DADriveService service, string? rules)
    {
        Assert.SkipUnless(CanMount, NeedsMount);
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var source = Drive.Folder.Combine("file.txt");
        await ProtonDriveHarness.WriteOldAsync(source, "data"u8.ToArray());
        var transfer = service.StartUpload(source, remote);
        await Drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == transfer && t.Status == ActivityStatus.Done), "file uploaded");
        var (top, store) = await ShowWithRulesAsync(service, remote, rules, "file.txt");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "placeholder synced");
        Assert.Equal(0, new FileInfo(Path.Combine(store, "file.txt")).Length);
        return new Shown(top, store);
    }

    /// <summary>Downloads a file by reading it through the mount, as a program would.</summary>
    private static async Task DownloadAsync(string path, string content)
    {
        var read = await ReadAsync(path);
        Assert.True(read.ExitCode == 0, read.Error);
        Assert.Equal(content, System.Text.Encoding.UTF8.GetString(read.Output));
    }

    private static RefusedMoveInfo Newest(DADriveService service) => service.GetState().RefusedMoves!.MaxBy(r => r.AtUtc)!;

    // Made and renamed by a program of its own, as an old archive unpacked there would be: .NET's names are text.
    private static async Task<(int Code, string Error)> BashAsync(string script, string folder)
    {
        using var bash = Process.Start(new ProcessStartInfo("bash", ["-c", script, "bash", folder]) { RedirectStandardError = true })!;
        var error = bash.StandardError.ReadToEndAsync(Ct);
        await bash.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        return (bash.ExitCode, await error);
    }

    [Fact]
    public async Task A_file_here_leaves_sync_by_a_rename_and_one_on_the_Drive_only_is_refused_with_why()
    {
        await using var service = await Drive.StartServiceAsync();
        var shown = await MountAsync(service, Rules);
        var path = Path.Combine(shown.Top, "file.txt");
        var stored = Path.Combine(shown.Store, "file.txt");

        // On the Drive only: refused before anything changes, and the user is told why. (A plain rename: .NET's move
        // without overwriting tries a hard link, then a rename, and then copies the file, which downloads it.)
        Assert.Throws<UnauthorizedAccessException>(() => File.Move(path, Path.Combine(shown.Top, "file.log"), overwrite: true));
        var excluded = Directory.CreateDirectory(Path.Combine(shown.Top, "private")).FullName;
        Assert.Throws<UnauthorizedAccessException>(() => File.Move(path, Path.Combine(excluded, "file.txt"), overwrite: true));
        Assert.Equal(0, new FileInfo(stored).Length);
        var refused = Newest(service);
        Assert.Equal(path, refused.Path);
        Assert.False(refused.Link);
        Assert.Equal("Your rules leave \"private/file.txt\" out of sync, and it is on your Drive only" + Fix, refused.Why);
        Assert.Equal(2, service.GetState().RefusedMoves!.Count);

        // A second name outside sync, never: the file would be in sync and out of it at once.
        Assert.Throws<IOException>(() => DADrive.Sync.Linux.Tests.TestFolder.HardLink(path, Path.Combine(shown.Top, "link.log")));
        refused = Newest(service);
        Assert.True(refused.Link);
        Assert.Equal("It was to have a second name (a hard link), \"link.log\", that your rules leave out of sync. Copy the file instead.", refused.Why);

        // Here: it goes, as in a folder synced in full, and stays on this computer, out of sync. (Its Drive copy leaves
        // the Drive folder at the engine's next look for changes, up to a minute later: not waited for here.)
        await DownloadAsync(path, "data");
        Assert.Equal(4, new FileInfo(stored).Length);
        File.Move(path, Path.Combine(shown.Top, "file.log"), overwrite: true);
        Assert.Equal("data", await File.ReadAllTextAsync(Path.Combine(shown.Top, "file.log"), Ct));
        Assert.Equal(3, service.GetState().RefusedMoves!.Count);

        // What is out of sync already moves freely.
        File.Move(Path.Combine(shown.Top, "file.log"), Path.Combine(excluded, "file.log"), overwrite: true);
        Assert.Equal("data", await File.ReadAllTextAsync(Path.Combine(excluded, "file.log"), Ct));
    }

    [Fact]
    public async Task A_literal_deleted_suffix_is_a_live_name_for_saves_moves_and_links()
    {
        await using var service = await Drive.StartServiceAsync();
        var shown = await MountAsync(service, Rules);
        var folder = Directory.CreateDirectory(Path.Combine(shown.Top, "drafts (deleted)")).FullName;
        var temporary = Path.Combine(folder, ".save.tmp");
        var saved = Path.Combine(folder, "note (deleted)");
        await File.WriteAllTextAsync(temporary, "edited", Ct);
        File.Move(temporary, saved, overwrite: true);
        var second = Path.Combine(shown.Top, "second.txt");
        DADrive.Sync.Linux.Tests.TestFolder.HardLink(saved, second);
        Assert.Equal("edited", await File.ReadAllTextAsync(second, Ct));

        var online = Path.Combine(shown.Top, "file.txt");
        Assert.Throws<UnauthorizedAccessException>(() => File.Move(online, Path.Combine(folder, "file.log"), overwrite: true));
        File.Move(online, Path.Combine(folder, "file.txt"), overwrite: true);
        Assert.Equal(0, new FileInfo(Path.Combine(shown.Store, "drafts (deleted)", "file.txt")).Length);
    }

    /// <summary>
    /// Without rules the mount asks only about a name that is not valid text, and an ordinary save in one folder not at
    /// all: under a name ending in " (deleted)" it failed once the mount asked without rules (review of 16 December).
    /// A file on the Drive only is still kept from a name that is not valid text there.
    /// </summary>
    [Fact]
    public async Task Without_rules_a_literal_deleted_suffix_is_a_live_name_too()
    {
        await using var service = await Drive.StartServiceAsync();
        var shown = await MountAsync(service, rules: null);
        var folder = Directory.CreateDirectory(Path.Combine(shown.Top, "drafts (deleted)")).FullName;
        var saved = Path.Combine(folder, "note (deleted)");
        await File.WriteAllTextAsync(Path.Combine(folder, ".save.tmp"), "edited", Ct);
        File.Move(Path.Combine(folder, ".save.tmp"), saved, overwrite: true);
        File.Move(saved, Path.Combine(shown.Top, "note.txt"), overwrite: true);
        File.Move(Path.Combine(shown.Top, "note.txt"), saved, overwrite: true);
        Assert.Equal("edited", await File.ReadAllTextAsync(saved, Ct));

        File.Move(Path.Combine(shown.Top, "file.txt"), Path.Combine(folder, "file.txt"), overwrite: true);
        var leaving = await BashAsync("cd \"$1\" && mv file.txt $'fil\\xe9.txt'", folder);
        Assert.NotEqual(0, leaving.Code);
        Assert.Contains("Permission denied", leaving.Error, StringComparison.Ordinal);
        Assert.Equal(0, new FileInfo(Path.Combine(shown.Store, "drafts (deleted)", "file.txt")).Length);
    }

    [Fact]
    public async Task A_folder_leaves_sync_only_with_all_of_it_here()
    {
        await using var service = await Drive.StartServiceAsync();
        var shown = await MountAsync(service, Rules);
        var box = Directory.CreateDirectory(Path.Combine(shown.Top, "box")).FullName;
        Directory.CreateDirectory(Path.Combine(box, "deep"));
        await File.WriteAllTextAsync(Path.Combine(box, "deep", "local.txt"), "local", Ct);
        File.Move(Path.Combine(shown.Top, "file.txt"), Path.Combine(box, "deep", "file.txt"), overwrite: true);
        var excluded = Directory.CreateDirectory(Path.Combine(shown.Top, "private")).FullName;

        Assert.ThrowsAny<IOException>(() => Directory.Move(box, Path.Combine(excluded, "box")));
        var refused = Newest(service);
        Assert.Equal(box, refused.Path);
        Assert.Equal("Your rules leave \"private/box\" out of sync, and \"deep/file.txt\" in it is on your Drive only" + Fix, refused.Why);
        Assert.Equal("local", await File.ReadAllTextAsync(Path.Combine(box, "deep", "local.txt"), Ct));

        await DownloadAsync(Path.Combine(box, "deep", "file.txt"), "data");
        Directory.Move(box, Path.Combine(excluded, "box"));
        Assert.Equal("data", await File.ReadAllTextAsync(Path.Combine(excluded, "box", "deep", "file.txt"), Ct));
        Assert.Equal("local", await File.ReadAllTextAsync(Path.Combine(excluded, "box", "deep", "local.txt"), Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_remote_parent_rename_keeps_the_file_on_both_sides(bool sameRenameHere)
    {
        Assert.SkipUnless(CanMount, NeedsMount);
        var (started, remote) = await ServiceWithFolderAsync();
        await using var service = started;
        var parent = await service.CreateDriveFolderAsync(remote, "before", Ct);
        var source = Drive.Folder.Combine("note.txt");
        await ProtonDriveHarness.WriteOldAsync(source, "only on Drive");
        var transfer = service.StartUpload(source, parent);
        await Drive.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == transfer && t.Status == ActivityStatus.Done), "file uploaded");
        var (top, store) = await ShowWithRulesAsync(service, remote, "/after/note.txt");
        var before = Path.Combine(top, "before", "note.txt");
        var after = Path.Combine(top, "after", "note.txt");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate && File.Exists(before), "placeholder ready");
        Assert.Equal(0, new FileInfo(Path.Combine(store, "before", "note.txt")).Length);
        var folder = service.GetState().Folders.Single();
        if (sameRenameHere)
        {
            await DownloadAsync(before, "only on Drive");
            await service.SetFolderPausedAsync(folder.Id, true, Ct);
            Directory.Move(Path.GetDirectoryName(before)!, Path.GetDirectoryName(after)!);
            await service.RenameDriveItemAsync(parent, "after", Ct);
            await service.SetFolderPausedAsync(folder.Id, false, Ct);
        }
        else
        {
            await service.RenameDriveItemAsync(parent, "after", Ct);
            await Drive.WaitUntilAsync(() => service.GetState().RefusedMoves?.Count > 0, "online-only child protected");
            Assert.Contains("after/note.txt", Newest(service).Why);
            Assert.Contains("before/note.txt", Newest(service).Why);
            Assert.False(File.Exists(after));
            service.CompareWithDrive(folder.Id);
            await Drive.WaitUntilAsync(() => !service.GetState().Folders.Single().ComparingWithDrive, "compared while waiting");
            Assert.Single(service.GetState().RefusedMoves!);
            await DownloadAsync(before, "only on Drive");
            service.SyncNow();
        }

        await Drive.WaitUntilAsync(() => File.Exists(after) && service.GetState().Status == OverallStatus.UpToDate, "move retried after download");
        Assert.Equal("only on Drive", await File.ReadAllTextAsync(after, Ct));
        Assert.Equal("note.txt", Assert.Single(await service.ListDriveAsync(parent, Ct)).Name);
        Assert.Equal("after/note.txt", service.GetState().Folders.Single().MovedExclusion?.Example);
    }

    [Fact]
    public async Task A_folder_moved_within_sync_where_a_rule_leaves_part_of_it_out_needs_that_part_here()
    {
        await using var service = await Drive.StartServiceAsync();
        var shown = await MountAsync(service, Rules);
        var before = Path.Combine(shown.Top, "before");
        var inner = Directory.CreateDirectory(Path.Combine(before, "inner")).FullName;
        File.Move(Path.Combine(shown.Top, "file.txt"), Path.Combine(inner, "note.txt"), overwrite: true);

        Assert.ThrowsAny<IOException>(() => Directory.Move(before, Path.Combine(shown.Top, "after")));
        Assert.Equal("At its new place, your rules leave \"after/inner/note.txt\" out of sync, and \"inner/note.txt\" in it is on your Drive only" + Fix, Newest(service).Why);

        // A local file there (it was refused too, 16 December), or one downloaded: the folder goes.
        await File.WriteAllTextAsync(Path.Combine(inner, "other.txt"), "other", Ct);
        await DownloadAsync(Path.Combine(inner, "note.txt"), "data");
        Directory.Move(before, Path.Combine(shown.Top, "after"));
        Assert.Equal("data", await File.ReadAllTextAsync(Path.Combine(shown.Top, "after", "inner", "note.txt"), Ct));
        Assert.Equal("other", await File.ReadAllTextAsync(Path.Combine(shown.Top, "after", "inner", "other.txt"), Ct));
    }

    /// <summary>
    /// Without rules, a name that is not valid text still takes an item out of sync: a file on the Drive only was let take
    /// one, and could no longer be downloaded (16 December).
    /// </summary>
    [Fact]
    public async Task Without_rules_a_name_that_is_not_valid_text_needs_the_file_here()
    {
        await using var service = await Drive.StartServiceAsync();
        var shown = await MountAsync(service, rules: null);

        var leaving = await BashAsync("cd \"$1\" && mv file.txt $'fil\\xe9.txt'", shown.Top);
        Assert.NotEqual(0, leaving.Code);
        Assert.Contains("Permission denied", leaving.Error, StringComparison.Ordinal);
        Assert.Equal(
            "Its new name is not valid text (UTF-8), which sync leaves out, and it is on your Drive only: out of sync, it could no longer be downloaded. "
            + "Download it first (open it, or choose Keep on this computer), or choose a name that is valid text.",
            Newest(service).Why);

        // Text to text is not asked about, and from a name that is not text nothing leaves sync.
        File.Move(Path.Combine(shown.Top, "file.txt"), Path.Combine(shown.Top, "renamed.txt"), overwrite: true);
        var made = await BashAsync("cd \"$1\" && printf x > $'caf\\xe9.txt' && mv $'caf\\xe9.txt' cafe.txt", shown.Top);
        Assert.True(made.Code == 0, made.Error);

        await DownloadAsync(Path.Combine(shown.Top, "renamed.txt"), "data");
        var left = await BashAsync("cd \"$1\" && mv renamed.txt $'fil\\xe9.txt' && cat $'fil\\xe9.txt'", shown.Top);
        Assert.True(left.Code == 0, left.Error);
        Assert.Single(service.GetState().RefusedMoves!);
    }

    /// <summary>
    /// Live-readiness review of 16 December, finding 2: without rules, a rename to a name Proton's engine leaves out (a
    /// temporary file's, as "file.tmp") went ahead for a file on the Drive only. The engine took the file for removed, its
    /// Drive copy went to the Drive's trash, and what stayed was an empty placeholder that could no longer be downloaded.
    /// It is refused as a rename into an excluded place is. One here goes, and its content is never let go of as synced
    /// afterwards: not by the download cache, nor when the folder stops without its downloads.
    /// </summary>
    [Fact]
    public async Task A_temporary_files_name_takes_a_file_out_of_sync_only_with_it_here_and_it_stays_here()
    {
        await using var service = await Drive.StartServiceAsync();
        await service.UpdateSettingsAsync(service.GetState().Settings with { CacheGiB = 1 }, Ct);
        var shown = await MountAsync(service, rules: null);
        var path = Path.Combine(shown.Top, "file.txt");
        var renamed = Path.Combine(shown.Top, "file.tmp");

        Assert.Throws<UnauthorizedAccessException>(() => File.Move(path, renamed, overwrite: true));
        Assert.Equal(
            "\"file.tmp\" is a temporary file's name, which sync leaves out, and it is on your Drive only: out of sync, it could no longer be downloaded. "
            + "Download it first (open it, or choose Keep on this computer), or choose a name that is not a temporary file's.",
            Newest(service).Why);
        Assert.Equal(0, new FileInfo(Path.Combine(shown.Store, "file.txt")).Length);

        // Here: it goes, with its content, which the cache does not free and stopping the folder keeps.
        await DownloadAsync(path, "data");
        File.Move(path, renamed, overwrite: true);
        var folder = service.GetState().Folders.Single();
        service.TrimDownloadCache(folder.Id, () => 1, Ct);
        Assert.Equal(4, new FileInfo(Path.Combine(shown.Store, "file.tmp")).Length);
        await service.RemoveFolderAsync(folder.Id, Ct, keepFetched: false);
        Assert.Equal("data", await File.ReadAllTextAsync(renamed, Ct));
    }

    /// <summary>
    /// Security review of 18 December: a swap of two names (renameat2 with RENAME_EXCHANGE) to an ordinary name went
    /// ahead without the check, as a rename within one folder does, while the other item took the name asked from: a
    /// file on the Drive only, swapped with a temporary file of the user's, took its name and left sync as a rename to it
    /// would. A swap is checked both ways now.
    /// </summary>
    [Fact]
    public async Task A_swap_of_names_that_gives_a_file_on_the_Drive_only_a_temporary_files_name_is_refused()
    {
        await using var service = await Drive.StartServiceAsync();
        var shown = await MountAsync(service, rules: null);
        var path = Path.Combine(shown.Top, "file.txt");
        var temporary = Path.Combine(shown.Top, "file.tmp");
        await File.WriteAllTextAsync(temporary, "scratch", Ct);

        const int atCwd = -100;
        var swapped = DADrive.Sync.Linux.Interop.Libc.RenameAt2(atCwd, temporary, atCwd, path, DADrive.Sync.Linux.Interop.Libc.RENAME_EXCHANGE);
        var error = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();

        Assert.True(swapped == -1 && error is 1 or 13, $"the swap: {swapped}, error {error}");
        Assert.Contains("\"file.tmp\" is a temporary file's name", Newest(service).Why, StringComparison.Ordinal);
        Assert.Equal(0, new FileInfo(Path.Combine(shown.Store, "file.txt")).Length);
        Assert.Equal("scratch", await File.ReadAllTextAsync(temporary, Ct));

        // Here, it may: the swap goes, both ways.
        await DownloadAsync(path, "data");
        Assert.Equal(0, DADrive.Sync.Linux.Interop.Libc.RenameAt2(atCwd, temporary, atCwd, path, DADrive.Sync.Linux.Interop.Libc.RENAME_EXCHANGE));
        Assert.Equal("scratch", await File.ReadAllTextAsync(path, Ct));
        Assert.Equal("data", await File.ReadAllTextAsync(temporary, Ct));
    }

    /// <summary>
    /// A name in the sync engine's own pattern for a download under way (".~name-Temp-abcdef.tmp") is never given to a
    /// file of the user's on the mount: renamed to it, or given it as a second name, the file would leave sync as any
    /// temporary file's name does, while the download cache and a folder stopped without its downloads take such a name
    /// for the engine's own and could let go of its content as synced (showstopper review of 17 December, from reading:
    /// so it is refused, and stays so).
    /// </summary>
    [Fact]
    public async Task A_file_is_never_given_the_engines_own_temporary_name_on_the_mount()
    {
        await using var service = await Drive.StartServiceAsync();
        var shown = await MountAsync(service, rules: null);
        var path = Path.Combine(shown.Top, "file.txt");
        var named = Path.Combine(shown.Top, ".~file.txt-Temp-abcdef.tmp");

        await DownloadAsync(path, "data");
        Assert.Throws<IOException>(() => File.Move(path, named, overwrite: true));
        Assert.Throws<IOException>(() => DADrive.Sync.Linux.Tests.TestFolder.HardLink(path, named));
        Assert.False(File.Exists(Path.Combine(shown.Store, ".~file.txt-Temp-abcdef.tmp")));
        Assert.Equal("data", await File.ReadAllTextAsync(path, Ct));
    }

    /// <summary>
    /// Live-readiness review of 16 December, finding 1: an edit made while the folder was paused, whose size and time a
    /// program then put back, was taken for the synced version when the folder stopped without its downloads, and
    /// deleted: the only copy. Each download is read before it is deleted; one that is not the Drive's version is kept.
    /// </summary>
    [Fact]
    public async Task An_edit_whose_size_and_time_were_put_back_is_kept_when_the_folder_stops_without_its_downloads()
    {
        await using var service = await Drive.StartServiceAsync();
        var shown = await MountAsync(service, rules: null);
        var path = Path.Combine(shown.Top, "file.txt");
        var stored = Path.Combine(shown.Store, "file.txt");
        await DownloadAsync(path, "data");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        var folder = service.GetState().Folders.Single();
        await service.SetFolderPausedAsync(folder.Id, true, Ct);

        // Written, and its time put back, by a program of its own (as touch -r does), through the mount.
        var time = File.GetLastWriteTimeUtc(stored);
        var ticks = (time - DateTime.UnixEpoch).Ticks;
        var at = $"@{ticks / TimeSpan.TicksPerSecond}.{ticks % TimeSpan.TicksPerSecond * 100:D9}";
        var edit = await BashAsync($"printf edit > \"$1/file.txt\" && touch -m -d {at} \"$1/file.txt\"", shown.Top);
        Assert.True(edit.Code == 0, edit.Error);
        Assert.Equal(("edit", time), (await File.ReadAllTextAsync(stored, Ct), File.GetLastWriteTimeUtc(stored)));

        await service.RemoveFolderAsync(folder.Id, Ct, keepFetched: false);
        Assert.Equal("edit", await File.ReadAllTextAsync(path, Ct));
    }

    /// <summary>
    /// Live-readiness review of 16 December, finding 1, as it was found: such an edit made while the folder was paused
    /// was never uploaded (sync goes by size and time) and nothing said so. When the folder resumes, the check finds it
    /// and holds it as possibly damaged; Keep sends it up.
    /// </summary>
    [Fact]
    public async Task An_edit_made_while_paused_with_its_time_put_back_is_found_on_resume_and_goes_up_when_kept()
    {
        Drive.Integrity = new DADrive.Core.Integrity.IntegrityCheckOptions { StartDelay = TimeSpan.FromDays(1), WrittenSettle = TimeSpan.FromMilliseconds(300), OnBattery = () => false };
        await using var service = await Drive.StartServiceAsync();
        var shown = await MountAsync(service, rules: null);
        var path = Path.Combine(shown.Top, "file.txt");
        var stored = Path.Combine(shown.Store, "file.txt");
        await DownloadAsync(path, "data");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        var folder = service.GetState().Folders.Single();
        await Drive.WaitUntilAsync(() => service.ContentRecordsOf(folder.Id)?.Count == 1, "the download recorded");
        await service.SetFolderPausedAsync(folder.Id, true, Ct);

        var time = File.GetLastWriteTimeUtc(stored);
        var ticks = (time - DateTime.UnixEpoch).Ticks;
        var at = $"@{ticks / TimeSpan.TicksPerSecond}.{ticks % TimeSpan.TicksPerSecond * 100:D9}";
        var edit = await BashAsync($"printf edit > \"$1/file.txt\" && touch -m -d {at} \"$1/file.txt\"", shown.Top);
        Assert.True(edit.Code == 0, edit.Error);
        await service.SetFolderPausedAsync(folder.Id, false, Ct);

        await Drive.WaitUntilAsync(() => service.GetState().DamagedFiles?.Count == 1, "the edit made while paused, said");
        await service.KeepDamagedFileAsync(folder.Id, service.GetState().DamagedFiles![0].Path, Ct);
        await using var web = await Drive.SignInAsync();
        var readBack = Drive.Folder.Combine("read-back.txt");
                await Drive.WaitUntilAsync(
            async () =>
            {
                var file = Assert.Single(await service.ListDriveAsync(folder.RemoteFolderId, Ct));
                File.Delete(readBack);
                try
                {
                    await web.Browser.DownloadAsync(file.Id, readBack, null, Ct);
                }
                catch (Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemClientException ex) when (ex.ErrorCode == Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemErrorCode.MetadataMismatch)
                {
                    // The edit went up between the download's look at the file and its opening of it, and Proton's code
                    // refused the version that had just stopped being the newest: what is waited for came, so look
                    // again. Taken for a failure of the test, on a busy lab machine (p330-2, 19 December).
                    return false;
                }

                return await File.ReadAllTextAsync(readBack, Ct) == "edit";
            },
            "the edit on the Drive");
    }

    /// <summary>
    /// Review of 16 December: with rules, a rename from a name that is not valid text failed, though sync never held it
    /// and the rules say nothing of it, and DA Drive itself tells the user to make that rename to have it synced; so did
    /// every save in a folder so named, and a folder holding such a name could not be moved at all. They go as they do
    /// without rules. A file on the Drive only given such a name leaves sync, and is refused as into an excluded place.
    /// </summary>
    [Fact]
    public async Task Names_that_are_not_valid_text_are_renamed_and_moved_as_without_rules()
    {
        await using var service = await Drive.StartServiceAsync();
        var shown = await MountAsync(service, Rules);
        var top = shown.Top;

        var renamed = await BashAsync("cd \"$1\" && printf x > $'caf\\xe9.txt' && mv $'caf\\xe9.txt' cafe.txt", top);
        Assert.True(renamed.Code == 0, renamed.Error);
        Assert.Equal("x", await File.ReadAllTextAsync(Path.Combine(top, "cafe.txt"), Ct));

        var saved = await BashAsync("cd \"$1\" && mkdir $'d\\xe9j\\xe0' && printf z > $'d\\xe9j\\xe0/.note.tmp' && mv $'d\\xe9j\\xe0/.note.tmp' $'d\\xe9j\\xe0/note.txt'", top);
        Assert.True(saved.Code == 0, saved.Error);

        var moved = await BashAsync("cd \"$1\" && mkdir held && printf y > $'held/r\\xe9sum\\xe9' && mv held kept", top);
        Assert.True(moved.Code == 0, moved.Error);
        Assert.Single(Directory.GetFiles(Path.Combine(top, "kept")));

        // Excluded already, an item can take such a name too; one on the Drive only cannot, by a rename or a link.
        var excluded = await BashAsync("cd \"$1\" && printf l > notes.log && mv notes.log $'n\\xf6tes.log'", top);
        Assert.True(excluded.Code == 0, excluded.Error);
        var leaving = await BashAsync("cd \"$1\" && mv file.txt $'fil\\xe9.txt'", top);
        Assert.NotEqual(0, leaving.Code);
        Assert.Contains("Permission denied", leaving.Error, StringComparison.Ordinal);
        var linked = await BashAsync("cd \"$1\" && ln file.txt $'fil\\xe9.txt'", top);
        Assert.NotEqual(0, linked.Code);
        Assert.Contains("Permission denied", linked.Error, StringComparison.Ordinal);
        Assert.Equal("data", await File.ReadAllTextAsync(Path.Combine(top, "file.txt"), Ct));
    }
}
