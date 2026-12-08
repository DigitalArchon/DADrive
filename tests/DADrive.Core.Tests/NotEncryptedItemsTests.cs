// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Core.Backend;
using DADrive.Encryption;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// An item put into an encrypted folder without DA Drive (in Proton's web app, here the view of the Drive that is
/// Proton's own): the folder's card says what it is, the Drive page shows it as it is, and it can be dealt with from
/// there: encrypted into the folder, downloaded, moved out, or moved to the trash.
/// </summary>
public sealed class NotEncryptedItemsTests : EncryptedFolderSyncBase
{
    private const string Plain = "put there on the web, in the clear";

    private async Task<DriveItem> UploadOnTheWebAsync(IDriveBackend web, string name, string into, string content = Plain)
    {
        var source = Path.Combine(Directory.CreateDirectory(Web.Folder.Combine("to upload", Guid.NewGuid().ToString("N"))).FullName, name);
        await File.WriteAllTextAsync(source, content, Ct);
        await web.Browser.UploadAsync(source, into, null, Ct);

        return (await web.Browser.ListAsync(into, Ct)).Single(i => i.Name == name);
    }

    private static async Task<TransferInfo> EndedAsync(ProtonDriveHarness computer, DADriveService service, int transfer)
    {
        await computer.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == transfer && t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting)), "the transfer over");

        return service.GetState().Transfers.Single(t => t.Id == transfer);
    }

    private static string? Note(DADriveService service) => service.GetState().Folders.Single().EncryptionNote;

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task The_card_names_it_and_the_Drive_page_shows_it_as_it_is_and_only_what_is_made_for_it_handles_it()
    {
        var (a, aLocal, folder, _) = await FirstComputerAsync(("kept.txt", Secret + "kept"), (Path.Combine("Sub", "in.txt"), Secret + "in"));
        await using var _a = a;
        var before = Snapshot(aLocal);
        var web = await Web.SignInAsync();
        await using var _web = web;
        var added = await UploadOnTheWebAsync(web, "added on the web.txt", folder.RemoteFolderId);

        // The card: what it is, by name, and where the Drive page is to be opened to show it.
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().NotEncrypted is { Count: 1 }, "named on the card");
        Assert.Equal(
            "A file in this folder on the Drive was not made by DA Drive (added or renamed in Proton's web app, most likely): it is not encrypted like the rest, so it is not synced. Show it to encrypt it into the folder, move it out or remove it. Its name there: added on the web.txt",
            Note(a));
        Assert.Equal(new NotEncryptedItemInfo(added.Id, folder.RemoteFolderId, "added on the web.txt", false), a.GetState().Folders.Single().NotEncrypted!.Single());
        Assert.Equal(before, Snapshot(aLocal));

        // The Drive page: listed as it is on the Drive, marked; DA Drive's own beside it as ever.
        var listed = await a.ListDriveAsync(folder.RemoteFolderId, Ct);
        Assert.Equal(["Sub", "added on the web.txt", "kept.txt"], listed.Select(i => i.Name));
        var shown = listed.Single(i => i.NotEncrypted);
        Assert.Equal((added.Id, "added on the web.txt", false, (long?)Plain.Length), (shown.Id, shown.Name, shown.Held, shown.Size));
        var sub = listed.Single(i => i.Name == "Sub");
        var kept = listed.Single(i => i.Name == "kept.txt");

        // Where a folder is, by the names shown for it: for opening the page there.
        Assert.Equal(["My files", "Private", "Sub"], (await a.DrivePathAsync(sub.Id, Ct)).Folders.Select(p => p.Name));
        Assert.Equal([a.DriveRoot(), folder.RemoteFolderId, sub.Id], (await a.DrivePathAsync(sub.Id, Ct)).Folders.Select(p => p.Id));

        // What the page does with any item refuses this one: it is not handled as if it were encrypted.
        await Assert.ThrowsAsync<ServiceException>(() => a.RenameDriveItemAsync(added.Id, "renamed.txt", Ct));
        await Assert.ThrowsAsync<ServiceException>(() => a.TrashDriveItemAsync(added.Id, Ct));
        await Assert.ThrowsAsync<ServiceException>(() => a.MoveDriveItemAsync(added.Id, sub.Id, Ct));
        var downloads = Directory.CreateDirectory(A.Folder.Combine("downloads")).FullName;
        Assert.Equal(ActivityStatus.Failed, (await EndedAsync(A, a, a.StartDownload(added.Id, "through the folder's key.txt", downloads))).Status);
        Assert.Contains(await web.Browser.ListAsync(folder.RemoteFolderId, Ct), i => i.Id == added.Id && i.Name == "added on the web.txt");

        // Downloaded as Proton has it, under a name of the user's own, and never over a file that is there.
        Assert.Equal(ActivityStatus.Done, (await EndedAsync(A, a, a.StartDownloadNotEncrypted(added.Id, "as it is.txt", downloads))).Status);
        Assert.Equal(Plain, await File.ReadAllTextAsync(Path.Combine(downloads, "as it is.txt"), Ct));
        var again = await EndedAsync(A, a, a.StartDownloadNotEncrypted(added.Id, "as it is.txt", downloads));
        Assert.Equal(ActivityStatus.Failed, again.Status);
        Assert.Contains("does not write over it", again.Error, StringComparison.Ordinal);

        // And what is made for such items handles nothing else: not DA Drive's own in the folder, nor an item outside it.
        var outside = await UploadOnTheWebAsync(web, "plain at the top.txt", web.RootFolderId);
        foreach (var other in new[] { kept.Id, sub.Id, outside.Id, folder.RemoteFolderId })
        {
            await Assert.ThrowsAsync<ServiceException>(() => a.TrashNotEncryptedAsync(other, Ct));
            await Assert.ThrowsAsync<ServiceException>(() => a.MoveNotEncryptedOutAsync(other, a.DriveRoot(), Ct));
            Assert.Equal(ActivityStatus.Failed, (await EndedAsync(A, a, a.StartEncryptIntoFolder(other, "x"))).Status);
            Assert.Equal(ActivityStatus.Failed, (await EndedAsync(A, a, a.StartDownloadNotEncrypted(other, $"other {Guid.NewGuid():N}.bin", downloads))).Status);
        }

        Assert.Equal(["as it is.txt"], Directory.GetFiles(downloads).Select(Path.GetFileName));
        Assert.Equal(["Sub", "added on the web.txt", "kept.txt"], (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Select(i => i.Name));
        Assert.Equal(before, Snapshot(aLocal));

        // A computer that cannot open the folder is shown nothing of it: not even which of its items are in plain.
        await using var b = await B.StartServiceAsync();
        var locked = await b.ListDriveAsync(folder.RemoteFolderId, Ct);
        Assert.All(locked, i => Assert.True(i.Held && !i.NotEncrypted && i.Name == "Unreadable item"));
        await Assert.ThrowsAsync<ServiceException>(() => b.TrashNotEncryptedAsync(added.Id, Ct));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task Encrypted_into_the_folder_it_is_synced_like_the_rest_and_nothing_of_it_stays_on_the_Drive_in_plain()
    {
        var (a, aLocal, folder, code) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;
        var (b, bLocal) = await SecondComputerAsync(code, folder.RemoteFolderId);
        await using var _b = b;
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "kept.txt")), "B set up");
        var web = await Web.SignInAsync();
        await using var _web = web;
        var added = await UploadOnTheWebAsync(web, "added on the web.txt", folder.RemoteFolderId);
        var clash = await UploadOnTheWebAsync(web, "kept.txt", folder.RemoteFolderId, "another kept.txt, from the web");
        await A.WaitUntilAsync(() => Note(a)?.StartsWith("2 items in this folder on the Drive were not made by DA Drive", StringComparison.Ordinal) == true, "both said on the card");
        await B.WaitUntilAsync(() => Note(b)?.StartsWith("2 items", StringComparison.Ordinal) == true, "and on the other computer's");

        // Asked about under one name and found under another: not taken in.
        var renamed = await EndedAsync(A, a, a.StartEncryptIntoFolder(added.Id, "what the user was shown.txt"));
        Assert.Equal(ActivityStatus.Failed, renamed.Status);
        Assert.StartsWith("This item is not what you were shown any more", renamed.Error, StringComparison.Ordinal);
        Assert.Contains(await web.Browser.ListAsync(folder.RemoteFolderId, Ct), i => i.Id == added.Id && i.Name == "added on the web.txt");

        // Taken in: on both computers as a file like any other, with the content it had.
        var taken = await EndedAsync(A, a, a.StartEncryptIntoFolder(added.Id, "added on the web.txt"));
        Assert.Equal((ActivityStatus.Done, "added on the web.txt"), (taken.Status, taken.Name));
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(aLocal, "added on the web.txt")), "on this computer");
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "added on the web.txt")), "on the other computer");
        Assert.Equal(Plain, await File.ReadAllTextAsync(Path.Combine(aLocal, "added on the web.txt"), Ct));
        Assert.Equal(Plain, await File.ReadAllTextAsync(Path.Combine(bLocal, "added on the web.txt"), Ct));

        // On the Drive: the one that was in plain is gone (to the trash), and what took its place says nothing.
        var onDrive = await AsProtonSeesItAsync(web, folder.RemoteFolderId, Web.Folder.Combine("downloads"));
        Assert.DoesNotContain("added on the web.txt", onDrive.Keys);
        Assert.DoesNotContain(onDrive, i => i.Key != "kept.txt" && i.Value is { } content && content.AsSpan().IndexOf("in the clear"u8) >= 0);
        Assert.DoesNotContain(await web.Browser.ListAsync(folder.RemoteFolderId, Ct), i => i.Id == added.Id);
        Assert.Equal(["added on the web.txt", "kept.txt", "kept.txt"], (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.Empty(Directory.Exists(A.Paths.RestoreDirectory) ? Directory.GetFiles(A.Paths.RestoreDirectory, "*", SearchOption.AllDirectories) : []);

        // One fewer on both cards; the one left has the name of a file that is already there, and is not taken over it.
        await A.WaitUntilAsync(() => Note(a)?.StartsWith("A file in this folder on the Drive was not made by DA Drive", StringComparison.Ordinal) == true && Note(a)!.EndsWith("Its name there: kept.txt", StringComparison.Ordinal), "one left on the card");
        await B.WaitUntilAsync(() => Note(b)?.EndsWith("Its name there: kept.txt", StringComparison.Ordinal) == true, "and on the other computer's");
        var refused = await EndedAsync(A, a, a.StartEncryptIntoFolder(clash.Id, "kept.txt"));
        Assert.Equal(ActivityStatus.Failed, refused.Status);
        Assert.Contains("There is already something called \"kept.txt\" in that folder, encrypted", refused.Error, StringComparison.Ordinal);
        Assert.Equal(Secret + "kept", await File.ReadAllTextAsync(Path.Combine(aLocal, "kept.txt"), Ct));
        Assert.Contains(await web.Browser.ListAsync(folder.RemoteFolderId, Ct), i => i.Id == clash.Id);

        // Moved to the trash from the page instead: gone from the Drive, nothing more to say, nothing changed here.
        await a.TrashNotEncryptedAsync(clash.Id, Ct);
        Assert.DoesNotContain(await web.Browser.ListAsync(folder.RemoteFolderId, Ct), i => i.Id == clash.Id);
        Assert.Null(Note(a));
        Assert.Null(a.GetState().Folders.Single().NotEncrypted);
        await B.WaitUntilAsync(() => Note(b) is null, "nothing more on the other computer's card");
        Assert.Equal(Secret + "kept", await File.ReadAllTextAsync(Path.Combine(bLocal, "kept.txt"), Ct));
        Assert.Empty(a.GetState().HeldDriveItems ?? []);
        Assert.Empty(b.GetState().HeldDriveItems ?? []);
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_folder_is_taken_in_with_all_that_is_in_it_and_put_together_with_one_of_its_name_without_writing_over_anything()
    {
        var (a, aLocal, folder, _) = await FirstComputerAsync(("kept.txt", Secret + "kept"), (Path.Combine("Sub", "in.txt"), Secret + "in"));
        await using var _a = a;
        var web = await Web.SignInAsync();
        await using var _web = web;

        // On the web: a folder of files and folders, and a folder with the name of one that is DA Drive's own.
        var album = await web.Browser.CreateFolderAsync(folder.RemoteFolderId, "Album from the web", Ct);
        await UploadOnTheWebAsync(web, "one.txt", album, "one, in the clear");
        var inner = await web.Browser.CreateFolderAsync(album, "Inner", Ct);
        await UploadOnTheWebAsync(web, "two.txt", inner, "two, in the clear");
        await web.Browser.CreateFolderAsync(album, "Empty", Ct);
        var sub = await web.Browser.CreateFolderAsync(folder.RemoteFolderId, "Sub", Ct);
        await UploadOnTheWebAsync(web, "in.txt", sub, "another in.txt, in the clear");
        var fresh = await UploadOnTheWebAsync(web, "new.txt", sub, "new, in the clear");
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Count(i => i.NotEncrypted) == 2, "both on the Drive page");
        var listed = await a.ListDriveAsync(folder.RemoteFolderId, Ct);
        Assert.Equal(["Album from the web", "Sub"], listed.Where(i => i.NotEncrypted).Select(i => i.Name));

        // Inside one that DA Drive did not make, everything is as the Drive has it, and is taken in only with the folder.
        var inAlbum = await a.ListDriveAsync(album, Ct);
        Assert.All(inAlbum, i => Assert.True(i.NotEncrypted));
        Assert.Equal(["Empty", "Inner", "one.txt"], inAlbum.Select(i => i.Name));
        var alone = await EndedAsync(A, a, a.StartEncryptIntoFolder(inAlbum.Single(i => i.Name == "one.txt").Id, "one.txt"));
        Assert.Equal(ActivityStatus.Failed, alone.Status);
        Assert.Contains("inside a folder that DA Drive did not make either", alone.Error, StringComparison.Ordinal);

        // Counted first, for the question: the folder itself and what is in it.
        var shown = await a.SurveyNotEncryptedAsync(album, Ct);
        Assert.Equal(new NotEncryptedSurvey(Files: 2, Folders: 3, Bytes: "one, in the clear".Length + "two, in the clear".Length, TooMany: false), shown);

        // Without having been counted, or holding something else by the time of the yes, it is not taken in.
        var uncounted = await EndedAsync(A, a, a.StartEncryptIntoFolder(album, "Album from the web"));
        Assert.Equal(ActivityStatus.Failed, uncounted.Status);
        var slipped = await UploadOnTheWebAsync(web, "slipped in after the question.txt", inner, "three, in the clear");
        var changed = await EndedAsync(A, a, a.StartEncryptIntoFolder(album, "Album from the web", shown));
        Assert.Equal(ActivityStatus.Failed, changed.Status);
        Assert.StartsWith("This item is not what you were shown any more", changed.Error, StringComparison.Ordinal);
        Assert.Equal(["Album from the web", "Sub"], (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Where(i => i.NotEncrypted).Select(i => i.Name));
        await web.Browser.TrashAsync(slipped.Id, Ct);

        // The whole folder, as it was counted: here as a folder like any other, with what was in it.
        Assert.Equal(ActivityStatus.Done, (await EndedAsync(A, a, a.StartEncryptIntoFolder(album, "Album from the web", await a.SurveyNotEncryptedAsync(album, Ct)))).Status);
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(aLocal, "Album from the web", "Inner", "two.txt")) && Directory.Exists(Path.Combine(aLocal, "Album from the web", "Empty")), "the folder on this computer");
        Assert.Equal("one, in the clear", await File.ReadAllTextAsync(Path.Combine(aLocal, "Album from the web", "one.txt"), Ct));
        Assert.Equal("two, in the clear", await File.ReadAllTextAsync(Path.Combine(aLocal, "Album from the web", "Inner", "two.txt"), Ct));
        Assert.DoesNotContain(await web.Browser.ListAsync(folder.RemoteFolderId, Ct), i => i.Id == album);

        // The one of a name that is taken: put together with DA Drive's own. What is new goes in; what has the name
        // of a file there stays where it was, in plain, and that is said.
        var merged = await EndedAsync(A, a, a.StartEncryptIntoFolder(sub, "Sub", await a.SurveyNotEncryptedAsync(sub, Ct)));
        Assert.Equal(ActivityStatus.Failed, merged.Status);
        Assert.Equal("1 of its items are in the encrypted folder now. 1 are left where they were: something of the same name is already there, or they could not be read.", merged.Error);
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(aLocal, "Sub", "new.txt")), "the new file on this computer");
        Assert.Equal("new, in the clear", await File.ReadAllTextAsync(Path.Combine(aLocal, "Sub", "new.txt"), Ct));
        Assert.Equal(Secret + "in", await File.ReadAllTextAsync(Path.Combine(aLocal, "Sub", "in.txt"), Ct));
        Assert.Equal(["in.txt"], (await web.Browser.ListAsync(sub, Ct)).Select(i => i.Name));
        Assert.DoesNotContain(await web.Browser.ListAsync(sub, Ct), i => i.Id == fresh.Id);

        // Nothing of what was taken in is on the Drive in plain: only the one file that was left.
        var onDrive = await AsProtonSeesItAsync(web, folder.RemoteFolderId, Web.Folder.Combine("downloads"));
        Assert.Equal(["Sub/in.txt"], onDrive.Where(i => i.Value is { } content && content.AsSpan().IndexOf("in the clear"u8) >= 0).Select(i => i.Key));
        Assert.DoesNotContain(onDrive.Keys, name => name.Contains("Album", StringComparison.Ordinal) || name.EndsWith("new.txt", StringComparison.Ordinal));
        Assert.Empty(Directory.Exists(A.Paths.RestoreDirectory) ? Directory.GetFiles(A.Paths.RestoreDirectory, "*", SearchOption.AllDirectories) : []);
    }

    /// <summary>
    /// Third review, E7: once all that was counted in a folder was taken in, the folder went to the Drive's trash,
    /// with anything put into it while it was being taken in, unsaid. It now goes only if it is empty.
    /// </summary>
    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task What_is_put_into_a_folder_while_it_is_taken_in_stays_with_it()
    {
        var (a, _, folder, _) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;
        var web = await Web.SignInAsync();
        await using var _web = web;
        var album = await web.Browser.CreateFolderAsync(folder.RemoteFolderId, "Album from the web", Ct);
        await UploadOnTheWebAsync(web, "one.txt", album, "one, in the clear");
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Any(i => i.NotEncrypted), "on the Drive page");
        var shown = await a.SurveyNotEncryptedAsync(album, Ct);

        // While the one file counted, taken in, goes to the Drive's trash in plain, another is put into the folder on
        // the web.
        var release = new TaskCompletionSource();
        var held = 0;
        A.Proton.HoldAnswer = request => request.RequestUri!.AbsolutePath.EndsWith("/trash_multiple", StringComparison.Ordinal) && Interlocked.Exchange(ref held, 1) == 0
            ? release.Task
            : null;
        var taking = a.StartEncryptIntoFolder(album, "Album from the web", shown);
        await A.WaitUntilAsync(() => Volatile.Read(ref held) == 1, "the file taken in");
        await UploadOnTheWebAsync(web, "late.txt", album, "late, in the clear");
        release.SetResult();

        var ended = await EndedAsync(A, a, taking);
        Assert.Equal(ActivityStatus.Failed, ended.Status);
        Assert.Contains("1 are left where they were", ended.Error, StringComparison.Ordinal);
        Assert.Equal(["late.txt"], (await web.Browser.ListAsync(album, Ct)).Select(i => i.Name));
        Assert.Contains(await web.Browser.ListAsync(folder.RemoteFolderId, Ct), i => i.Id == album);
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task One_of_the_users_own_names_with_something_else_under_it_is_said_as_that_and_never_taken_into_the_folder()
    {
        var (a, aLocal, folder, _) = await FirstComputerAsync(("kept.txt", Secret + "kept"), ("accounts.ods", Secret + "accounts"));
        await using var _a = a;
        var before = Snapshot(aLocal);
        var web = await Web.SignInAsync();
        await using var _web = web;
        using var names = new NameCipher(FolderHeader.Open(DADriveCode.Parse(a.ShowCode())!, FolderHeader.FromText(a.ShowRecoverySheet().Folders.Single().Header)!, TestContext.Current.CancellationToken));

        // As a server would do it, having the account's keys: an item under the encrypted name of one of the user's
        // own files (which it has seen), holding what it likes. No encrypted file is that small.
        await web.Browser.TrashAsync((await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Single(i => i.Name == names.Encrypt("accounts.ods")).Id, Ct);
        var planted = await UploadOnTheWebAsync(web, names.Encrypt("accounts.ods"), folder.RemoteFolderId, "the server's own figures");

        // Said for what it is, by the name it claims: not "not encrypted", and with nothing offered that would let it in.
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().NotEncrypted is [{ ContentNotOurs: true }], "said on the card");
        Assert.Equal(
            "One of your files in this folder was changed on the Drive, and not by DA Drive: what is there under its name does not open with the folder's key, so it is not synced, and your copies stay as they are. Show it to download what is there, or to remove it. Its name: accounts.ods",
            Note(a));
        var listed = (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Single(i => i.Id == planted.Id);
        Assert.Equal(("accounts.ods", true, false, false), (listed.Name, listed.ContentNotOurs, listed.NotEncrypted, listed.Held));

        var taken = await EndedAsync(A, a, a.StartEncryptIntoFolder(planted.Id, "accounts.ods"));
        Assert.Equal(ActivityStatus.Failed, taken.Status);
        Assert.StartsWith("By its name this is one of DA Drive's own files, but what is on the Drive under it is not what DA Drive put there.", taken.Error, StringComparison.Ordinal);
        var moved = await Assert.ThrowsAsync<ServiceException>(() => a.MoveNotEncryptedOutAsync(planted.Id, a.DriveRoot(), Ct));
        Assert.StartsWith("By its name this is one of DA Drive's own files", moved.Message, StringComparison.Ordinal);
        Assert.Contains(await web.Browser.ListAsync(folder.RemoteFolderId, Ct), i => i.Id == planted.Id);

        // The user's own copy is as it was, and stays so. What is there can be looked at, and removed.
        Assert.Equal(Secret + "accounts", await File.ReadAllTextAsync(Path.Combine(aLocal, "accounts.ods"), Ct));
        var downloads = Directory.CreateDirectory(A.Folder.Combine("downloads")).FullName;
        Assert.Equal(ActivityStatus.Done, (await EndedAsync(A, a, a.StartDownloadNotEncrypted(planted.Id, "what is there.bin", downloads))).Status);
        Assert.Equal("the server's own figures", await File.ReadAllTextAsync(Path.Combine(downloads, "what is there.bin"), Ct));
        await a.TrashNotEncryptedAsync(planted.Id, Ct);
        Assert.DoesNotContain(await web.Browser.ListAsync(folder.RemoteFolderId, Ct), i => i.Id == planted.Id);
        Assert.Null(Note(a));
        Assert.Equal(Secret + "accounts", await File.ReadAllTextAsync(Path.Combine(aLocal, "accounts.ods"), Ct));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_folder_with_more_in_it_than_one_yes_is_to_cover_is_not_taken_in()
    {
        var (a, _, folder, _) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;
        var web = await Web.SignInAsync();
        await using var _web = web;
        var deep = await web.Browser.CreateFolderAsync(folder.RemoteFolderId, "Deep", Ct);
        var at = deep;
        for (var level = 0; level < 34; level++)
        {
            at = await web.Browser.CreateFolderAsync(at, "down", Ct);
        }

        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Any(i => i.NotEncrypted), "on the Drive page");
        var shown = await a.SurveyNotEncryptedAsync(deep, Ct);
        Assert.True(shown.TooMany);
        var refused = await EndedAsync(A, a, a.StartEncryptIntoFolder(deep, "Deep", shown));
        Assert.Equal(ActivityStatus.Failed, refused.Status);
        Assert.Contains("too much to take in on one yes", refused.Error, StringComparison.Ordinal);
        Assert.Equal(["Deep", "kept.txt"], (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Select(i => i.Name));
        Assert.True((await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Single(i => i.Name == "Deep").NotEncrypted);
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task Moved_out_it_is_a_plain_item_where_it_was_put_and_it_cannot_be_moved_to_another_place_in_an_encrypted_folder()
    {
        var (a, aLocal, folder, _) = await FirstComputerAsync(("kept.txt", Secret + "kept"), (Path.Combine("Sub", "in.txt"), Secret + "in"));
        await using var _a = new Disposal(() => a);
        var before = Snapshot(aLocal);
        var web = await Web.SignInAsync();
        await using var _web = web;
        var added = await UploadOnTheWebAsync(web, "added on the web.txt", folder.RemoteFolderId);
        var documents = await web.Browser.CreateFolderAsync(web.RootFolderId, "Documents", Ct);
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().NotEncrypted is { Count: 1 }, "named on the card");

        // DA Drive started again: the card still says what it is (the engine does not list the folder anew).
        await a.DisposeAsync();
        a = await A.StartServiceAsync(signIn: false);
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().NotEncrypted is [{ Name: "added on the web.txt" }], "named on the card after a restart");
        var sub = (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Single(i => i.Name == "Sub");

        // Not to another place in the folder (it would be as it is there too), nor into the folder itself again.
        var refusal = await Assert.ThrowsAsync<ServiceException>(() => a.MoveNotEncryptedOutAsync(added.Id, sub.Id, Ct));
        Assert.StartsWith("Choose a folder that is not encrypted.", refusal.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ServiceException>(() => a.MoveNotEncryptedOutAsync(added.Id, folder.RemoteFolderId, Ct));

        // Out, as it is: a plain file in a plain folder, and nothing more on the card.
        // "Documents", made on the web, is plain by the user's word (the Drive page asks once, when it is opened).
        await a.AnswerTopFolderAsync(documents, encrypted: false, Ct);
        await a.MoveNotEncryptedOutAsync(added.Id, documents, Ct);
        Assert.Equal(["added on the web.txt"], (await a.ListDriveAsync(documents, Ct)).Where(i => !i.NotEncrypted && !i.Held).Select(i => i.Name));
        Assert.Equal(["Sub", "kept.txt"], (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Select(i => i.Name));
        Assert.Null(Note(a));
        var downloads = Directory.CreateDirectory(A.Folder.Combine("downloads")).FullName;
        Assert.Equal(ActivityStatus.Done, (await EndedAsync(A, a, a.StartDownload(added.Id, "moved out.txt", downloads))).Status);
        Assert.Equal(Plain, await File.ReadAllTextAsync(Path.Combine(downloads, "moved out.txt"), Ct));
        Assert.Equal(before, Snapshot(aLocal));
    }
}
