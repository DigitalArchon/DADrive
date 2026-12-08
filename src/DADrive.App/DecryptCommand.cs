// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using DADrive.Encryption;

namespace DADrive.App;

/// <summary>
/// <c>dadrive decrypt</c>: opens an encrypted folder downloaded from Proton Drive, with the DA Drive code and nothing
/// else: no sign-in, no sync service, no network. The way back to the user's files whatever becomes of the computers
/// that synced them (<see cref="FolderRecovery"/>).
/// </summary>
/// <remarks>
/// The code is asked for on the terminal, not shown; or read from standard input when that is not a terminal. It is
/// never taken from the command line, which other users of the computer can read.
/// </remarks>
internal static class DecryptCommand
{
    public const string Name = "decrypt";

    private const string Usage = """
        Opens a DA Drive encrypted folder downloaded from Proton Drive.

          dadrive decrypt DOWNLOAD OUTPUT [--header TEXT | --header-file FILE] [--no-limits]

          DOWNLOAD        the zip file Proton's web app gave, or a folder holding the encrypted folder
          OUTPUT          a folder that does not exist yet: the plain files are written there
          --header        the folder's header from your recovery sheet, if the download has
                          no ".dadrive-encrypted" file
          --header-file   a file holding that header (as text, or the ".dadrive-encrypted" file itself)
          --no-limits     for a download of more than a million items: by default one that lists
                          more, or that would open to more than its own size, is stopped, since a
                          download made to fill your disk looks like that

        Your DA Drive code is asked for here and not shown. It is never given on the command line.
        """;

    /// <summary>How long a first Ctrl+C is given to end the work in order before the program ends regardless.</summary>
    private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(5);

    /// <summary>Runs the command from the program's start, with the terminal.</summary>
    public static int Run(string[] arguments)
    {
        using var cancel = new CancellationTokenSource();
        var asking = false;
        Console.CancelKeyPress += (_, e) =>
        {
            // Ctrl+C always ends the program within seconds. While the code is being asked for, and on a second
            // Ctrl+C, at once. Otherwise the file being written is taken away again first, with a limit: work stuck
            // on a disk that does not answer cannot be ended in order, and is not waited for.
            if (asking || cancel.IsCancellationRequested)
            {
                return;
            }

            e.Cancel = true;
            cancel.Cancel();
            _ = Task.Delay(StopLimit).ContinueWith(_ => Environment.Exit(130), TaskScheduler.Default);
        };

        return RunAsync(arguments, Console.In, Console.Out, Console.Error, Console.IsInputRedirected ? null : Ask, cancel.Token).GetAwaiter().GetResult();

        string? Ask()
        {
            asking = true;
            try
            {
                return ReadHidden();
            }
            finally
            {
                asking = false;
            }
        }
    }

    /// <summary>
    /// The code from standard input: its first line, without the line's end (\n or \r\n), and no more than a code or
    /// passphrase can be. What follows is not read: a pipe that stays open does not keep the command waiting.
    /// </summary>
    internal static async Task<string> FirstLineAsync(TextReader input, CancellationToken cancellationToken)
    {
        var line = new StringBuilder();
        var bytes = 0;
        var one = new char[1];

        // One byte more than the limit is read, for a line that ends in a carriage return before its line feed: the line
        // end is not counted, as the Python tool does not count it (review of rc.12: at exactly the limit, a CRLF line
        // was refused here and taken there).
        while (bytes <= Passphrase.MostBytesRead + 1 && await input.ReadAsync(one, cancellationToken).ConfigureAwait(false) == 1 && one[0] != '\n')
        {
            line.Append(one[0]);

            // UTF-8 bytes, as the Python tool counts them: a unit of a pair counts two, a pair four.
            bytes += one[0] < 0x80 ? 1 : one[0] < 0x800 || char.IsSurrogate(one[0]) ? 2 : 3;
        }

        if (line.Length > 0 && line[^1] == '\r')
        {
            line.Length--;
            bytes--;
        }

        if (bytes > Passphrase.MostBytesRead) throw new InvalidDataException("The first line of standard input is longer than any code or passphrase.");
        return line.ToString();
    }

    /// <param name="askCode">Asks for the code on a terminal without showing it; null when standard input is not one (the code is then its first line).</param>
    /// <returns>0 when everything opened; 2 when some items were left out; 1 when nothing could be done.</returns>
    internal static async Task<int> RunAsync(string[] arguments, TextReader input, TextWriter output, TextWriter errors, Func<string?>? askCode, CancellationToken cancellationToken)
    {
        var places = new List<string>();
        string? headerText = null;
        string? headerFile = null;
        var limits = new RecoveryLimits();
        for (var i = 0; i < arguments.Length; i++)
        {
            switch (arguments[i])
            {
                case "--help" or "-h":
                    await output.WriteLineAsync(Usage).ConfigureAwait(false);

                    return 0;

                case "--header" when i + 1 < arguments.Length:
                    headerText = arguments[++i];
                    break;

                case "--header-file" when i + 1 < arguments.Length:
                    headerFile = arguments[++i];
                    break;

                case "--no-limits":
                    limits = RecoveryLimits.None;
                    break;

                case var option when option.StartsWith("--", StringComparison.Ordinal):
                    await errors.WriteLineAsync($"dadrive decrypt: {option} is not an option here.\n\n{Usage}").ConfigureAwait(false);

                    return 1;

                default:
                    places.Add(arguments[i]);
                    break;
            }
        }

        if (places.Count != 2 || (headerText is not null && headerFile is not null))
        {
            await errors.WriteLineAsync(Usage).ConfigureAwait(false);

            return 1;
        }

        try
        {
            var header = ReadHeader(headerText, headerFile);

            string? typed;
            if (askCode is not null)
            {
                await errors.WriteAsync("Your DA Drive code: ").ConfigureAwait(false);
                typed = askCode();
                await errors.WriteLineAsync().ConfigureAwait(false);
            }
            else
            {
                typed = await FirstLineAsync(input, cancellationToken).ConfigureAwait(false);
            }

            var result = await FolderRecovery.OpenTypedAsync(places[0], places[1], typed ?? string.Empty, header, cancellationToken, limits).ConfigureAwait(false);

            await output.WriteLineAsync($"{result.Files} file(s) written to {places[1]}.").ConfigureAwait(false);
            if (result.Files > 0)
            {
                // What "opened" proves, and what it does not: said every time, so that a clean run is not read as more.
                await output.WriteLineAsync(FolderRecovery.WhatOpenedMeans).ConfigureAwait(false);
            }

            if (result.NotOpened.Count == 0)
            {
                return 0;
            }

            await errors.WriteLineAsync($"{result.NotOpened.Count} item(s) were not opened:").ConfigureAwait(false);
            foreach (var item in result.NotOpened)
            {
                await errors.WriteLineAsync($"  {item.Name}: {item.Why}").ConfigureAwait(false);
            }

            return 2;
        }
        catch (FolderRecoveryException ex)
        {
            await errors.WriteLineAsync($"dadrive decrypt: {ex.Message}").ConfigureAwait(false);

            return 1;
        }
        catch (OperationCanceledException)
        {
            await errors.WriteLineAsync("dadrive decrypt: stopped. What was written so far is whole; the rest was not written.").ConfigureAwait(false);

            return 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException)
        {
            // Whatever a download or a path can be made to cause: said in a line, never as a stack trace.
            await errors.WriteLineAsync($"dadrive decrypt: {ex.Message}").ConfigureAwait(false);

            return 1;
        }
    }

    private static byte[]? ReadHeader(string? text, string? file)
    {
        if (text is not null)
        {
            return FolderHeader.FromText(text) ?? throw new FolderRecoveryException("That is not a header from a recovery sheet.");
        }

        if (file is null)
        {
            return null;
        }

        // Either form: the header file itself, or its text from the sheet. Neither is longer than a few hundred bytes.
        byte[] content;
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            content = new byte[1024];
            var read = stream.ReadAtLeast(content, content.Length, throwOnEndOfStream: false);
            content = content[..read];
        }

        return FolderHeader.IsHeader(content)
            ? content
            : FolderHeader.FromText(System.Text.Encoding.UTF8.GetString(content)) ?? throw new FolderRecoveryException($"{file} does not hold the header of an encrypted folder.");
    }

    /// <summary>Reads a line from the terminal without showing it.</summary>
    private static string? ReadHidden()
    {
        var typed = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            switch (key.Key)
            {
                case ConsoleKey.Enter:
                    return typed.ToString();

                case ConsoleKey.Backspace:
                    if (typed.Length > 0)
                    {
                        // A whole character: one beyond the first 65,536 is two UTF-16 units.
                        typed.Length -= typed.Length > 1 && char.IsLowSurrogate(typed[^1]) && char.IsHighSurrogate(typed[^2]) ? 2 : 1;
                    }

                    break;

                default:
                    if (!char.IsControl(key.KeyChar))
                    {
                        typed.Append(key.KeyChar);
                    }

                    break;
            }
        }
    }
}
