// SPDX-License-Identifier: GPL-3.0-or-later

using System.IO.Compression;
using System.Text;
using DADrive.Encryption;
using DADrive.Sync.Linux.Tests;

namespace DADrive.Core.Tests;

/// <summary>
/// Opening a downloaded encrypted folder with the code alone (<see cref="FolderRecovery"/>, which <c>dadrive decrypt</c>
/// runs): everything DA Drive encrypted comes back, nothing else is written, and nothing in the download decides where.
/// </summary>
public sealed class FolderRecoveryTests : IDisposable
{
    private readonly TestFolder _folder = new();
    private readonly DADriveCode _code = DADriveCode.New();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task The_zip_of_an_encrypted_folder_opens_to_its_plain_files_and_folders()
    {
        var tree = Tree();
        var zip = _folder.Combine("Private.zip");
        await tree.WriteZipAsync(zip);
        var output = _folder.Combine("opened");

        var result = await FolderRecovery.OpenAsync(zip, output, _code, header: null, Ct);

        Assert.Empty(result.NotOpened);
        Assert.Equal(tree.Items.Values.Count(content => content is not null), result.Files);
        Assert.Equal(tree.Items.Values.Count(content => content is null), result.Folders);
        ReferenceScriptTests.AssertSame(tree, output);

        // The folder is the user's alone: what is in it is what the encryption was for.
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(output));

        // The same download, whichever way the web app lays it out: with no folder at its top, or folders only implied.
        var flat = _folder.Combine("flat.zip");
        await tree.WriteZipAsync(flat, top: null);
        Assert.Empty((await FolderRecovery.OpenAsync(flat, _folder.Combine("opened flat"), _code, null, Ct)).NotOpened);
        ReferenceScriptTests.AssertSame(tree, _folder.Combine("opened flat"));
    }

    [Fact]
    public async Task A_download_without_its_header_opens_with_the_header_from_the_recovery_sheet()
    {
        var tree = Tree();
        tree.WithHeader = false;
        var zip = _folder.Combine("Private.zip");
        await tree.WriteZipAsync(zip);

        var missing = await Assert.ThrowsAsync<FolderRecoveryException>(() => FolderRecovery.OpenAsync(zip, _folder.Combine("no"), _code, null, Ct));
        Assert.Contains("recovery sheet", missing.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_folder.Combine("no")));

        var sheet = FolderHeader.FromText(FolderHeader.ToText(tree.Header));
        Assert.Empty((await FolderRecovery.OpenAsync(zip, _folder.Combine("opened"), _code, sheet, Ct)).NotOpened);
        ReferenceScriptTests.AssertSame(tree, _folder.Combine("opened"));

        // With no folder at the zip's top, and with one folder of the encrypted folder's own as the only thing in it:
        // that one is a folder inside, not the encrypted folder itself.
        var flat = _folder.Combine("flat.zip");
        await tree.WriteZipAsync(flat, top: null);
        Assert.Empty((await FolderRecovery.OpenAsync(flat, _folder.Combine("opened flat"), _code, sheet, Ct)).NotOpened);
        ReferenceScriptTests.AssertSame(tree, _folder.Combine("opened flat"));

        var single = new EncryptedTree(_code) { WithHeader = false };
        single.Items["Only"] = null;
        single.Items["Only/file.txt"] = "one"u8.ToArray();
        var singleZip = _folder.Combine("single.zip");
        await single.WriteZipAsync(singleZip, top: null);
        Assert.Empty((await FolderRecovery.OpenAsync(singleZip, _folder.Combine("opened single"), _code, single.Header, Ct)).NotOpened);
        ReferenceScriptTests.AssertSame(single, _folder.Combine("opened single"));

        // A header that is another folder's opens with the code, and then opens nothing of this folder.
        var other = new EncryptedTree(_code);
        var result = await FolderRecovery.OpenAsync(zip, _folder.Combine("with another header"), _code, other.Header, Ct);
        Assert.Equal(0, result.Files);
        Assert.NotEmpty(result.NotOpened);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_folder.Combine("with another header")));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task What_was_not_made_for_the_folder_or_was_changed_is_left_out_and_said()
    {
        var tree = new EncryptedTree(_code);
        tree.Items["Papers"] = null;
        tree.Items["Papers/will.txt"] = "to my heirs"u8.ToArray();
        tree.Items["kept.txt"] = "kept"u8.ToArray();

        // Put there on the web, in the clear, with a folder of its own; a file of the folder's cut short; one whose
        // size no encrypted file has; one from another folder; and a name from another folder.
        var other = new EncryptedTree(_code);
        tree.Foreign["added on the web.txt"] = "not encrypted, and long enough to have the size of an encrypted file: 56 bytes or more"u8.ToArray();
        tree.Foreign["New folder/inside.txt"] = "in a folder made on the web"u8.ToArray();
        tree.Foreign[tree.Encrypt("Papers") + "/plain in an encrypted folder.txt"] = "in the clear"u8.ToArray();
        tree.Foreign[tree.Encrypt("cut short.bin")] = (await tree.EncryptAsync(EncryptionVectors.Pattern(3000)))[..^1];
        tree.Foreign[tree.Encrypt("too small.bin")] = new byte[55];
        tree.Foreign[tree.Encrypt("from another folder.bin")] = await other.EncryptAsync("another folder's"u8.ToArray());
        tree.Foreign[other.Encrypt("another folder's name.txt")] = await tree.EncryptAsync("right key, wrong name"u8.ToArray());

        var download = _folder.Combine("Private");
        await tree.WriteFolderAsync(download);
        var output = _folder.Combine("opened");

        var result = await FolderRecovery.OpenAsync(download, output, _code, null, Ct);

        Assert.Equal(2, result.Files);
        ReferenceScriptTests.AssertSame(tree, output);
        string[] expected =
        [
            "New folder",
            "New folder/inside.txt",
            "Papers/plain in an encrypted folder.txt",
            "added on the web.txt",
            "cut short.bin",
            "from another folder.bin",
            "too small.bin",
            other.Encrypt("another folder's name.txt"),
        ];
        Assert.Equal(expected.Order(StringComparer.Ordinal), result.NotOpened.Select(item => item.Name).Order(StringComparer.Ordinal));
        Assert.Contains("in a folder whose name", result.NotOpened.Single(i => i.Name == "New folder/inside.txt").Why, StringComparison.Ordinal);
        Assert.Contains("changed or cut short", result.NotOpened.Single(i => i.Name == "cut short.bin").Why, StringComparison.Ordinal);
        Assert.Contains("no encrypted file has its size", result.NotOpened.Single(i => i.Name == "too small.bin").Why, StringComparison.Ordinal);

        // Nothing half-written is left behind, under any name.
        Assert.DoesNotContain(Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories), path => path.Contains("partial", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task Nothing_in_a_download_can_write_outside_the_output_folder()
    {
        var tree = new EncryptedTree(_code);
        tree.Items["kept.txt"] = "kept"u8.ToArray();

        // Entries that climb out, start at the root, or carry what a terminal would act on.
        var content = await tree.EncryptAsync("escaped"u8.ToArray());
        tree.Foreign["../escaped.txt"] = content;
        tree.Foreign["../../escaped.txt"] = content;
        tree.Foreign["/escaped-at-root.txt"] = content;
        tree.Foreign[tree.Encrypt("a") + "/../../escaped.txt"] = content;
        tree.Foreign["bell\a and escape\u001b[31m.txt"] = content;

        var zip = _folder.Combine("download", "Private.zip");
        Directory.CreateDirectory(_folder.Combine("download"));
        await tree.WriteZipAsync(zip);
        var output = _folder.Combine("out", "deep", "opened");
        Directory.CreateDirectory(_folder.Combine("out", "deep"));

        var result = await FolderRecovery.OpenAsync(zip, output, _code, null, Ct);

        Assert.Equal(1, result.Files);
        Assert.Equal(["kept.txt"], Directory.EnumerateFileSystemEntries(output, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(output, p)));
        Assert.Equal(["deep"], Directory.EnumerateFileSystemEntries(_folder.Combine("out")).Select(Path.GetFileName));
        Assert.Equal(["opened"], Directory.EnumerateFileSystemEntries(_folder.Combine("out", "deep")).Select(Path.GetFileName));
        Assert.False(File.Exists("/escaped-at-root.txt"));
        Assert.DoesNotContain(result.NotOpened, item => item.Name.Any(char.IsControl));

        // Unpacked, with a link put among the files: it is not followed, whatever it points at.
        var download = _folder.Combine("unpacked");
        var plain = new EncryptedTree(_code);
        plain.Items["kept.txt"] = "kept"u8.ToArray();
        await plain.WriteFolderAsync(download);
        var secret = _folder.Combine("secret outside.bin");
        await File.WriteAllBytesAsync(secret, await plain.EncryptAsync("read through a link"u8.ToArray()), Ct);
        File.CreateSymbolicLink(Path.Combine(download, plain.Encrypt("link.txt")), secret);
        Directory.CreateSymbolicLink(Path.Combine(download, plain.Encrypt("linked folder")), _folder.Combine("out"));

        var unpacked = await FolderRecovery.OpenAsync(download, _folder.Combine("opened unpacked"), _code, null, Ct);
        Assert.Equal(1, unpacked.Files);
        Assert.Equal(["link.txt", "linked folder"], unpacked.NotOpened.Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["kept.txt"], Directory.EnumerateFileSystemEntries(_folder.Combine("opened unpacked"), "*", SearchOption.AllDirectories).Select(Path.GetFileName));
    }

    [Fact]
    public async Task What_cannot_be_opened_at_all_is_said_and_nothing_is_written()
    {
        var tree = Tree();
        var zip = _folder.Combine("Private.zip");
        await tree.WriteZipAsync(zip);

        // Another code.
        var wrong = await Assert.ThrowsAsync<FolderRecoveryException>(() => FolderRecovery.OpenAsync(zip, _folder.Combine("no"), DADriveCode.New(), null, Ct));
        Assert.Contains("does not open this encrypted folder", wrong.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_folder.Combine("no")));

        // An output folder, or file, that is already there is never written into.
        Directory.CreateDirectory(_folder.Combine("there"));
        await File.WriteAllTextAsync(_folder.Combine("a file"), "mine", Ct);
        foreach (var existing in new[] { _folder.Combine("there"), _folder.Combine("a file") })
        {
            var refused = await Assert.ThrowsAsync<FolderRecoveryException>(() => FolderRecovery.OpenAsync(zip, existing, _code, null, Ct));
            Assert.Contains("already there", refused.Message, StringComparison.Ordinal);
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(_folder.Combine("there")));
        Assert.Equal("mine", await File.ReadAllTextAsync(_folder.Combine("a file"), Ct));

        // Not a zip, and not there.
        var notZip = await Assert.ThrowsAsync<FolderRecoveryException>(() => FolderRecovery.OpenAsync(_folder.Combine("a file"), _folder.Combine("no"), _code, null, Ct));
        Assert.Contains("not a zip file", notZip.Message, StringComparison.Ordinal);
        var absent = await Assert.ThrowsAsync<FolderRecoveryException>(() => FolderRecovery.OpenAsync(_folder.Combine("absent.zip"), _folder.Combine("no"), _code, null, Ct));
        Assert.Contains("neither a zip file nor a folder", absent.Message, StringComparison.Ordinal);

        // A header file in the download that was swapped for something else.
        var swapped = _folder.Combine("swapped.zip");
        File.Copy(zip, swapped);
        using (var archive = ZipFile.Open(swapped, ZipArchiveMode.Update))
        {
            archive.GetEntry("Private/" + FolderHeader.FileName)!.Delete();
            await using var entry = archive.CreateEntry("Private/" + FolderHeader.FileName).Open();
            await entry.WriteAsync(Encoding.UTF8.GetBytes("not a header"), Ct);
        }

        var bad = await Assert.ThrowsAsync<FolderRecoveryException>(() => FolderRecovery.OpenAsync(swapped, _folder.Combine("no"), _code, null, Ct));
        Assert.Contains("not the header", bad.Message, StringComparison.Ordinal);

        // Stopped before it began: nothing opened.
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FolderRecovery.OpenAsync(zip, _folder.Combine("stopped"), _code, null, cancelled.Token));
        Assert.False(Directory.Exists(_folder.Combine("stopped")));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task Nothing_in_a_download_is_passed_over_without_being_said()
    {
        // Two encrypted folders in one zip, the second deeper than the first: only one can be opened in a run (the
        // one whose header is nearest the top), and everything of the other is said, not skipped.
        var first = new EncryptedTree(_code);
        first.Items["kept.txt"] = "kept"u8.ToArray();
        var second = new EncryptedTree(_code);
        second.Items["other.txt"] = "the other folder's"u8.ToArray();
        var zip = _folder.Combine("two.zip");
        await using (var file = File.Create(zip))
        {
            using var archive = new ZipArchive(file, ZipArchiveMode.Create);
            await AddAsync(archive, "A/" + FolderHeader.FileName, first.Header);
            await AddAsync(archive, "A/" + first.Encrypt("kept.txt"), await first.EncryptAsync(first.Items["kept.txt"]!));
            archive.CreateEntry("Deeper/B/");
            await AddAsync(archive, "Deeper/B/" + FolderHeader.FileName, second.Header);
            await AddAsync(archive, "Deeper/B/" + second.Encrypt("other.txt"), await second.EncryptAsync(second.Items["other.txt"]!));
            await AddAsync(archive, "beside.txt", "beside the folders"u8.ToArray());

            // The same name twice, and a name that is a file and a folder at once.
            await AddAsync(archive, "A/" + first.Encrypt("twice.txt"), await first.EncryptAsync("the first"u8.ToArray()));
            await AddAsync(archive, "A/" + first.Encrypt("twice.txt"), await first.EncryptAsync("the second"u8.ToArray()));
            await AddAsync(archive, "A/" + first.Encrypt("both"), await first.EncryptAsync("a file"u8.ToArray()));
            await AddAsync(archive, "A/" + first.Encrypt("both") + "/" + first.Encrypt("inside.txt"), await first.EncryptAsync("in a folder"u8.ToArray()));

            // Made to be deep, and made to be long: neither is worth more than a line.
            await AddAsync(archive, "A/" + string.Concat(Enumerable.Repeat("a/", 30_000)) + "deep.txt", [1]);
            await AddAsync(archive, "A/" + new string('x', 60_000), [1]);
            await AddAsync(archive, "A/bidi \u202e and bell \a.txt", [1]);
        }

        var result = await FolderRecovery.OpenAsync(zip, _folder.Combine("opened"), _code, null, Ct);

        Assert.Equal(3, result.Files);
        Assert.Equal("kept", await File.ReadAllTextAsync(_folder.Combine("opened", "kept.txt"), Ct));
        Assert.Equal("the first", await File.ReadAllTextAsync(_folder.Combine("opened", "twice.txt"), Ct));
        Assert.Equal("a file", await File.ReadAllTextAsync(_folder.Combine("opened", "both"), Ct));
        var said = result.NotOpened.ToDictionary(item => item.Name, item => item.Why);
        Assert.Contains("outside the encrypted folder", said["Deeper/B"], StringComparison.Ordinal);
        Assert.Contains("outside the encrypted folder", said["Deeper/B/" + FolderHeader.FileName], StringComparison.Ordinal);
        Assert.Contains("outside the encrypted folder", said["Deeper/B/" + second.Encrypt("other.txt")], StringComparison.Ordinal);
        Assert.Contains("outside the encrypted folder", said["beside.txt"], StringComparison.Ordinal);
        Assert.Contains("the same name", said["twice.txt"], StringComparison.Ordinal);
        Assert.Contains("could not be read or written", said["both/inside.txt"], StringComparison.Ordinal);
        Assert.Contains(said, item => item.Value.Contains("nested deeper", StringComparison.Ordinal) && item.Key.Length <= 301);
        Assert.Contains(said, item => item.Key.StartsWith("xxxx", StringComparison.Ordinal) && item.Key.Length <= 301);
        Assert.Contains("bidi ? and bell ?.txt", said.Keys);
        Assert.Equal(9, result.NotOpened.Count);

        // The header file of the download, when it cannot be read, is said in words; so is one swapped for a link.
        var broken = _folder.Combine("broken.zip");
        await using (var file = File.Create(broken))
        {
            using var archive = new ZipArchive(file, ZipArchiveMode.Create);
            await using (var entry = archive.CreateEntry("A/" + FolderHeader.FileName, CompressionLevel.SmallestSize).Open())
            {
                await entry.WriteAsync(new byte[4000], Ct);
            }
        }

        var bytes = await File.ReadAllBytesAsync(broken, Ct);
        var data = bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(FolderHeader.FileName)) + FolderHeader.FileName.Length;
        bytes.AsSpan(data, 12).Fill(0xff);
        await File.WriteAllBytesAsync(broken, bytes, Ct);
        var unreadable = await Assert.ThrowsAsync<FolderRecoveryException>(() => FolderRecovery.OpenAsync(broken, _folder.Combine("no"), _code, null, Ct));
        Assert.Contains("could not be read", unreadable.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_folder.Combine("no")));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task An_unpacked_download_is_read_only_as_plain_files_and_folders_and_what_cannot_be_read_is_said()
    {
        var tree = new EncryptedTree(_code);
        tree.Items["kept.txt"] = "kept"u8.ToArray();
        tree.Items["Locked"] = null;
        tree.Items["Locked/unseen.txt"] = "cannot be listed"u8.ToArray();
        var download = _folder.Combine("Private");
        await tree.WriteFolderAsync(download);

        // The header swapped for a link to a file elsewhere (a real header, even): a link is never read.
        var elsewhere = _folder.Combine("a header elsewhere");
        await File.WriteAllBytesAsync(elsewhere, tree.Header, Ct);
        File.Delete(Path.Combine(download, FolderHeader.FileName));
        File.CreateSymbolicLink(Path.Combine(download, FolderHeader.FileName), elsewhere);
        var linked = await Assert.ThrowsAsync<FolderRecoveryException>(() => FolderRecovery.OpenAsync(download, _folder.Combine("no"), _code, null, Ct));
        Assert.Contains("There is no " + FolderHeader.FileName, linked.Message, StringComparison.Ordinal);

        // With the header given, the link is one more item that is not the folder's; a folder that cannot be listed
        // is said, not taken for empty.
        var locked = Path.Combine(download, tree.Encrypt("Locked"));
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            Assert.SkipWhen(Try(() => Directory.EnumerateFileSystemEntries(locked).Any()), "Run as a user that can read anything: nothing is unreadable to it");
            var result = await FolderRecovery.OpenAsync(download, _folder.Combine("opened"), _code, tree.Header, Ct);

            Assert.Equal(1, result.Files);
            var said = result.NotOpened.ToDictionary(item => item.Name, item => item.Why);
            Assert.Contains("could not be read", said["Locked"], StringComparison.Ordinal);
            Assert.Contains(FolderHeader.FileName, said.Keys);
            Assert.Equal(2, said.Count);
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        static bool Try(Func<bool> listing)
        {
            try
            {
                listing();

                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    [Fact]
    public async Task Stopped_part_way_it_leaves_no_file_that_is_not_whole_and_the_output_folder_is_made_only_if_new()
    {
        var tree = new EncryptedTree(_code);
        tree.Items["a small one.txt"] = "whole"u8.ToArray();
        tree.Items["large.bin"] = EncryptionVectors.Pattern(40 * 1024 * 1024);
        var download = _folder.Combine("Private");
        await tree.WriteFolderAsync(download);
        var output = _folder.Combine("opened");

        // Stopped (Ctrl+C) as soon as the large file has begun to be written. Watched for from a thread of its own, so
        // that a busy machine does not get round to stopping it only when the file is done; and if it still was done
        // first, tried again: what is being shown needs a file caught half-way.
        var stopped = false;
        for (var attempt = 0; attempt < 10 && !stopped; attempt++)
        {
            output = _folder.Combine($"opened {attempt}");
            using var stop = new CancellationTokenSource();
            var folder = output;
            var watching = new Thread(() =>
            {
                while (!stop.IsCancellationRequested && !(Directory.Exists(folder) && Directory.EnumerateFiles(folder, ".dadrive-partial-*").Any()))
                {
                    Thread.SpinWait(200);
                }

                stop.Cancel();
            });
            watching.Start();
            try
            {
                await FolderRecovery.OpenAsync(download, output, _code, null, stop.Token);
            }
            catch (OperationCanceledException)
            {
                stopped = true;
            }

            await stop.CancelAsync();
            watching.Join();

            // Stopped or not: nothing under a name it does not have whole, and nothing left half-written under any name.
            Assert.All(Directory.EnumerateFiles(output), path => Assert.Contains(Path.GetFileName(path), new[] { "a small one.txt", "large.bin" }));
            if (File.Exists(Path.Combine(output, "large.bin")))
            {
                Assert.Equal(tree.Items["large.bin"]!.Length, new FileInfo(Path.Combine(output, "large.bin")).Length);
            }
        }

        Assert.True(stopped, "never caught part-way in ten tries");
        Assert.False(File.Exists(Path.Combine(output, "large.bin")));

        // The folder it would write to must be new, and the folder that is to hold it must be there.
        Assert.Contains("already there", (await Assert.ThrowsAsync<FolderRecoveryException>(() => FolderRecovery.OpenAsync(download, output, _code, null, Ct))).Message, StringComparison.Ordinal);
        Assert.Contains("does not exist", (await Assert.ThrowsAsync<FolderRecoveryException>(() => FolderRecovery.OpenAsync(download, _folder.Combine("absent", "opened"), _code, null, Ct))).Message, StringComparison.Ordinal);
        foreach (var nowhere in new[] { string.Empty, " " })
        {
            await Assert.ThrowsAsync<FolderRecoveryException>(() => FolderRecovery.OpenAsync(download, nowhere, _code, null, Ct));
            await Assert.ThrowsAsync<FolderRecoveryException>(() => FolderRecovery.OpenAsync(nowhere, _folder.Combine("no"), _code, null, Ct));
        }
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_header_file_put_elsewhere_in_the_download_does_not_stand_in_the_way_of_the_real_folder()
    {
        // Review finding F10: the header-named file nearest the top was taken for the folder's, and where it lay for
        // the folder's top, so one file of that name put above the real folder made every item fail to open. The user is
        // told not to unpack the zip, so could not take it out.
        Assert.SkipUnless(ReferenceScriptTests.HasPython, "Needs python3 with the cryptography package");
        var script = _folder.Combine("dadrive-decrypt.py");
        await File.WriteAllTextAsync(script, EncryptionVectors.Text("tools/dadrive-decrypt.py"), Ct);
        var tree = Tree();
        var sheet = FolderHeader.FromText(FolderHeader.ToText(tree.Header));
        var other = new EncryptedTree(DADriveCode.New());

        async Task<string> WithAsync(string name, params (string Path, byte[] Content)[] added)
        {
            var zip = _folder.Combine(name + ".zip");
            await tree.WriteZipAsync(zip, top: "Backup/Private");
            await using var file = new FileStream(zip, FileMode.Open, FileAccess.ReadWrite);
            using var archive = new ZipArchive(file, ZipArchiveMode.Update);
            foreach (var (path, content) in added)
            {
                await AddAsync(archive, path, content);
            }

            return zip;
        }

        var decoys = new (string Name, (string Path, byte[] Content)[] Added)[]
        {
            // Above the folder: garbage of a header's size, a header of another code, and a copy of the real one.
            ("garbage above", [(FolderHeader.FileName, new byte[FolderHeader.Size])]),
            ("another code's above", [("Backup/" + FolderHeader.FileName, other.Header)]),
            ("a copy of the real one above", [(FolderHeader.FileName, tree.Header)]),
            ("several", [(FolderHeader.FileName, new byte[3]), ("Backup/" + FolderHeader.FileName, other.Header), ("Elsewhere/" + FolderHeader.FileName, tree.Header)]),
        };
        foreach (var (name, added) in decoys)
        {
            var zip = await WithAsync(name, added);

            // With the download's own header, and with the one from the recovery sheet: the folder opens whole. The
            // files put in the way are said to be outside it.
            foreach (var (how, header) in new (string, byte[]?)[] { ("own", null), ("sheet", sheet) })
            {
                var output = _folder.Combine($"{name}, {how}");
                var result = await FolderRecovery.OpenAsync(zip, output, _code, header, Ct);
                Assert.Equal(tree.Items.Values.Count(content => content is not null), result.Files);
                ReferenceScriptTests.AssertSame(tree, output);
                Assert.Equal(added.Select(a => a.Path).Order(StringComparer.Ordinal), result.NotOpened.Select(i => i.Name).Order(StringComparer.Ordinal));
                Assert.All(result.NotOpened, item => Assert.Contains("outside the encrypted folder", item.Why, StringComparison.Ordinal));
            }

            // And the script makes the same of it.
            var theirs = _folder.Combine($"{name}, script");
            Assert.Equal(2, ReferenceScriptTests.Run("python3", ["-I", script, zip, theirs], _code.ToString(), out var said, out var problems));
            ReferenceScriptTests.AssertSame(tree, theirs);
            Assert.Contains($"{added.Length} item(s) were not opened", problems, StringComparison.Ordinal);
            Assert.Contains(FolderRecovery.WhatOpenedMeans, said, StringComparison.Ordinal);
        }

        // No header in the download that this code opens: said, with nothing written, by both.
        var none = _folder.Combine("none.zip");
        tree.WithHeader = false;
        await tree.WriteZipAsync(none);
        await using (var file = new FileStream(none, FileMode.Open, FileAccess.ReadWrite))
        {
            using var archive = new ZipArchive(file, ZipArchiveMode.Update);
            await AddAsync(archive, FolderHeader.FileName, other.Header);
            await AddAsync(archive, "Private/" + FolderHeader.FileName, new byte[FolderHeader.Size]);
        }

        var refused = await Assert.ThrowsAsync<FolderRecoveryException>(() => FolderRecovery.OpenAsync(none, _folder.Combine("no"), _code, null, Ct));
        Assert.StartsWith($"The download holds 2 files called {FolderHeader.FileName}, and this code opens none of them.", refused.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_folder.Combine("no")));
        Assert.NotEqual(0, ReferenceScriptTests.Run("python3", ["-I", script, none, _folder.Combine("no either")], _code.ToString(), out _, out var why));
        Assert.Contains($"The download holds 2 files called {FolderHeader.FileName}, and this code opens none of them.", why, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_folder.Combine("no either")));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_download_made_to_cost_more_than_it_is_worth_is_stopped_unless_the_limits_are_lifted()
    {
        Assert.SkipUnless(ReferenceScriptTests.HasPython, "Needs python3 with the cryptography package");
        var script = _folder.Combine("dadrive-decrypt.py");
        await File.WriteAllTextAsync(script, EncryptionVectors.Text("tools/dadrive-decrypt.py"), Ct);

        // Forty genuine files of 100,000 bytes each, to try the limits on.
        var tree = new EncryptedTree(_code);
        for (var i = 0; i < 40; i++)
        {
            tree.Items[$"copy {i:00}.bin"] = EncryptionVectors.Pattern(100_000);
        }

        var zip = _folder.Combine("many.zip");
        await tree.WriteZipAsync(zip);

        // More items than the download is let list: nothing is opened.
        var tooMany = await Assert.ThrowsAsync<FolderRecoveryException>(() => FolderRecovery.OpenAsync(zip, _folder.Combine("too many"), _code, null, Ct, new RecoveryLimits(MostItems: 10)));
        Assert.Contains("lists more than 10 files and folders", tooMany.Message, StringComparison.Ordinal);
        Assert.Contains("--no-limits", tooMany.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_folder.Combine("too many")));

        // More bytes than it is let write: what fits is written whole, the first that does not is said with the way
        // out, and nothing after it is written.
        var capped = await FolderRecovery.OpenAsync(zip, _folder.Combine("capped"), _code, null, Ct, new RecoveryLimits(MostBytes: 1_000_000));
        Assert.Equal(9, capped.Files);
        Assert.Equal(9, Directory.GetFiles(_folder.Combine("capped")).Length);
        Assert.Contains("--no-limits", Assert.Single(capped.NotOpened).Why, StringComparison.Ordinal);

        // As it is, the download is no larger than itself: all of it opens under the usual limits, and with none.
        Assert.Equal(40, (await FolderRecovery.OpenAsync(zip, _folder.Combine("usual"), _code, null, Ct)).Files);
        Assert.Equal(40, (await FolderRecovery.OpenAsync(zip, _folder.Combine("none"), _code, null, Ct, RecoveryLimits.None)).Files);

        // A zip that says its files add up to more than it takes itself (entries that deflate: no content of DA
        // Drive's does): stopped by the command and by the script alike, and opened in full by neither.
        var bomb = _folder.Combine("bomb.zip");
        await using (var file = File.Create(bomb))
        {
            using var archive = new ZipArchive(file, ZipArchiveMode.Create);
            await using (var header = archive.CreateEntry("Private/" + FolderHeader.FileName, CompressionLevel.NoCompression).Open())
            {
                await header.WriteAsync(tree.Header, Ct);
            }

            for (var i = 0; i < 30; i++)
            {
                await using var entry = archive.CreateEntry("Private/" + tree.Encrypt($"big {i:00}.bin"), CompressionLevel.SmallestSize).Open();
                await entry.WriteAsync(new byte[8 * 1024 * 1024], Ct);
            }
        }

        Assert.True(new FileInfo(bomb).Length < 1_000_000);
        var stopped = await FolderRecovery.OpenAsync(bomb, _folder.Combine("bomb"), _code, null, Ct);
        Assert.Equal(0, stopped.Files);
        Assert.Contains("says it holds more than it can", Assert.Single(stopped.NotOpened).Why, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(_folder.Combine("bomb")));
        Assert.Equal(2, ReferenceScriptTests.Run("python3", ["-I", script, bomb, _folder.Combine("bomb by the script")], _code.ToString(), out _, out var problems));
        Assert.Contains("1 item(s) were not opened", problems, StringComparison.Ordinal);
        Assert.Contains("says it holds more than it can", problems, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFileSystemEntries(_folder.Combine("bomb by the script")));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task The_script_and_the_command_make_the_same_of_a_download_benign_or_not()
    {
        Assert.SkipUnless(ReferenceScriptTests.HasPython, "Needs python3 with the cryptography package");
        var script = _folder.Combine("dadrive-decrypt.py");
        await File.WriteAllTextAsync(script, EncryptionVectors.Text("tools/dadrive-decrypt.py"), Ct);

        // As it should be: file for file the same.
        var tree = Tree();
        var zip = _folder.Combine("Private.zip");
        await tree.WriteZipAsync(zip);
        Assert.Equal(0, ReferenceScriptTests.Run("python3", ["-I", script, zip, _folder.Combine("by the script")], _code.ToString(), out _, out _));
        ReferenceScriptTests.AssertSame(tree, _folder.Combine("by the script"));

        // And as someone with the Drive but no key can make it: both leave out the same items, and write the same files.
        var hostile = new EncryptedTree(_code);
        hostile.Items["kept.txt"] = "kept"u8.ToArray();
        hostile.Items["Papers"] = null;
        hostile.Items["Papers/will.txt"] = "to my heirs"u8.ToArray();
        hostile.Foreign["added on the web.txt"] = "in the clear"u8.ToArray();
        hostile.Foreign["../climbs out.txt"] = "x"u8.ToArray();
        hostile.Foreign[hostile.Encrypt("cut short.bin")] = (await hostile.EncryptAsync(EncryptionVectors.Pattern(3000)))[..^1];
        hostile.Foreign[hostile.Encrypt("kept.txt") + "/under a file.txt"] = await hostile.EncryptAsync("x"u8.ToArray());
        var hostileZip = _folder.Combine("hostile.zip");
        await hostile.WriteZipAsync(hostileZip);
        await using (var file = new FileStream(hostileZip, FileMode.Open, FileAccess.ReadWrite))
        {
            using var archive = new ZipArchive(file, ZipArchiveMode.Update);
            await AddAsync(archive, "Private/" + hostile.Encrypt("kept.txt"), await hostile.EncryptAsync("a second file of the same name"u8.ToArray()));
            await AddAsync(archive, "outside the folder.txt", "x"u8.ToArray());
        }

        var ours = await FolderRecovery.OpenAsync(hostileZip, _folder.Combine("ours"), _code, null, Ct);
        Assert.Equal(2, ReferenceScriptTests.Run("python3", ["-I", script, hostileZip, _folder.Combine("theirs")], _code.ToString(), out var said, out var problems));
        Assert.Contains($"{ours.Files} file(s) written", said, StringComparison.Ordinal);
        Assert.Contains($"{ours.NotOpened.Count} item(s) were not opened", problems, StringComparison.Ordinal);
        Assert.All(ours.NotOpened, item => Assert.Contains("  " + item.Name + ": ", problems, StringComparison.Ordinal));
        Assert.Equal(Listing(_folder.Combine("ours")), Listing(_folder.Combine("theirs")));
        ReferenceScriptTests.AssertSame(hostile, _folder.Combine("theirs"));

        // Unpacked, with a link and something that is no file put among the files: neither tool follows or opens them.
        var download = _folder.Combine("unpacked");
        var unpacked = new EncryptedTree(_code);
        unpacked.Items["kept.txt"] = "kept"u8.ToArray();
        await unpacked.WriteFolderAsync(download);
        var secret = _folder.Combine("outside.bin");
        await File.WriteAllBytesAsync(secret, await unpacked.EncryptAsync("read through a link"u8.ToArray()), Ct);
        File.CreateSymbolicLink(Path.Combine(download, unpacked.Encrypt("link.txt")), secret);
        Directory.CreateSymbolicLink(Path.Combine(download, unpacked.Encrypt("linked folder")), _folder.Path);
        var oursUnpacked = await FolderRecovery.OpenAsync(download, _folder.Combine("ours unpacked"), _code, null, Ct);
        Assert.Equal(2, ReferenceScriptTests.Run("python3", ["-I", script, download, _folder.Combine("theirs unpacked")], _code.ToString(), out _, out problems));
        Assert.Equal(["link.txt", "linked folder"], oursUnpacked.NotOpened.Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.All(oursUnpacked.NotOpened, item => Assert.Contains("  " + item.Name + ": ", problems, StringComparison.Ordinal));
        Assert.Equal(Listing(_folder.Combine("ours unpacked")), Listing(_folder.Combine("theirs unpacked")));

        // A header from the sheet that is not one is said in words by the script too, with nothing written.
        Assert.NotEqual(0, ReferenceScriptTests.Run("python3", ["-I", script, zip, _folder.Combine("bad header"), "--header", "not a header"], _code.ToString(), out _, out problems));
        Assert.Contains("not a header from a recovery sheet", problems, StringComparison.Ordinal);
        Assert.DoesNotContain("Traceback", problems, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_folder.Combine("bad header")));

        static string[] Listing(string folder) =>
            [.. Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(folder, path)).Order(StringComparer.Ordinal)];
    }

    private static async Task AddAsync(ZipArchive archive, string name, byte[] content)
    {
        await using var entry = archive.CreateEntry(name, CompressionLevel.NoCompression).Open();
        await entry.WriteAsync(content, Ct);
    }

    /// <summary>Names of every length and script, content of every size, folders nested and empty.</summary>
    /// <summary>
    /// Sync-failure review of 6 December, item 70: opened onto a disk that does not tell names apart by case (a vfat or
    /// exFAT stick), "Photos" and "photos" were one folder, and what was in both went into it. Here a tmpfs that folds
    /// case stands for the stick: it needs a user namespace to be mounted (unshare -rm), and says it was skipped
    /// elsewhere.
    /// </summary>
    [Fact]
    public async Task Two_folders_whose_names_differ_only_in_case_are_not_put_into_one_on_a_disk_that_cannot_tell_them_apart()
    {
        var stick = Directory.CreateDirectory(_folder.Combine("stick")).FullName;
        Assert.SkipUnless(Run("mount", "-t", "tmpfs", "-o", "casefold", "tmpfs", stick), "A tmpfs that folds case could not be mounted here: run inside a user namespace (unshare -rm).");
        try
        {
            var folding = Directory.CreateDirectory(Path.Combine(stick, "folding")).FullName;
            Assert.True(Run("chattr", "+F", folding));
            var tree = new EncryptedTree(_code);
            tree.Items["Photos"] = null;
            tree.Items["Photos/one.jpg"] = "one"u8.ToArray();
            tree.Items["photos"] = null;
            tree.Items["photos/two.jpg"] = "two"u8.ToArray();
            var zip = _folder.Combine("Private.zip");
            await tree.WriteZipAsync(zip);

            var result = await FolderRecovery.OpenAsync(zip, Path.Combine(folding, "opened"), _code, header: null, Ct);

            // One of the two is opened; the other, and what is in it, is said and not put into the first.
            Assert.Equal(1, result.Folders);
            Assert.Equal(1, result.Files);
            var opened = Assert.Single(Directory.GetDirectories(Path.Combine(folding, "opened")));
            Assert.Single(Directory.GetFiles(opened));
            Assert.Contains(result.NotOpened, item => item.Why.Contains("upper and lower case", StringComparison.Ordinal));

            // The script does the same (public beta review of 7 December: it put both into one).
            if (ReferenceScriptTests.HasPython)
            {
                var script = _folder.Combine("dadrive-decrypt.py");
                await File.WriteAllTextAsync(script, EncryptionVectors.Text("tools/dadrive-decrypt.py"), Ct);
                Assert.Equal(2, ReferenceScriptTests.Run("python3", ["-I", script, zip, Path.Combine(folding, "by the script")], _code.ToString(), out _, out var problems));
                var theirs = Assert.Single(Directory.GetDirectories(Path.Combine(folding, "by the script")));
                Assert.Single(Directory.GetFiles(theirs));
                Assert.Contains("upper and lower case", problems, StringComparison.Ordinal);
            }
        }
        finally
        {
            Run("umount", "-l", stick);
        }
    }

    /// <summary>
    /// Second check of the public beta review, 7 December: the script put each opened file in place with a rename that
    /// replaces, so a file another program saved under that name in the output folder meanwhile was lost. It now never
    /// replaces: such a file stays, and the item is said as not opened.
    /// </summary>
    [Fact]
    public async Task The_script_never_puts_an_opened_file_in_place_of_one_made_there_meanwhile()
    {
        Assert.SkipUnless(ReferenceScriptTests.HasPython, "Needs python3 with the cryptography package");
        var script = _folder.Combine("dadrive-decrypt.py");
        await File.WriteAllTextAsync(script, EncryptionVectors.Text("tools/dadrive-decrypt.py"), Ct);
        var partial = _folder.Combine(".dadrive-partial-1");
        var target = _folder.Combine("report.pdf");
        await File.WriteAllTextAsync(partial, "opened", Ct);
        await File.WriteAllTextAsync(target, "saved by another program", Ct);

        // The script's own step, called as the script calls it.
        const string Call = """
            import importlib.util, sys
            spec = importlib.util.spec_from_file_location("decrypt", sys.argv[1])
            module = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(module)
            try:
                module.move_into_place(sys.argv[2], sys.argv[3])
            except module.NotOpened as problem:
                sys.exit("refused: " + str(problem))
            """;
        Assert.Equal(1, ReferenceScriptTests.Run("python3", ["-I", "-c", Call, script, partial, target], null, out _, out var problems));

        Assert.Contains("refused: something else made a file of that name", problems, StringComparison.Ordinal);
        Assert.Equal("saved by another program", await File.ReadAllTextAsync(target, Ct));

        // With the name free, it is put in place.
        File.Delete(target);
        Assert.Equal(0, ReferenceScriptTests.Run("python3", ["-I", "-c", Call, script, partial, target], null, out _, out _));
        Assert.Equal("opened", await File.ReadAllTextAsync(target, Ct));
        Assert.False(File.Exists(partial));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_zip_whose_list_of_entries_is_too_large_is_refused_before_the_list_is_read()
    {
        // Found by the review of rc.12: both readers read a zip's whole list of entries into memory, and only then
        // counted them; one made to list millions used up the memory first. The size the zip gives its list at its end
        // is held to first. Here the list itself is damaged, as only a reader that reads it would find.
        var tree = Tree();
        var zip = _folder.Combine("listed.zip");
        await tree.WriteZipAsync(zip);
        var bytes = await File.ReadAllBytesAsync(zip, Ct);
        var end = bytes.AsSpan().LastIndexOf("PK\u0005\u0006"u8);
        var listAt = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(end + 16));
        bytes.AsSpan(listAt, 4).Fill(0xEE);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(end + 12), 300u * 1024 * 1024);
        await File.WriteAllBytesAsync(zip, bytes, Ct);

        var refused = await Assert.ThrowsAsync<FolderRecoveryException>(() => FolderRecovery.OpenAsync(zip, _folder.Combine("no"), _code, null, Ct));
        Assert.Contains("lists more than", refused.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_folder.Combine("no")));

        if (ReferenceScriptTests.HasPython)
        {
            var script = _folder.Combine("dadrive-decrypt.py");
            await File.WriteAllTextAsync(script, EncryptionVectors.Text("tools/dadrive-decrypt.py"), Ct);
            Assert.NotEqual(0, ReferenceScriptTests.Run("python3", ["-I", script, zip, _folder.Combine("no by the script")], _code.ToString(), out _, out var said));
            Assert.Contains("lists more than", said, StringComparison.Ordinal);
            Assert.False(Directory.Exists(_folder.Combine("no by the script")));
        }
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task A_named_pipe_in_an_unpacked_download_is_said_and_never_waited_on()
    {
        // Found by the review of rc.12: the command took anything not a folder or a link for a file, and opening a
        // named pipe for reading waits for a writer, for ever. The header and one of the files are pipes here.
        Assert.SkipUnless(File.Exists("/usr/bin/mkfifo"), "Needs mkfifo");
        var tree = new EncryptedTree(_code);
        tree.Items["kept.txt"] = "kept"u8.ToArray();
        tree.Items["piped.txt"] = "replaced by a pipe"u8.ToArray();
        var download = _folder.Combine("Private");
        await tree.WriteFolderAsync(download);
        foreach (var name in new[] { FolderHeader.FileName, tree.Encrypt("piped.txt") })
        {
            File.Delete(Path.Combine(download, name));
            Assert.True(Run("/usr/bin/mkfifo", Path.Combine(download, name)));
        }

        // No header to be had but the pipe: said, at once.
        var noHeader = await Assert.ThrowsAsync<FolderRecoveryException>(() => FolderRecovery.OpenAsync(download, _folder.Combine("no"), _code, null, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Contains(FolderHeader.FileName, noHeader.Message, StringComparison.Ordinal);

        // With the header from the recovery sheet: the pipe is one item not opened, and the file beside it is.
        var result = await FolderRecovery.OpenAsync(download, _folder.Combine("opened"), _code, tree.Header, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(1, result.Files);
        Assert.Equal("kept", await File.ReadAllTextAsync(_folder.Combine("opened", "kept.txt"), Ct));
        Assert.Equal("piped.txt", Assert.Single(result.NotOpened).Name);
    }

    private static bool Run(string program, params string[] arguments)
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo(program) { RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            using var process = System.Diagnostics.Process.Start(start)!;
            if (!process.WaitForExit(TimeSpan.FromSeconds(10)))
            {
                process.Kill();

                return false;
            }

            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private EncryptedTree Tree()
    {
        var tree = new EncryptedTree(_code);
        tree.Items["Notes"] = null;
        tree.Items["Notes/todo.txt"] = "buy milk"u8.ToArray();
        tree.Items["Notes/empty.bin"] = [];
        tree.Items["Notes/Empty folder"] = null;
        tree.Items["Notes/Deeper"] = null;
        tree.Items["Notes/Deeper/Still deeper"] = null;
        tree.Items["Notes/Deeper/Still deeper/leaf.txt"] = "leaf"u8.ToArray();
        tree.Items["Фото"] = null;
        tree.Items["Фото/отпуск 🙂.jpg"] = EncryptionVectors.Pattern(70_000);
        tree.Items["big.bin"] = EncryptionVectors.Pattern(ContentFormat.FirstPlainSegmentSize + ContentFormat.PlainSegmentSize + 77);
        tree.Items[new string('长', 80) + ".txt"] = "a name in the denser form"u8.ToArray();
        tree.Items[new string('n', 175)] = "the longest name in base64url"u8.ToArray();
        tree.Items[new string('m', 255)] = "the longest name there is"u8.ToArray();

        return tree;
    }
}
