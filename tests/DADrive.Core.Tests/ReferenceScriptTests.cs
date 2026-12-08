// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Text;
using DADrive.Encryption;
using DADrive.Sync.Linux.Tests;

namespace DADrive.Core.Tests;

/// <summary>
/// The Python script that opens an encrypted folder with nothing of DA Drive's (tools/dadrive-decrypt.py): written from
/// the format's description alone, on the <c>cryptography</c> package. That it opens what DA Drive encrypts shows two
/// things at once: a user's files are never readable by DA Drive only, and DA Drive's code does what the description says.
/// </summary>
/// <remarks>Skipped on a machine without Python 3 and that package.</remarks>
public sealed class ReferenceScriptTests : IDisposable
{
    private static readonly Lazy<bool> PythonThere = new(() =>
        Run("python3", ["-I", "-c", "from cryptography.hazmat.primitives.ciphers.aead import AESSIV, AESGCM"], null, out _, out _) == 0);

    /// <summary>Whether the script can stretch a passphrase here: Argon2id from the cryptography package, or the system's libargon2.</summary>
    private static readonly Lazy<bool> Argon2There = new(() => PythonThere.Value && Run("python3", ["-I", "-c", """
        import ctypes.util, sys
        try:
            from cryptography.hazmat.primitives.kdf.argon2 import Argon2id
            Argon2id(salt=bytes(16), length=32, iterations=1, lanes=1, memory_cost=8).derive(b"x")
        except Exception:
            sys.exit(0 if ctypes.util.find_library("argon2") else 1)
        """], null, out _, out _) == 0);

    /// <summary>Argon2id of "correct horse battery staple ünïcödé" with the salt 00 01 … 0f, as a folder's ID salts it.</summary>
    internal const string FolderVector = "79bd4a60c60f2352d1201298f16922917d635286b8fd60bec1c20f6f47f938c5";

    /// <summary>The same passphrase stretched for the account "user-1" (DADriveCode.RecordsSalt).</summary>
    internal const string RecordsVector = "ccbfa6f020d0a38a3e89ce7ae903697747b33c25fc3ff7734c36f23e1b7e9ee7";

    /// <summary>Whether this machine has Python 3 with the cryptography package, which the script needs.</summary>
    internal static bool HasPython => PythonThere.Value;

    private readonly TestFolder _folder = new();
    private readonly DADriveCode _code = DADriveCode.New();
    private readonly string _script;

    public ReferenceScriptTests()
    {
        _script = _folder.Combine("dadrive-decrypt.py");
        File.WriteAllText(_script, EncryptionVectors.Text("tools/dadrive-decrypt.py"));
    }

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void The_reader_disables_kernel_dumps_before_parsing_arguments_and_stops_if_refused()
    {
        Assert.SkipUnless(HasPython, "Needs python3 with the cryptography package");
        var check = """
            import ctypes, importlib.util, sys
            from unittest.mock import patch
            spec = importlib.util.spec_from_file_location("reader", sys.argv[1])
            reader = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(reader)
            with patch.object(reader.argparse.ArgumentParser, "parse_args", side_effect=KeyboardInterrupt):
                try:
                    reader.main()
                except KeyboardInterrupt:
                    assert ctypes.CDLL(None).prctl(3, 0, 0, 0, 0) == 0  # PR_GET_DUMPABLE
            with patch.object(reader, "_libc", object()):
                try:
                    reader.main()
                except SystemExit as error:
                    assert "Could not disable crash dumps" in str(error)
                else:
                    raise AssertionError("Reader continued after the kernel guard failed")
            """;
        Assert.Equal((0, string.Empty), (Run("python3", ["-I", "-c", check, _script], null, out _, out var errors), errors));
    }

    [Fact]
    public void The_script_stretches_a_passphrase_to_the_fixed_vectors()
    {
        Assert.SkipUnless(Argon2There.Value, "Needs python3 with Argon2id (the cryptography package, or libargon2)");
        var program = """
            import importlib.util, sys
            spec = importlib.util.spec_from_file_location("tool", sys.argv[1])
            tool = importlib.util.module_from_spec(spec); spec.loader.exec_module(tool)
            print(tool.passphrase_key(sys.argv[2], bytes(range(16))).hex())
            print(tool.passphrase_key(sys.argv[2], b"DA Drive passphrase records v3\0user-1").hex())
            """;
        Assert.True(Run("python3", ["-I", "-c", program, _script, "correct horse battery staple ünïcödé"], null, out var output, out var error) == 0, error);
        Assert.Equal([FolderVector, RecordsVector], output.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void The_script_opens_a_header_rc_11_wrote_from_a_passphrase_as_typed()
    {
        // DA Drive 1.0.0-rc.11's service could not normalize, and stretched a passphrase as typed. The script tries the
        // typed spelling after NFC, as DA Drive does.
        Assert.SkipUnless(Argon2There.Value, "Needs python3 with Argon2id (the cryptography package, or libargon2)");
        const string decomposed = "correct horse battery staple u\u0308ni\u0308co\u0308de\u0301";
        var key = FolderKey.New();
        var header = FolderHeader.Seal(DADriveCode.FromPassphrase(decomposed, account: null), key);
        var bound = header.Length - 12 - FolderKey.SecretSize - 16;
        using (var aes = new System.Security.Cryptography.AesGcm(Passphrase.Derive(decomposed, header.AsSpan(6, FolderKey.IdSize), TestContext.Current.CancellationToken), 16))
        {
            aes.Encrypt(header.AsSpan(bound, 12), key.Secret, header.AsSpan(bound + 12, FolderKey.SecretSize), header.AsSpan(header.Length - 16), header.AsSpan(0, bound));
        }

        var file = _folder.Combine("rc11-header");
        File.WriteAllBytes(file, header);
        var program = """
            import importlib.util, sys
            spec = importlib.util.spec_from_file_location("tool", sys.argv[1])
            tool = importlib.util.module_from_spec(spec); spec.loader.exec_module(tool)
            print(tool.open_header(sys.argv[2], open(sys.argv[3], "rb").read())[0].hex())
            """;
        Assert.True(Run("python3", ["-I", "-c", program, _script, decomposed, file], null, out var output, out var error) == 0, error);
        Assert.Equal(Convert.ToHexStringLower(key.Secret), output.Trim());
    }

    [Fact]
    public async Task The_independent_reader_opens_a_version_two_header_with_Argon2id()
    {
        Assert.SkipUnless(Argon2There.Value, "Needs python3 with Argon2id (the cryptography package, or libargon2)");
        const string text = "Café 苔虹 random 2G9SpT8Q 🌿";
        var tree = new EncryptedTree(DADriveCode.FromPassphrase(text, account: null));
        tree.Items["letter.txt"] = "paper"u8.ToArray();
        var zip = _folder.Combine("Private.zip");
        await tree.WriteZipAsync(zip);
        var output = _folder.Combine("opened");
        var decomposed = text.Normalize(NormalizationForm.FormD);
        Assert.NotEqual(text, decomposed);
        Assert.True(Run("python3", ["-I", _script, zip, output], decomposed, out _, out var error) == 0, error);
        AssertSame(tree, output);
    }

    [Fact]
    public async Task The_script_opens_the_zip_of_an_encrypted_folder_names_of_every_length_and_content_of_every_size()
    {
        Assert.SkipUnless(PythonThere.Value, "Needs python3 with the cryptography package");
        var tree = new EncryptedTree(_code);
        var longName = new string('长', 80) + ".txt";
        tree.Items["Notes"] = null;
        tree.Items["Notes/todo.txt"] = Encoding.UTF8.GetBytes("buy milk");
        tree.Items["Notes/empty.bin"] = [];
        tree.Items["Notes/Empty folder"] = null;
        tree.Items["Фото"] = null;
        tree.Items["Фото/отпуск 🙂.jpg"] = EncryptionVectors.Pattern(70_000);
        tree.Items["big.bin"] = EncryptionVectors.Pattern(ContentFormat.FirstPlainSegmentSize + ContentFormat.PlainSegmentSize + 77);
        tree.Items["exactly one segment.bin"] = EncryptionVectors.Pattern(ContentFormat.FirstPlainSegmentSize);
        tree.Items[longName] = Encoding.UTF8.GetBytes("a name in the denser form");
        tree.Items[new string('n', 175)] = Encoding.UTF8.GetBytes("the longest name in base64url");
        Assert.True(Encoding.UTF8.GetByteCount(tree.Encrypt(longName)) > 255, "longer than a file system holds: only the zip can carry it");

        var zip = _folder.Combine("Private.zip");
        await tree.WriteZipAsync(zip);
        var output = _folder.Combine("opened");

        Assert.Equal((0, string.Empty), (Run("python3", ["-I", _script, zip, output], _code.ToString(), out var said, out var problems), problems));
        Assert.Contains($"{tree.Items.Values.Count(content => content is not null)} file(s) written", said, StringComparison.Ordinal);
        AssertSame(tree, output);

        // The header from a recovery sheet, for a download without it; the code typed loosely, as a person does.
        tree.WithHeader = false;
        var bare = _folder.Combine("no header.zip");
        await tree.WriteZipAsync(bare);
        Assert.NotEqual(0, Run("python3", ["-I", _script, bare, _folder.Combine("opened without")], _code.ToString(), out _, out problems));
        Assert.Contains("recovery sheet", problems, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_folder.Combine("opened without")));

        var sheet = FolderHeader.ToText(tree.Header);
        var typed = _code.ToString().ToLowerInvariant().Replace('-', ' ');
        Assert.Equal(0, Run("python3", ["-I", _script, bare, _folder.Combine("opened with the sheet"), "--header", sheet[..50] + "\n " + sheet[50..]], typed, out _, out _));
        AssertSame(tree, _folder.Combine("opened with the sheet"));
    }

    [Fact]
    [Trait("Attack", "Encrypted")]
    public async Task The_script_opens_a_folder_unpacked_and_leaves_out_what_was_not_made_for_it_or_was_changed()
    {
        Assert.SkipUnless(PythonThere.Value, "Needs python3 with the cryptography package");
        var tree = new EncryptedTree(_code);
        tree.Items["Papers"] = null;
        tree.Items["Papers/will.txt"] = Encoding.UTF8.GetBytes("to my heirs");
        tree.Items["Papers/deed.pdf"] = EncryptionVectors.Pattern(5000);
        tree.Items["kept.txt"] = Encoding.UTF8.GetBytes("kept");

        // Put there on the web, in the clear; and a file of the folder's cut short, and one from another folder.
        tree.Foreign["added on the web.txt"] = Encoding.UTF8.GetBytes("not encrypted");
        var cut = await tree.EncryptAsync(EncryptionVectors.Pattern(3000));
        tree.Foreign[tree.Encrypt("cut short.bin")] = cut[..^1];
        var other = new EncryptedTree(_code);
        tree.Foreign[tree.Encrypt("from another folder.bin")] = await other.EncryptAsync(Encoding.UTF8.GetBytes("another folder's"));
        tree.Foreign[other.Encrypt("another folder's name.txt")] = await tree.EncryptAsync(Encoding.UTF8.GetBytes("right key, wrong name"));

        var download = _folder.Combine("Private");
        await tree.WriteFolderAsync(download);
        var output = _folder.Combine("opened");

        Assert.Equal(2, Run("python3", ["-I", _script, download, output], _code.ToString(), out var said, out var problems));
        Assert.Contains("3 file(s) written", said, StringComparison.Ordinal);
        Assert.Contains("4 item(s) were not opened", problems, StringComparison.Ordinal);
        Assert.Contains("added on the web.txt", problems, StringComparison.Ordinal);
        Assert.Contains("cut short.bin", problems, StringComparison.Ordinal);
        AssertSame(tree, output);

        // Nothing of the four is in the output, half-written or otherwise.
        Assert.Equal(3, Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories).Count());

        // Another code opens nothing and writes nothing; nor does text that is no code.
        Assert.NotEqual(0, Run("python3", ["-I", _script, download, _folder.Combine("wrong")], DADriveCode.New().ToString(), out _, out problems));
        Assert.Contains("does not open this folder", problems, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_folder.Combine("wrong")));
        Assert.NotEqual(0, Run("python3", ["-I", _script, download, _folder.Combine("wrong")], "not a code", out _, out problems));
        Assert.Contains("not a DA Drive code", problems, StringComparison.Ordinal);

        // An output folder that is already there is never written into.
        Assert.NotEqual(0, Run("python3", ["-I", _script, download, output], _code.ToString(), out _, out problems));
        Assert.Contains("already there", problems, StringComparison.Ordinal);
    }

    /// <summary>The plain tree in <paramref name="output"/> is exactly the tree's items.</summary>
    internal static void AssertSame(EncryptedTree tree, string output)
    {
        foreach (var (path, content) in tree.Items)
        {
            var target = Path.Combine(output, path);
            if (content is null)
            {
                Assert.True(Directory.Exists(target), $"no folder {path}");
            }
            else
            {
                Assert.True(File.Exists(target), $"no file {path}");
                Assert.True(content.AsSpan().SequenceEqual(File.ReadAllBytes(target)), $"{path} differs");
            }
        }

        var expected = tree.Items.Keys.Order(StringComparer.Ordinal);
        var found = Directory.EnumerateFileSystemEntries(output, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(output, p)).Order(StringComparer.Ordinal);
        Assert.Equal(expected, found);
    }

    /// <summary>Runs a program with a limit, the code on its standard input (never on its command line).</summary>
    internal static int Run(string program, string[] arguments, string? input, out string output, out string errors)
    {
        output = string.Empty;
        errors = string.Empty;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(program, arguments)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            })!;
            var reading = process.StandardOutput.ReadToEndAsync();
            var readingErrors = process.StandardError.ReadToEndAsync();
            if (input is not null)
            {
                process.StandardInput.WriteLine(input);
            }

            process.StandardInput.Close();
            if (!process.WaitForExit(TimeSpan.FromSeconds(120)))
            {
                process.Kill(entireProcessTree: true);

                return -1;
            }

            output = reading.Wait(TimeSpan.FromSeconds(10)) ? reading.Result : string.Empty;
            errors = readingErrors.Wait(TimeSpan.FromSeconds(10)) ? readingErrors.Result.Trim() : string.Empty;

            return process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // No such program on this machine.
            return -1;
        }
    }
}
