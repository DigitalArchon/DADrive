// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App;

/// <summary>
/// <c>dadrive state &lt;path&gt;</c>: says what DA Drive knows of an item of a sync folder (synced, syncing, waiting for
/// your answer, not synced, a problem) and why, where there is a reason; the same as a file manager's mark says. With
/// <c>--notify</c> it is said in a desktop notification too: that is what a file manager's "Why is it marked so?" runs,
/// which has no terminal. It asks the running sync service, and gives up after a few seconds.
/// </summary>
internal static class StateCommand
{
    public const string Name = "state";

    public const string Notify = "--notify";

    public const string Usage = "Usage: dadrive state [--notify] <path>   (a file or folder in one of your sync folders)";

    /// <summary>The service answers within a second and a half with what it knows by then.</summary>
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(5);

    public static int Run(string[] arguments) =>
        RunAsync(arguments, App.SocketPath(), SessionDesktop.NotifyAsync, Console.Out, Console.Error).GetAwaiter().GetResult();

    /// <param name="notify">Shows a desktop notification: a title and a message.</param>
    /// <param name="answerLimit">How long the service is given to answer; a test gives less.</param>
    /// <returns>0 when the service said what the item is; 3 when it had nothing to say; 1 when it could not be asked; 2 for a wrong command.</returns>
    internal static async Task<int> RunAsync(string[] arguments, string socketPath, Func<string, string, Task> notify, TextWriter output, TextWriter error, TimeSpan? answerLimit = null)
    {
        var notifying = arguments.Contains(Notify, StringComparer.Ordinal);
        if (arguments.Where(a => a != Notify).ToArray() is not [{ Length: > 0 } given])
        {
            await error.WriteLineAsync(Usage).ConfigureAwait(false);

            return 2;
        }

        string title = "DA Drive";
        string text;
        int code;
        try
        {
            // A file manager may hand over a file:// address in place of a path. Anything else is a path as it is: a
            // name with a percent sign in it is not an address to be decoded.
            var path = Path.TrimEndingDirectorySeparator(
                given.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(given, UriKind.Absolute, out var uri) && uri.IsFile
                    ? uri.LocalPath
                    : Path.GetFullPath(given));
            var name = Path.GetFileName(path);
            var folder = Path.GetDirectoryName(path);
            if (name.Length == 0 || folder is null)
            {
                throw new ArgumentException("No name", nameof(arguments));
            }

            title = name;
            IpcClient connection;
            try
            {
                connection = await IpcClient.ConnectAsync(socketPath, ConnectLimit, CancellationToken.None).ConfigureAwait(false);
            }
            catch (ServiceUnavailableException)
            {
                throw new NotRunningException();
            }

            await using var service = connection;

            // The item's folder, as a file manager asks it: the same answer its mark comes from.
            var states = await service.CallAsync<ItemStatesInfo>(Methods.ItemStates, new LocalPathRequest(folder), answerLimit ?? AnswerLimit).ConfigureAwait(false);
            if (states?.Items.TryGetValue(name, out var item) == true)
            {
                text = Describe(item);
                code = 0;
            }
            else
            {
                text = "DA Drive has nothing to say about it: it is not in a sync folder, its folder is paused or starting, or it has not been looked at yet.";
                code = 3;
            }
        }
        catch (ServiceException ex)
        {
            text = ex.Message;
            code = 1;
        }
        catch (NotRunningException)
        {
            text = "DA Drive is not running, so it cannot say. Start DA Drive and ask again.";
            code = 1;
        }
        catch (ServiceUnavailableException)
        {
            // It is running, and did not answer in time or went away meanwhile.
            text = "DA Drive did not answer in time. Try again in a moment.";
            code = 1;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            text = "That is not a path DA Drive can use.";
            code = 1;
        }

        await (code == 1 ? error : output).WriteLineAsync(text).ConfigureAwait(false);
        if (notifying)
        {
            await notify(title, text).ConfigureAwait(false);
        }

        return code;
    }

    /// <summary>
    /// What the service said of an item, in a sentence or two: its reason where it gave one, and in a folder with files on
    /// demand, where its content is. That was left out: a file on the Drive only was "the same here and on your Drive"
    /// (review of 16 December, A2).
    /// </summary>
    internal static string Describe(ItemStateInfo item)
    {
        var state = item.Why is { Length: > 0 } why
            ? why
            : item.State switch
            {
                ItemState.Synced when item.Availability is "away" => "Synced: it is on your Drive, and not downloaded to this computer.",
                ItemState.Synced => "Synced: it is the same here and on your Drive.",
                ItemState.Syncing => "Syncing: a change to it is on its way.",
                ItemState.Held => "Waiting for your answer: DA Drive holds it until you say. Open DA Drive to see.",
                ItemState.NotSynced => "Not synced.",
                _ => "A problem: it could not be synced. Open DA Drive to see.",
            };

        var where = (item.Availability, item.Keep) switch
        {
            ("away", true) => "Keep on this computer is chosen for it, and it is not here yet: it is downloaded as soon as it can be. Until then it opens only with a connection.",
            ("away", false) => "It is downloaded when a program opens it.",
            ("kept", _) => "It is kept on this computer, and opens without a connection.",
            ("here", _) => "It is downloaded; its space can be freed.",
            _ => null,
        };

        return where is null ? state : $"{state} {where}";
    }

    private sealed class NotRunningException : Exception;
}
