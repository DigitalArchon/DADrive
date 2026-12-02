// SPDX-License-Identifier: GPL-3.0-or-later

using System.IO.Compression;
using System.Text;
using DADrive.Core.Backend;
using DADrive.Encryption;
using DADrive.Ipc;

namespace DADrive.Core.Tests;

/// <summary>
/// Encrypted folders through the whole service, against the stand-in Proton: two of the user's computers, and a third
/// view of the Drive that is Proton's own (signed in with the account, without DA Drive's encryption): what Proton's
/// apps, and Proton's servers with the user's password, can see.
/// </summary>
public abstract class EncryptedFolderSyncBase : IDisposable
{
    private protected const string Secret = "TOP SECRET, never to be on the Drive in plain: ";

    private protected EncryptedFolderSyncBase()
    {
        // A folder found moved away from the top of the Drive is looked at again after two minutes; sooner here.
        // Change records' waits are shortened too (for these services only), for the tests that turn them on.
        var quick = new Sync.RecordsTimings
        {
            WriteDelay = TimeSpan.FromMilliseconds(200),
            ReadDelay = TimeSpan.FromMilliseconds(100),
            HeldChangeGrace = TimeSpan.Zero,
            StartingRetryDelay = TimeSpan.FromMilliseconds(300),
        };
        A = new ProtonDriveHarness { Records = quick, Options = options => options with { EncryptedPlaceRecheck = TimeSpan.FromSeconds(1) } };
        B = new ProtonDriveHarness(A.Proton) { Records = quick, Options = options => options with { EncryptedPlaceRecheck = TimeSpan.FromSeconds(1) } };
        Web = new ProtonDriveHarness(A.Proton);
    }

    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    private protected ProtonDriveHarness A { get; }

    private protected ProtonDriveHarness B { get; }

    /// <summary>Signs in as the user, with nothing of DA Drive's encryption: the Drive as Proton has it.</summary>
    private protected ProtonDriveHarness Web { get; }

    public void Dispose()
    {
        Web.Dispose();
        B.Dispose();
        A.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>A, with a code, and a new encrypted folder "Private" synced with a local folder holding the given files.</summary>
    private protected async Task<(DADriveService Service, string Local, FolderInfo Folder, string Code)> FirstComputerAsync(params (string Path, string Content)[] files)
    {
        var a = await A.StartServiceAsync();
        var code = await a.CreateCodeAsync(Ct);
        var local = Directory.CreateDirectory(A.Folder.Combine("Private on A")).FullName;
        foreach (var (path, content) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(local, path))!);
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, path), content);
        }

        var folder = await a.AddNewEncryptedFolderAsync(local, "Private", Ct);
        Assert.True(folder.Encrypted);
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "A up to date");

        return (a, local, folder, code);
    }

    /// <summary>B, with the same code, syncing the encrypted folder A made into a folder of its own.</summary>
    private protected async Task<(DADriveService Service, string Local)> SecondComputerAsync(string code, string remoteFolderId)
    {
        var b = await B.StartServiceAsync();
        await b.EnterCodeAsync(code, Ct);
        var local = Directory.CreateDirectory(B.Folder.Combine("Private on B")).FullName;
        Assert.True((await b.AddExistingEncryptedFolderAsync(local, remoteFolderId, "Private", Ct)).Encrypted);

        return (b, local);
    }

    /// <summary>Everything in a Drive folder as Proton has it: each item's path (names as Proton's apps show them) and a file's content.</summary>
    private protected static async Task<Dictionary<string, byte[]?>> AsProtonSeesItAsync(IDriveBackend web, string folderId, string downloads)
    {
        var seen = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        await Collect(folderId, string.Empty);

        return seen;

        async Task Collect(string id, string prefix)
        {
            foreach (var item in await web.Browser.ListAsync(id, Ct))
            {
                Assert.False(item.Held, "Proton's own view holds nothing: every item is validly Proton's");
                if (item.IsFolder)
                {
                    seen[prefix + item.Name] = null;
                    await Collect(item.Id, prefix + item.Name + "/");
                    continue;
                }

                var target = Path.Combine(Directory.CreateDirectory(downloads).FullName, Guid.NewGuid().ToString("N"));
                await web.Browser.DownloadAsync(item.Id, target, null, Ct);
                seen[prefix + item.Name] = await File.ReadAllBytesAsync(target, Ct);
            }
        }
    }

    private protected static SortedDictionary<string, string?> Snapshot(string folder)
    {
        var all = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(folder, path);
            if (relative.StartsWith('$') || Path.GetFileName(path).StartsWith(".~", StringComparison.Ordinal))
            {
                continue;
            }

            all[relative] = Directory.Exists(path) ? null : File.ReadAllText(path);
        }

        return all;
    }
}

public sealed class EncryptedFolderSyncTests : EncryptedFolderSyncBase
{
    [Fact]
    public async Task Two_computers_sync_an_encrypted_folder_and_Proton_has_nothing_of_it_in_plain_and_the_code_alone_recovers_it()
    {
        var longName = new string('长', 80) + ".txt";
        var large = string.Concat(Enumerable.Repeat(Secret, 40_000));
        var (a, aLocal, folder, code) = await FirstComputerAsync(
            ("notes.txt", Secret + "notes"),
            ("empty.txt", string.Empty),
            ("Papers/will.txt", Secret + "will"),
            ("Фото/отпуск 🙂.txt", Secret + "holiday"),
            ("large.txt", large),
            (longName, Secret + "a long name"));
        await using var _ = a;
        Directory.CreateDirectory(Path.Combine(aLocal, "Papers", "Empty folder"));
        await A.WaitUntilAsync(async () => (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Count >= 6, "everything on the Drive");
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "A up to date");

        // The Drive as Proton has it: the folder's own name, the header, and nothing else in plain.
        var web = await Web.SignInAsync();
        await using var __ = web;
        var top = await web.Browser.ListAsync(web.RootFolderId, Ct);
        Assert.Contains(top, item => item.Name == "Private" && item.Id == folder.RemoteFolderId);
        Dictionary<string, byte[]?> onDrive = [];
        await A.WaitUntilAsync(
            async () => (onDrive = await AsProtonSeesItAsync(web, folder.RemoteFolderId, Web.Folder.Combine("downloads"))).Count == 10,
            "all ten items as Proton sees them");
        var key = FolderHeader.Open(DADriveCode.Parse(code)!, onDrive[FolderHeader.FileName]!);
        using var names = new NameCipher(key);
        string[] plainNames = ["notes", "empty", "Papers", "will", "Фото", "отпуск", "large", "Empty folder", "长长长", ".txt"];
        foreach (var (path, content) in onDrive.Where(item => item.Key != FolderHeader.FileName))
        {
            Assert.All(plainNames, plain => Assert.DoesNotContain(plain, path, StringComparison.Ordinal));
            Assert.All(path.Split('/'), part => Assert.True(names.TryDecrypt(part, out var _), $"{part} is not an encrypted name"));
            if (content is not null)
            {
                Assert.Equal(-1, content.AsSpan().IndexOf("TOP SECRET"u8));
                Assert.True(ContentFormat.TryPlainSize(content.Length, out var _), $"{content.Length} is no encrypted file's size");
            }
        }

        // Nor did anything go to Proton's servers in plain on the way (it is all inside Proton's own encryption there,
        // which is what the view above was read through).
        Assert.DoesNotContain(A.Proton.Requests, request => request.Body is { } body && (body.Contains("TOP SECRET", StringComparison.Ordinal) || body.Contains("will.txt", StringComparison.Ordinal)));

        // The other computer, with the code: the same files, in plain.
        var (b, bLocal) = await SecondComputerAsync(code, folder.RemoteFolderId);
        await using var ___ = b;
        await B.WaitUntilAsync(() => Snapshot(bLocal).Count == Snapshot(aLocal).Count && b.GetState().Status == OverallStatus.UpToDate, "B has it all");
        Assert.Equal(Snapshot(aLocal), Snapshot(bLocal));
        Assert.Equal(large, Snapshot(bLocal)["large.txt"]);
        Assert.DoesNotContain(FolderHeader.FileName, Snapshot(bLocal).Keys);

        // Changes both ways.
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(aLocal, "notes.txt"), Secret + "notes, second version");
        File.Move(Path.Combine(aLocal, "Papers", "will.txt"), Path.Combine(aLocal, "Papers", "testament.txt"));
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(bLocal, "from B.txt"), Secret + "from B");
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(aLocal, "from B.txt")), "B's file on A");
        await B.WaitUntilAsync(
            () => Snapshot(bLocal) is var local && local.GetValueOrDefault("notes.txt") == Secret + "notes, second version"
                && local.ContainsKey(Path.Combine("Papers", "testament.txt")) && !local.ContainsKey(Path.Combine("Papers", "will.txt")),
            "A's changes on B");
        Assert.Equal(Snapshot(aLocal), Snapshot(bLocal));
        Assert.All([a, b], service => Assert.Null(service.GetState().Folders.Single().EncryptionNote));

        // The way back with nothing but the code: what Proton's web app would give as a download of the folder,
        // opened by "dadrive decrypt", is what is on the computers. The recovery sheet's header opens it as well.
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate && b.GetState().Status == OverallStatus.UpToDate, "both up to date");
        var download = Web.Folder.Combine("Private.zip");
        var finalState = await AsProtonSeesItAsync(web, folder.RemoteFolderId, Web.Folder.Combine("downloads"));
        await using (var file = File.Create(download))
        {
            using var zip = new ZipArchive(file, ZipArchiveMode.Create);
            foreach (var (path, content) in finalState)
            {
                if (content is null)
                {
                    zip.CreateEntry("Private/" + path + "/");
                    continue;
                }

                await using var entry = zip.CreateEntry("Private/" + path, CompressionLevel.NoCompression).Open();
                await entry.WriteAsync(content, Ct);
            }
        }

        var recovered = await FolderRecovery.OpenAsync(download, Web.Folder.Combine("recovered"), DADriveCode.Parse(code)!, header: null, Ct);
        Assert.Empty(recovered.NotOpened);
        Assert.Equal(Snapshot(aLocal), Snapshot(Web.Folder.Combine("recovered")));

        var sheet = a.ShowRecoverySheet();
        Assert.Equal(code, sheet.Code);
        var onSheet = Assert.Single(sheet.Folders);
        Assert.Equal("Private", onSheet.Name);
        Assert.True(FolderHeader.Open(DADriveCode.Parse(code)!, FolderHeader.FromText(onSheet.Header)!).Matches(key));
        Assert.DoesNotContain(code, sheet.ToString(), StringComparison.Ordinal);
        Assert.Equal(sheet.Folders, b.ShowRecoverySheet().Folders);
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task An_encrypted_folder_is_added_only_with_the_code_that_opens_it_and_never_as_a_plain_one()
    {
        var (a, _, folder, code) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;
        var b = await B.StartServiceAsync();
        await using var _b = b;
        var bLocal = Directory.CreateDirectory(B.Folder.Combine("Private on B")).FullName;

        // Without a code, and with another code: refused, and nothing is set up.
        Assert.Contains("needs your DA Drive code", (await Assert.ThrowsAsync<ServiceException>(() => b.AddExistingEncryptedFolderAsync(bLocal, folder.RemoteFolderId, "Private", Ct))).Message, StringComparison.Ordinal);
        await b.EnterCodeAsync(DADriveCode.New().ToString(), Ct);
        Assert.Contains("does not open that folder", (await Assert.ThrowsAsync<ServiceException>(() => b.AddExistingEncryptedFolderAsync(bLocal, folder.RemoteFolderId, "Private", Ct))).Message, StringComparison.Ordinal);
        Assert.Empty(b.GetState().Folders);
        Assert.Empty(Directory.EnumerateFileSystemEntries(bLocal));

        // A folder that is not at the top of the Drive, and one with no header: refused as encrypted folders.
        await b.ForgetCodeAsync(Ct);
        await b.EnterCodeAsync(code, Ct);
        var plain = await b.CreateDriveFolderAsync(b.DriveRoot(), "Documents", Ct);
        var deeper = await b.CreateDriveFolderAsync(plain, "Deeper", Ct);
        Assert.Contains("no header file", (await Assert.ThrowsAsync<ServiceException>(() => b.AddExistingEncryptedFolderAsync(bLocal, plain, "Documents", Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("at the top of your Drive", (await Assert.ThrowsAsync<ServiceException>(() => b.AddExistingEncryptedFolderAsync(bLocal, deeper, "Deeper", Ct))).Message, StringComparison.Ordinal);

        // The server hides the header (to have the folder added as a plain one, and every new file with it): refused
        // as an encrypted folder, and it is the user who said it is one, so it is not added as anything else.
        var web = await Web.SignInAsync();
        await using var _web = web;
        var header = (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Single(item => item.Name == FolderHeader.FileName);
        var hidden = A.Proton.Drive.Find(header.Id)!;
        hidden.State = FakeDrive.LinkState.Trashed;
        Assert.Contains("no header file", (await Assert.ThrowsAsync<ServiceException>(() => b.AddExistingEncryptedFolderAsync(bLocal, folder.RemoteFolderId, "Private", Ct))).Message, StringComparison.Ordinal);
        Assert.Empty(b.GetState().Folders);

        // With the header back and the right code it is added; the code cannot be forgotten while it is.
        hidden.State = FakeDrive.LinkState.Active;
        Assert.True((await b.AddExistingEncryptedFolderAsync(bLocal, folder.RemoteFolderId, "Private", Ct)).Encrypted);
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "kept.txt")), "the file on B");
        Assert.Contains("encrypted folder synced here", (await Assert.ThrowsAsync<ServiceException>(() => b.ForgetCodeAsync(Ct))).Message, StringComparison.Ordinal);

        // A new one needs a name that is free at the top of the Drive, and a code.
        var other = Directory.CreateDirectory(B.Folder.Combine("Another")).FullName;
        Assert.Contains("already an item called Private", (await Assert.ThrowsAsync<ServiceException>(() => b.AddNewEncryptedFolderAsync(other, "Private", Ct))).Message, StringComparison.Ordinal);

        // Removed from the list, its key is no longer kept here, and the code can be forgotten.
        await b.RemoveFolderAsync(b.GetState().Folders.Single().Id, Ct);
        Assert.Empty(b.ShowRecoverySheet().Folders);
        await b.ForgetCodeAsync(Ct);
        Assert.Contains("needs your DA Drive code", (await Assert.ThrowsAsync<ServiceException>(() => b.AddNewEncryptedFolderAsync(other, "Second", Ct))).Message, StringComparison.Ordinal);
    }
}

public sealed class EncryptedFolderUpkeepTests : EncryptedFolderSyncBase
{
    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task What_DA_Drive_did_not_make_in_the_folder_is_never_synced_and_its_card_says_so()
    {
        var (a, aLocal, folder, _) = await FirstComputerAsync(("will.txt", Secret + "will"), ("kept.txt", Secret + "kept"));
        await using var _a = a;
        var before = Snapshot(aLocal);
        var web = await Web.SignInAsync();
        await using var _web = web;

        // On the web: a plain file and a plain folder put in, and a file of ours renamed to a plain name.
        var plain = Web.Folder.Combine("added on the web.txt");
        await File.WriteAllTextAsync(plain, "in the clear", Ct);
        await web.Browser.UploadAsync(plain, folder.RemoteFolderId, null, Ct);
        await web.Browser.CreateFolderAsync(folder.RemoteFolderId, "New folder", Ct);
        using var names = new NameCipher(FolderHeader.Open(DADriveCode.Parse(a.ShowCode())!, FolderHeader.FromText(a.ShowRecoverySheet().Folders.Single().Header)!));
        var will = (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Single(item => item.Name == names.Encrypt("will.txt"));
        await web.Browser.RenameAsync(will.Id, "renamed on the web.txt", Ct);

        await A.WaitUntilAsync(() => a.GetState().Folders.Single().EncryptionNote?.StartsWith("3 items in this folder on the Drive were not made by DA Drive", StringComparison.Ordinal) == true, "the three said on the card");
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        Assert.Equal(before, Snapshot(aLocal));

        // A computer that adds the folder as it now is gets only what is ours, and says the same.
        var (b, bLocal) = await SecondComputerAsync(a.ShowCode(), folder.RemoteFolderId);
        await using var _b = b;
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "kept.txt")) && b.GetState().Folders.Single().EncryptionNote?.StartsWith("3 items", StringComparison.Ordinal) == true, "B has what is ours, and says what is not");
        Assert.Equal(["kept.txt"], Snapshot(bLocal).Keys);

        // The name given back on the web: ours again, synced, and one fewer on the card.
        await web.Browser.RenameAsync(will.Id, names.Encrypt("will.txt"), Ct);
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "will.txt")), "the file on B once its name is back");
        await B.WaitUntilAsync(() => b.GetState().Folders.Single().EncryptionNote?.StartsWith("2 items", StringComparison.Ordinal) == true, "two left on B's card");
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().EncryptionNote?.StartsWith("2 items", StringComparison.Ordinal) == true, "two left on A's card");
        Assert.Equal(before, Snapshot(aLocal));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task The_header_removed_or_replaced_on_the_Drive_is_put_back_and_the_folder_goes_on_encrypting()
    {
        var (a, aLocal, folder, code) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;
        var web = await Web.SignInAsync();
        await using var _web = web;
        var kept = FolderHeader.FromText(a.ShowRecoverySheet().Folders.Single().Header)!;
        using var names = new NameCipher(FolderHeader.Open(DADriveCode.Parse(code)!, kept));

        // Removed on the web (or by the server): without it the code alone could never open the folder again.
        var header = (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Single(item => item.Name == FolderHeader.FileName);
        await web.Browser.TrashAsync(header.Id, Ct);
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().EncryptionNote?.Contains("header file was gone from the Drive", StringComparison.Ordinal) == true, "said on the card");
        var back = (await AsProtonSeesItAsync(web, folder.RemoteFolderId, Web.Folder.Combine("downloads")))[FolderHeader.FileName];
        Assert.Equal(kept, back);

        // Meanwhile and after, what goes up is encrypted as before: never as plain because the header was not there.
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(aLocal, "after.txt"), Secret + "after");
        await A.WaitUntilAsync(async () => (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Any(item => item.Name == names.Encrypt("after.txt")), "the new file up, encrypted");
        Assert.DoesNotContain(await web.Browser.ListAsync(folder.RemoteFolderId, Ct), item => item.Name == "after.txt");

        // Replaced by something else of that name: ours is put back over it.
        var current = (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Single(item => item.Name == FolderHeader.FileName);
        await web.Browser.TrashAsync(current.Id, Ct);
        var forged = Web.Folder.Combine(FolderHeader.FileName);
        await File.WriteAllBytesAsync(forged, FolderHeader.Seal(DADriveCode.New(), FolderKey.New()), Ct);
        await web.Browser.UploadAsync(forged, folder.RemoteFolderId, null, Ct);
        await A.WaitUntilAsync(
            async () => (await AsProtonSeesItAsync(web, folder.RemoteFolderId, Web.Folder.Combine("downloads"))).GetValueOrDefault(FolderHeader.FileName) is { } now && now.AsSpan().SequenceEqual(kept),
            "this computer's header over the forged one");

        // And a computer added afterwards opens the folder with the code, as ever.
        var (b, bLocal) = await SecondComputerAsync(code, folder.RemoteFolderId);
        await using var _b = b;
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "after.txt")), "the files on B");
        Assert.Equal(Snapshot(aLocal), Snapshot(bLocal));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task An_encrypted_folder_moved_away_from_the_top_of_the_Drive_is_not_synced_until_it_is_back()
    {
        var (a, aLocal, folder, _) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;
        var web = await Web.SignInAsync();
        await using var _web = web;
        var elsewhere = await web.Browser.CreateFolderAsync(web.RootFolderId, "Documents", Ct);

        await web.Browser.MoveAsync(folder.RemoteFolderId, elsewhere, Ct);
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().Problem?.Contains("moved away from the top of your Drive", StringComparison.Ordinal) == true, "said on the card");

        // Nothing here was removed, and nothing goes up while it is away.
        Assert.Equal(["kept.txt"], Snapshot(aLocal).Keys);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(aLocal, "while away.txt"), Secret + "while away");
        await Task.Delay(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(2, (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Count);

        // Not from the Drive page either, and a restart finds it where it is: still not synced.
        var refused = await Assert.ThrowsAsync<ServiceException>(() => a.MoveDriveItemAsync(folder.RemoteFolderId, elsewhere, Ct));
        Assert.Contains("stays at the top of your Drive", refused.Message, StringComparison.Ordinal);

        // Back at the top: synced again, with what was made meanwhile.
        await web.Browser.MoveAsync(folder.RemoteFolderId, web.RootFolderId, Ct);
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().Problem is null, "syncing again");
        await A.WaitUntilAsync(async () => (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Count == 3, "what was made meanwhile is up");
    }
}

public sealed class EncryptedFolderBoundaryTests : EncryptedFolderSyncBase
{
    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_plain_sync_folder_and_an_encrypted_folder_never_overlap_and_neither_is_taken_for_the_other()
    {
        var (a, _, folder, code) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;

        // Where the encrypted folder is synced: neither it nor the whole Drive can be added as a plain folder.
        var plainLocal = Directory.CreateDirectory(A.Folder.Combine("Plain")).FullName;
        Assert.Contains("already synced", (await Assert.ThrowsAsync<ServiceException>(() => a.AddFolderAsync(plainLocal, folder.RemoteFolderId, "Private", Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("already synced", (await Assert.ThrowsAsync<ServiceException>(() => a.AddFolderAsync(plainLocal, a.DriveRoot(), "My files", Ct))).Message, StringComparison.Ordinal);

        // On a computer that does not sync it: the folder is still not added as a plain one (its header says what it
        // is), with or without the code.
        var b = await B.StartServiceAsync();
        await using var _b = b;
        var bPlain = Directory.CreateDirectory(B.Folder.Combine("Plain")).FullName;
        Assert.Contains("is an encrypted folder", (await Assert.ThrowsAsync<ServiceException>(() => b.AddFolderAsync(bPlain, folder.RemoteFolderId, "Private", Ct))).Message, StringComparison.Ordinal);

        // The whole Drive as one plain sync folder there: the encrypted folder in it is not synced through it. No
        // encrypted names or content land on the computer, nothing goes into it from there, and the card says so.
        var documents = await b.CreateDriveFolderAsync(b.DriveRoot(), "Documents", Ct);
        var whole = Directory.CreateDirectory(B.Folder.Combine("Whole Drive")).FullName;
        await b.AddFolderAsync(whole, b.DriveRoot(), "My files", Ct);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(whole, "Documents")).FullName, "plain.txt"), "plain");
        await B.WaitUntilAsync(async () => (await b.ListDriveAsync(documents, Ct)).Any(i => i.Name == "plain.txt"), "the plain file up");
        await B.WaitUntilAsync(() => b.GetState().Folders.Single().EncryptionNote?.Contains("An encrypted folder is inside this folder on the Drive", StringComparison.Ordinal) == true, "said on the card");
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        Assert.All(Snapshot(whole).Keys, path => Assert.True(path is "Documents" or "Private" || path == Path.Combine("Documents", "plain.txt"), path));

        // And with the whole Drive synced as one folder, an encrypted folder cannot be added there, new or existing.
        await b.EnterCodeAsync(code, Ct);
        var encryptedLocal = Directory.CreateDirectory(B.Folder.Combine("Encrypted")).FullName;
        Assert.Contains("Your whole Drive is synced as one folder", (await Assert.ThrowsAsync<ServiceException>(() => b.AddNewEncryptedFolderAsync(encryptedLocal, "Another", Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("inside one that is already synced", (await Assert.ThrowsAsync<ServiceException>(() => b.AddExistingEncryptedFolderAsync(encryptedLocal, folder.RemoteFolderId, "Private", Ct))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_encrypted_folder_goes_on_syncing_after_a_restart_and_after_the_session_ended_and_signing_out_forgets_its_key()
    {
        var (a, aLocal, folder, code) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        var web = await Web.SignInAsync();
        await using var _web = web;
        using var names = new NameCipher(FolderHeader.Open(DADriveCode.Parse(code)!, FolderHeader.FromText(a.ShowRecoverySheet().Folders.Single().Header)!));
        await a.DisposeAsync();

        // A restart: the key comes from the vault, and what was made meanwhile goes up encrypted.
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(aLocal, "while stopped.txt"), Secret + "while stopped");
        a = await A.StartServiceAsync(signIn: false);
        await using var _a = a;
        Assert.True(a.GetState().Folders.Single().Encrypted);
        await A.WaitUntilAsync(async () => (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Any(i => i.Name == names.Encrypt("while stopped.txt")), "up, encrypted, after the restart");

        // The server ends the session; the same account signs in again: the folder is synced as before.
        A.Proton.SessionRevoked = true;
        await A.WaitUntilAsync(() => !a.GetState().Account.SignedIn, "the session ended");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(aLocal, "while signed out.txt"), Secret + "while signed out");
        A.Proton.SessionRevoked = false;
        await a.BeginSignInAsync();
        await A.WaitUntilAsync(() => a.GetState().Account.SignInUrl is not null, "the sign-in link");
        A.Proton.SignInInBrowser(a.GetState().Account.SignInUrl!);
        await A.WaitUntilAsync(() => a.GetState().Account.SignedIn, "signed in again");
        await A.WaitUntilAsync(async () => (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Any(i => i.Name == names.Encrypt("while signed out.txt")), "up, encrypted, after signing in again");
        Assert.DoesNotContain(await web.Browser.ListAsync(folder.RemoteFolderId, Ct), i => i.Name.Contains("while", StringComparison.Ordinal));

        // Signing out forgets the folder's key with everything else: nothing of it is left in the vault.
        await a.SignOutAsync(Ct);
        var vault = await DADrive.Secrets.SecretVault.OpenAsync(A.Keyring, A.Paths.VaultDirectory, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Ct);
        Assert.Empty(Directory.EnumerateFiles(A.Paths.VaultDirectory, "encrypted-*"));
        Assert.Null(vault.Read("code-secret"));
        Assert.Equal(["kept.txt", "while signed out.txt", "while stopped.txt"], Snapshot(aLocal).Keys);
    }
}

public sealed class EncryptedFolderDrivePageTests : EncryptedFolderSyncBase
{
    [Fact]
    public async Task The_Drive_page_works_inside_an_encrypted_folder_and_nothing_it_does_there_goes_up_in_plain()
    {
        var (a, aLocal, folder, code) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;
        var (b, bLocal) = await SecondComputerAsync(code, folder.RemoteFolderId);
        await using var _b = b;
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "kept.txt")), "B set up");
        var web = await Web.SignInAsync();
        await using var _web = web;

        // Listed in plain, without the header; the folder itself is marked as encrypted.
        Assert.Equal(["kept.txt"], (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Select(i => i.Name));
        Assert.True((await a.ListDriveAsync(a.DriveRoot(), Ct)).Single(i => i.Id == folder.RemoteFolderId).Encrypted);

        // An upload, a new folder, a rename and a move, all from the Drive page: the other computer gets them in plain.
        var source = A.Folder.Combine("uploaded from the page.txt");
        await File.WriteAllTextAsync(source, Secret + "uploaded from the page", Ct);
        var upload = a.StartUpload(source, folder.RemoteFolderId);
        await A.WaitUntilAsync(() => a.GetState().Transfers.Any(t => t.Id == upload && t.Status == ActivityStatus.Done), "the upload done");
        var made = await a.CreateDriveFolderAsync(folder.RemoteFolderId, "Made on the page", Ct);
        var uploaded = (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Single(i => i.Name == "uploaded from the page.txt");
        await a.RenameDriveItemAsync(uploaded.Id, "renamed on the page.txt", Ct);
        await a.MoveDriveItemAsync(uploaded.Id, made, Ct);
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "Made on the page", "renamed on the page.txt")), "on the other computer");
        Assert.Equal(Secret + "uploaded from the page", await File.ReadAllTextAsync(Path.Combine(bLocal, "Made on the page", "renamed on the page.txt"), Ct));
        Assert.Equal(["renamed on the page.txt"], (await a.ListDriveAsync(made, Ct)).Select(i => i.Name));

        // As Proton has it: nothing of that in plain.
        var onDrive = await AsProtonSeesItAsync(web, folder.RemoteFolderId, Web.Folder.Combine("downloads"));
        Assert.Equal(4, onDrive.Count);
        Assert.All(onDrive.Where(i => i.Key != FolderHeader.FileName), item =>
        {
            Assert.DoesNotContain("page", item.Key, StringComparison.Ordinal);
            Assert.True(item.Value is null || item.Value.AsSpan().IndexOf("TOP SECRET"u8) < 0);
        });

        // A download from the page is the plain file.
        var downloads = Directory.CreateDirectory(A.Folder.Combine("downloads")).FullName;
        var download = a.StartDownload(uploaded.Id, "downloaded.txt", downloads);
        await A.WaitUntilAsync(() => a.GetState().Transfers.Any(t => t.Id == download && t.Status == ActivityStatus.Done), "the download done");
        Assert.Equal(Secret + "uploaded from the page", await File.ReadAllTextAsync(Path.Combine(downloads, "downloaded.txt"), Ct));

        // Across the folder's edge nothing moves: a plain item would be left inside, or an encrypted one outside.
        var outside = await a.CreateDriveFolderAsync(a.DriveRoot(), "Documents", Ct);
        var plainFile = A.Folder.Combine("plain.txt");
        await File.WriteAllTextAsync(plainFile, "plain", Ct);
        var plainUpload = a.StartUpload(plainFile, outside);
        await A.WaitUntilAsync(() => a.GetState().Transfers.Any(t => t.Id == plainUpload && t.Status == ActivityStatus.Done), "a plain upload done");
        var plainItem = (await a.ListDriveAsync(outside, Ct)).Single();
        Assert.Equal("plain.txt", (await web.Browser.ListAsync(outside, Ct)).Single().Name);
        await Assert.ThrowsAsync<ServiceException>(() => a.MoveDriveItemAsync(plainItem.Id, folder.RemoteFolderId, Ct));
        await Assert.ThrowsAsync<ServiceException>(() => a.MoveDriveItemAsync(uploaded.Id, outside, Ct));
        Assert.Equal(["plain.txt"], (await a.ListDriveAsync(outside, Ct)).Select(i => i.Name));

        // Removed from the page, it is removed on the other computer as a removal by one of the user's computers.
        await a.TrashDriveItemAsync(uploaded.Id, Ct);
        await B.WaitUntilAsync(() => !File.Exists(Path.Combine(bLocal, "Made on the page", "renamed on the page.txt")), "removed on the other computer");
        Assert.True(File.Exists(Path.Combine(aLocal, "kept.txt")));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task Without_the_folders_key_the_Drive_page_shows_it_locked_and_puts_nothing_into_it()
    {
        var (a, _, folder, code) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;
        var web = await Web.SignInAsync();
        await using var _web = web;

        // A computer of the user's without the code (or with another one).
        var b = await B.StartServiceAsync();
        await using var _b = b;
        var inside = await b.ListDriveAsync(folder.RemoteFolderId, Ct);
        Assert.True(Assert.Single(inside).Held, "the item's name cannot be read here, and is not shown as the Drive has it");
        Assert.True((await b.ListDriveAsync(b.DriveRoot(), Ct)).Single(i => i.Id == folder.RemoteFolderId).Encrypted);

        var file = B.Folder.Combine("would be plain.txt");
        await File.WriteAllTextAsync(file, "would go up unencrypted", Ct);
        var upload = b.StartUpload(file, folder.RemoteFolderId);
        await B.WaitUntilAsync(() => b.GetState().Transfers.Any(t => t.Id == upload && t.Status == ActivityStatus.Failed), "the upload refused");
        Assert.Contains("does not have its key", b.GetState().Transfers.Single(t => t.Id == upload).Error, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ServiceException>(() => b.CreateDriveFolderAsync(folder.RemoteFolderId, "New", Ct));
        Assert.Equal(2, (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Count);

        // With the code pasted, the page reads the folder (it is not a sync folder here), and what it puts there is encrypted.
        await b.EnterCodeAsync(code, Ct);
        await B.WaitUntilAsync(async () => (await b.ListDriveAsync(folder.RemoteFolderId, Ct)) is [{ Held: false, Name: "kept.txt" }], "readable with the code");
        var second = b.StartUpload(file, folder.RemoteFolderId);
        await B.WaitUntilAsync(() => b.GetState().Transfers.Any(t => t.Id == second && t.Status == ActivityStatus.Done), "the upload done");
        Assert.DoesNotContain(await web.Browser.ListAsync(folder.RemoteFolderId, Ct), i => i.Name.Contains("plain", StringComparison.Ordinal));
        Assert.Equal(3, (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Count);
    }
}

public sealed class EncryptedFolderRecordsTests : EncryptedFolderSyncBase
{
    [Fact]
    [Trait("Attack", "Records")]
    public async Task Change_records_hold_what_the_encryption_cannot_tell_two_of_the_folders_own_files_swapped_on_the_Drive()
    {
        var (a, aLocal, folder, code) = await FirstComputerAsync(("one.txt", Secret + "the first"), ("two.txt", Secret + "the second"));
        await using var _a = a;
        await a.StartRecordsAsync(Ct);
        await A.WaitUntilAsync(() => a.GetState().Records is { On: true, Busy: false }, "A's starting point read");
        await A.WaitUntilAsync(async () => await RecordFilesAsync(a) == 2, "A's record files on the Drive");

        var (b, bLocal) = await SecondComputerAsync(code, folder.RemoteFolderId);
        await using var _b = b;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await b.JoinRecordsAsync(Ct);
                break;
            }
            catch (ServiceException ex) when (attempt < 5 && ex.Message.Contains("Try again", StringComparison.Ordinal))
            {
                await Task.Delay(TimeSpan.FromSeconds(1), Ct);
            }
        }

        await B.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "two.txt")) && b.GetState().Records is { On: true, Busy: false }, "B set up");
        await B.WaitUntilAsync(async () => await RecordFilesAsync(b) == 4, "B's record files on the Drive");

        // The records are of plain names and plain content, read through the encryption: a change one computer makes
        // is taken by the other without asking. (The starting point never saw the header or an encrypted name.)
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(aLocal, "three.txt"), Secret + "the third");
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "three.txt")), "A's new file on B, unasked");
        Assert.Equal(0, b.GetState().Records!.HeldChangeCount);
        Assert.Equal(0, a.GetState().Records!.HeldChangeCount);

        // On the web, or by the server: the two files' names swapped. Each name is one DA Drive encrypted for this
        // folder and each content opens with the folder's key, so the encryption has nothing to refuse. The change
        // records do: no DA Drive of the user's made these changes.
        var web = await Web.SignInAsync();
        await using var _web = web;
        using var names = new NameCipher(FolderHeader.Open(DADriveCode.Parse(code)!, FolderHeader.FromText(a.ShowRecoverySheet().Folders.Single().Header)!));
        var listed = await web.Browser.ListAsync(folder.RemoteFolderId, Ct);
        var one = listed.Single(i => i.Name == names.Encrypt("one.txt"));
        var two = listed.Single(i => i.Name == names.Encrypt("two.txt"));
        await web.Browser.RenameAsync(one.Id, names.Encrypt("aside.txt"), Ct);
        await web.Browser.RenameAsync(two.Id, names.Encrypt("one.txt"), Ct);
        await web.Browser.RenameAsync(one.Id, names.Encrypt("two.txt"), Ct);

        await B.WaitUntilAsync(() => b.GetState().Records!.HeldChangeCount == 2, "both held on B");
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 2, "both held on A");
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        foreach (var local in new[] { aLocal, bLocal })
        {
            Assert.Equal(Secret + "the first", await File.ReadAllTextAsync(Path.Combine(local, "one.txt"), Ct));
            Assert.Equal(Secret + "the second", await File.ReadAllTextAsync(Path.Combine(local, "two.txt"), Ct));
        }

        // Nothing in the record files is in plain either: they are locked with the same code.
        Assert.All(a.GetState().Records!.HeldChanges, held => Assert.Contains(held.Name, new[] { "one.txt", "two.txt", "aside.txt" }));
    }

    private static async Task<int> RecordFilesAsync(DADriveService service) =>
        (await service.ListDriveAsync(service.DriveRoot(), Ct)).FirstOrDefault(i => i.Name == DADriveService.RecordsFolderName) is { } records
            ? (await service.ListDriveAsync(records.Id, Ct)).Count
            : 0;
}
