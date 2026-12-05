// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using DADrive.Core.Encrypted;
using DADrive.Encryption;
using DADrive.Sync.TestDrive;

namespace DADrive.Sync.EngineTests;

/// <summary>
/// An encrypted sync folder, through Proton's real sync engine: the engine and the computer's folder work in plain,
/// and the Drive holds only what was encrypted with the folder's key. Two harnesses on one Drive are two of the
/// user's computers.
/// </summary>
public sealed class EncryptedFolderTests
{
    private const string Secret = "TOP SECRET: the plain content, which must be nowhere on the Drive. ";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Two_computers_sync_an_encrypted_folder_and_the_Drive_holds_nothing_of_it_in_plain()
    {
        var key = FolderKey.New();
        var drive = NewEncryptedDrive(key);
        var longName = new string('n', 200) + ".txt";
        var large = string.Concat(Enumerable.Repeat(Secret, 40_000));

        await using var a = await EngineHarness.StartAsync(
            h =>
            {
                Directory.CreateDirectory(h.Local("Papers", "Empty folder"));
                Directory.CreateDirectory(h.Local("Фото"));
                h.WriteLocal("notes.txt", Secret + "notes");
                h.WriteLocal("empty.txt", string.Empty);
                h.WriteLocal("Papers/will.txt", Secret + "will");
                h.WriteLocal("Фото/отпуск 🙂.txt", Secret + "holiday");
                h.WriteLocal("large.txt", large);
                h.WriteLocal(longName, Secret + "long name");
            },
            drive: drive,
            encrypted: key);
        await a.ConvergeAsync(150);

        // The Drive, as Proton has it: no name of ours, no content of ours, and the header at the top.
        using var names = new NameCipher(key);
        var onDrive = Everything(drive);
        Assert.Equal(10, onDrive.Count);
        Assert.Single(onDrive, item => item.Path == FolderHeader.FileName);
        var plainNames = new[] { "notes", "empty", "Papers", "will", "Фото", "отпуск", "large", "Empty folder", "nnnnnnnn", ".txt" };
        foreach (var item in onDrive.Where(i => i.Path != FolderHeader.FileName))
        {
            Assert.All(plainNames, plain => Assert.DoesNotContain(plain, item.Path, StringComparison.Ordinal));
            Assert.All(item.Path.Split('/'), part => Assert.True(names.TryDecrypt(part, out _), $"{part} is not an encrypted name"));
            if (item.Content is { } content)
            {
                Assert.Equal(-1, content.AsSpan().IndexOf("TOP SECRET"u8));
                Assert.True(ContentFormat.TryPlainSize(content.Length, out _));
            }
        }

        // Each file's size on the Drive is the encrypted size of its content, to the byte; the long name is in the denser form.
        Assert.Contains(onDrive, i => i.Content?.Length == ContentFormat.EncryptedSize(Encoding.UTF8.GetByteCount(large)));
        Assert.Contains(onDrive, i => i.Content?.Length == ContentFormat.SmallestEncryptedSize);
        Assert.Contains(onDrive, i => DenseText.IsDense(i.Path[0]));

        // The other computer, with the same key, gets it all in plain; neither ever sees the header as a file.
        await using var b = await EngineHarness.StartAsync(drive: drive, encrypted: key);
        await b.ConvergeAsync(150);
        Assert.Equal(a.LocalSnapshot(), b.LocalSnapshot());
        Assert.Equal(large, b.LocalSnapshot()["large.txt"]);
        Assert.DoesNotContain(FolderHeader.FileName, b.LocalSnapshot().Keys);
        Assert.True(b.Witness.HeadersListed > 0, "the header was not seen in the listing of the folder's top");

        // Changes go both ways: a new version, a rename, a move, a removal, and a new file from the other side.
        a.WriteLocal("notes.txt", Secret + "notes, second version");
        File.Move(a.Local("Papers", "will.txt"), a.Local("Papers", "testament.txt"));
        File.Move(a.Local(longName), a.Local("Фото", longName));
        b.WriteLocal("from the other computer.txt", Secret + "from b");
        await a.WaitUntilAsync(() => a.LocalSnapshot().ContainsKey("from the other computer.txt"), "b's new file on a");
        await b.WaitUntilAsync(
            () => b.LocalSnapshot() is var local && local.GetValueOrDefault("notes.txt") == Secret + "notes, second version"
                && local.ContainsKey("Papers/testament.txt") && !local.ContainsKey("Papers/will.txt") && local.ContainsKey("Фото/" + longName),
            "a's changes on b");
        await a.ConvergeAsync(150);
        await b.ConvergeAsync(150);
        Assert.Equal(a.LocalSnapshot(), b.LocalSnapshot());

        File.Delete(b.Local("empty.txt"));
        await a.WaitUntilAsync(() => !a.LocalSnapshot().ContainsKey("empty.txt"), "the removal on a");

        // After all of it: still nothing in plain on the Drive, and nothing either computer took for foreign.
        foreach (var item in Everything(drive).Where(i => i.Path != FolderHeader.FileName))
        {
            Assert.All(item.Path.Split('/'), part => Assert.True(names.TryDecrypt(part, out _), $"{part} is not an encrypted name"));
            Assert.True(item.Content is null || item.Content.AsSpan().IndexOf("TOP SECRET"u8) < 0);
        }

        Assert.Empty(a.Witness.ForeignSeen);
        Assert.Empty(b.Witness.ForeignSeen);
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task What_DA_Drive_did_not_make_in_an_encrypted_folder_is_never_synced_and_changes_nothing_on_the_computer()
    {
        var key = FolderKey.New();
        var drive = NewEncryptedDrive(key);
        using var names = new NameCipher(key);

        await using var a = await EngineHarness.StartAsync(
            h =>
            {
                Directory.CreateDirectory(h.Local("Papers"));
                h.WriteLocal("will.txt", "to my heirs");
                h.WriteLocal("Papers/deed.txt", "the deed");
                h.WriteLocal("Papers/cut.txt", "to be cut short");
                h.WriteLocal("kept.txt", "kept");
            },
            drive: drive,
            encrypted: key);
        await a.ConvergeAsync();
        var before = a.LocalSnapshot();

        // On the web, or by the server, with no key: a plain file and a plain folder put in; a file of ours renamed to
        // a plain name; a new version of one that is not ours (of a size an encrypted file can have); and a new version
        // of another of a size no encrypted file has.
        var papers = drive.IdOf(names.Encrypt("Papers"))!;
        var will = drive.IdOf(names.Encrypt("will.txt"))!;
        var added = drive.PutFile("added on the web.txt", "in the clear");
        var plainFolder = drive.CreateFolder("Plain folder");
        drive.PutFile("Plain folder/inside.txt", "in the clear too");
        drive.RenameItem(will, "renamed on the web.txt");
        var deed = drive.UploadInto(papers, names.Encrypt("deed.txt"), new byte[200], DateTime.UtcNow);
        var cut = drive.UploadInto(papers, names.Encrypt("cut.txt"), new byte[40], DateTime.UtcNow);

        // The engine was told of each (the feed), and of one more change it does take, which shows it was listening.
        a.Drive.UploadInto(drive.RootId, names.Encrypt("from another computer.txt"), await EncryptAsync(key, "made with the key"), DateTime.UtcNow);
        await a.WaitUntilAsync(() => a.LocalSnapshot().ContainsKey("from another computer.txt"), "the one change that is ours");
        await a.WaitUntilAsync(() => a.Witness.ForeignSeen.Any(f => f.Id == deed && f.Reason == ForeignReason.Content), "the version that is not ours refused");
        await a.SettleAsync();

        var after = a.LocalSnapshot();
        after.Remove("from another computer.txt");
        Assert.Equal(before, after);
        Assert.Contains((added, ForeignReason.Name), a.Witness.ForeignSeen);
        Assert.Contains((plainFolder, ForeignReason.Name), a.Witness.ForeignSeen);
        Assert.Contains((will, ForeignReason.Name), a.Witness.ForeignSeen);
        Assert.Contains((cut, ForeignReason.Size), a.Witness.ForeignSeen);

        // Nothing half-downloaded is left anywhere in the folder.
        Assert.DoesNotContain(Directory.EnumerateFiles(a.LocalRoot, "*", SearchOption.AllDirectories), path => Path.GetFileName(path).StartsWith(".~", StringComparison.Ordinal));

        // A computer that starts on the folder as it now is (listings, not the feed) takes only what is ours.
        await using var b = await EngineHarness.StartAsync(drive: drive, encrypted: key);
        await b.WaitUntilAsync(() => b.LocalSnapshot().ContainsKey("kept.txt") && b.LocalSnapshot().ContainsKey("from another computer.txt"), "what is ours on b");
        await b.WaitUntilAsync(() => b.Witness.ForeignSeen.Any(f => f.Id == deed && f.Reason == ForeignReason.Content), "the version that is not ours refused on b");
        await b.SettleAsync();
        Assert.Equal(["Papers", "from another computer.txt", "kept.txt"], b.LocalSnapshot().Keys);
        Assert.Contains((added, ForeignReason.Name), b.Witness.ForeignSeen);
        Assert.Contains((plainFolder, ForeignReason.Name), b.Witness.ForeignSeen);
        Assert.Contains((will, ForeignReason.Name), b.Witness.ForeignSeen);
        Assert.Contains((cut, ForeignReason.Size), b.Witness.ForeignSeen);

        // And nothing of it was removed from the Drive by either computer for not being ours.
        var onDrive = Everything(drive).Select(i => i.Path).ToList();
        Assert.Contains("added on the web.txt", onDrive);
        Assert.Contains("Plain folder/inside.txt", onDrive);
        Assert.Contains("renamed on the web.txt", onDrive);

        // Put right on the web (the name given back), the item is ours again and syncs.
        drive.RenameItem(will, names.Encrypt("will.txt"));
        await b.WaitUntilAsync(() => b.LocalSnapshot().GetValueOrDefault("will.txt") == "to my heirs", "the file given its name back, on b");
        Assert.DoesNotContain(b.Witness.ForeignSeen, f => f.Id == will);
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_plain_sync_folder_does_not_sync_an_encrypted_folder_found_inside_it()
    {
        var key = FolderKey.New();
        using var names = new NameCipher(key);
        var header = FolderHeader.Seal(DADriveCode.New(), key);
        var encrypted = await EncryptAsync(key, "made on another computer");

        // The whole Drive as one sync folder, with an encrypted folder at its top that another computer made.
        await using var plain = await EngineHarness.StartAsync(h =>
        {
            h.Drive.CreateFolder("Documents");
            h.Drive.PutFile("Documents/a.txt", "plain");
            var made = h.Drive.CreateFolder("Private");

            // The header is not the first thing listed: what comes before it must not have been taken as files by then.
            h.Drive.UploadInto(made, names.Encrypt("first.txt"), encrypted, DateTime.UtcNow);
            h.Drive.CreateFolderIn(made, names.Encrypt("Inside"));
            h.Drive.UploadInto(made, FolderHeader.FileName, header, DateTime.UtcNow);
            h.Drive.UploadInto(made, names.Encrypt("last.txt"), encrypted, DateTime.UtcNow);
        });
        var privateId = plain.Drive.IdOf("Private")!;
        await plain.WaitUntilAsync(() => plain.LocalSnapshot().ContainsKey("Documents/a.txt"), "the plain folder synced");
        await plain.WaitUntilAsync(() => plain.EncryptedInside.Contains(privateId), "the encrypted folder noticed");
        await plain.SettleAsync();

        // No encrypted names or content as files on the computer: at most the folder itself, empty. (Whether it is
        // there depends on what the engine heard of first, the folder or the header in it.)
        Assert.Equal(["Documents", "Documents/a.txt"], plain.LocalSnapshot().Keys.Where(path => path != "Private"));

        // A header never goes up from a plain folder, where it would switch that folder off on every other computer;
        // everything else still syncs.
        plain.WriteLocal("Documents/" + FolderHeader.FileName, "would switch Documents off everywhere");
        plain.WriteLocal("Documents/b.txt", "plain too");
        await plain.WaitUntilAsync(() => plain.Drive.Snapshot().ContainsKey("Documents/b.txt"), "the plain file uploaded");
        await plain.SettleAsync();
        Assert.Equal(["a.txt", "b.txt"], plain.Drive.ListFolder(plain.Drive.IdOf("Documents")!).Select(i => i.Name).Order());
        Assert.Equal(4, plain.Drive.ListFolder(privateId).Count);

        // A folder this computer already syncs gets a header (another computer made it an encrypted folder's home, or
        // the server planted one): from then on nothing goes into it or out of it through here, and nothing here is removed.
        // That holds at any depth: the engine knows the folder's subfolders from before, and what concerns them names
        // only their own parent.
        var shared = plain.Drive.CreateFolder("Shared");
        var sub = plain.Drive.CreateFolder("Shared/Sub");
        plain.Drive.PutFile("Shared/x.txt", "synced before");
        plain.Drive.PutFile("Shared/Sub/y.txt", "synced before, a level down");
        await plain.WaitUntilAsync(() => plain.LocalSnapshot().ContainsKey("Shared/x.txt") && plain.LocalSnapshot().ContainsKey("Shared/Sub/y.txt"), "the folder synced as a plain one");
        plain.Drive.UploadInto(shared, FolderHeader.FileName, header, DateTime.UtcNow);
        await plain.WaitUntilAsync(() => plain.EncryptedInside.Contains(shared), "the header noticed");
        plain.Drive.UploadInto(shared, names.Encrypt("later.txt"), encrypted, DateTime.UtcNow);
        plain.Drive.UploadInto(sub, names.Encrypt("later, a level down.txt"), encrypted, DateTime.UtcNow);
        plain.WriteLocal("Shared/put here.txt", "would go up unencrypted");
        plain.WriteLocal("Shared/Sub/put here too.txt", "would go up unencrypted, a level down");
        File.Delete(plain.Local("Shared", "x.txt"));
        File.Delete(plain.Local("Shared", "Sub", "y.txt"));
        plain.WriteLocal("Documents/c.txt", "plain again");
        await plain.WaitUntilAsync(() => plain.Drive.Snapshot().ContainsKey("Documents/c.txt"), "the plain file uploaded");
        await plain.SettleAsync();
        string[] inShared = [FolderHeader.FileName, "Sub", names.Encrypt("later.txt"), "x.txt"];
        string[] inSub = [names.Encrypt("later, a level down.txt"), "y.txt"];
        Assert.Equal(inShared.Order(StringComparer.Ordinal), plain.Drive.ListFolder(shared).Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.Equal(inSub.Order(StringComparer.Ordinal), plain.Drive.ListFolder(sub).Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["Shared/Sub", "Shared/Sub/put here too.txt", "Shared/put here.txt"], plain.LocalSnapshot().Keys.Where(path => path.StartsWith("Shared/", StringComparison.Ordinal)));

        // Removing its folder here removes nothing on the Drive.
        Directory.Delete(plain.Local("Shared"), recursive: true);
        plain.WriteLocal("Documents/d.txt", "still syncing");
        await plain.WaitUntilAsync(() => plain.Drive.Snapshot().ContainsKey("Documents/d.txt"), "the plain file uploaded");
        await plain.SettleAsync();
        Assert.Equal(4, plain.Drive.ListFolder(shared).Count);
        Assert.Equal(2, plain.Drive.ListFolder(sub).Count);
        Assert.Equal(4, plain.Drive.ListFolder(privateId).Count);

        // It is remembered across a restart, with nothing listed again to say so.
        await plain.StopAgentAsync();
        Directory.CreateDirectory(plain.Local("Shared", "Sub"));
        plain.WriteLocal("Shared/after the restart.txt", "would go up unencrypted");
        plain.WriteLocal("Shared/Sub/after the restart.txt", "would go up unencrypted, a level down");
        plain.WriteLocal("Documents/e.txt", "after the restart");
        await plain.StartAgentAsync();
        Assert.Contains(shared, plain.EncryptedInside);
        Assert.Contains(privateId, plain.EncryptedInside);
        await plain.WaitUntilAsync(() => plain.Drive.Snapshot().ContainsKey("Documents/e.txt"), "the plain file uploaded after the restart");
        await plain.SettleAsync();
        Assert.Equal(4, plain.Drive.ListFolder(shared).Count);
        Assert.Equal(2, plain.Drive.ListFolder(sub).Count);
        Assert.Equal(4, plain.Drive.ListFolder(privateId).Count);
    }

    [Fact]
    public async Task What_was_moved_on_both_computers_while_one_was_not_running_arrives_as_moves()
    {
        var key = FolderKey.New();
        var drive = NewEncryptedDrive(key);
        await using var a = await EngineHarness.StartAsync(
            h =>
            {
                foreach (var folder in new[] { "a", "b", "c/deep", "r", "s" })
                {
                    Directory.CreateDirectory(h.Local(folder));
                }

                h.WriteLocal("a/one.txt", Secret + "one");
                h.WriteLocal("a/two.txt", Secret + "two");
                h.WriteLocal("c/deep/three.txt", Secret + "three");
                h.WriteLocal("rename-me.txt", Secret + "four");
                h.WriteLocal("r/five.txt", Secret + "five");
                h.WriteLocal("r/six.txt", Secret + "six");
                h.WriteLocal("rename-on-b.txt", Secret + "seven");
            },
            drive: drive,
            encrypted: key);
        await a.ConvergeAsync(150);
        await using var b = await EngineHarness.StartAsync(drive: drive, encrypted: key);
        await b.ConvergeAsync(150);
        var ids = AllIds(drive);
        var onA = new[] { "r", "r/five.txt", "r/six.txt", "rename-on-b.txt" }.Select(a.InodeOf).ToList();
        var onB = new[] { "c", "c/deep/three.txt", "a/one.txt", "rename-me.txt" }.Select(b.InodeOf).ToList();
        await a.StopAgentAsync();

        // While a is not running: moves on a, which only it can see, and moves on b, which reach the Drive at once.
        File.Move(a.Local("a/one.txt"), a.Local("b/one.txt"));
        File.Move(a.Local("rename-me.txt"), a.Local("renamed.txt"));
        Directory.Move(a.Local("c"), a.Local("b/c"));
        File.Move(a.Local("a/two.txt"), a.Local("b/two.txt"));
        a.WriteLocal("b/two.txt", Secret + "two, changed after the move");
        File.Move(b.Local("r/six.txt"), b.Local("s/six.txt"));
        File.Move(b.Local("rename-on-b.txt"), b.Local("renamed-on-b.txt"));
        Directory.Move(b.Local("r"), b.Local("s/r"));
        await b.ConvergeAsync(150);

        await a.StartAgentAsync();
        await a.ConvergeAsync(150);
        await b.ConvergeAsync(150);

        Assert.Equal(
            [
                "a", "b", "b/c", "b/c/deep", "b/c/deep/three.txt", "b/one.txt", "b/two.txt", "renamed-on-b.txt", "renamed.txt",
                "s", "s/r", "s/r/five.txt", "s/six.txt",
            ],
            a.LocalSnapshot().Keys);
        Assert.Equal(Secret + "two, changed after the move", a.LocalSnapshot()["b/two.txt"]);
        Assert.Equal(a.LocalSnapshot(), b.LocalSnapshot());
        Assert.Equal(a.LocalSnapshot(), a.DriveSnapshot());

        // The same items on the Drive, moved: none uploaded as new, none put in its trash.
        Assert.Equal(ids, AllIds(drive));
        Assert.Empty(drive.TrashSnapshot());

        // The same files on each computer, moved there: none fetched again. The only thing in either computer's trash
        // is b's old version of the file changed on a, as a version replaced from the Drive always goes there.
        Assert.Equal(onA, new[] { "s/r", "s/r/five.txt", "s/six.txt", "renamed-on-b.txt" }.Select(a.InodeOf));
        Assert.Equal(onB, new[] { "b/c", "b/c/deep/three.txt", "b/one.txt", "renamed.txt" }.Select(b.InodeOf));
        Assert.Empty(InTrash(a));
        Assert.Equal(["files/two.txt"], InTrash(b));
        Assert.Equal(Secret + "two", File.ReadAllText(Path.Combine(b.TrashPath, "files", "two.txt")));
    }

    private static string[] InTrash(EngineHarness h) =>
        Directory.Exists(Path.Combine(h.TrashPath, "files"))
            ? [.. Directory.EnumerateFileSystemEntries(Path.Combine(h.TrashPath, "files"), "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(h.TrashPath, p))]
            : [];

    /// <summary>The IDs of every item on the Drive that is not in its trash, the header's included.</summary>
    private static SortedSet<string> AllIds(FakeDrive drive)
    {
        var ids = new SortedSet<string>(StringComparer.Ordinal);
        Collect(drive.RootId);

        return ids;

        void Collect(string folderId)
        {
            foreach (var item in drive.ListFolder(folderId))
            {
                ids.Add(item.Id);
                if (item.IsFolder)
                {
                    Collect(item.Id);
                }
            }
        }
    }

    /// <summary>A Drive whose top is an encrypted folder: empty but for its header, as when one has just been made.</summary>
    private static FakeDrive NewEncryptedDrive(FolderKey key)
    {
        var drive = new FakeDrive();
        drive.UploadInto(drive.RootId, FolderHeader.FileName, FolderHeader.Seal(DADriveCode.New(), key), DateTime.UtcNow);

        return drive;
    }

    /// <summary>Everything on the Drive as Proton has it: each item's path, and a file's content.</summary>
    private static List<(string Path, byte[]? Content)> Everything(FakeDrive drive)
    {
        var all = new List<(string, byte[]?)>();
        Collect(drive.RootId, string.Empty);

        return all;

        void Collect(string folderId, string prefix)
        {
            foreach (var item in drive.ListFolder(folderId))
            {
                all.Add((prefix + item.Name, item.IsFolder ? null : drive.ReadContent(item.Id)));
                if (item.IsFolder)
                {
                    Collect(item.Id, prefix + item.Name + "/");
                }
            }
        }
    }

    private static async Task<byte[]> EncryptAsync(FolderKey key, string content)
    {
        var plain = Encoding.UTF8.GetBytes(content);
        using var stream = new EncryptingReadStream(new MemoryStream(plain), key, plain.Length);
        var encrypted = new MemoryStream();
        await stream.CopyToAsync(encrypted, Ct);

        return encrypted.ToArray();
    }
}
