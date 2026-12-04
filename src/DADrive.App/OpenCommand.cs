// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App;

/// <summary>
/// <c>dadrive open &lt;file&gt;</c>: opens the Proton Doc or Sheet that a placeholder file in a sync folder stands for,
/// in the browser. It is what the desktop runs when such a file is double-clicked (the file type is registered from
/// Settings). The running sync service is asked which document the file is; the file itself is not read, so a file
/// with the same ending from anywhere else opens nothing.
/// </summary>
internal static class OpenCommand
{
    public const string Name = "open";

    /// <summary>The service asks the Drive, which is given a minute; a little more than that here.</summary>
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(75);

    public static int Run(string[] arguments) =>
        RunAsync(arguments, App.SocketPath(), Desktop.OpenPrivatelyAsync, message => SessionDesktop.NotifyAsync("DA Drive", message), Console.Error).GetAwaiter().GetResult();

    /// <param name="open">Opens an address in the browser.</param>
    /// <param name="say">Tells the user why nothing was opened: a double-click has no terminal to read it in.</param>
    internal static async Task<int> RunAsync(string[] arguments, string socketPath, Func<string, Task> open, Func<string, Task> say, TextWriter error)
    {
        if (arguments is not [{ Length: > 0 } given])
        {
            await error.WriteLineAsync("Usage: dadrive open <file>   (a Proton Doc or Sheet's file in one of your sync folders)").ConfigureAwait(false);

            return 2;
        }

        string? problem;
        try
        {
            // A file manager may hand over a file:// address in place of a path.
            var path = Uri.TryCreate(given, UriKind.Absolute, out var uri) && uri.IsFile ? uri.LocalPath : Path.GetFullPath(given);
            await using var service = await IpcClient.ConnectAsync(socketPath, TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            var address = await service.CallAsync<string>(Methods.DocumentAddressOfPath, new LocalPathRequest(path), AnswerLimit).ConfigureAwait(false);
            if (address is { Length: > 0 })
            {
                await open(address).ConfigureAwait(false);

                return 0;
            }

            problem = "DA Drive's sync service gave no address for it.";
        }
        catch (ServiceException ex)
        {
            problem = ex.Message;
        }
        catch (ServiceUnavailableException)
        {
            problem = "DA Drive is not running, so it cannot say which document this file stands for. Start DA Drive and open the file again.";
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            problem = "That is not a path DA Drive can use.";
        }

        await error.WriteLineAsync(problem).ConfigureAwait(false);
        await say(problem).ConfigureAwait(false);

        return 1;
    }
}
