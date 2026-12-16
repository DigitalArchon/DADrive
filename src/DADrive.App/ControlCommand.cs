// SPDX-License-Identifier: GPL-3.0-or-later

using DADrive.App.ViewModels;
using DADrive.Ipc;

namespace DADrive.App;

/// <summary>
/// <c>dadrive status</c>, <c>dadrive pause [&lt;path&gt;]</c> and <c>dadrive resume [&lt;path&gt;]</c>: how syncing stands,
/// folder by folder, and pausing or resuming every sync folder or the one a path is in. They ask the running sync
/// service, and give up after a few seconds.
/// </summary>
internal static class ControlCommand
{
    public const string Status = "status";

    public const string Pause = "pause";

    public const string Resume = "resume";

    public const string Usage = "Usage: dadrive status | dadrive pause [<path>] | dadrive resume [<path>]   (a path in one of your sync folders, or none for all of them)";

    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(5);

    public static bool Handles(string[] arguments) => arguments is [Status or Pause or Resume, ..];

    public static int Run(string[] arguments) =>
        RunAsync(arguments, App.SocketPath(), Console.Out, Console.Error).GetAwaiter().GetResult();

    /// <returns>0 when done (or said); 1 when the service could not be asked or refused; 2 for a wrong command; 3 when no sync folder fits the path.</returns>
    internal static async Task<int> RunAsync(string[] arguments, string socketPath, TextWriter output, TextWriter error, TimeSpan? answerLimit = null)
    {
        if (arguments is not ([Status] or [Pause or Resume] or [Pause or Resume, { Length: > 0 }]))
        {
            await error.WriteLineAsync(Usage).ConfigureAwait(false);

            return 2;
        }

        try
        {
            IpcClient connection;
            try
            {
                connection = await IpcClient.ConnectAsync(socketPath, ConnectLimit, CancellationToken.None).ConfigureAwait(false);
            }
            catch (ServiceUnavailableException)
            {
                await error.WriteLineAsync("DA Drive is not running. Start DA Drive first.").ConfigureAwait(false);

                return 1;
            }

            await using var service = connection;
            var limit = answerLimit ?? AnswerLimit;
            var state = await service.CallAsync<ServiceState>(Methods.GetState, null, limit).ConfigureAwait(false)
                ?? throw new ServiceUnavailableException("No answer");

            if (arguments is [Status])
            {
                await output.WriteLineAsync(Describe(state)).ConfigureAwait(false);

                return 0;
            }

            var pausing = arguments[0] == Pause;
            IReadOnlyList<FolderInfo> folders = state.Folders;
            if (arguments is [_, var given])
            {
                var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(given));
                folders = [.. state.Folders.Where(f => path == f.LocalPath || path.StartsWith(Path.TrimEndingDirectorySeparator(f.LocalPath) + "/", StringComparison.Ordinal))];
                if (folders.Count == 0)
                {
                    await error.WriteLineAsync("That is not in one of your sync folders.").ConfigureAwait(false);

                    return 3;
                }
            }

            var changed = 0;
            foreach (var folder in folders.Where(f => f.Paused != pausing))
            {
                await service.CallAsync<object>(Methods.SetFolderPaused, new FolderPausedRequest(folder.Id, pausing), limit).ConfigureAwait(false);
                changed++;
            }

            await output.WriteLineAsync(folders.Count == 0
                ? "There are no sync folders."
                : changed == 0
                    ? (pausing ? "Already paused." : "Already syncing.")
                    : $"{(pausing ? "Paused" : "Resumed")}: {string.Join(", ", folders.Where(f => f.Paused != pausing).Select(f => Plain(f.LocalPath)))}.").ConfigureAwait(false);

            return 0;
        }
        catch (ServiceException ex)
        {
            await error.WriteLineAsync(ex.Message).ConfigureAwait(false);

            return 1;
        }
        catch (ServiceUnavailableException)
        {
            await error.WriteLineAsync("DA Drive did not answer in time. Try again in a moment.").ConfigureAwait(false);

            return 1;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            await error.WriteLineAsync("That is not a path DA Drive can use.").ConfigureAwait(false);

            return 1;
        }
    }

    /// <summary>How syncing stands, a line for the whole and one for each sync folder.</summary>
    internal static string Describe(ServiceState state)
    {
        var lines = new List<string>();
        if (!state.Account.SignedIn)
        {
            lines.Add("Not signed in.");
        }

        // In words, never the state's own name: before the first sync folder, the first thing a new user was shown
        // here was "NotSyncing".
        var whole = state.Status switch
        {
            OverallStatus.UpToDate when MainWindowViewModel.PausedAmongUpToDate(state) is > 0 and var paused => MainWindowViewModel.PartlyPaused(state.Folders.Count - paused, paused) + ".",
            OverallStatus.UpToDate => "Up to date.",
            OverallStatus.Syncing => "Syncing.",
            OverallStatus.Starting => "Starting.",
            OverallStatus.Paused => "Paused.",
            OverallStatus.Offline => "Offline: Proton cannot be reached.",
            OverallStatus.Failed => "Something failed: open DA Drive to see what.",
            OverallStatus.NeedsAttention => "Needs your attention: open DA Drive to see what.",
            _ => state.Account.SignedIn ? "No folders are being synced yet." : null,
        };
        if (whole is not null)
        {
            lines.Insert(0, whole);
        }

        foreach (var folder in state.Folders)
        {
            var status = folder.Status switch
            {
                FolderStatus.UpToDate => "up to date",
                FolderStatus.Syncing => folder.ItemsLeft is > 0 and var left ? $"syncing, {left:N0} left" : "syncing",
                FolderStatus.Starting => "starting",
                FolderStatus.Paused => "paused",
                FolderStatus.Missing => "missing",
                FolderStatus.Incomplete => "not all synced",
                FolderStatus.Failed => "a problem",
                _ => "stopped",
            };
            lines.Add($"{Plain(folder.LocalPath)}: {status}{(folder.Problem is { Length: > 0 } problem ? $" ({Plain(problem)})" : string.Empty)}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>What the service said, on one line and with nothing a terminal would act on.</summary>
    private static string Plain(string text) => new([.. text.Select(c => char.IsControl(c) ? ' ' : c)]);
}
