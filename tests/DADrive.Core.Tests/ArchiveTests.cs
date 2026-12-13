// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Encryption;
using DADrive.Ipc;
using DADrive.Sync.Safety;

namespace DADrive.Core.Tests;

/// <summary>
/// Archives: a local folder copied to the Drive by syncing it until it is up to date and then stopping, plain (in
/// "Archives" at the top of the Drive) or encrypted (at the top, with the DA Drive code or a code of its own), brought
/// up to date again on the user's word. The folder here is never changed by it.
/// </summary>
public sealed class ArchiveTests : EncryptedFolderSyncBase
{
    /// <summary>Everything about a folder's files a change here would show: each file's text and time, and each folder.</summary>
    private static SortedDictionary<string, string> Unchanged(string root)
    {
        var seen = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, path);
            seen[relative] = Directory.Exists(path)
                ? "folder"
                : $"{File.ReadAllText(path)}|{File.GetLastWriteTimeUtc(path):O}";
        }

        return seen;
    }

    private async Task<string> LocalFolderAsync(ProtonDriveHarness on, string name, params (string Path, string Content)[] files)
    {
        var local = Directory.CreateDirectory(on.Folder.Combine(name)).FullName;
        foreach (var (path, content) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(local, path))!);
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, path), content);
        }

        return local;
    }

    private static FolderInfo Archive(DADriveService service) => Assert.Single(service.GetState().Archives ?? []);

    /// <summary>Waits until the archive's run has ended: stopped, all of it on the Drive since <paramref name="after"/>.</summary>
    private Task DoneAsync(DADriveService service, string what, DateTime? after = null) =>
        A.WaitUntilAsync(
            () => service.GetState().Archives is [{ Paused: true, Archive.DoneUtc: { } done }] && done > (after ?? DateTime.MinValue),
            () => $"{what} (archive now: {service.GetState().Archives?.SingleOrDefault()})");

    private static async Task<IReadOnlyList<string>> NamesAsync(DADriveService service, string folderId) =>
        [.. (await service.ListDriveAsync(folderId, Ct)).Where(i => !i.Held).Select(i => i.Name).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task A_plain_archive_goes_into_Archives_is_left_as_it_is_once_it_is_all_there_and_is_updated_without_the_folder_here_ever_changing()
    {
        var a = await A.StartServiceAsync();
        await using var _a = a;
        var local = await LocalFolderAsync(A, "Projects", ("plan.txt", "the plan"), (Path.Combine("2025", "report.txt"), "the report for 2025"), (Path.Combine("2025", "old.txt"), "an old note"));
        var before = Unchanged(local);

        var preview = await a.PreviewArchiveAsync(local, "Projects", ArchiveEncryption.None, Ct);
        Assert.Null(preview.Problem);
        Assert.Equal(4, preview.Items);
        Assert.Contains("\"Archives\" at the top of your Drive", preview.Where, StringComparison.Ordinal);
        Assert.Null(preview.AskAboutArchives);

        var started = await a.ArchiveFolderAsync(new ArchiveRequest(local, "Projects", ArchiveEncryption.None), Ct);
        Assert.Equal(ArchiveEncryption.None, started.Archive?.Encryption);
        await DoneAsync(a, "the archive all on the Drive");

        // On the Drive: "Archives" at the top, made for it, and the folder in it as it is here.
        var root = a.DriveRoot();
        var archives = Assert.Single(await a.ListDriveAsync(root, Ct), i => i.Name == DADriveService.ArchivesFolderName);
        Assert.False(archives.Encrypted);
        Assert.Equal(["Projects"], await NamesAsync(a, archives.Id));
        var archive = Archive(a);
        Assert.Equal(["2025", "plan.txt"], await NamesAsync(a, archive.RemoteFolderId));

        // Listed as an archive, not as a sync folder; no reminder of a folder left paused; nothing here changed.
        Assert.Equal([new DriveArchiveInfo(archive.RemoteFolderId, "Projects", ArchiveEncryption.None, FolderId: archive.Id)], await a.ListDriveArchivesAsync(Ct));
        var state = a.GetState();
        Assert.Empty(state.Folders);
        Assert.Null(state.Reminder);
        Assert.Equal(OverallStatus.NotSyncing, state.Status);
        Assert.Equal(before, Unchanged(local));
        Assert.Empty(await a.SyncRootsAsync(Ct));

        // Changes here since: brought up to date, the file removed here to the Drive's trash.
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "plan.txt"), "the plan, changed");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "new.txt"), "written after the first run");
        File.Delete(Path.Combine(local, "2025", "old.txt"));
        var changed = Unchanged(local);
        var firstDone = Archive(a).Archive!.DoneUtc;
        await a.UpdateArchiveAsync(archive.Id, code: null, passphrase: false, Ct);
        await DoneAsync(a, "the archive up to date again", firstDone);
        Assert.Equal(["2025", "new.txt", "plan.txt"], await NamesAsync(a, archive.RemoteFolderId));
        Assert.Contains(await TrashListing.ReadAsync(a, Ct), i => i.Name == "old.txt");
        Assert.Equal(changed, Unchanged(local));

        // A change made to the copy on the Drive is never brought here: the run does not end as done, and says why.
        var reportId = (await a.ListDriveAsync(archive.RemoteFolderId, Ct)).Single(i => i.Name == "2025").Id;
        await a.CreateDriveFolderAsync(reportId, "made on the Drive", Ct);
        var secondDone = Archive(a).Archive!.DoneUtc;
        await a.UpdateArchiveAsync(archive.Id, code: null, passphrase: false, Ct);
        await A.WaitUntilAsync(
            () => Archive(a) is { Paused: false, Status: FolderStatus.Incomplete, NotSynced: { } why } && why.Contains("an archive never changes the folder on this computer", StringComparison.Ordinal),
            () => $"the archive held at the change on the Drive (now: {Archive(a)})");
        Assert.Equal(secondDone, Archive(a).Archive!.DoneUtc);
        Assert.Equal(changed, Unchanged(local));

        // Taken off the list, as it is (in that update): the copy on the Drive and the folder here stay, and it is still
        // found on the Drive, as an archive this computer no longer has on its list.
        await a.RemoveArchiveAsync(archive.Id, Ct);
        Assert.Empty(a.GetState().Archives ?? []);
        Assert.Contains("plan.txt", await NamesAsync(a, archive.RemoteFolderId));
        Assert.Equal(changed, Unchanged(local));
        Assert.Equal([new DriveArchiveInfo(archive.RemoteFolderId, "Projects", ArchiveEncryption.None)], await a.ListDriveArchivesAsync(Ct));
        Assert.Empty(A.Proton.Unexpected);
    }

    [Fact]
    public async Task An_archive_with_its_own_code_forgets_its_key_when_asked_and_opens_again_only_with_that_code_here_and_on_another_computer()
    {
        var a = await A.StartServiceAsync();
        await using var _a = a;
        var driveCode = await a.CreateCodeAsync(Ct);
        var local = await LocalFolderAsync(A, "Tax papers", ("return.txt", Secret + "the return"), (Path.Combine("Receipts", "one.txt"), Secret + "a receipt"));
        var before = Unchanged(local);
        var ownCode = DADriveCode.New().ToString();

        // The DA Drive code is not a code of its own.
        Assert.Contains("That is your DA Drive code", (await Assert.ThrowsAsync<ServiceException>(() => a.ArchiveFolderAsync(new ArchiveRequest(local, "Tax papers", ArchiveEncryption.OwnCode, driveCode, KeepKey: false), Ct))).Message, StringComparison.Ordinal);

        Assert.Null((await a.PreviewArchiveAsync(local, "Tax papers", ArchiveEncryption.OwnCode, Ct)).Problem);
        await a.ArchiveFolderAsync(new ArchiveRequest(local, "Tax papers", ArchiveEncryption.OwnCode, ownCode, KeepKey: false), Ct);
        await DoneAsync(a, "the archive all on the Drive");

        // Its key goes once its engine has stopped, a moment after the run is written down as done.
        await A.WaitUntilAsync(() => Archive(a).Archive is { KeyHere: false }, "the archive's key forgotten");
        var archive = Archive(a);
        Assert.Equal(new ArchiveInfo(archive.Archive!.CreatedUtc, archive.Archive.DoneUtc, ArchiveEncryption.OwnCode, KeyHere: false, KeyKept: false, ForgetKey: true), archive.Archive);
        Assert.Equal(before, Unchanged(local));

        // Its pointer in "Archives", by which every computer finds it.
        var root = a.DriveRoot();
        var archivesFolder = Assert.Single(await a.ListDriveAsync(root, Ct), i => i.Name == DADriveService.ArchivesFolderName);
        Assert.Equal(["Tax papers" + DADriveService.PointerSuffix], await NamesAsync(a, archivesFolder.Id));
        Assert.Equal([new DriveArchiveInfo(archive.RemoteFolderId, "Tax papers", ArchiveEncryption.OwnCode, Locked: true, FolderId: archive.Id)], await a.ListDriveArchivesAsync(Ct));

        // At the top of the Drive, encrypted and locked: nothing in it can be read without its code.
        var onDrive = Assert.Single(await a.ListDriveAsync(root, Ct), i => i.Id == archive.RemoteFolderId);
        Assert.True(onDrive.Encrypted);
        Assert.True(onDrive.Locked);
        Assert.Empty(await NamesAsync(a, archive.RemoteFolderId));

        // Its header opens with its own code only, and the recovery sheet of the DA Drive code leaves it out.
        var sheet = a.ArchiveSheetOf(archive.Id);
        var header = FolderHeader.FromText(sheet.Header)!;
        _ = FolderHeader.Open(DADriveCode.Parse(ownCode)!, header, Ct);
        Assert.Throws<FolderHeaderException>(() => FolderHeader.Open(DADriveCode.Parse(driveCode)!, header, Ct));
        Assert.Empty(a.ShowRecoverySheet().Folders);

        // An update needs the code, and only the right one; it forgets the key again when it ends.
        Assert.Equal(DADriveService.ArchiveNeedsCodeText, (await Assert.ThrowsAsync<ServiceException>(() => a.UpdateArchiveAsync(archive.Id, null, false, Ct))).Message);
        Assert.Contains("does not open", (await Assert.ThrowsAsync<ServiceException>(() => a.UpdateArchiveAsync(archive.Id, DADriveCode.New().ToString(), false, Ct))).Message, StringComparison.Ordinal);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "later.txt"), Secret + "written later");
        await a.UpdateArchiveAsync(archive.Id, ownCode, false, Ct);
        await DoneAsync(a, "the archive up to date again", archive.Archive.DoneUtc);
        await A.WaitUntilAsync(() => Archive(a).Archive is { KeyHere: false }, "the archive's key forgotten again");

        // Unlocked for the session, it opens on the Drive page; locked again, it does not.
        await a.UnlockArchiveAsync(archive.Id, ownCode, passphrase: false, keep: false, Ct);
        Assert.True(Archive(a).Archive is { KeyHere: true, KeyKept: false });
        Assert.Equal(["Receipts", "later.txt", "return.txt"], await NamesAsync(a, archive.RemoteFolderId));
        a.LockArchive(archive.Id);
        Assert.Empty(await NamesAsync(a, archive.RemoteFolderId));

        // Kept on the user's word, it stays kept across a restart; forgotten, it is gone.
        await a.UnlockArchiveAsync(archive.Id, ownCode, passphrase: false, keep: true, Ct);
        await a.DisposeAsync();
        a = await A.StartServiceAsync(signIn: false);
        await using var _a2 = a;
        await A.WaitUntilAsync(() => a.GetState().Archives is [{ Archive.KeyKept: true }], "the key kept after a restart");
        Assert.Equal(["Receipts", "later.txt", "return.txt"], await NamesAsync(a, archive.RemoteFolderId));
        await a.ForgetArchiveKeyAsync(archive.Id, Ct);
        Assert.True(Archive(a).Archive is { KeyHere: false, ForgetKey: true });

        // On another computer, with the same DA Drive code, it is found among the archives, locked until its own code is given.
        var b = await B.StartServiceAsync();
        await using var _b = b;
        await b.EnterCodeAsync(driveCode, Ct);
        Assert.Equal([new DriveArchiveInfo(archive.RemoteFolderId, "Tax papers", ArchiveEncryption.OwnCode, Locked: true)], await b.ListDriveArchivesAsync(Ct));
        Assert.True(Assert.Single(await b.ListDriveAsync(root, Ct), i => i.Id == archive.RemoteFolderId).Locked);
        Assert.Contains("does not open", (await Assert.ThrowsAsync<ServiceException>(() => b.UnlockDriveFolderAsync(archive.RemoteFolderId, driveCode, false, Ct))).Message, StringComparison.Ordinal);
        await b.UnlockDriveFolderAsync(archive.RemoteFolderId, ownCode, false, Ct);
        Assert.False(Assert.Single(await b.ListDriveArchivesAsync(Ct)).Locked);
        Assert.False(Assert.Single(await b.ListDriveAsync(root, Ct), i => i.Id == archive.RemoteFolderId).Locked);
        Assert.Equal(["Receipts", "later.txt", "return.txt"], await NamesAsync(b, archive.RemoteFolderId));

        // And downloads as it was archived.
        var into = Directory.CreateDirectory(B.Folder.Combine("Downloads")).FullName;
        var transfer = b.StartDownloadFolder(archive.RemoteFolderId, "Tax papers", into);
        await B.WaitUntilAsync(() => b.GetState().Transfers.Single(t => t.Id == transfer).Status == ActivityStatus.Done, "the archive downloaded on the other computer");
        Assert.Equal(FolderContent.Of(local), FolderContent.Of(Path.Combine(into, "Tax papers")));
        Assert.Empty(A.Proton.Unexpected);
    }

    [Fact]
    public async Task An_archive_with_a_chosen_passphrase_kept_here_and_one_with_the_DA_Drive_code_open_as_encrypted_folders_do()
    {
        var a = await A.StartServiceAsync();
        await using var _a = a;
        var driveCode = await a.CreateCodeAsync(Ct);
        var first = await LocalFolderAsync(A, "Letters", ("dear.txt", Secret + "a letter"));
        var second = await LocalFolderAsync(A, "Diaries", ("monday.txt", Secret + "a diary"));

        // A passphrase too weak is refused before anything is made.
        Assert.Contains("70 estimated bits", (await Assert.ThrowsAsync<ServiceException>(() => a.ArchiveFolderAsync(new ArchiveRequest(first, "Letters", ArchiveEncryption.OwnCode, "too short", Passphrase: true), Ct))).Message, StringComparison.Ordinal);
        Assert.Empty(a.GetState().Archives ?? []);

        const string Chosen = "pVgXwn94Jq8ZrLaF6shECuT2W";
        await a.ArchiveFolderAsync(new ArchiveRequest(first, "Letters", ArchiveEncryption.OwnCode, Chosen, Passphrase: true, KeepKey: true), Ct);
        await A.WaitUntilAsync(() => a.GetState().Archives is [{ Paused: true, Archive.DoneUtc: not null }], "the first archive done");
        var letters = Archive(a);
        Assert.True(letters.Archive is { Encryption: ArchiveEncryption.OwnCode, KeyHere: true, KeyKept: true, ForgetKey: false });
        Assert.Equal(["dear.txt"], await NamesAsync(a, letters.RemoteFolderId));
        Assert.True(FolderHeader.UsesPassphrase(FolderHeader.FromText(a.ArchiveSheetOf(letters.Id).Header)));

        // The same folder again is the same archive: brought up to date, not archived twice.
        Assert.Contains("overlaps one that is archived", (await a.PreviewArchiveAsync(first, "Letters again", ArchiveEncryption.None, Ct)).Problem, StringComparison.Ordinal);

        // With the DA Drive code: on the recovery sheet, and open here as any encrypted folder; the name at the top is taken.
        Assert.Contains("already something called \"Letters\"", (await a.PreviewArchiveAsync(second, "Letters", ArchiveEncryption.DriveCode, Ct)).Problem, StringComparison.Ordinal);
        await a.ArchiveFolderAsync(new ArchiveRequest(second, "Diaries", ArchiveEncryption.DriveCode), Ct);
        await A.WaitUntilAsync(() => (a.GetState().Archives ?? []).Count == 2 && a.GetState().Archives!.All(f => f is { Paused: true, Archive.DoneUtc: not null }), "both archives done");
        var diaries = a.GetState().Archives!.Single(f => f.RemoteFolderName == "Diaries");
        Assert.Equal(ArchiveEncryption.DriveCode, diaries.Archive?.Encryption);

        // Both found on another computer with the DA Drive code: the one with it opens there at once, the other is locked.
        var b = await B.StartServiceAsync();
        await using var _b = b;
        await b.EnterCodeAsync(driveCode, Ct);
        Assert.Equal(
            [new DriveArchiveInfo(diaries.RemoteFolderId, "Diaries", ArchiveEncryption.DriveCode), new DriveArchiveInfo(letters.RemoteFolderId, "Letters", ArchiveEncryption.OwnCode, Locked: true)],
            await b.ListDriveArchivesAsync(Ct));
        Assert.Equal(["monday.txt"], await NamesAsync(b, diaries.RemoteFolderId));
        Assert.Equal(["Diaries"], a.ShowRecoverySheet().Folders.Select(f => f.Name));
        Assert.Equal(["monday.txt"], await NamesAsync(a, diaries.RemoteFolderId));

        // The DA Drive code is not forgotten while something is locked with it; the archive with its own code does not hold it.
        Assert.Contains("Remove it from the list", (await Assert.ThrowsAsync<ServiceException>(() => a.ForgetCodeAsync(Ct))).Message, StringComparison.OrdinalIgnoreCase);
        await a.RemoveArchiveAsync(diaries.Id, Ct);
        await a.ForgetCodeAsync(Ct);
        Assert.Equal(["dear.txt"], await NamesAsync(a, letters.RemoteFolderId));
        Assert.Empty(A.Proton.Unexpected);
    }

    [Fact]
    public async Task Plain_archives_do_not_go_into_an_Archives_that_is_a_file_or_not_known_to_be_plain_until_the_user_says()
    {
        var a = await A.StartServiceAsync();
        await using var _a = a;
        var local = await LocalFolderAsync(A, "Music", ("song.txt", "a song"));
        var root = a.DriveRoot();

        // Made elsewhere (on the web): this computer does not know whether it is plain. The user is asked first.
        var web = await Web.SignInAsync();
        await using var _web = web;
        var made = await web.Browser.CreateFolderAsync(root, DADriveService.ArchivesFolderName, Ct);
        var preview = await a.PreviewArchiveAsync(local, "Music", ArchiveEncryption.None, Ct);
        Assert.Null(preview.Problem);
        Assert.Equal(made, preview.AskAboutArchives);
        Assert.Contains("Say which on the Archive page first", (await Assert.ThrowsAsync<ServiceException>(() => a.ArchiveFolderAsync(new ArchiveRequest(local, "Music", ArchiveEncryption.None), Ct))).Message, StringComparison.Ordinal);

        await a.AnswerTopFolderAsync(made, encrypted: false, Ct);
        Assert.Null((await a.PreviewArchiveAsync(local, "Music", ArchiveEncryption.None, Ct)).AskAboutArchives);
        await a.ArchiveFolderAsync(new ArchiveRequest(local, "Music", ArchiveEncryption.None), Ct);
        await DoneAsync(a, "the archive in the Archives folder made elsewhere");
        Assert.Equal(["Music"], await NamesAsync(a, made));

        // A second folder of the same name is refused, and nothing is made for it.
        var other = await LocalFolderAsync(A, "Other music", ("tune.txt", "a tune"));
        Assert.Contains("already something called \"Music\"", (await Assert.ThrowsAsync<ServiceException>(() => a.ArchiveFolderAsync(new ArchiveRequest(other, "Music", ArchiveEncryption.None), Ct))).Message, StringComparison.Ordinal);
        Assert.Equal(["Music"], await NamesAsync(a, made));
        Assert.Empty(A.Proton.Unexpected);
    }
}
