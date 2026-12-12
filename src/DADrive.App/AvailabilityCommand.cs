// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.App.Services;
using DADrive.Ipc;

namespace DADrive.App;

/// <summary>
/// <c>dadrive keep &lt;path&gt;…</c> and <c>dadrive free &lt;path&gt;…</c>: for items of a folder with files on demand,
/// "keep on this computer" (downloaded, and kept so: what arrives in a folder kept later too) and "free up space" (what
/// was downloaded let go of: listed still, downloaded again when opened). <c>dadrive auto &lt;path&gt;…</c> takes either
/// mark off. With <c>--notify</c>, a failure is said in a desktop notification: a file manager's menu runs it.
/// </summary>
internal static class AvailabilityCommand
{
    public const string Keep = "keep";

    public const string Free = "free";

    public const string Auto = "auto";

    public const string Notify = "--notify";

    public const string Usage = "Usage: dadrive keep|free|auto [--notify] <path>…   (items of a folder with files on demand)";

    private static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(5);

    /// <summary>Marking a large folder goes through everything in it: given time.</summary>
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromMinutes(3);

    public static bool Handles(string[] arguments) => arguments is [Keep or Free or Auto, ..];

    public static int Run(string[] arguments) =>
        RunAsync(arguments, App.SocketPath(), SessionDesktop.NotifyAsync, Console.Error).GetAwaiter().GetResult();

    /// <returns>0 when done; 1 when it could not be done; 2 for a wrong command.</returns>
    internal static async Task<int> RunAsync(string[] arguments, string socketPath, Func<string, string, Task> notify, TextWriter error)
    {
        var notifying = arguments.Contains(Notify, StringComparer.Ordinal);
        var given = arguments.Skip(1).Where(a => a != Notify).ToList();
        if (arguments is not [Keep or Free or Auto, ..] || given.Count == 0)
        {
            await error.WriteLineAsync(Usage).ConfigureAwait(false);

            return 2;
        }

        string? problem;
        try
        {
            var paths = given.Select(p => Path.TrimEndingDirectorySeparator(
                p.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(p, UriKind.Absolute, out var uri) && uri.IsFile ? uri.LocalPath : Path.GetFullPath(p))).ToList();
            await using var service = await IpcClient.ConnectAsync(socketPath, ConnectLimit, CancellationToken.None).ConfigureAwait(false);
            await service.CallAsync(Methods.SetAvailability, new AvailabilityRequest(paths, arguments[0]), AnswerLimit).ConfigureAwait(false);
            problem = null;
        }
        catch (ServiceException ex)
        {
            problem = ex.Message;
        }
        catch (ServiceUnavailableException)
        {
            problem = "DA Drive is not running, or did not answer in time. Start DA Drive and try again.";
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            problem = "That is not a path DA Drive can use.";
        }

        if (problem is null)
        {
            return 0;
        }

        await error.WriteLineAsync(problem).ConfigureAwait(false);
        if (notifying)
        {
            await notify("DA Drive", problem).ConfigureAwait(false);
        }

        return 1;
    }
}
