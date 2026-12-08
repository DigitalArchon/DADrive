// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using DADrive.Core.Tests;
using DADrive.Encryption;

namespace DADrive.App.Tests;

/// <summary>
/// <c>dadrive decrypt</c>, as typed in a terminal: the download and the output folder on the command line, the code
/// never. What it opens and refuses is <see cref="FolderRecovery"/>'s business, tested with it; this is the command.
/// </summary>
public sealed class DecryptCommandTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("dadrive-decrypt-").FullName;
    private readonly DADriveCode _code = DADriveCode.New();
    private readonly StringWriter _output = new();
    private readonly StringWriter _errors = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task The_code_is_the_first_line_of_standard_input_and_nothing_after_it_is_read()
    {
        Assert.Equal("code", await DecryptCommand.FirstLineAsync(new StringReader("code\r\nmore lines\n"), TestContext.Current.CancellationToken));
        Assert.Equal("a passphrase", await DecryptCommand.FirstLineAsync(new StringReader("a passphrase"), TestContext.Current.CancellationToken));
        var reader = new StringReader("first\nsecond");
        await DecryptCommand.FirstLineAsync(reader, TestContext.Current.CancellationToken);
        Assert.Equal("second", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
        // Up to 16,384 UTF-8 bytes, as the Python tool reads: counted in bytes, not in characters.
        Assert.Equal(16_384, (await DecryptCommand.FirstLineAsync(new StringReader(new string('x', 16_384)), TestContext.Current.CancellationToken)).Length);
        await Assert.ThrowsAsync<InvalidDataException>(() => DecryptCommand.FirstLineAsync(new StringReader(new string('x', 16_385)), TestContext.Current.CancellationToken));

        // The line's end is not counted, LF or CRLF, as the Python tool does not count it (review of rc.12).
        Assert.Equal(16_384, (await DecryptCommand.FirstLineAsync(new StringReader(new string('x', 16_384) + "\n"), TestContext.Current.CancellationToken)).Length);
        Assert.Equal(16_384, (await DecryptCommand.FirstLineAsync(new StringReader(new string('x', 16_384) + "\r\n"), TestContext.Current.CancellationToken)).Length);
        await Assert.ThrowsAsync<InvalidDataException>(() => DecryptCommand.FirstLineAsync(new StringReader(new string('x', 16_385) + "\r\n"), TestContext.Current.CancellationToken));
        Assert.Equal(5_461, (await DecryptCommand.FirstLineAsync(new StringReader(new string('é', 5_461)), TestContext.Current.CancellationToken)).Length);
        await Assert.ThrowsAsync<InvalidDataException>(() => DecryptCommand.FirstLineAsync(new StringReader(new string('é', 8_193)), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_decrypt_command_reads_the_passphrase_kind_from_the_header()
    {
        const string text = "Café 苔虹 random 2G9SpT8Q 🌿";
        var tree = new EncryptedTree(DADriveCode.FromPassphrase(text, account: null));
        tree.Items["note.txt"] = "page"u8.ToArray();
        var zip = Path.Combine(_folder, "Private.zip");
        await tree.WriteZipAsync(zip);
        var output = Path.Combine(_folder, "opened");
        var decomposed = text.Normalize(System.Text.NormalizationForm.FormD);
        Assert.NotEqual(text, decomposed);
        Assert.Equal(0, await RunAsync([zip, output], decomposed));
        Assert.Equal("page", await File.ReadAllTextAsync(Path.Combine(output, "note.txt"), Ct));
    }

    [Fact]
    public async Task The_code_comes_from_the_terminal_or_standard_input_and_the_folder_is_opened()
    {
        var tree = new EncryptedTree(_code);
        tree.Items["Papers"] = null;
        tree.Items["Papers/will.txt"] = "to my heirs"u8.ToArray();
        tree.Items[new string('长', 80) + ".txt"] = "a long name"u8.ToArray();
        var zip = Path.Combine(_folder, "Private.zip");
        await tree.WriteZipAsync(zip);

        // Standard input is not a terminal (a pipe, a file): the code is its first line.
        var piped = Path.Combine(_folder, "piped");
        Assert.Equal(0, await RunAsync([zip, piped], _code.ToString()));
        Assert.Equal("to my heirs", await File.ReadAllTextAsync(Path.Combine(piped, "Papers", "will.txt"), Ct));
        Assert.Contains("2 file(s) written", _output.ToString(), StringComparison.Ordinal);
        Assert.Empty(_errors.ToString());

        // On a terminal it is asked for, and what is typed is not put on the screen by the command.
        var asked = Path.Combine(_folder, "asked");
        var typed = _code.ToString().ToLowerInvariant().Replace('-', ' ');
        Assert.Equal(0, await DecryptCommand.RunAsync([zip, asked], TextReader.Null, _output, _errors, () => typed, Ct));
        Assert.True(File.Exists(Path.Combine(asked, new string('长', 80) + ".txt")));
        Assert.Contains("Your DA Drive code: ", _errors.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(typed, _output.ToString() + _errors, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_code.ToString(), _output.ToString() + _errors, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_header_can_come_from_the_recovery_sheet_as_text_or_as_a_file()
    {
        var tree = new EncryptedTree(_code) { WithHeader = false };
        tree.Items["kept.txt"] = "kept"u8.ToArray();
        var zip = Path.Combine(_folder, "Private.zip");
        await tree.WriteZipAsync(zip);
        var sheet = FolderHeader.ToText(tree.Header);

        Assert.Equal(1, await RunAsync([zip, Path.Combine(_folder, "none")], _code.ToString()));
        Assert.Contains("recovery sheet", _errors.ToString(), StringComparison.Ordinal);

        Assert.Equal(0, await RunAsync([zip, Path.Combine(_folder, "as text"), "--header", sheet], _code.ToString()));
        Assert.Equal("kept", await File.ReadAllTextAsync(Path.Combine(_folder, "as text", "kept.txt"), Ct));

        // A file: the sheet's text (a line break at its end and all), or the header file itself.
        await File.WriteAllTextAsync(Path.Combine(_folder, "sheet.txt"), sheet[..60] + "\n" + sheet[60..] + "\n", Ct);
        await File.WriteAllBytesAsync(Path.Combine(_folder, ".dadrive-encrypted"), tree.Header, Ct);
        Assert.Equal(0, await RunAsync(["--header-file", Path.Combine(_folder, "sheet.txt"), zip, Path.Combine(_folder, "from text file")], _code.ToString()));
        Assert.Equal(0, await RunAsync([zip, Path.Combine(_folder, "from header file"), "--header-file", Path.Combine(_folder, ".dadrive-encrypted")], _code.ToString()));
        Assert.True(File.Exists(Path.Combine(_folder, "from text file", "kept.txt")));
        Assert.True(File.Exists(Path.Combine(_folder, "from header file", "kept.txt")));

        Assert.Equal(1, await RunAsync([zip, Path.Combine(_folder, "bad"), "--header", "not a header"], _code.ToString()));
        Assert.Contains("not a header from a recovery sheet", _errors.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, await RunAsync([zip, Path.Combine(_folder, "bad"), "--header-file", zip], _code.ToString()));
        Assert.Contains("does not hold the header", _errors.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, await RunAsync([zip, Path.Combine(_folder, "bad"), "--header-file", Path.Combine(_folder, "absent")], _code.ToString()));
        Assert.False(Directory.Exists(Path.Combine(_folder, "bad")));
    }

    [Fact]
    public async Task What_goes_wrong_is_said_in_words_with_an_exit_code_to_match()
    {
        var tree = new EncryptedTree(_code);
        tree.Items["kept.txt"] = "kept"u8.ToArray();
        tree.Foreign["added on the web.txt"] = "in the clear"u8.ToArray();
        var zip = Path.Combine(_folder, "Private.zip");
        await tree.WriteZipAsync(zip);

        // Some items left out: said one by one, and the exit code says so to a script.
        Assert.Equal(2, await RunAsync([zip, Path.Combine(_folder, "some")], _code.ToString()));
        Assert.Contains("1 file(s) written", _output.ToString(), StringComparison.Ordinal);
        Assert.Contains("1 item(s) were not opened", _errors.ToString(), StringComparison.Ordinal);
        Assert.Contains("added on the web.txt: its name is not one DA Drive encrypted", _errors.ToString(), StringComparison.Ordinal);

        // No code, text that is none, another code: nothing is written.
        foreach (var (typed, said) in new[] { (string.Empty, "not a DA Drive code"), ("hunter2", "not a DA Drive code"), (DADriveCode.New().ToString(), "does not open this encrypted folder") })
        {
            Assert.Equal(1, await RunAsync([zip, Path.Combine(_folder, "none")], typed));
            Assert.Contains(said, _errors.ToString(), StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(_folder, "none")));
        }

        // The command line: two places, no more and no fewer, and only the options there are. The code is not one of them.
        foreach (var arguments in new string[][] { [], [zip], [zip, "a", "b"], [zip, "out", "--code", _code.ToString()], [zip, "out", "--header"], [zip, "out", "--header", "x", "--header-file", "y"] })
        {
            Assert.Equal(1, await RunAsync(arguments, _code.ToString()));
            Assert.Contains("dadrive decrypt DOWNLOAD OUTPUT", _errors.ToString(), StringComparison.Ordinal);
        }

        // A place that is no place: said in a line, after nothing was written, and never as a stack trace.
        foreach (var arguments in new string[][] { [zip, string.Empty], [string.Empty, Path.Combine(_folder, "none")], [zip, Path.Combine(_folder, "absent", "deeper")] })
        {
            Assert.Equal(1, await RunAsync(arguments, _code.ToString()));
            Assert.StartsWith("dadrive decrypt: ", _errors.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("   at ", _errors.ToString(), StringComparison.Ordinal);
        }

        Assert.Equal(0, await RunAsync(["--help"], string.Empty));
        Assert.Contains("never given on the command line", _output.ToString(), StringComparison.Ordinal);

        // Stopped with Ctrl+C: it ends, and says what state things are in.
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();
        _errors.GetStringBuilder().Clear();
        Assert.Equal(1, await DecryptCommand.RunAsync([zip, Path.Combine(_folder, "stopped")], new StringReader(_code.ToString()), _output, _errors, null, stopped.Token));
        Assert.Contains("stopped", _errors.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_program_itself_runs_the_command_without_a_window_or_the_sync_service()
    {
        var program = Program();
        Assert.SkipUnless(program is not null, "The app's program is not built where the tests can run it");

        var tree = new EncryptedTree(_code);
        tree.Items["kept.txt"] = "kept"u8.ToArray();
        var zip = Path.Combine(_folder, "Private.zip");
        await tree.WriteZipAsync(zip);
        var output = Path.Combine(_folder, "opened");

        var start = new ProcessStartInfo(program!, [DecryptCommand.Name, zip, output])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        // No display, no session bus, and folders of its own: it must need none of them, and start nothing.
        foreach (var name in new[] { "DISPLAY", "WAYLAND_DISPLAY", "DBUS_SESSION_BUS_ADDRESS" })
        {
            start.Environment.Remove(name);
        }

        start.Environment["XDG_RUNTIME_DIR"] = Path.Combine(_folder, "runtime");
        start.Environment["XDG_CONFIG_HOME"] = Path.Combine(_folder, "config");
        start.Environment["XDG_DATA_HOME"] = Path.Combine(_folder, "data");
        start.Environment["XDG_STATE_HOME"] = Path.Combine(_folder, "state");
        using var process = Process.Start(start)!;
        var said = process.StandardOutput.ReadToEndAsync(Ct);
        var problems = process.StandardError.ReadToEndAsync(Ct);
        await process.StandardInput.WriteLineAsync(_code.ToString());
        process.StandardInput.Close();
        if (!process.WaitForExit(TimeSpan.FromSeconds(60)))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("dadrive decrypt did not end");
        }

        Assert.Equal((0, string.Empty), (process.ExitCode, (await problems).Trim()));
        Assert.Contains("1 file(s) written", await said, StringComparison.Ordinal);
        Assert.Equal("kept", await File.ReadAllTextAsync(Path.Combine(output, "kept.txt"), Ct));

        // Nothing was started or kept for it: no service's folders, no socket.
        foreach (var made in new[] { "runtime", "config", "data", "state" })
        {
            Assert.False(Directory.Exists(Path.Combine(_folder, made)), $"{made} was made");
        }
    }

    [Fact]
    public async Task Ctrl_C_ends_the_program_within_seconds_whatever_it_is_waiting_for()
    {
        var program = Program();
        Assert.SkipUnless(program is not null, "The app's program is not built where the tests can run it");

        // Waiting for the code on a standard input that never gives a line: nothing there can be stopped in order.
        // Started as a terminal starts it, with Ctrl+C's signal not ignored. (A test run in the background of a script
        // is started with it ignored, and hands that on: the program would then not hear of a Ctrl+C sent before it
        // has set itself up to, however long that takes on a busy machine.)
        var start = new ProcessStartInfo("env", ["--default-signal=INT", program!, DecryptCommand.Name, Path.Combine(_folder, "absent.zip"), Path.Combine(_folder, "opened")])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var process = Process.Start(start)!;
        try
        {
            // Whenever it comes: before the program has set itself up (the signal then ends it, as it ends any program),
            // or after (it stops in order, or is ended regardless after five seconds).
            await Task.Delay(TimeSpan.FromSeconds(2), Ct);
            Assert.False(process.HasExited, "ended before it was asked to");

            var asked = Stopwatch.StartNew();
            using (var interrupt = Process.Start("kill", ["-INT", process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]))
            {
                Assert.True(interrupt.WaitForExit(TimeSpan.FromSeconds(10)));
            }

            // In order if it can, and regardless after five seconds; a second Ctrl+C is not needed.
            Assert.True(process.WaitForExit(TimeSpan.FromSeconds(20)), "still running 20 seconds after Ctrl+C");
            Assert.True(asked.Elapsed < TimeSpan.FromSeconds(15), $"took {asked.Elapsed}");
            Assert.NotEqual(0, process.ExitCode);
            Assert.False(Directory.Exists(Path.Combine(_folder, "opened")));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    /// <summary>
    /// The app's own program, as "dadrive decrypt" starts it: the one tests/run-all.sh built (DADRIVE_APP), or the one a
    /// plain build leaves beside the tests, when it is whole there. Null if neither is there.
    /// </summary>
    private static string? Program()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "dadrive");
        var program = Environment.GetEnvironmentVariable("DADRIVE_APP")
            ?? (File.Exists(beside) && File.Exists(beside + ".runtimeconfig.json") ? beside : null);

        return program is not null && File.Exists(program) ? program : null;
    }

    /// <summary>Runs the command as with standard input that is not a terminal, with fresh output to look at.</summary>
    private Task<int> RunAsync(string[] arguments, string input)
    {
        _output.GetStringBuilder().Clear();
        _errors.GetStringBuilder().Clear();

        return DecryptCommand.RunAsync(arguments, new StringReader(input), _output, _errors, null, Ct);
    }
}
