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
        A = new ProtonDriveHarness { Records = quick, Options = Quick, Name = "A" };
        B = new ProtonDriveHarness(A.Proton) { Records = quick, Options = Quick, Name = "B" };
        A.Others.Add(B);
        B.Others.Add(A);
        Web = new ProtonDriveHarness(A.Proton);
    }

    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// A folder found away from the top of the Drive is looked at again after two minutes, a header that could not be
    /// put back after five, and a header that is in order every six hours: sooner here.
    /// </summary>
    private protected static Sync.FolderSyncOptions Quick(Sync.FolderSyncOptions options) => options with
    {
        EncryptedPlaceRecheck = TimeSpan.FromSeconds(1),
        EncryptedHeaderRetry = TimeSpan.FromSeconds(1),
        EncryptedHeaderRecheck = TimeSpan.FromSeconds(2),
        CompareAgainAfter = TimeSpan.FromMilliseconds(300),
    };

    /// <summary>The stand-in refuses what the test says it should, as a server that will not have it.</summary>
    private protected static HttpResponseMessage Refusal() => new(System.Net.HttpStatusCode.UnprocessableEntity)
    {
        Content = new StringContent(new System.Text.Json.Nodes.JsonObject { ["Code"] = 2001, ["Error"] = "Not now" }.ToJsonString(), Encoding.UTF8, "application/json"),
    };

    private protected static bool MakesAFile(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal);

    private protected static bool Trashes(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/trash_multiple", StringComparison.Ordinal);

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

    /// <summary>
    /// The same for a wait, where "not yet" is an answer: an item that is being replaced can be listed and then not be
    /// there to read (the download finds it changed under it), or be read between two of its changes, as neither (its
    /// name then cannot be verified, seen once on the CachyOS machine). Nothing then, and the wait looks again: an
    /// item that stays so never lets the wait end, and fails the test there.
    /// </summary>
    private protected static async Task<Dictionary<string, byte[]?>?> AsProtonSeesItOnceSettledAsync(IDriveBackend web, string folderId, string downloads)
    {
        try
        {
            return await AsProtonSeesItAsync(web, folderId, downloads);
        }
        catch (Exception ex) when (ex is Proton.Drive.Sdk.Sync.Shared.FileSystem.FileSystemClientException or Backend.ProtonAccount.HeldItemException)
        {
            return null;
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
            async () => (onDrive = await AsProtonSeesItOnceSettledAsync(web, folder.RemoteFolderId, Web.Folder.Combine("downloads")) ?? []).Count == 10,
            "all ten items as Proton sees them");
        var key = FolderHeader.Open(DADriveCode.Parse(code)!, onDrive[FolderHeader.FileName]!, TestContext.Current.CancellationToken);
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

        // (What went to Proton's servers on the way is inside Proton's own encryption, so the requests themselves show
        // nothing either way: the view above, read with the account's own keys, is the check.)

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
        Assert.True(FolderHeader.Open(DADriveCode.Parse(code)!, FolderHeader.FromText(onSheet.Header)!, TestContext.Current.CancellationToken).Matches(key));
        Assert.DoesNotContain(code, sheet.ToString(), StringComparison.Ordinal);
        Assert.Equal(sheet.Folders, b.ShowRecoverySheet().Folders);
    }

    /// <summary>
    /// Seen on a real account, 2026-12-05: a file moved from one folder to another inside an encrypted folder was
    /// uploaded at its new place as a new file, and the one on the Drive stayed where it was. It is moved, as one item.
    /// </summary>
    [Theory]
    [InlineData("Papers", "Archive")]
    [InlineData("", "Archive")]
    [InlineData("Papers", "")]
    public async Task A_file_moved_to_another_folder_inside_an_encrypted_folder_is_moved_on_the_Drive(string from, string to)
    {
        var (a, local, folder, _) = await FirstComputerAsync((Path.Combine(from, "will.txt"), Secret + "will"), (Path.Combine("Archive", "kept.txt"), Secret + "kept"), (Path.Combine("Papers", "other.txt"), Secret + "other"));
        await using var _a = a;
        async Task<IReadOnlyList<DriveItemInfo>> InAsync(string path)
        {
            var id = folder.RemoteFolderId;
            foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                id = (await a.ListDriveAsync(id, Ct)).Single(i => i.Name == part).Id;
            }

            return await a.ListDriveAsync(id, Ct);
        }

        var before = (await InAsync(from)).Single(i => i.Name == "will.txt");
        File.Move(Path.Combine(local, from, "will.txt"), Path.Combine(local, to, "will.txt"));

        await A.WaitUntilAsync(async () => (await InAsync(to)).Any(i => i.Name == "will.txt") && a.GetState().Status == OverallStatus.UpToDate, "moved on the Drive");
        Assert.Equal(before.Id, (await InAsync(to)).Single(i => i.Name == "will.txt").Id);
        Assert.DoesNotContain(await InAsync(from), i => i.Name == "will.txt");
    }

    /// <summary>
    /// Seen on a real account, 2026-12-05: after every start an encrypted folder said "syncing" for a minute or more,
    /// with nothing in Recent Activity. The watcher's first look over the folder came in while the engine's first pass
    /// was under way, and what it marked to read again waited for the engine's next pass, a minute on. That pass is
    /// now asked for at once.
    /// </summary>
    [Fact]
    public async Task After_a_restart_an_encrypted_folder_is_up_to_date_without_waiting_for_the_engines_next_pass()
    {
        var (a, local, _, _) = await FirstComputerAsync(("kept.txt", Secret + "kept"), (Path.Combine("Sub", "deeper.txt"), Secret + "deeper"));
        await a.DisposeAsync();

        var started = System.Diagnostics.Stopwatch.StartNew();
        a = await A.StartServiceAsync(signIn: false);
        await using var _a = a;
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "up to date after the restart");

        // The engine's next pass comes a minute after its first: up to date well before that.
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(40), $"up to date after {started.Elapsed.TotalSeconds:F0} s");
        Assert.True(File.Exists(Path.Combine(local, "Sub", "deeper.txt")));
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

public sealed class EncryptedFolderSetUpTests : EncryptedFolderSyncBase
{
    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_new_encrypted_folder_is_made_only_of_a_new_empty_folder_at_the_top_of_the_Drive()
    {
        var a = await A.StartServiceAsync();
        await using var _a = a;
        await a.CreateCodeAsync(Ct);
        var local = Directory.CreateDirectory(A.Folder.Combine("Private on A")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "kept.txt"), Secret + "kept");
        var documents = await a.CreateDriveFolderAsync(a.DriveRoot(), "Documents", Ct);
        var taxes = await a.CreateDriveFolderAsync(documents, "Taxes", Ct);

        // An encrypted folder is at the top of the Drive. The ID of "the folder just made" is the server's to give:
        // answered with that of a folder elsewhere on the Drive, or of one at the top that is not the one asked for,
        // nothing is made an encrypted folder, no key is kept, and nothing is removed.
        foreach (var claimed in new[] { taxes, documents })
        {
            A.Proton.AnswerWith = request => request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/folders", StringComparison.Ordinal)
                ? new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(new System.Text.Json.Nodes.JsonObject { ["Code"] = 1000, ["Folder"] = new System.Text.Json.Nodes.JsonObject { ["ID"] = claimed } }.ToJsonString(), Encoding.UTF8, "application/json"),
                }
                : null;
            var refused = await Assert.ThrowsAsync<ServiceException>(() => a.AddNewEncryptedFolderAsync(local, "Private", Ct));
            Assert.Contains("did not answer with a new", refused.Message, StringComparison.Ordinal);
            A.Proton.AnswerWith = null;
            Assert.Empty(a.GetState().Folders);
            // No key kept (what is known of the folders at the top, "Documents" made here among them, is kept beside the keys).
            Assert.DoesNotContain(Directory.EnumerateFiles(A.Paths.VaultDirectory, "encrypted-*"), f => !Path.GetFileName(f).StartsWith("encrypted-top-folders", StringComparison.Ordinal));
            Assert.Equal(["Documents"], (await a.ListDriveAsync(a.DriveRoot(), Ct)).Select(i => i.Name));
            Assert.Equal(["Taxes"], (await a.ListDriveAsync(documents, Ct)).Select(i => i.Name));
            Assert.Empty(await a.ListDriveAsync(taxes, Ct));
            Assert.All(await a.ListDriveAsync(a.DriveRoot(), Ct), i => Assert.False(i.Encrypted));
        }

        // Answered truthfully, it is made as ever.
        Assert.True((await a.AddNewEncryptedFolderAsync(local, "Private", Ct)).Encrypted);
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_new_encrypted_folder_that_cannot_be_finished_leaves_no_key_in_use_and_no_folder_behind()
    {
        var a = await A.StartServiceAsync();
        await using var _a = a;
        await a.CreateCodeAsync(Ct);
        var local = Directory.CreateDirectory(A.Folder.Combine("Private on A")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(local, "kept.txt"), Secret + "kept");

        // The header cannot be written (the server refuses it): nothing may ever be encrypted with the folder's key,
        // since the code alone could not open it again. The folder made for it is taken away again.
        A.Proton.AnswerWith = request => MakesAFile(request) ? Refusal() : null;
        var refused = await Assert.ThrowsAsync<ServiceException>(() => a.AddNewEncryptedFolderAsync(local, "Private", Ct));
        Assert.Contains("was removed again", refused.Message, StringComparison.Ordinal);
        Assert.Empty(a.GetState().Folders);
        Assert.Empty(a.ShowRecoverySheet().Folders);
        Assert.Empty(Directory.EnumerateFiles(A.Paths.VaultDirectory, "encrypted-*"));
        Assert.DoesNotContain(await a.ListDriveAsync(a.DriveRoot(), Ct), i => i.Name == "Private");

        // Nor can the folder be taken away: it is left, empty and plain, and said. It is not an encrypted folder: the
        // Drive page does not show it as one, and nothing is encrypted there with a key that was not kept.
        A.Proton.AnswerWith = request => MakesAFile(request) || Trashes(request) ? Refusal() : null;
        refused = await Assert.ThrowsAsync<ServiceException>(() => a.AddNewEncryptedFolderAsync(local, "Private", Ct));
        Assert.Contains("A folder called Private may be left at the top of your Drive", refused.Message, StringComparison.Ordinal);
        A.Proton.AnswerWith = null;
        var left = (await a.ListDriveAsync(a.DriveRoot(), Ct)).Single(i => i.Name == "Private");
        Assert.False(left.Encrypted);
        Assert.Empty(await a.ListDriveAsync(left.Id, Ct));
        Assert.Empty(Directory.EnumerateFiles(A.Paths.VaultDirectory, "encrypted-*"));
        Assert.Contains("already an item called Private", (await Assert.ThrowsAsync<ServiceException>(() => a.AddNewEncryptedFolderAsync(local, "Private", Ct))).Message, StringComparison.Ordinal);

        // Removed as the message says, and tried again: set up, and synced encrypted.
        await a.TrashDriveItemAsync(left.Id, Ct);
        var folder = await a.AddNewEncryptedFolderAsync(local, "Private", Ct);
        Assert.True(folder.Encrypted);
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "A up to date");
        var web = await Web.SignInAsync();
        await using var _web = web;
        Assert.Equal(2, (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Count);
        Assert.DoesNotContain(await web.Browser.ListAsync(folder.RemoteFolderId, Ct), i => i.Name == "kept.txt");
        Assert.Single(Directory.EnumerateFiles(A.Paths.VaultDirectory, "encrypted-*"));
    }

    [Fact]
    public async Task A_chosen_passphrase_opens_a_folder_on_another_computer_in_another_normalisation()
    {
        const string text = "Café 月桂 48jG tP69 Vx7s 雲舟 203";
        await using var a = await A.StartServiceAsync();
        await Assert.ThrowsAsync<ServiceException>(() => a.EnterCodeAsync("passwordpasswordpassword", Ct, passphrase: true, choosing: true));
        await a.EnterCodeAsync(text, Ct, passphrase: true, choosing: true);
        var local = Directory.CreateDirectory(A.Folder.Combine("Chosen")).FullName;
        await File.WriteAllTextAsync(Path.Combine(local, "letter.txt"), Secret, Ct);
        var folder = await a.AddNewEncryptedFolderAsync(local, "Chosen", Ct);
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "uploaded the letter");
        var sheet = a.ShowRecoverySheet();
        Assert.True(sheet.Passphrase);
        var header = FolderHeader.FromText(sheet.Folders.Single().Header)!;
        Assert.Equal(2, header[5]);
        Assert.Equal(FolderHeader.MaxSize, header.Length);
        header[22] ^= 1;
        Assert.False(FolderHeader.IsHeader(header));

        // Other settings are a later DA Drive's, not "no header": never written over with an older copy.
        Assert.Equal(FolderHeaderProblem.NewerVersion, Assert.Throws<FolderHeaderException>(() => FolderHeader.Open(DADriveCode.FromPassphrase(text, account: null), header, TestContext.Current.CancellationToken)).Problem);

        await using var b = await B.StartServiceAsync();
        // Typed the other way on B (Normalize works here: the service runs with ICU, and the next line says so).
        var decomposed = text.Normalize(NormalizationForm.FormD);
        Assert.NotEqual(text, decomposed);
        await b.EnterCodeAsync(decomposed, Ct, passphrase: true);
        var second = Directory.CreateDirectory(B.Folder.Combine("Chosen")).FullName;
        await b.AddExistingEncryptedFolderAsync(second, folder.RemoteFolderId, "Chosen", Ct);
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(second, "letter.txt")), "decrypted the letter");
        Assert.Equal(Secret, await File.ReadAllTextAsync(Path.Combine(second, "letter.txt"), Ct));
        Assert.Equal(sheet.Code, b.ShowCode());
    }

    [Fact]
    public async Task A_new_computer_can_restore_a_missing_header_from_its_sheet()
    {
        var (a, _, folder, code) = await FirstComputerAsync(("letter.txt", Secret));
        var sheet = a.ShowRecoverySheet().Folders.Single().Header;
        await a.DisposeAsync();
        await using var web = await Web.SignInAsync();
        await using var b = await B.StartServiceAsync();
        await b.EnterCodeAsync(code, Ct);
        var local = Directory.CreateDirectory(B.Folder.Combine("Restored")).FullName;
        var id = folder.RemoteFolderId;
        var different = FolderHeader.ToText(FolderHeader.Seal(DADriveCode.Parse(code)!, FolderKey.New()));
        await Assert.ThrowsAsync<ServiceException>(() => b.AddExistingEncryptedFolderAsync(local, id, "Private", Ct, different));
        var header = (await web.Browser.ListAsync(id, Ct)).Single(item => item.Name == FolderHeader.FileName);
        await web.Browser.TrashAsync(header.Id, Ct);
        Assert.Null((await b.PreviewEncryptedFolderAsync(id, local, Ct, sheet)).Problem);
        Assert.DoesNotContain(await web.Browser.ListAsync(id, Ct), item => item.Name == FolderHeader.FileName);
        Assert.True((await b.AddExistingEncryptedFolderAsync(local, id, "Private", Ct, sheet)).Encrypted);
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(local, "letter.txt")), "file decrypted on B");
        Assert.Equal(Secret, await File.ReadAllTextAsync(Path.Combine(local, "letter.txt"), Ct));
        Assert.Equal(FolderHeader.FromText(sheet), (await AsProtonSeesItAsync(web, id, Web.Folder.Combine("restored")))[FolderHeader.FileName]);
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task Another_folders_header_served_in_a_folder_is_refused_when_the_folder_is_added()
    {
        // Two encrypted folders of the user's, made with the same code.
        var (a, _, folder, code) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        var otherLocal = Directory.CreateDirectory(A.Folder.Combine("Other on A")).FullName;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(otherLocal, "other.txt"), Secret + "other");
        var other = await a.AddNewEncryptedFolderAsync(otherLocal, "Other", Ct);
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "A up to date");
        var headers = a.ShowRecoverySheet().Folders.ToDictionary(f => f.Name, f => FolderHeader.FromText(f.Header)!);
        await a.DisposeAsync();

        // The server serves the second folder's header in the first (it opens with the code, to the wrong key).
        var web = await Web.SignInAsync();
        await using var _web = web;
        await web.Browser.TrashAsync((await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Single(i => i.Name == FolderHeader.FileName).Id, Ct);
        var swapped = Web.Folder.Combine(FolderHeader.FileName);
        await File.WriteAllBytesAsync(swapped, headers["Other"], Ct);
        await web.Browser.UploadAsync(swapped, folder.RemoteFolderId, null, Ct);

        // A computer that adds the folder now would take the wrong key for it, and what it then uploads could be opened
        // by no other computer: refused, by the items in the folder, which that key did not encrypt.
        var b = await B.StartServiceAsync();
        await using var _b = b;
        await b.EnterCodeAsync(code, Ct);
        var bLocal = Directory.CreateDirectory(B.Folder.Combine("Private on B")).FullName;
        var refused = await Assert.ThrowsAsync<ServiceException>(() => b.AddExistingEncryptedFolderAsync(bLocal, folder.RemoteFolderId, "Private", Ct));
        Assert.Contains("it is another folder's header", refused.Message, StringComparison.Ordinal);
        Assert.Empty(b.GetState().Folders);
        Assert.Empty(Directory.EnumerateFiles(B.Paths.VaultDirectory, "encrypted-*"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(bLocal));

        // The folder whose header it is still opens with it.
        var otherOnB = Directory.CreateDirectory(B.Folder.Combine("Other on B")).FullName;
        Assert.True((await b.AddExistingEncryptedFolderAsync(otherOnB, other.RemoteFolderId, "Other", Ct)).Encrypted);
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(otherOnB, "other.txt")), "the other folder's file on B");

        // The first computer, started again, finds a header in its folder that gives another key, and puts its own back.
        a = await A.StartServiceAsync(signIn: false);
        await using var _a = a;
        await A.WaitUntilAsync(
            async () => (await AsProtonSeesItOnceSettledAsync(web, folder.RemoteFolderId, Web.Folder.Combine("downloads")))?.GetValueOrDefault(FolderHeader.FileName) is { } now && now.AsSpan().SequenceEqual(headers["Private"]),
            "the folder's own header back");
        Assert.True((await b.AddExistingEncryptedFolderAsync(bLocal, folder.RemoteFolderId, "Private", Ct)).Encrypted);
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "kept.txt")), "the file on B");
    }
}

public sealed class EncryptedFolderUpkeepTests : EncryptedFolderSyncBase
{
    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task What_DA_Drive_did_not_make_in_the_folder_is_never_synced_and_its_card_says_so()
    {
        var (a, aLocal, folder, _) = await FirstComputerAsync(("will.txt", Secret + "will"), ("kept.txt", Secret + "kept"), (Path.Combine("Sub", "in.txt"), Secret + "in"));
        await using var _a = new Disposal(() => a);
        var before = Snapshot(aLocal);
        var web = await Web.SignInAsync();
        await using var _web = web;

        // On the web: a plain file and a plain folder put in, and a file of ours renamed to a plain name.
        var plain = Web.Folder.Combine("added on the web.txt");
        await File.WriteAllTextAsync(plain, "in the clear", Ct);
        await web.Browser.UploadAsync(plain, folder.RemoteFolderId, null, Ct);
        await web.Browser.CreateFolderAsync(folder.RemoteFolderId, "New folder", Ct);
        using var names = new NameCipher(FolderHeader.Open(DADriveCode.Parse(a.ShowCode())!, FolderHeader.FromText(a.ShowRecoverySheet().Folders.Single().Header)!, TestContext.Current.CancellationToken));
        var will = (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Single(item => item.Name == names.Encrypt("will.txt"));
        await web.Browser.RenameAsync(will.Id, "renamed on the web.txt", Ct);

        await A.WaitUntilAsync(() => a.GetState().Folders.Single().EncryptionNote?.StartsWith("3 items in this folder on the Drive were not made by DA Drive", StringComparison.Ordinal) == true, "the three said on the card");
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        Assert.Equal(before, Snapshot(aLocal));

        // A computer that adds the folder as it now is gets only what is ours, and says the same.
        var (b, bLocal) = await SecondComputerAsync(a.ShowCode(), folder.RemoteFolderId);
        await using var _b = b;
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "kept.txt")) && File.Exists(Path.Combine(bLocal, "Sub", "in.txt")) && b.GetState().Folders.Single().EncryptionNote?.StartsWith("3 items", StringComparison.Ordinal) == true, "B has what is ours, and says what is not");
        Assert.Equal(["Sub", Path.Combine("Sub", "in.txt"), "kept.txt"], Snapshot(bLocal).Keys);

        // The name given back on the web: ours again, synced, and one fewer on the card.
        await web.Browser.RenameAsync(will.Id, names.Encrypt("will.txt"), Ct);
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "will.txt")), "the file on B once its name is back");
        await B.WaitUntilAsync(() => b.GetState().Folders.Single().EncryptionNote?.StartsWith("2 items", StringComparison.Ordinal) == true, "two left on B's card");
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().EncryptionNote?.StartsWith("2 items", StringComparison.Ordinal) == true, "two left on A's card");
        Assert.Equal(before, Snapshot(aLocal));

        // One of them removed on the web: no longer there to be counted. The card says what the other is, and what can be done.
        var added = (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Single(item => item.Name == "added on the web.txt");
        await web.Browser.TrashAsync(added.Id, Ct);
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().EncryptionNote?.EndsWith("Its name there: New folder", StringComparison.Ordinal) == true, "one left on A's card");
        await B.WaitUntilAsync(() => b.GetState().Folders.Single().EncryptionNote?.EndsWith("Its name there: New folder", StringComparison.Ordinal) == true, "one left on B's card");
        Assert.Contains("Show it to encrypt it into the folder, move it out or remove it.", a.GetState().Folders.Single().EncryptionNote, StringComparison.Ordinal);

        // After a restart the engine does not list the folder again (it knows it), and the card still says it.
        await a.DisposeAsync();
        a = await A.StartServiceAsync(signIn: false);
        await using var _again = a;
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().EncryptionNote?.EndsWith("Its name there: New folder", StringComparison.Ordinal) == true, "still said after a restart");

        // Something put into a folder inside it on the web, which this run of the engine has not listed: the feed
        // gives only that folder's ID, so the Drive is asked where the folder is, once. What is made elsewhere on the
        // Drive (the feed is the whole Drive's) is not counted.
        var sub = (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Single(item => item.IsFolder && item.Name != "New folder");
        var deep = Web.Folder.Combine("deep on the web.txt");
        await File.WriteAllTextAsync(deep, "in the clear", Ct);
        await web.Browser.UploadAsync(deep, sub.Id, null, Ct);
        var elsewhere = await web.Browser.CreateFolderAsync(web.RootFolderId, "Elsewhere", Ct);
        await web.Browser.UploadAsync(deep, elsewhere, null, Ct);
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().EncryptionNote?.StartsWith("2 items", StringComparison.Ordinal) == true, "the one inside counted");

        // One more inside, made after the one elsewhere: when it is counted, the feed has passed the other by.
        var third = Web.Folder.Combine("another on the web.txt");
        await File.WriteAllTextAsync(third, "in the clear", Ct);
        await web.Browser.UploadAsync(third, sub.Id, null, Ct);
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().EncryptionNote?.StartsWith("3 items", StringComparison.Ordinal) == true, "three, and not four");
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
        using var names = new NameCipher(FolderHeader.Open(DADriveCode.Parse(code)!, kept, TestContext.Current.CancellationToken));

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
            async () => (await AsProtonSeesItOnceSettledAsync(web, folder.RemoteFolderId, Web.Folder.Combine("downloads")))?.GetValueOrDefault(FolderHeader.FileName) is { } now && now.AsSpan().SequenceEqual(kept),
            "this computer's header over the forged one");

        // And a computer added afterwards opens the folder with the code, as ever.
        var (b, bLocal) = await SecondComputerAsync(code, folder.RemoteFolderId);
        await using var _b = b;
        await B.WaitUntilAsync(() => Snapshot(aLocal).SequenceEqual(Snapshot(bLocal)), "the files on B, all of them");
        Assert.Equal(Snapshot(aLocal), Snapshot(bLocal));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_header_that_goes_missing_without_a_word_or_cannot_be_put_back_or_keeps_being_changed_is_said()
    {
        var (a, _, folder, code) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;
        var web = await Web.SignInAsync();
        await using var _web = web;
        var kept = FolderHeader.FromText(a.ShowRecoverySheet().Folders.Single().Header)!;
        string? Note() => a.GetState().Folders.Single().EncryptionNote;
        async Task<byte[]?> OnDriveAsync() => (await AsProtonSeesItAsync(web, folder.RemoteFolderId, Web.Folder.Combine("downloads"))).GetValueOrDefault(FolderHeader.FileName);

        // While the header is being put back it can be listed and not yet be there to read: for a wait, "not yet".
        async Task<byte[]?> OnDriveOnceSettledAsync() =>
            (await AsProtonSeesItOnceSettledAsync(web, folder.RemoteFolderId, Web.Folder.Combine("downloads")))?.GetValueOrDefault(FolderHeader.FileName);

        // The server takes the header away and says nothing of it in the feed, and refuses to have it back: the folder's
        // card says the header is missing and could not be put back (it is looked at from time to time, not only when
        // the feed speaks of it).
        A.Proton.AnswerWith = request => MakesAFile(request) ? Refusal() : null;
        A.Proton.Drive.Find((await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Single(item => item.Name == FolderHeader.FileName).Id)!.State = FakeDrive.LinkState.Trashed;
        await A.WaitUntilAsync(() => Note()?.Contains("header file is missing from the Drive, and DA Drive could not put this computer's copy back yet", StringComparison.Ordinal) == true, "said on the card");
        Assert.Null(await OnDriveAsync());

        // Once the server takes it: put back, and the card says that it was, and no longer that it could not be.
        A.Proton.AnswerWith = null;
        await A.WaitUntilAsync(async () => await OnDriveOnceSettledAsync() is { } now && now.AsSpan().SequenceEqual(kept), "put back");
        await A.WaitUntilAsync(() => Note()?.Contains("DA Drive put it back from this computer's copy", StringComparison.Ordinal) == true, "said on the card");

        // Something goes on replacing it (another computer with another key for the folder, or the server): put back
        // a few times, then left, and said: two computers do not write over each other's header for ever.
        var forged = Web.Folder.Combine(FolderHeader.FileName);
        await File.WriteAllBytesAsync(forged, FolderHeader.Seal(DADriveCode.Parse(code)!, FolderKey.New()), Ct);
        var forgedBytes = await File.ReadAllBytesAsync(forged, Ct);
        // Counted: the times the forged header got there. A header found gone (between the two steps below) is put
        // back however often, and is not one of them.
        for (int changed = 0, round = 0; Note()?.Contains("so it is no longer put back", StringComparison.Ordinal) != true; round++)
        {
            Assert.True(changed < 6, "DA Drive went on putting the header back over the changed one");
            Assert.True(round < 30, "the forged header never got there");
            try
            {
                var current = (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Single(item => item.Name == FolderHeader.FileName);
                await web.Browser.TrashAsync(current.Id, Ct);
                await web.Browser.UploadAsync(forged, folder.RemoteFolderId, null, Ct);
                changed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // DA Drive put its header back between the two steps (it looks every second or two here): once more.
                continue;
            }

            await A.WaitUntilAsync(
                async () => Note()?.Contains("so it is no longer put back", StringComparison.Ordinal) == true || (await OnDriveOnceSettledAsync() is { } now && now.AsSpan().SequenceEqual(kept)),
                "put back, or given up");
        }

        Assert.Equal(forgedBytes, await OnDriveAsync());
        Assert.Contains("recovery sheet", Note(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task An_encrypted_folder_moved_away_from_the_top_of_the_Drive_is_not_synced_until_it_is_back()
    {
        var (a, aLocal, folder, _) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = new Disposal(() => a);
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

        // Not from the Drive page either.
        var refused = await Assert.ThrowsAsync<ServiceException>(() => a.MoveDriveItemAsync(folder.RemoteFolderId, elsewhere, Ct));
        Assert.Contains("stays at the top of your Drive", refused.Message, StringComparison.Ordinal);

        // A restart finds it where it is: still not synced, and still looked at, so that it is noticed when it is back.
        await a.DisposeAsync();
        a = await A.StartServiceAsync(signIn: false);
        await using var _again = a;
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().Problem?.Contains("moved away from the top of your Drive", StringComparison.Ordinal) == true, "said on the card after a restart");
        Assert.Equal(2, (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Count);

        // While the Drive does not say where the folder is, it is not taken to be back.
        A.Proton.AnswerWith = request => request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/links/" + folder.RemoteFolderId, StringComparison.Ordinal) ? Refusal() : null;
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);
        Assert.Contains("moved away from the top of your Drive", a.GetState().Folders.Single().Problem, StringComparison.Ordinal);
        A.Proton.AnswerWith = null;

        // Back at the top: synced again, with what was made meanwhile.
        await web.Browser.MoveAsync(folder.RemoteFolderId, web.RootFolderId, Ct);
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().Problem is null, "syncing again");
        await A.WaitUntilAsync(async () => (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Count == 3, "what was made meanwhile is up");
    }
}

public sealed class EncryptedFolderBoundaryTests : EncryptedFolderSyncBase
{
    [Fact]
    public async Task A_plain_folder_syncs_the_found_folder_as_plain_after_confirmation()
    {
        await using var a = await A.StartServiceAsync();
        await using var web = await Web.SignInAsync();
        var documents = await web.Browser.CreateFolderAsync(web.RootFolderId, "Documents", Ct);
        var child = await web.Browser.CreateFolderAsync(documents, "Found", Ct);
        var header = Web.Folder.Combine(FolderHeader.FileName);
        await File.WriteAllBytesAsync(header, FolderHeader.Seal(DADriveCode.New(), FolderKey.New()), Ct);
        await web.Browser.UploadAsync(header, child, null, Ct);
        var note = Web.Folder.Combine("note.txt");
        await File.WriteAllTextAsync(note, "ordinary bytes", Ct);
        await web.Browser.UploadAsync(note, child, null, Ct);

        var local = Directory.CreateDirectory(A.Folder.Combine("Documents")).FullName;
        var folder = await a.AddFolderAsync(local, documents, "Documents", Ct);
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().FoundEncryptedId == child, "encrypted marker found");
        var copy = Path.Combine(local, "Found", "note.txt");
        Assert.False(File.Exists(copy));
        await a.ForgetEncryptedInsideAsync(folder.Id, child, Ct);
        await A.WaitUntilAsync(() => File.Exists(copy), "plain content downloaded after confirmation");
        Assert.Equal("ordinary bytes", await File.ReadAllTextAsync(copy, Ct));
        await File.WriteAllTextAsync(Path.Combine(local, "Found", "new.txt"), "also plain", Ct);
        await A.WaitUntilAsync(async () => (await web.Browser.ListAsync(child, Ct)).Any(i => i.Name == "new.txt"), "a plain name uploaded");
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task One_of_the_users_own_encrypted_folders_found_in_a_plain_folder_is_not_forgotten()
    {
        // Found by the review of rc.10: an encrypted folder of the user's own, moved under a plain sync folder, could be
        // confirmed away as "someone else's", and its encrypted content then synced as plain.
        await using var a = await A.StartServiceAsync();
        var code = DADriveCode.Parse(await a.CreateCodeAsync(Ct))!;
        await using var web = await Web.SignInAsync();
        var documents = await web.Browser.CreateFolderAsync(web.RootFolderId, "Documents", Ct);
        var own = await web.Browser.CreateFolderAsync(documents, "Mine", Ct);
        var header = Web.Folder.Combine(FolderHeader.FileName);
        await File.WriteAllBytesAsync(header, FolderHeader.Seal(code, FolderKey.New()), Ct);
        await web.Browser.UploadAsync(header, own, null, Ct);

        var local = Directory.CreateDirectory(A.Folder.Combine("Documents")).FullName;
        var folder = await a.AddFolderAsync(local, documents, "Documents", Ct);
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().FoundEncryptedId == own, "encrypted marker found");
        Assert.Contains("your own encrypted folders", (await Assert.ThrowsAsync<ServiceException>(() => a.ForgetEncryptedInsideAsync(folder.Id, own, Ct))).Message, StringComparison.Ordinal);
        Assert.Equal(own, a.GetState().Folders.Single().FoundEncryptedId);
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_folder_of_an_encrypted_folder_moved_into_a_plain_sync_folder_in_the_web_app_is_seen_there()
    {
        var (a, aLocal, folder, _) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;
        var web = await Web.SignInAsync();
        await using var _web = web;

        // A plain sync folder beside the encrypted one.
        var documents = await a.CreateDriveFolderAsync(a.DriveRoot()!, "Documents", Ct);
        var plainLocal = Directory.CreateDirectory(A.Folder.Combine("Documents here")).FullName;
        await a.AddFolderAsync(plainLocal, documents, "Documents", Ct);
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "up to date");

        // Two folders made in the encrypted one. The plain folder's guard asks where the first is (elsewhere on the
        // Drive), and takes the second, made in the same place, for elsewhere too without asking.
        async Task<string> MadeAsync(string name)
        {
            var before = (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
            Directory.CreateDirectory(Path.Combine(aLocal, name));
            string? made = null;
            await A.WaitUntilAsync(async () => (made = (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).FirstOrDefault(i => !before.Contains(i.Id))?.Id) is not null, name + " up");
            await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "up to date after " + name);

            return made!;
        }

        await MadeAsync("First");
        var second = await MadeAsync("Second");

        // Moved into the plain sync folder in the web app: found there, and said. It stayed taken for elsewhere, and
        // the feed's word of it was passed over, with nothing said.
        await web.Browser.MoveAsync(second, documents, Ct);
        await A.WaitUntilAsync(
            () => a.GetState().Folders.Single(f => !f.Encrypted).EncryptionNote?.Contains("An encrypted folder is inside this folder on the Drive", StringComparison.Ordinal) == true,
            () => "said on the plain folder's card; it says: " + a.GetState().Folders.Single(f => !f.Encrypted).EncryptionNote);
        Assert.Empty(Directory.EnumerateFileSystemEntries(plainLocal));
    }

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
    public async Task An_unreadable_on_demand_list_does_not_discard_the_keys_of_encrypted_folders()
    {
        Assert.SkipWhen(Environment.UserName == "root", "root reads every file");
        var (service, _, _, _) = await FirstComputerAsync(("kept.txt", Secret));
        await service.DisposeAsync();
        var key = Assert.Single(Directory.EnumerateFiles(A.Paths.VaultDirectory, "encrypted-*"));
        await File.WriteAllTextAsync(A.Paths.OnDemandFoldersFile, "{}", Ct);
        File.SetUnixFileMode(A.Paths.OnDemandFoldersFile, UnixFileMode.None);
        try
        {
            await using var restarted = await A.StartServiceAsync(signIn: false, before: s => s.ReadRetryDelay = TimeSpan.FromMilliseconds(10));
            Assert.Empty(restarted.GetState().Folders);
            Assert.Contains("could not be read from the disk", restarted.GetState().Problem, StringComparison.Ordinal);
            Assert.True(File.Exists(key));
        }
        finally
        {
            File.SetUnixFileMode(A.Paths.OnDemandFoldersFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public async Task An_encrypted_folder_goes_on_syncing_after_a_restart_and_after_the_session_ended_and_signing_out_forgets_its_key()
    {
        var (a, aLocal, folder, code) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        var web = await Web.SignInAsync();
        await using var _web = web;
        var sheetBefore = a.ShowRecoverySheet().Folders.Single().Header;
        using var names = new NameCipher(FolderHeader.Open(DADriveCode.Parse(code)!, FolderHeader.FromText(sheetBefore)!, TestContext.Current.CancellationToken));
        await a.DisposeAsync();

        // A restart: the key comes from the vault, and what was made meanwhile goes up encrypted. A key left over in
        // the vault, of a folder that is not on the list, is deleted.
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(aLocal, "while stopped.txt"), Secret + "while stopped");
        var vaultBefore = await DADrive.Secrets.SecretVault.OpenAsync(A.Keyring, A.Paths.VaultDirectory, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Ct);
        vaultBefore.Write("encrypted-0123456789abcdef0123456789abcdef", new byte[FolderHeader.Size + FolderKey.SecretSize]);
        Assert.Equal(2, Directory.EnumerateFiles(A.Paths.VaultDirectory, "encrypted-*").Count());
        a = await A.StartServiceAsync(signIn: false);
        Assert.True(a.GetState().Folders.Single().Encrypted);
        await A.WaitUntilAsync(async () => (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Any(i => i.Name == names.Encrypt("while stopped.txt")), "up, encrypted, after the restart");

        // On the Drive is not yet in the engine's records: stopped in between, the next start finds a file on each
        // side that it knows nothing of, and keeps both (a name clash). So the stop waits for the pass to end.
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "A up to date");
        var keptKey = Assert.Single(Directory.EnumerateFiles(A.Paths.VaultDirectory, "encrypted-*"));
        await a.DisposeAsync();

        // The list of sync folders damaged on the disk: nothing says which folders there are, so no key is taken for
        // left over. With the list back, the folder syncs as before.
        var list = await File.ReadAllTextAsync(A.Paths.FoldersFile, Ct);
        await File.WriteAllTextAsync(A.Paths.FoldersFile, "{ \"NextId\": 2, \"Folders\": [ cut short", Ct);
        await using (var damaged = await A.StartServiceAsync(signIn: false))
        {
            Assert.Empty(damaged.GetState().Folders);
            await A.WaitUntilAsync(() => damaged.GetState().Account.SignedIn, "signed in");
            Assert.Equal([keptKey], Directory.EnumerateFiles(A.Paths.VaultDirectory, "encrypted-*"));
        }

        Assert.Equal([keptKey], Directory.EnumerateFiles(A.Paths.VaultDirectory, "encrypted-*"));
        await File.WriteAllTextAsync(A.Paths.FoldersFile, list, Ct);

        // The folder's key lost on this computer (the code is still here): had again from the folder's header on the
        // Drive, as on the day the folder was added. Nothing is asked of the user, and nothing goes up in plain.
        File.Delete(keptKey);
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(aLocal, "without the key.txt"), Secret + "without the key");
        a = await A.StartServiceAsync(signIn: false);
        await using var _a = a;
        await A.WaitUntilAsync(async () => (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Any(i => i.Name == names.Encrypt("without the key.txt")), "up, encrypted, with the key had again");
        await A.WaitUntilAsync(() => a.GetState().Status == OverallStatus.UpToDate, "A up to date");
        Assert.Null(a.GetState().Folders.Single().Problem);
        Assert.Single(Directory.EnumerateFiles(A.Paths.VaultDirectory, "encrypted-*"));
        Assert.Equal(sheetBefore, a.ShowRecoverySheet().Folders.Single().Header);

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
        Assert.Equal(["kept.txt", "while signed out.txt", "while stopped.txt", "without the key.txt"], Snapshot(aLocal).Keys);
    }

    [Fact]
    public async Task The_code_gone_from_a_computer_that_syncs_an_encrypted_folder_the_folder_syncs_on_and_only_its_own_code_is_taken_again()
    {
        var (a, aLocal, folder, code) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        var web = await Web.SignInAsync();
        await using var _web = web;
        var header = FolderHeader.FromText(a.ShowRecoverySheet().Folders.Single().Header)!;
        await a.DisposeAsync();

        // Seen on a real account: the code is no longer kept here (its two items are gone from the vault), the
        // folder's own key still is.
        var vault = await DADrive.Secrets.SecretVault.OpenAsync(A.Keyring, A.Paths.VaultDirectory, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Ct);
        vault.Delete("code-secret");
        vault.Delete("code-account");
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(aLocal, "made without the code.txt"), Secret + "made without the code");

        a = await A.StartServiceAsync(signIn: false);
        await using var _a = a;
        using var names = new NameCipher(FolderHeader.Open(DADriveCode.Parse(code)!, header, TestContext.Current.CancellationToken));
        await A.WaitUntilAsync(async () => (await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Any(i => i.Name == names.Encrypt("made without the code.txt")), "the file up, encrypted as before");
        Assert.DoesNotContain(await web.Browser.ListAsync(folder.RemoteFolderId, Ct), i => i.Name.Contains("made", StringComparison.Ordinal));
        Assert.False(a.GetState().Code!.Held);
        Assert.Null(a.GetState().Folders.Single().Problem);

        // "Create a code" is what the page offers a computer without one. A new code would not open this folder, and
        // would be shown and printed as its code: refused, and so is another code pasted.
        Assert.Contains("the one that folder was made with", (await Assert.ThrowsAsync<ServiceException>(() => a.CreateCodeAsync(Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("does not open the encrypted folders set up on this computer", (await Assert.ThrowsAsync<ServiceException>(() => a.EnterCodeAsync(DADriveCode.New().ToString(), Ct))).Message, StringComparison.Ordinal);
        Assert.False(a.GetState().Code!.Held);

        // Its own code is taken, and is the one shown from then on.
        await a.EnterCodeAsync(code, Ct);
        Assert.True(a.GetState().Code!.Held);
        Assert.Equal(code, a.ShowCode());
        Assert.Empty(A.Proton.Unexpected);
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task Without_its_key_and_without_a_header_that_gives_it_an_encrypted_folder_is_not_synced_and_never_as_a_plain_one()
    {
        var (a, aLocal, folder, code) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        var web = await Web.SignInAsync();
        await using var _web = web;
        await a.DisposeAsync();

        // The key is gone from this computer, and the code with it; the header is not on the Drive either.
        foreach (var kept in Directory.EnumerateFiles(A.Paths.VaultDirectory, "encrypted-*"))
        {
            File.Delete(kept);
        }

        var vault = await DADrive.Secrets.SecretVault.OpenAsync(A.Keyring, A.Paths.VaultDirectory, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, Ct);
        vault.Delete("code-secret");
        var header = A.Proton.Drive.Find((await web.Browser.ListAsync(folder.RemoteFolderId, Ct)).Single(item => item.Name == FolderHeader.FileName).Id)!;
        header.State = FakeDrive.LinkState.Trashed;
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(aLocal, "would be plain.txt"), Secret + "would be plain");

        a = await A.StartServiceAsync(signIn: false);
        await using var _a = a;
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().Problem?.Contains("neither this encrypted folder's key nor your DA Drive code", StringComparison.Ordinal) == true, "said on the card");

        // Another code is not the folder's: there is nothing here to check it against but the Drive, where the header
        // is hidden, so the folder stays as it is. Nothing went up.
        await a.EnterCodeAsync(DADriveCode.New().ToString(), Ct);
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().Problem?.Contains("header file is not on the Drive either", StringComparison.Ordinal) == true, "said on the card");
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        Assert.Single(await web.Browser.ListAsync(folder.RemoteFolderId, Ct));
        Assert.True(a.GetState().Folders.Single().Encrypted);

        // The header back on the Drive, and a code here that does not open it: still not synced, and said.
        header.State = FakeDrive.LinkState.Active;
        var id = a.GetState().Folders.Single().Id;
        await a.SetFolderPausedAsync(id, true, Ct);
        await a.SetFolderPausedAsync(id, false, Ct);
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().Problem?.Contains("does not open the folder's header", StringComparison.Ordinal) == true, "said on the card");
        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        Assert.Single(await web.Browser.ListAsync(folder.RemoteFolderId, Ct), i => i.Name != FolderHeader.FileName);
        Assert.Equal(["kept.txt", "would be plain.txt"], Snapshot(aLocal).Keys);

        // With the folder's own code (the folder taken off the list, the wrong code forgotten, the folder added again
        // into a folder of its own): opened, and synced encrypted.
        await a.RemoveFolderAsync(id, Ct);
        await a.ForgetCodeAsync(Ct);
        await a.EnterCodeAsync(code, Ct);
        var again = Directory.CreateDirectory(A.Folder.Combine("Private again")).FullName;
        Assert.True((await a.AddExistingEncryptedFolderAsync(again, folder.RemoteFolderId, "Private", Ct)).Encrypted);
        await A.WaitUntilAsync(() => File.Exists(Path.Combine(again, "kept.txt")), "the file down again");
        Assert.DoesNotContain(await web.Browser.ListAsync(folder.RemoteFolderId, Ct), i => i.Name.Contains("plain", StringComparison.Ordinal));
    }
}

public sealed class EncryptedFolderDrivePageTests : EncryptedFolderSyncBase
{
    /// <summary>
    /// Third review, E5: an encrypted folder this computer has never opened, moved below another folder from the Drive
    /// page, went there when the question "is it one" was not answered (or had been answered "no" minutes before), and
    /// then stopped syncing on every computer. The question is now asked afresh, and the move waits for its answer.
    /// </summary>
    [Fact]
    public async Task A_folder_moved_below_another_is_asked_about_afresh_and_not_moved_unanswered()
    {
        var (a, _, folder, _) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;
        await using var b = await B.StartServiceAsync();
        var documents = await b.CreateDriveFolderAsync(b.DriveRoot()!, "Documents", Ct);

        B.Proton.AnswerWith = request => request.RequestUri!.AbsolutePath.EndsWith("/checkAvailableHashes", StringComparison.Ordinal)
            ? new HttpResponseMessage(System.Net.HttpStatusCode.UnprocessableEntity)
            : null;
        var refused = await Assert.ThrowsAsync<ServiceException>(() => b.MoveDriveItemAsync(folder.RemoteFolderId, documents, Ct, isFolder: true));
        Assert.Contains("could not be asked of the Drive just now", refused.Message, StringComparison.Ordinal);

        B.Proton.AnswerWith = null;
        refused = await Assert.ThrowsAsync<ServiceException>(() => b.MoveDriveItemAsync(folder.RemoteFolderId, documents, Ct, isFolder: true));
        Assert.Contains("stays at the top of your Drive", refused.Message, StringComparison.Ordinal);
        Assert.Contains((await b.ListDriveAsync(b.DriveRoot()!, Ct)), i => i.Id == folder.RemoteFolderId);

        // A plain folder goes where it is moved, and a file is not asked about.
        var plain = await b.CreateDriveFolderAsync(b.DriveRoot()!, "Plain", Ct);
        await b.MoveDriveItemAsync(plain, documents, Ct, isFolder: true);
        Assert.Contains((await b.ListDriveAsync(documents, Ct)), i => i.Id == plain);
    }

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
        await a.MoveDriveItemAsync(uploaded.Id, made, Ct, isFolder: false);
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
    public async Task An_encrypted_folder_moved_under_another_folder_is_still_encrypted_on_the_Drive_page_of_any_computer()
    {
        var (a, aLocal, folder, code) = await FirstComputerAsync(("kept.txt", Secret + "kept"), (Path.Combine("Inner", "deep.txt"), Secret + "deep"));
        await using var _a = a;
        var web = await Web.SignInAsync();
        await using var _web = web;
        var documents = await web.Browser.CreateFolderAsync(web.RootFolderId, "Documents", Ct);
        await web.Browser.MoveAsync(folder.RemoteFolderId, documents, Ct);
        await A.WaitUntilAsync(() => a.GetState().Folders.Single().Problem?.Contains("moved away from the top of your Drive", StringComparison.Ordinal) == true, "said on the card");

        async Task<int> UploadAsync(DADriveService service, ProtonDriveHarness computer, string name, string into)
        {
            var source = computer.Folder.Combine(name);
            await File.WriteAllTextAsync(source, Secret + name, Ct);
            var id = service.StartUpload(source, into);
            await computer.WaitUntilAsync(() => service.GetState().Transfers.Any(t => t.Id == id && t.Status is ActivityStatus.Done or ActivityStatus.Failed), "the upload over");

            return id;
        }

        async Task NothingInPlainAsync()
        {
            var onDrive = await AsProtonSeesItAsync(web, folder.RemoteFolderId, Web.Folder.Combine("downloads"));
            Assert.All(onDrive.Where(i => i.Key != FolderHeader.FileName), item =>
            {
                Assert.DoesNotContain("page", item.Key, StringComparison.Ordinal);
                Assert.DoesNotContain(".txt", item.Key, StringComparison.Ordinal);
                Assert.True(item.Value is null || item.Value.AsSpan().IndexOf("TOP SECRET"u8) < 0);
            });
        }

        // Where it is synced (its key is here): on the Drive page it is what it was. Listed in plain, without its
        // header, and what is put into it is encrypted.
        Assert.True((await a.ListDriveAsync(documents, Ct)).Single().Encrypted);
        Assert.Equal(["Inner", "kept.txt"], (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Select(i => i.Name).Order());
        var inner = (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Single(i => i.Name == "Inner").Id;
        var first = await UploadAsync(a, A, "from the page.txt", folder.RemoteFolderId);
        var second = await UploadAsync(a, A, "deeper from the page.txt", inner);
        Assert.All(new[] { first, second }, id => Assert.Equal(ActivityStatus.Done, a.GetState().Transfers.Single(t => t.Id == id).Status));
        await a.CreateDriveFolderAsync(inner, "Made on the page", Ct);
        Assert.Equal(["Made on the page", "deep.txt", "deeper from the page.txt"], (await a.ListDriveAsync(inner, Ct)).Select(i => i.Name).Order(StringComparer.Ordinal));
        await NothingInPlainAsync();

        // A computer that does not sync it, has never seen it at the top of the Drive, and goes straight to a folder
        // inside it. Without the code: nothing goes in. With it: what goes in is encrypted.
        var b = await B.StartServiceAsync();
        await using var _b = b;
        var refused = await UploadAsync(b, B, "from B without the code.txt", inner);
        Assert.Contains("this computer cannot open", b.GetState().Transfers.Single(t => t.Id == refused).Error, StringComparison.Ordinal);
        await Assert.ThrowsAsync<ServiceException>(() => b.CreateDriveFolderAsync(inner, "New", Ct));
        await b.EnterCodeAsync(code, Ct);
        var sent = await UploadAsync(b, B, "from B with the code.txt", inner);
        Assert.Equal(ActivityStatus.Done, b.GetState().Transfers.Single(t => t.Id == sent).Status);
        Assert.Contains("from B with the code.txt", (await b.ListDriveAsync(inner, Ct)).Select(i => i.Name));
        Assert.DoesNotContain(FolderHeader.FileName, (await b.ListDriveAsync(folder.RemoteFolderId, Ct)).Select(i => i.Name));
        await NothingInPlainAsync();

        // Neither it nor a folder inside it is added there as a plain sync folder.
        var bPlain = Directory.CreateDirectory(B.Folder.Combine("Plain")).FullName;
        Assert.Contains("is an encrypted folder", (await Assert.ThrowsAsync<ServiceException>(() => b.AddFolderAsync(bPlain, folder.RemoteFolderId, "Private", Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("is inside an encrypted folder", (await Assert.ThrowsAsync<ServiceException>(() => b.AddFolderAsync(bPlain, inner, "Inner", Ct))).Message, StringComparison.Ordinal);
        Assert.Empty(b.GetState().Folders);

        // Moved back from the Drive page, as the card says: synced again, and what was put there comes down in plain.
        await a.MoveDriveItemAsync(folder.RemoteFolderId, a.DriveRoot(), Ct);
        // Both files that were put there, whichever comes down first: one being here says nothing of the other yet.
        await A.WaitUntilAsync(
            () => File.Exists(Path.Combine(aLocal, "Inner", "from B with the code.txt")) && File.Exists(Path.Combine(aLocal, "from the page.txt")),
            "synced again, with what was put there meanwhile");
        Assert.Equal(Secret + "from B with the code.txt", await File.ReadAllTextAsync(Path.Combine(aLocal, "Inner", "from B with the code.txt"), Ct));
    }

    [Fact]
    public async Task Older_versions_of_a_file_in_an_encrypted_folder_are_listed_downloaded_in_plain_and_restored()
    {
        // Proton keeps the versions of a file in an encrypted folder as of any file, each encrypted as the file is.
        // Its own apps can only hand out the encrypted bytes, and restoring one there looks to DA Drive like a file
        // rolled back: so the versions are listed, opened and restored here.
        var (a, aLocal, folder, code) = await FirstComputerAsync(("kept.txt", Secret + " first"));
        await using var _a = a;
        var web = await Web.SignInAsync();
        await using var _web = web;
        var file = (await a.ListDriveAsync(folder.RemoteFolderId, Ct)).Single(i => i.Name == "kept.txt");
        var onDrive = A.Proton.Drive.Find(file.Id)!.Revisions;
        string[] later = [Secret + " second, and longer", Secret + " third"];
        for (var i = 0; i < later.Length; i++)
        {
            await ProtonDriveHarness.WriteOldAsync(Path.Combine(aLocal, "kept.txt"), later[i]);
            var wanted = i + 2;
            await A.WaitUntilAsync(() => onDrive.Count(r => r.State != FakeDrive.RevisionState.Draft) == wanted && a.GetState().Status == OverallStatus.UpToDate, $"version {wanted} on the Drive");
        }

        // A computer without the folder's key gets no version of it, in any form.
        var b = await B.StartServiceAsync();
        await using var _b = b;
        var locked = Directory.CreateDirectory(B.Folder.Combine("downloads")).FullName;
        var refused = b.StartDownloadVersion(file.Id, onDrive[0].Id, "kept (first).txt", locked);
        await B.WaitUntilAsync(() => b.GetState().Transfers.Any(t => t.Id == refused && t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting)), "refused without the key");
        Assert.Equal(ActivityStatus.Failed, b.GetState().Transfers.Single(t => t.Id == refused).Status);
        Assert.Empty(Directory.EnumerateFileSystemEntries(locked));

        // With the code it syncs the folder, as a second computer of the user's.
        await b.EnterCodeAsync(code, Ct);
        var bLocal = Directory.CreateDirectory(B.Folder.Combine("Private on B")).FullName;
        Assert.True((await b.AddExistingEncryptedFolderAsync(bLocal, folder.RemoteFolderId, "Private", Ct)).Encrypted);
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "kept.txt")) && File.ReadAllText(Path.Combine(bLocal, "kept.txt")) == later[1], "the third version on B");

        // Listed, the newest first; the first one downloaded comes out in plain, and the file is left as it is.
        var versions = (await a.ListDriveVersionsAsync(file.Id, Ct)).Versions;
        Assert.Equal(3, versions.Count);
        Assert.True(versions[0].Current);
        var first = versions.Single(v => v.Id == onDrive[0].Id);
        var downloads = Directory.CreateDirectory(A.Folder.Combine("downloads")).FullName;
        var fetched = a.StartDownloadVersion(file.Id, first.Id, "kept (first).txt", downloads);
        await A.WaitUntilAsync(() => a.GetState().Transfers.Any(t => t.Id == fetched && t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting)), "the first version downloaded");
        Assert.Equal(ActivityStatus.Done, a.GetState().Transfers.Single(t => t.Id == fetched).Status);
        Assert.Equal(Secret + " first", await File.ReadAllTextAsync(Path.Combine(downloads, "kept (first).txt"), Ct));
        Assert.Equal(later[1], await File.ReadAllTextAsync(Path.Combine(aLocal, "kept.txt"), Ct));

        // As Proton has that version: nothing of the content shows.
        var raw = Web.Folder.Combine("raw first version");
        await web.Browser.DownloadVersionAsync(file.Id, first.Id, raw, null, Ct);
        Assert.Equal(-1, (await File.ReadAllBytesAsync(raw, Ct)).AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(Secret)));

        // Restored on A: a fourth version on the Drive, encrypted like the others, which reaches A's own folder and B
        // as any change does. Nothing is held on either.
        var restored = a.StartRestoreVersion(file.Id, first.Id, "kept.txt");
        await A.WaitUntilAsync(() => a.GetState().Transfers.Any(t => t.Id == restored && t.Status is not (ActivityStatus.InProgress or ActivityStatus.Waiting)), "restored");
        Assert.Equal(ActivityStatus.Done, a.GetState().Transfers.Single(t => t.Id == restored).Status);
        Assert.Equal(4, onDrive.Count(r => r.State != FakeDrive.RevisionState.Draft));
        await A.WaitUntilAsync(() => File.ReadAllText(Path.Combine(aLocal, "kept.txt")) == Secret + " first", "the restored version in A's folder");
        await B.WaitUntilAsync(() => File.ReadAllText(Path.Combine(bLocal, "kept.txt")) == Secret + " first", "the restored version on B");
        Assert.Empty(a.GetState().HeldDriveItems ?? []);
        Assert.Empty(b.GetState().HeldDriveItems ?? []);
        var proton = await AsProtonSeesItAsync(web, folder.RemoteFolderId, Web.Folder.Combine("downloads"));
        Assert.DoesNotContain(proton.Values, content => content is not null && content.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(Secret)) >= 0);
        Assert.False(Directory.Exists(A.Paths.RestoreDirectory) && Directory.EnumerateFileSystemEntries(A.Paths.RestoreDirectory).Any());
        Assert.Empty(A.Proton.Unexpected);
    }

    [Fact]
    public async Task A_computer_that_never_opened_an_encrypted_folder_shows_it_as_one_at_the_top_of_the_Drive()
    {
        // Seen with two computers on a real account: the second listed the first one's encrypted folder as an ordinary
        // folder until it was opened there. Each folder at the top is now asked one small thing (is the header's name
        // in it?), and only the one that says yes is read.
        var (a, _, folder, code) = await FirstComputerAsync(("kept.txt", Secret + "kept"));
        await using var _a = a;
        var plain = await a.CreateDriveFolderAsync(a.DriveRoot(), "Ordinary", Ct);
        var other = await a.CreateDriveFolderAsync(a.DriveRoot(), "Another ordinary one", Ct);

        var b = await B.StartServiceAsync();
        await using var _b = b;
        int Asked() => B.Proton.Requests.Count(r => r.Uri.AbsolutePath.EndsWith("/checkAvailableHashes", StringComparison.Ordinal));
        int Read(string id) => B.Proton.Requests.Count(r => r.Uri.AbsolutePath.EndsWith($"/folders/{id}/children", StringComparison.Ordinal));
        var (askedBefore, plainReadBefore) = (Asked(), Read(plain) + Read(other));

        // Before it has listed anything: it does not move the folder below another one either, though nothing here
        // has told it yet what the folder is.
        var refusal = await Assert.ThrowsAsync<ServiceException>(() => b.MoveDriveItemAsync(folder.RemoteFolderId, plain, Ct));
        Assert.Contains("An encrypted folder stays at the top of your Drive", refusal.Message, StringComparison.Ordinal);
        askedBefore = Asked();

        // The first thing this computer does with the Drive is list its top: without the code, and never having opened anything.
        var top = await b.ListDriveAsync(b.DriveRoot(), Ct);
        Assert.True(top.Single(i => i.Id == folder.RemoteFolderId).Encrypted, "the encrypted folder is not marked");
        Assert.False(top.Single(i => i.Id == plain).Encrypted);
        Assert.False(top.Single(i => i.Id == other).Encrypted);
        Assert.Equal(2, Asked() - askedBefore);
        Assert.Equal(plainReadBefore, Read(plain) + Read(other));

        // Again at once: the ordinary folders are not asked about a second time, and the page's own way of reading a
        // folder (in pieces, as the Drive page does) marks it the same.
        var askedOnce = Asked();
        Assert.True((await b.ListDriveAsync(b.DriveRoot(), Ct)).Single(i => i.Id == folder.RemoteFolderId).Encrypted);
        var listing = b.StartListing(b.DriveRoot());
        ListingPage page;
        do
        {
            page = b.ListingPage(listing, 0);
            await Task.Delay(20, Ct);
        }
        while (!page.Done);
        Assert.True(page.Items.Single(i => i.Id == folder.RemoteFolderId).Encrypted);
        Assert.False(page.Items.Single(i => i.Id == plain).Encrypted);
        Assert.Equal(askedOnce, Asked());

        // With the code it is the same folder, now readable.
        await b.EnterCodeAsync(code, Ct);
        await B.WaitUntilAsync(async () => (await b.ListDriveAsync(folder.RemoteFolderId, Ct)).Any(i => i is { Held: false, Name: "kept.txt" }), "readable with the code");
        Assert.True((await b.ListDriveAsync(b.DriveRoot(), Ct)).Single(i => i.Id == folder.RemoteFolderId).Encrypted);
        Assert.Empty(B.Proton.Unexpected);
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
        Assert.Contains("this computer cannot open", b.GetState().Transfers.Single(t => t.Id == upload).Error, StringComparison.Ordinal);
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
        await JoinAsync(b);
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "two.txt")) && b.GetState().Records is { On: true, Busy: false }, "B set up");
        await B.WaitUntilAsync(async () => await RecordFilesAsync(b) == 4, "B's record files on the Drive");

        // The records are of plain names and plain content, read through the encryption: a change one computer makes
        // is taken by the other without asking. (The starting point never saw the header or an encrypted name.)
        await ProtonDriveHarness.WriteOldAsync(Path.Combine(aLocal, "three.txt"), Secret + "the third");
        // Progress is what only goes forward: the file on the Drive, what was written there (the upload, the records),
        // what B holds. A state that comes and goes (busy, syncing) would count as progress at every look of the
        // engine, and a file that never came would never end the wait.
        await B.WaitWhileProgressingAsync(
            () => File.Exists(Path.Combine(bLocal, "three.txt")),
            () => (A.Proton.Drive.ChildrenOf(folder.RemoteFolderId).Count(), A.Proton.Requests.Count(r => r.Method != HttpMethod.Get),
                   b.GetState().Records?.HeldChangeCount),
            "A's new file uploaded, recorded and downloaded to B");
        Assert.Equal(0, b.GetState().Records!.HeldChangeCount);
        Assert.Equal(0, a.GetState().Records!.HeldChangeCount);

        // On the web, or by the server: the two files' names swapped. Each name is one DA Drive encrypted for this
        // folder and each content opens with the folder's key, so the encryption has nothing to refuse. The change
        // records do: no DA Drive of the user's made these changes.
        var web = await Web.SignInAsync();
        await using var _web = web;
        using var names = new NameCipher(FolderHeader.Open(DADriveCode.Parse(code)!, FolderHeader.FromText(a.ShowRecoverySheet().Folders.Single().Header)!, TestContext.Current.CancellationToken));
        var listed = await web.Browser.ListAsync(folder.RemoteFolderId, Ct);
        var one = listed.Single(i => i.Name == names.Encrypt("one.txt"));
        var two = listed.Single(i => i.Name == names.Encrypt("two.txt"));
        await web.Browser.RenameAsync(one.Id, names.Encrypt("aside.txt"), Ct);
        await web.Browser.RenameAsync(two.Id, names.Encrypt("one.txt"), Ct);
        await web.Browser.RenameAsync(one.Id, names.Encrypt("two.txt"), Ct);

        await B.WaitUntilAsync(() => b.GetState().Records!.HeldChangeCount == 2, "both held on B");
        await A.WaitUntilAsync(() => a.GetState().Records!.HeldChangeCount == 2, "both held on A");
        foreach (var local in new[] { aLocal, bLocal })
        {
            Assert.Equal(Secret + "the first", await File.ReadAllTextAsync(Path.Combine(local, "one.txt"), Ct));
            Assert.Equal(Secret + "the second", await File.ReadAllTextAsync(Path.Combine(local, "two.txt"), Ct));
        }

        // Nothing in the record files is in plain either: they are locked with the same code.
        Assert.All(a.GetState().Records!.HeldChanges, held => Assert.Contains(held.Name, new[] { "one.txt", "two.txt", "aside.txt" }));
    }

    /// <summary>
    /// A computer with none but encrypted sync folders learns from the change feed that another computer wrote its
    /// records. The folder's own encryption passes on only what has a name of that folder's, and a record file has not:
    /// such a computer read the records once, a moment after it held a change, and then not until the next regular
    /// reading, five minutes on. A change whose record came after that one reading stayed held, and was shown as held,
    /// until then. (Found as the swap test below failing on a busy lab machine: there A wrote its record a moment
    /// later than B read.)
    /// </summary>
    [Fact]
    [Trait("Attack", "Records")]
    public async Task A_record_written_after_the_one_reading_that_follows_a_hold_is_read_when_the_change_feed_shows_it()
    {
        // A writes its records two seconds after a change; B reads them half a second after it holds one. The regular
        // reading while something is held is left at its five minutes, as in the app: only the feed can tell B in time.
        A.Records = A.Records! with { WriteDelay = TimeSpan.FromSeconds(2) };
        var (a, aLocal, folder, code) = await FirstComputerAsync(("one.txt", Secret + "the first"));
        await using var _a = a;
        await a.StartRecordsAsync(Ct);
        await A.WaitUntilAsync(() => a.GetState().Records is { On: true, Busy: false }, "A's starting point read");
        await A.WaitUntilAsync(async () => await RecordFilesAsync(a) == 2, "A's record files on the Drive");

        var (b, bLocal) = await SecondComputerAsync(code, folder.RemoteFolderId);
        await using var _b = b;
        await JoinAsync(b);
        await B.WaitUntilAsync(() => File.Exists(Path.Combine(bLocal, "one.txt")) && b.GetState().Records is { On: true, Busy: false }, "B set up");
        await B.WaitUntilAsync(async () => await RecordFilesAsync(b) == 4, "B's record files on the Drive");

        await ProtonDriveHarness.WriteOldAsync(Path.Combine(aLocal, "two.txt"), Secret + "the second");
        await B.WaitWhileProgressingAsync(
            () => File.Exists(Path.Combine(bLocal, "two.txt")),
            () => (A.Proton.Drive.ChildrenOf(folder.RemoteFolderId).Count(), A.Proton.Requests.Count(r => r.Method != HttpMethod.Get),
                   b.GetState().Records?.HeldChangeCount),
            "A's new file uploaded, recorded late and downloaded to B");
        Assert.Equal(Secret + "the second", await File.ReadAllTextAsync(Path.Combine(bLocal, "two.txt"), Ct));
        Assert.Equal(0, b.GetState().Records!.HeldChangeCount);
    }

    /// <summary>Joins the change records another computer started; again if that computer's files are not all there yet.</summary>
    private static async Task JoinAsync(DADriveService service)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await service.JoinRecordsAsync(Ct);

                return;
            }
            catch (ServiceException ex) when (attempt < 5 && ex.Message.Contains("Try again", StringComparison.Ordinal))
            {
                await Task.Delay(TimeSpan.FromSeconds(1), Ct);
            }
        }
    }

    private static async Task<int> RecordFilesAsync(DADriveService service) =>
        (await service.ListDriveAsync(service.DriveRoot(), Ct)).FirstOrDefault(i => i.Name == DADriveService.RecordsFolderName) is { } records
            ? (await service.ListDriveAsync(records.Id, Ct)).Count
            : 0;
}

/// <summary>Disposes of whatever service a test has at its end: the first one started, or one started again after it.</summary>
internal sealed class Disposal(Func<DADriveService> service) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => service().DisposeAsync();
}
