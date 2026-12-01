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

        // What the independent script makes of the same zip is the same, file for file.
        if (ReferenceScriptTests.HasPython)
        {
            var script = _folder.Combine("dadrive-decrypt.py");
            await File.WriteAllTextAsync(script, EncryptionVectors.Text("tools/dadrive-decrypt.py"), Ct);
            Assert.Equal(0, ReferenceScriptTests.Run("python3", ["-I", script, zip, _folder.Combine("by the script")], _code.ToString(), out _, out _));
            ReferenceScriptTests.AssertSame(tree, _folder.Combine("by the script"));
        }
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

    /// <summary>Names of every length and script, content of every size, folders nested and empty.</summary>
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
