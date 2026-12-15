// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Proton Docs and Sheets: items with no content of their own on the Drive, which open in the browser. In a sync
/// folder each is an empty placeholder file; nothing written into that reaches the document.
/// </summary>
public sealed class ProtonDocumentTests : HostileServerTestsBase
{
    private const string DocType = "application/vnd.proton.doc";
    private const string SheetType = "application/vnd.proton.sheet";

    [Fact]
    public async Task A_document_opens_from_its_path_on_a_mount()
    {
        Assert.SkipUnless(File.Exists("/dev/fuse") && OnDemand.MountTable.FindFuse3() is not null
            && File.Exists(Path.Combine(AppContext.BaseDirectory, "dadrive-mount")), "Needs FUSE and the mount program");
        var (service, remote, doc, _) = await DriveWithDocumentsAsync();
        await using var closing = service;
        var shown = Drive.Folder.Combine("Mounted");
        await service.AddOnDemandFolderAsync(shown, remote, "Sync", Ct);
        var placeholder = Path.Combine(shown, "Meeting notes.protondoc");
        await Drive.WaitUntilAsync(() => File.Exists(placeholder) && service.GetState().Status == OverallStatus.UpToDate, "the mounted document");
        Assert.Equal(await service.DocumentAddressAsync(doc.Id, Ct), await service.DocumentAddressOfPathAsync(placeholder, Ct));
    }

    [Fact]
    public async Task A_documents_placeholder_is_read_only_nothing_written_into_it_is_uploaded_and_a_rename_leaves_it_a_document()
    {
        var (service, remote, doc, sheet) = await DriveWithDocumentsAsync();
        await using var closing = new Closing(() => service.DisposeAsync());
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync here")).FullName;
        var folder = await service.AddFolderAsync(local, remote, "Sync", Ct);

        // Each arrives as an empty file with the ending Proton's engine gives it, and cannot be written to.
        var placeholder = Path.Combine(local, "Meeting notes.protondoc");
        var sheetPlaceholder = Path.Combine(local, "Budget.protonsheet");
        await Drive.WaitUntilAsync(() => File.Exists(placeholder) && File.Exists(sheetPlaceholder) && service.GetState().Status == OverallStatus.UpToDate, "the placeholders");
        const UnixFileMode write = UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
        Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(placeholder) & write);
        Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(sheetPlaceholder) & write);

        // It holds a line that says what it is (an empty file is never handed to DA Drive by a GNOME or Cinnamon
        // desktop, whatever its name). That line is the placeholder's, not the document's: the engine takes the file
        // as synced, and nothing of it goes up. Shown by a file made beside it, which the engine does take up.
        Assert.Equal(DADrive.Sync.Linux.FileSystem.DocumentPlaceholders.Note, await File.ReadAllTextAsync(placeholder, Ct));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "beside.txt"), "an ordinary file");
        await Drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "beside.txt"), "the file beside it uploaded");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date");
        Assert.DoesNotContain(service.GetState().Activity, a => a.Name.EndsWith(".protondoc", StringComparison.Ordinal) && a.Direction == TransferDirection.Upload);
        Assert.Single(doc.Revisions);
        Assert.Empty(doc.Active!.Blocks);

        // The folder taken off the list and added again over the same files: the placeholder and its document are
        // one item still. No second file for the placeholder appears on either side.
        // One of them as builds before the line made it (empty, and writable): the same item too.
        await service.RemoveFolderAsync(folder.Id, Ct);
        var sheetWritten = File.GetLastWriteTimeUtc(sheetPlaceholder);
        File.SetUnixFileMode(sheetPlaceholder, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await File.WriteAllBytesAsync(sheetPlaceholder, [], Ct);
        File.SetLastWriteTimeUtc(sheetPlaceholder, sheetWritten);
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "after adding again.txt"), "an ordinary file");
        await Drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "after adding again.txt"), "a file uploaded after the folder was added again");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date after adding again");
        Assert.Equal(["Budget.protonsheet", "Meeting notes.protondoc", "after adding again.txt", "beside.txt"], Directory.GetFiles(local).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(["Budget.protonsheet", "Meeting notes.protondoc", "after adding again.txt", "beside.txt"], (await service.ListDriveAsync(remote, Ct)).Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.Single(doc.Revisions);
        Assert.Equal(DocType, doc.MediaType);

        // DA Drive started again: the engine reads the folder afresh, and finds the placeholders as it left them.
        await service.DisposeAsync();
        service = await Drive.StartServiceAsync(signIn: false);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "after a restart.txt"), "an ordinary file");
        await Drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "after a restart.txt"), "a file uploaded after the restart");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date after the restart");
        Assert.DoesNotContain(service.GetState().Activity, a => DADrive.Sync.Linux.FileSystem.DocumentPlaceholders.HasEnding(a.Name));
        Assert.Equal(5, Directory.GetFiles(local).Length);
        Assert.Single(doc.Revisions);
        Assert.Single(sheet.Revisions);

        // A program that writes into it all the same (the user let it): nothing goes up. The document on the Drive
        // has the one empty version it had, and is still a document; the app says the upload was refused.
        File.SetUnixFileMode(placeholder, File.GetUnixFileMode(placeholder) | UnixFileMode.UserWrite);
        await File.WriteAllTextAsync(placeholder, "typed into the placeholder", Ct);
        await Drive.WaitUntilAsync(
            () => service.GetState().Activity.Any(a => a.Name == "Meeting notes.protondoc" && a.Direction == TransferDirection.Upload && a.Status == ActivityStatus.Failed),
            "the upload refused");
        Assert.Single(doc.Revisions);
        Assert.Empty(doc.Active!.Blocks);
        Assert.Equal(DocType, doc.MediaType);
        Assert.Equal("typed into the placeholder", await File.ReadAllTextAsync(placeholder, Ct));

        // Why is said with the failure, and the folder says that something in it is not synced, and the way back.
        var failure = service.GetState().Activity.First(a => a.Name == "Meeting notes.protondoc" && a.Status == ActivityStatus.Failed);
        Assert.Equal("A Proton Doc or Sheet is changed in the browser: what is written into its file here is not uploaded.", failure.Error);
        await Drive.WaitUntilAsync(() => service.GetState().Folders.Single().NotSynced is not null, "the folder saying it");
        Assert.Contains("Meeting notes.protondoc (the Drive has it as a Proton Doc or Sheet", service.GetState().Folders.Single().NotSynced, StringComparison.Ordinal);
        Assert.Contains("If the file holds something you want, copy it somewhere else first", service.GetState().Folders.Single().NotSynced, StringComparison.Ordinal);
        Assert.Contains("put the document back from the trash on the Drive page", service.GetState().Folders.Single().NotSynced, StringComparison.Ordinal);

        // That way back: the file to the Trash here takes the document to the Drive's trash; put back from there, it
        // is a document as before, and its placeholder is here again.
        File.Delete(placeholder);
        await Drive.WaitUntilAsync(() => Server.Find(doc.Id)!.TrashTime is not null, "the document in the Drive's trash");
        // In the trash it is listed as everywhere else here: with its ending, and marked as a document (it was listed
        // under its bare Drive name, unmarked).
        var trashed = Assert.Single(await TrashListing.ReadAsync(service, Ct), item => item.Id == doc.Id);
        Assert.Equal(("Meeting notes.protondoc", "doc"), (trashed.Name, trashed.Document));
        Assert.Empty((await service.RestoreFromTrashAsync([doc.Id], Ct)).Failed);
        await Drive.WaitUntilAsync(() => File.Exists(placeholder) && service.GetState() is { Status: OverallStatus.UpToDate } now && now.Folders.Single().NotSynced is null, "the placeholder back");
        Assert.Equal(DADrive.Sync.Linux.FileSystem.DocumentPlaceholders.Note, await File.ReadAllTextAsync(placeholder, Ct));
        Assert.Equal(DocType, doc.MediaType);

        Assert.Single(doc.Revisions);

        // Renamed here: the document has the new name on the Drive, and is a document still. (The type went up with
        // the name, worked out from the name: "unknown", for a name with this ending.)
        var renamed = Path.Combine(local, "Plan.protondoc");
        File.Move(placeholder, renamed);
        await Drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Id == doc.Id && i.Name == "Plan.protondoc"), "the rename on the Drive");
        Assert.Equal(DocType, doc.MediaType);
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date after the rename");
        Assert.True(File.Exists(renamed));
        Assert.Single(doc.Revisions);

        // Where each opens: Proton's Docs page, by the Drive's own IDs. Asked by the file here, or by the item.
        var address = await service.DocumentAddressOfPathAsync(renamed, Ct);
        Assert.Matches("^https://docs\\.proton\\.me/doc\\?type=doc&mode=open&volumeId=[A-Za-z0-9_=-]+&linkId=" + System.Text.RegularExpressions.Regex.Escape(doc.Id) + "$", address);
        Assert.Equal(address, await service.DocumentAddressAsync(doc.Id, Ct));

        // Through a link to the sync folder, it is the same file, and the same document: which sync folder a file is
        // in is told by what its folders are, not by how its path is written.
        var link = Drive.Folder.Combine("Link to the sync folder");
        Directory.CreateSymbolicLink(link, local);
        Assert.Equal(address, await service.DocumentAddressOfPathAsync(Path.Combine(link, "Plan.protondoc"), Ct));
        Assert.Contains("type=sheet&", await service.DocumentAddressOfPathAsync(sheetPlaceholder, Ct), StringComparison.Ordinal);

        // The Drive page lists a folder in pages, and that listing marks each document as what it is: the mark is
        // what makes the page offer "Open in browser". (It was made only in the other way of listing, which the page
        // does not use: the button was never there.)
        var paged = service.StartListing(remote);
        await Drive.WaitUntilAsync(() => service.ListingPage(paged, 0).Done, "the folder listed in pages");
        var page = service.ListingPage(paged, 0).Items;
        Assert.Equal("sheet", page.Single(i => i.Name == "Budget.protonsheet").Document);
        Assert.Equal("doc", page.Single(i => i.Name.EndsWith(".protondoc", StringComparison.Ordinal) && i.Id == doc.Id).Document);
        Assert.All(page.Where(i => i.Name.EndsWith(".txt", StringComparison.Ordinal)), i => Assert.Null(i.Document));
        Assert.Equal("doc", (await service.ListDriveAsync(remote, Ct)).Single(i => i.Id == doc.Id).Document);

        // The folder downloaded from the Drive page: each document comes as its placeholder (the line, read-only),
        // not as an ordinary empty file, and the download is whole.
        var downloads = Directory.CreateDirectory(Drive.Folder.Combine("Downloads")).FullName;
        var download = service.StartDownloadFolder(remote, "Sync", downloads);
        await Drive.WaitUntilAsync(() => service.GetState().Transfers.Single(t => t.Id == download).Status is ActivityStatus.Done or ActivityStatus.Failed, "the folder download");
        Assert.Equal((ActivityStatus.Done, (string?)null), (service.GetState().Transfers.Single(t => t.Id == download).Status, service.GetState().Transfers.Single(t => t.Id == download).Error));
        var downloaded = Path.Combine(downloads, "Sync", "Budget.protonsheet");
        Assert.Equal(DADrive.Sync.Linux.FileSystem.DocumentPlaceholders.Note, await File.ReadAllTextAsync(downloaded, Ct));
        Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(downloaded) & write);

        // A file of the user's own named like a placeholder (an empty one here; a copy of a placeholder holds its
        // line): it goes up as an ordinary file, and opens nothing.
        var copy = Path.Combine(local, "Copy of plan.protondoc");
        await ProtonDriveHarness.WriteOldAsync(copy, Array.Empty<byte>());
        await Drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "Copy of plan.protondoc"), "the copy on the Drive");
        await Drive.WaitUntilAsync(() => service.GetState().Status == OverallStatus.UpToDate, "up to date after the copy");
        var refused = await Assert.ThrowsAsync<ServiceException>(() => service.DocumentAddressOfPathAsync(copy, Ct));
        Assert.Contains("not a Proton Doc or Sheet", refused.Message, StringComparison.Ordinal);

        // So does a file with the ending anywhere else on the computer, whatever is in it.
        var stray = Drive.Folder.Combine("From an email.protondoc");
        await File.WriteAllTextAsync(stray, "{\"url\":\"https://example.com/\"}", Ct);
        refused = await Assert.ThrowsAsync<ServiceException>(() => service.DocumentAddressOfPathAsync(stray, Ct));
        Assert.Contains("not in one of DA Drive's sync folders", refused.Message, StringComparison.Ordinal);

        // And an ordinary file of the Drive.
        var (plainId, _) = await UploadAsync(service, remote, "Report.pdf", blocks: 1);
        refused = await Assert.ThrowsAsync<ServiceException>(() => service.DocumentAddressAsync(plainId, Ct));
        Assert.Contains("not a Proton Doc or Sheet", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Fifth review, D10: a placeholder whose time alone changed (<c>touch</c>, a backup tool putting files back) was
    /// taken for an edit, refused at every try, and "not synced" for good, though it held exactly its line. Its time is
    /// put back, while DA Drive runs and when it reads the folder at its next start.
    /// </summary>
    [Fact]
    public async Task A_placeholder_whose_time_alone_changed_is_not_taken_for_an_edit()
    {
        var (service, remote, doc, sheet) = await DriveWithDocumentsAsync();
        await using var closing = new Closing(() => service.DisposeAsync());
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        var placeholder = Path.Combine(local, "Meeting notes.protondoc");
        var sheetPlaceholder = Path.Combine(local, "Budget.protonsheet");
        await Drive.WaitUntilAsync(() => File.Exists(placeholder) && File.Exists(sheetPlaceholder) && service.GetState().Status == OverallStatus.UpToDate, "the placeholders");

        var given = File.GetLastWriteTimeUtc(placeholder);
        File.SetLastWriteTimeUtc(placeholder, DateTime.UtcNow);
        await Drive.WaitUntilAsync(() => File.GetLastWriteTimeUtc(placeholder) == given, "the time put back");

        // The engine had its chance: a file written after it goes up, and nothing of the placeholder was tried.
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "beside.txt"), "an ordinary file");
        await Drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "beside.txt") && service.GetState().Status == OverallStatus.UpToDate, "the file beside it uploaded");
        Assert.DoesNotContain(service.GetState().Activity, a => DADrive.Sync.Linux.FileSystem.DocumentPlaceholders.HasEnding(a.Name) && a.Direction == TransferDirection.Upload);
        Assert.Null(service.GetState().Folders.Single().NotSynced);
        Assert.Single(doc.Revisions);

        // Changed while DA Drive was not running: put back when the folder is read at the next start.
        await service.DisposeAsync();
        var sheetGiven = File.GetLastWriteTimeUtc(sheetPlaceholder);
        File.SetLastWriteTimeUtc(sheetPlaceholder, DateTime.UtcNow.AddMinutes(-1));
        service = await Drive.StartServiceAsync(signIn: false);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "after a restart.txt"), "an ordinary file");
        await Drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "after a restart.txt") && service.GetState().Status == OverallStatus.UpToDate, "a file uploaded after the restart");
        Assert.Equal(sheetGiven, File.GetLastWriteTimeUtc(sheetPlaceholder));
        Assert.DoesNotContain(service.GetState().Activity, a => DADrive.Sync.Linux.FileSystem.DocumentPlaceholders.HasEnding(a.Name) && a.Direction == TransferDirection.Upload);
        Assert.Null(service.GetState().Folders.Single().NotSynced);
        Assert.Single(sheet.Revisions);
    }

    /// <summary>
    /// Fifth review, D10: an ordinary empty file named like a placeholder arrives as one (by its name: see D2), with
    /// the line and read-only. Content given to it later on another computer came down read-only too, the
    /// placeholder's mode taken for the user's. It now comes down as any new file would be made.
    /// </summary>
    [Fact]
    public async Task A_file_named_like_a_placeholder_that_gets_content_later_is_not_left_read_only()
    {
        using var web = new ProtonDriveHarness(Drive.Proton);
        var other = await web.SignInAsync();
        await using var service = await Drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var empty = Drive.Folder.Combine("list.protondoc");
        await File.WriteAllBytesAsync(empty, [], Ct);
        await other.Browser.UploadAsync(empty, remote, null, Ct);

        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        var here = Path.Combine(local, "list.protondoc");
        await Drive.WaitUntilAsync(() => File.Exists(here) && service.GetState().Status == OverallStatus.UpToDate, "the empty file here");
        Assert.Equal(DADrive.Sync.Linux.FileSystem.DocumentPlaceholders.Note, await File.ReadAllTextAsync(here, Ct));
        Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(here) & UnixFileMode.UserWrite);

        var written = Drive.Folder.Combine("with content.txt");
        await File.WriteAllTextAsync(written, "milk, bread", Ct);
        var id = (await service.ListDriveAsync(remote, Ct)).Single(i => i.Name == "list.protondoc").Id;
        await other.Browser.UploadNewVersionAsync(id, written, null, Ct);

        await Drive.WaitUntilAsync(async () => File.Exists(here) && await File.ReadAllTextAsync(here, Ct) == "milk, bread", "the content here");
        Assert.Equal(UnixFileMode.UserWrite, File.GetUnixFileMode(here) & UnixFileMode.UserWrite);
    }

    /// <summary>
    /// Fifth review, D10: the first comparison, adding a folder, took a Drive file named like a placeholder whose size is
    /// not known (an old upload without signed details) for the placeholder here, though it holds content: its content
    /// never came down. Only an item that stores nothing is taken for a document now.
    /// </summary>
    [Fact]
    public async Task A_file_named_like_a_placeholder_that_holds_content_is_not_taken_for_the_placeholder_here()
    {
        string remote;
        using (var web = new ProtonDriveHarness(Drive.Proton))
        {
            await using var maker = await web.StartServiceAsync();
            remote = await maker.CreateDriveFolderAsync(maker.DriveRoot()!, "Sync", Ct);
            var source = web.Folder.Combine("list.protondoc");
            await File.WriteAllTextAsync(source, "milk, bread, and much more besides", Ct);
            maker.StartUpload(source, remote);
            await web.WaitUntilAsync(async () => (await maker.ListDriveAsync(remote, Ct)).Any(i => i.Name == "list.protondoc"), "uploaded");
            var file = Server.Find((await maker.ListDriveAsync(remote, Ct)).Single(i => i.Name == "list.protondoc").Id)!;
            file.Active!.XAttr = null;
            Server.Changed(file, FakeDrive.EventType.UpdateMetadata);
        }

        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync here")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "list.protondoc"), DADrive.Sync.Linux.FileSystem.DocumentPlaceholders.Note);
        await using var service = await Drive.StartServiceAsync();
        await service.AddFolderAsync(local, remote, "Sync", Ct);

        // The engine moves the file here aside (it is not the Drive's) and puts the Drive's in its place: a file listed
        // may be gone under that name by the time it is read, which is "not yet" and not a failure (it failed the test
        // once, on a loaded machine).
        async Task<string?> ReadAsync(string file)
        {
            try
            {
                return await File.ReadAllTextAsync(file, Ct);
            }
            catch (IOException)
            {
                return null;
            }
        }

        await Drive.WaitUntilAsync(
            async () => await Task.WhenAll(Directory.GetFiles(local).Select(ReadAsync)) is var texts && texts.Contains("milk, bread, and much more besides"),
            () => $"the content here ({string.Join(", ", Directory.GetFiles(local).Select(Path.GetFileName))})");
    }

    [Fact]
    [Trait("Attack", "D2")]
    public async Task A_file_with_content_that_the_server_then_calls_a_document_keeps_its_name_and_content_here()
    {
        // A file of the user's, made on another computer, that this one has only ever seen without signed details
        // (an old upload): patch 19 has nothing to hold it by when the server says what it likes about it.
        string remote;
        FakeDrive.Node file;
        using (var web = new ProtonDriveHarness(Drive.Proton))
        {
            await using var maker = await web.StartServiceAsync();
            remote = await maker.CreateDriveFolderAsync(maker.DriveRoot()!, "Sync", Ct);
            var (id, _) = await UploadAsync(maker, remote, "Accounts.ods", blocks: 1);
            file = Server.Find(id)!;
            file.Active!.XAttr = null;
            Server.Changed(file, FakeDrive.EventType.UpdateMetadata);
        }

        await using var service = await Drive.StartServiceAsync();
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        var here = Path.Combine(local, "Accounts.ods");
        await Drive.WaitUntilAsync(() => File.Exists(here) && service.GetState().Status == OverallStatus.UpToDate, "the file synced");
        var content = await File.ReadAllBytesAsync(here, Ct);
        Assert.NotEmpty(content);

        // The server: "it is a Proton Sheet, and it is empty". (Seen after a restart: a running client keeps what it read.)
        await service.DisposeAsync();
        file.MediaType = SheetType;
        file.Active.EncryptedSize = 0;
        Server.Changed(file, FakeDrive.EventType.UpdateMetadata);
        await using var restarted = await Drive.StartServiceAsync(signIn: false);

        // The file here is not renamed into a placeholder's name, and keeps what it holds; the folder says why.
        await Drive.WaitUntilAsync(() => restarted.GetState().Folders.Single().NotSynced is not null, "the folder saying it");
        Assert.Contains("the Drive now calls it a Proton Doc or Sheet, which a file of yours never becomes", restarted.GetState().Folders.Single().NotSynced, StringComparison.Ordinal);
        Assert.Equal(["Accounts.ods"], Directory.GetFiles(local).Select(Path.GetFileName));
        Assert.Equal(content, await File.ReadAllBytesAsync(here, Ct));
    }

    [Fact]
    [Trait("Attack", "D8")]
    public async Task An_empty_file_of_the_users_that_the_server_then_calls_a_document_keeps_its_name_here()
    {
        // Rightly empty, and uploaded from here with its signed size of nought: a document's look, so the server's
        // "it is a Proton Doc" got it renamed "__init__.py.protondoc", with nothing said, and what was written into it
        // afterwards was refused upload.
        await using var service = await Drive.StartServiceAsync();
        var remote = await service.CreateDriveFolderAsync(service.DriveRoot()!, "Sync", Ct);
        var local = Directory.CreateDirectory(Drive.Folder.Combine("Sync here")).FullName;
        await service.AddFolderAsync(local, remote, "Sync", Ct);
        var here = Path.Combine(local, "__init__.py");
        await File.WriteAllBytesAsync(here, [], Ct);
        await Drive.WaitUntilAsync(async () => (await service.ListDriveAsync(remote, Ct)).Any(i => i.Name == "__init__.py") && service.GetState().Status == OverallStatus.UpToDate, "the empty file uploaded");
        var file = Server.Find((await service.ListDriveAsync(remote, Ct)).Single(i => i.Name == "__init__.py").Id)!;

        await service.DisposeAsync();
        file.MediaType = DocType;
        Server.Changed(file, FakeDrive.EventType.UpdateMetadata);
        await using var restarted = await Drive.StartServiceAsync(signIn: false);

        await Drive.WaitUntilAsync(() => restarted.GetState().Folders.Single().NotSynced is not null, "the folder saying it");
        Assert.Contains("the Drive now calls it a Proton Doc or Sheet, which a file of yours never becomes", restarted.GetState().Folders.Single().NotSynced, StringComparison.Ordinal);
        Assert.Equal(["__init__.py"], Directory.GetFiles(local).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_folder_download_fetches_the_content_of_a_file_that_only_looks_like_a_document()
    {
        // A file of the user's named like a placeholder, made where this computer has never seen its signed details
        // (an old upload), and listed as empty: by its look, a document. The Drive does not call it one.
        string remote;
        byte[] content;
        using (var web = new ProtonDriveHarness(Drive.Proton))
        {
            await using var maker = await web.StartServiceAsync();
            remote = await maker.CreateDriveFolderAsync(maker.DriveRoot()!, "Notes", Ct);
            (var id, content) = await UploadAsync(maker, remote, "Looks like one.protondoc", blocks: 1);
            var file = Server.Find(id)!;
            file.Active!.XAttr = null;
            file.Active.EncryptedSize = 0;
            Server.Changed(file, FakeDrive.EventType.UpdateMetadata);
        }

        await using var service = await Drive.StartServiceAsync();
        var downloads = Directory.CreateDirectory(Drive.Folder.Combine("Downloads")).FullName;
        var download = service.StartDownloadFolder(remote, "Notes", downloads);
        await Drive.WaitUntilAsync(() => service.GetState().Transfers.Single(t => t.Id == download).Status is ActivityStatus.Done or ActivityStatus.Failed, "the folder download");
        Assert.Equal((ActivityStatus.Done, (string?)null), (service.GetState().Transfers.Single(t => t.Id == download).Status, service.GetState().Transfers.Single(t => t.Id == download).Error));

        // Its content, not a placeholder's line in its place.
        Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(downloads, "Notes", "Looks like one.protondoc"), Ct));
    }

    [Fact]
    public void An_address_is_made_only_from_the_two_kinds_and_from_ids_that_are_ids()
    {
        Assert.Equal("https://docs.proton.me/doc?type=doc&mode=open&volumeId=vol-1_A==&linkId=lnk9", ProtonDocuments.Address("doc", "vol-1_A==", "lnk9"));
        Assert.Equal("https://docs.proton.me/doc?type=sheet&mode=open&volumeId=v&linkId=l", ProtonDocuments.Address("sheet", "v", "l"));
        Assert.Null(ProtonDocuments.Address("doc&mode=x", "v", "l"));
        Assert.Null(ProtonDocuments.Address("doc", "v", "l&token=1"));
        Assert.Null(ProtonDocuments.Address("doc", "v/../x", "l"));
        Assert.Null(ProtonDocuments.Address("doc", "v", "l#frag"));
        Assert.Null(ProtonDocuments.Address("doc", "v", string.Empty));
        Assert.Null(ProtonDocuments.Address("doc", "v", "l@evil.example"));
        Assert.Null(ProtonDocuments.Address("doc", "v", "l\n"));
        Assert.Null(ProtonDocuments.Address("doc", "v\n", "l"));

        // On the Drive page a document is marked by its look: the ending, and a size of nothing or not known (a real
        // document has no signed details, so its size is not known; seen on a real account).
        Assert.Equal("doc", ProtonDocuments.LooksLike("Notes.protondoc", null, isFolder: false));
        Assert.Equal("sheet", ProtonDocuments.LooksLike("Budget.protonsheet", 0, isFolder: false));
        Assert.Null(ProtonDocuments.LooksLike("Notes.protondoc", 173, isFolder: false));
        Assert.Null(ProtonDocuments.LooksLike("Notes.protondoc", null, isFolder: true));
        Assert.Null(ProtonDocuments.LooksLike("Notes.txt", null, isFolder: false));

        Assert.Equal("doc", ProtonDocuments.KindOf("application/vnd.proton.doc"));
        Assert.Equal("sheet", ProtonDocuments.KindOf("Application/vnd.Proton.sheet"));
        Assert.Null(ProtonDocuments.KindOf("application/pdf"));
        Assert.Null(ProtonDocuments.KindOf(null));
    }

    private sealed class Closing(Func<ValueTask> close) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => close();
    }

    /// <summary>
    /// A Drive folder holding a Doc and a Sheet as Proton's web app makes them, as seen on a real account: files with
    /// no content, the type, and no signed details (so their size is not known to a client). They are made from
    /// another computer, so that this one has never seen them with details.
    /// </summary>
    private async Task<(DADriveService Service, string Remote, FakeDrive.Node Doc, FakeDrive.Node Sheet)> DriveWithDocumentsAsync()
    {
        string remote;
        var made = new List<FakeDrive.Node>();
        using (var web = new ProtonDriveHarness(Drive.Proton))
        {
            await using var maker = await web.StartServiceAsync();
            remote = await maker.CreateDriveFolderAsync(maker.DriveRoot()!, "Sync", Ct);
            foreach (var (name, type) in new[] { ("Meeting notes", DocType), ("Budget", SheetType) })
            {
                var source = Path.Combine(Directory.CreateDirectory(web.Folder.Combine("sources")).FullName, name);
                await ProtonDriveHarness.WriteOldAsync(source, Array.Empty<byte>());
                maker.StartUpload(source, remote);
                await web.WaitUntilAsync(() => maker.GetState().Transfers.Any(t => t.Name == name && t.Status == ActivityStatus.Done), "the upload of " + name);
                var node = Server.Find((await maker.ListDriveAsync(remote, Ct)).Single(i => i.Name == name).Id)!;
                node.MediaType = type;
                node.Active!.XAttr = null;
                Server.Changed(node, FakeDrive.EventType.UpdateMetadata);
                made.Add(node);
            }
        }

        return (await Drive.StartServiceAsync(), remote, made[0], made[1]);
    }
}
